using System.Runtime.InteropServices;

namespace MidiDeck.Midi;

public sealed class MidiEvent
{
    public DateTime At { get; init; } = DateTime.Now;
    public int Channel { get; init; }
    public string Kind { get; init; } = "";
    public int Data1 { get; init; }
    public int Data2 { get; init; }

    public string Key => $"{Kind}:{Channel}:{Data1}";
}

/// <summary>WinMM input with per-control coalescing (last value wins).</summary>
public sealed class MidiInput : IDisposable
{
    private const uint MIM_DATA = 0x3C3;
    private const uint CALLBACK_FUNCTION = 0x00030000;

    private delegate void MidiInProc(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Caps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")] private static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint midiInGetDevCaps(UIntPtr id, ref Caps caps, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiInOpen(out IntPtr h, uint id, MidiInProc cb, IntPtr inst, uint flags);
    [DllImport("winmm.dll")] private static extern uint midiInStart(IntPtr h);
    [DllImport("winmm.dll")] private static extern uint midiInStop(IntPtr h);
    [DllImport("winmm.dll")] private static extern uint midiInReset(IntPtr h);
    [DllImport("winmm.dll")] private static extern uint midiInClose(IntPtr h);

    private readonly object _gate = new();
    private readonly Dictionary<string, MidiEvent> _pending = new();
    private readonly System.Timers.Timer _flush;
    private MidiInProc? _callback;
    private IntPtr _handle = IntPtr.Zero;
    private int _deviceIndex = -1;

    public event Action<MidiEvent>? ControlChanged;
    public event Action<IReadOnlyList<MidiEvent>>? Batch;
    public event Action<string>? Log;

    public string DeviceName { get; private set; } = "";
    public bool IsOpen => _handle != IntPtr.Zero;
    public int CoalesceMs { get; set; } = 20;

    public MidiInput()
    {
        _flush = new System.Timers.Timer(20) { AutoReset = true };
        _flush.Elapsed += (_, _) => Flush();
    }

    public static IReadOnlyList<string> EnumerateDevices()
    {
        var result = new List<string>();
        uint n = midiInGetNumDevs();
        for (uint i = 0; i < n; i++)
        {
            var caps = new Caps { szPname = "" };
            if (midiInGetDevCaps((UIntPtr)i, ref caps, (uint)Marshal.SizeOf(caps)) == 0)
                result.Add(caps.szPname);
        }
        return result;
    }

    public bool Open(string? nameContains = null)
    {
        Close();
        uint n = midiInGetNumDevs();
        int chosen = -1;
        for (uint i = 0; i < n; i++)
        {
            var caps = new Caps { szPname = "" };
            uint rc = midiInGetDevCaps((UIntPtr)i, ref caps, (uint)Marshal.SizeOf(caps));
            if (rc != 0) continue;
            if (nameContains is null || caps.szPname.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            {
                chosen = (int)i;
                DeviceName = caps.szPname;
                break;
            }
        }
        if (chosen < 0)
        {
            Log?.Invoke("device not found");
            return false;
        }

        _callback = OnMidiIn;
        uint open = midiInOpen(out _handle, (uint)chosen, _callback, IntPtr.Zero, CALLBACK_FUNCTION);
        if (open != 0)
        {
            _handle = IntPtr.Zero;
            Log?.Invoke($"midiInOpen failed: {open}");
            return false;
        }
        uint start = midiInStart(_handle);
        if (start != 0)
        {
            Log?.Invoke($"midiInStart failed: {start}");
            midiInClose(_handle);
            _handle = IntPtr.Zero;
            return false;
        }
        _deviceIndex = chosen;
        _flush.Start();
        Log?.Invoke($"opened \"{DeviceName}\" index={chosen}");
        return true;
    }

    private void OnMidiIn(IntPtr h, uint msg, IntPtr inst, IntPtr p1, IntPtr p2)
    {
        if (msg != MIM_DATA) return;
        long m = p1.ToInt64();
        uint status = (uint)(m & 0xFF);
        uint d1 = (uint)((m >> 8) & 0xFF);
        uint d2 = (uint)((m >> 16) & 0xFF);

        string kind;
        switch (status & 0xF0)
        {
            case 0x80: kind = "noteoff"; break;
            case 0x90: kind = d2 == 0 ? "noteoff" : "noteon"; break;
            case 0xB0: kind = "cc"; break;
            case 0xE0: kind = "pitchbend"; break;
            default: return;
        }

        var ev = new MidiEvent
        {
            Channel = (int)(status & 0x0F) + 1,
            Kind = kind,
            Data1 = (int)d1,
            Data2 = (int)d2
        };

        lock (_gate) _pending[ev.Key] = ev;
    }

    private void Flush()
    {
        List<MidiEvent>? batch = null;
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            batch = _pending.Values.ToList();
            _pending.Clear();
        }
        foreach (var e in batch) ControlChanged?.Invoke(e);
        Batch?.Invoke(batch);
    }

    public void Close()
    {
        _flush.Stop();
        if (_handle == IntPtr.Zero) return;
        midiInStop(_handle);
        midiInReset(_handle);
        midiInClose(_handle);
        _handle = IntPtr.Zero;
        _deviceIndex = -1;
    }

    public void Dispose()
    {
        Close();
        _flush.Dispose();
    }
}
