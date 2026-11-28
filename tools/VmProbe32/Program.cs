using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VmProbe32;

internal static class Program
{
    private const string Dll = "VoicemeeterRemote.dll";

    private static readonly string[] Dirs =
    {
        @"C:\Program Files (x86)\VB\Voicemeeter",
        @"C:\Program Files\VB\Voicemeeter"
    };

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_Login();

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetVoicemeeterType(out int type);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetVoicemeeterVersion(out int version);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_GetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, out float value);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_SetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, float value);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    private static extern int VBVMR_Logout();

    private static int Main()
    {
        var sb = new StringBuilder();
        void Say(string s) { Console.WriteLine(s); sb.AppendLine(s); }

        NativeLibrary.SetDllImportResolver(typeof(Program).Assembly, (name, _, _) =>
        {
            if (!string.Equals(name, Dll, StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
            foreach (var d in Dirs)
            {
                var p = Path.Combine(d, Dll);
                if (File.Exists(p) && NativeLibrary.TryLoad(p, out var h))
                {
                    Say("dll: " + p);
                    return h;
                }
            }
            return IntPtr.Zero;
        });

        Say($"probe: {(Environment.Is64BitProcess ? "x64" : "x86")}");

        try
        {
            int rc = VBVMR_Login();
            Say($"VBVMR_Login rc={rc}");

            if (rc >= 0)
            {
                VBVMR_GetVoicemeeterType(out var type);
                VBVMR_GetVoicemeeterVersion(out var version);
                Say($"type={type} version={(version >> 24) & 0xFF}.{(version >> 16) & 0xFF}.{(version >> 8) & 0xFF}.{version & 0xFF}");

                if (VBVMR_GetParameterFloat("Strip[0].Gain", out var gain) >= 0)
                    Say($"Strip[0].Gain={gain:F2}");

                if (VBVMR_GetParameterFloat("Strip[0].Gain", out var original) >= 0)
                {
                    VBVMR_SetParameterFloat("Strip[0].Gain", -6f);
                    Thread.Sleep(250);
                    VBVMR_GetParameterFloat("Strip[0].Gain", out var after);
                    Say($"write -6 dB -> read {after:F2}");
                    VBVMR_SetParameterFloat("Strip[0].Gain", original);
                    Thread.Sleep(200);
                    VBVMR_GetParameterFloat("Strip[0].Gain", out var restored);
                    Say($"restored {restored:F2} (was {original:F2})");
                }

                VBVMR_Logout();
            }
        }
        catch (Exception ex)
        {
            Say("exception: " + ex.Message);
        }

        Say("vm processes: " + string.Join(", ",
            new[] { "voicemeeter8x64", "voicemeeter8", "voicemeeterpro", "voicemeeter" }
                .Select(n => (name: n, count: SafeCount(n)))
                .Where(x => x.count > 0)
                .Select(x => $"{x.name}={x.count}")));

        try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "vmprobe32-result.txt"), sb.ToString(), new UTF8Encoding(false)); }
        catch { }

        return 0;
    }

    private static int SafeCount(string name)
    {
        try { return Process.GetProcessesByName(name).Length; }
        catch { return -1; }
    }
}
