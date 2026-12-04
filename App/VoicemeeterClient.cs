using System.IO;
using System.Runtime.InteropServices;

namespace MidiDeck.App;

public sealed class VmSettings
{
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Voicemeeter Remote API (VoicemeeterRemote64.dll).
/// Позволяет управлять громкостями/мьютами напрямую, без MIDI, и читать состояние обратно.
/// </summary>
public sealed class VoicemeeterClient : IDisposable
{
    private const string Dll = "VoicemeeterRemote64.dll";
    private bool _loggedIn;
    private bool _session;

    private static readonly string[] CandidateDirs =
    {
        @"C:\Program Files (x86)\VB\Voicemeeter",
        @"C:\Program Files\VB\Voicemeeter"
    };

    static VoicemeeterClient()
    {
        NativeLibrary.SetDllImportResolver(typeof(VoicemeeterClient).Assembly, (name, _, _) =>
        {
            if (!string.Equals(name, Dll, StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
            foreach (var dir in CandidateDirs)
            {
                var path = Path.Combine(dir, Dll);
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle)) return handle;
            }
            return IntPtr.Zero;
        });
    }

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_Login();

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_Logout();

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_RunVoicemeeter(int type);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetVoicemeeterType(out int type);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetVoicemeeterVersion(out int version);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_IsParametersDirty();

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, out float value);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetParameterStringA(
        [MarshalAs(UnmanagedType.LPStr)] string name,
        [MarshalAs(UnmanagedType.LPStr)] System.Text.StringBuilder value);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_SetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, float value);

    public bool IsLoggedIn => _loggedIn;
    public int Edition { get; private set; }

    /// <summary>Сессия с DLL открыта (VM при этом может быть ещё не запущена).</summary>
    public bool HasSession => _session;

    /// <summary>Запущен ли сам процесс Voicemeeter (любой редакции).</summary>
    public static bool VmProcessRunning()
    {
        foreach (var name in new[] { "voicemeeter8x64", "voicemeeter8", "voicemeeterpro", "voicemeeter", "voicemeeterbanana" })
        {
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName(name).Length > 0) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>Проверка, что запущенная Voicemeeter отвечает.</summary>
    public bool IsAlive()
    {
        if (!_session || !_loggedIn) return false;
        if (!VmProcessRunning())
        {
            _loggedIn = false;
            return false;
        }

        try
        {
            int rc = VBVMR_GetVoicemeeterType(out _);
            if (rc >= 0) return true;

            Paths.Log($"vm: связь потеряна (rc={rc})");
            _loggedIn = false;
            return false;
        }
        catch
        {
            _loggedIn = false;
            return false;
        }
    }

    /// <summary>
    /// Сбросить локальное состояние сессии. Сам VBVMR_Logout не вызываем:
    /// если Voicemeeter уже завершилась, он роняет процесс (access violation).
    /// </summary>
    public void Reset()
    {
        _session = false;
        _loggedIn = false;
    }

    /// <summary>Сырой вызов VBVMR_Login без побочных эффектов — для диагностики.</summary>
    public int LoginRaw()
    {
        try
        {
            int rc = VBVMR_Login();
            _loggedIn = rc == 0;
            _session = rc is 0 or 1 or -2;
            return rc;
        }
        catch (Exception ex)
        {
            Paths.Log("vm: LoginRaw failed — " + ex.Message);
            return int.MinValue;
        }
    }

    public bool TryLogin(out string message)
    {
        try
        {
            // Пока процесса нет, Login бессмысленен: он открывает «мёртвую» сессию,
            // после чего повторный вызов возвращает -2 до самого Logout.
            if (!VmProcessRunning())
            {
                _session = false;
                _loggedIn = false;
                message = "Voicemeeter не запущена";
                return false;
            }

            int rc = VBVMR_Login();

            // Логаут здесь не вызываем ни при каких кодах: если Voicemeeter
            // завершилась между проверкой процесса и вызовом, Logout роняет процесс.
            if (rc == 1)
            {
                _session = false;
                _loggedIn = false;
                message = "Voicemeeter ещё не готова";
                return false;
            }

            _session = rc == 0;

            if (rc != 0)
            {
                _loggedIn = false;
                message = $"VBVMR_Login rc={rc}";
                return false;
            }

            _loggedIn = true;

            VBVMR_GetVoicemeeterType(out var type);
            VBVMR_GetVoicemeeterVersion(out var version);
            Edition = type;
            message = $"type={type} version={version >> 24}.{(version >> 16) & 0xFF}.{(version >> 8) & 0xFF}";
            Paths.Log("vm: login ok, " + message);
            return true;
        }
        catch (DllNotFoundException)
        {
            message = "VoicemeeterRemote64.dll не найден";
            Paths.Log("vm: " + message);
            return false;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            Paths.Log("vm: login failed — " + ex.Message);
            return false;
        }
    }

    public bool TrySet(string parameter, float value)
    {
        if (!_loggedIn || !VmProcessRunning()) return false;
        try
        {
            int rc = VBVMR_SetParameterFloat(parameter, value);
            if (rc < 0) Paths.Log($"vm: set {parameter}={value:F2} rc={rc}");
            return rc >= 0;
        }
        catch (Exception ex)
        {
            Paths.Log($"vm: set failed — {ex.Message}");
            return false;
        }
    }

    public bool TryGet(string parameter, out float value)
    {
        value = 0;
        if (!_loggedIn || !VmProcessRunning()) return false;
        try
        {
            return VBVMR_GetParameterFloat(parameter, out value) >= 0;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetString(string parameter, out string value)
    {
        value = "";
        if (!_loggedIn || !VmProcessRunning()) return false;
        try
        {
            var sb = new System.Text.StringBuilder(512);
            if (VBVMR_GetParameterStringA(parameter, sb) < 0) return false;
            value = sb.ToString().Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IsDirty()
    {
        if (!_loggedIn || !VmProcessRunning()) return false;
        try { return VBVMR_IsParametersDirty() > 0; }
        catch { return false; }
    }

    public void Dispose()
    {
        // Logout не вызываем: если Voicemeeter уже завершилась, он роняет процесс.
        _loggedIn = false;
        _session = false;
    }
}
