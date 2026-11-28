using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace MidiDeck.App;

public static class VmTest
{
    private static readonly string[] VmProcessNames =
    {
        "voicemeeter8x64", "voicemeeter8", "voicemeeterpro", "voicemeeter", "voicemeeterbanana"
    };

    public static int Run()
    {
        var result = new List<string>();
        void Line(string s) { result.Add(s); Paths.Log("vmtest: " + s); }

        int exitCode = 0;
        try
        {
            Line($"process: {(Environment.Is64BitProcess ? "x64" : "x86")}, session={Process.GetCurrentProcess().SessionId}, " +
                 $"elevated={IsElevated()}, user={Environment.UserName}");
            Line("dll: " + DescribeDll());

            var found = new List<string>();
            foreach (var name in VmProcessNames)
            {
                try
                {
                    var count = Process.GetProcessesByName(name).Length;
                    if (count > 0) found.Add($"{name}={count}");
                }
                catch { }
            }
            Line("vm processes: " + (found.Count > 0 ? string.Join(", ", found) : "не найдены (из этого процесса)"));

            using var vm = new VoicemeeterClient();
            int rc = vm.LoginRaw();
            Line($"VBVMR_Login rc={rc}");

            if (rc < 0)
            {
                Line("rc<0: клиент Remote API не создан");
                Line("проверь по порядку: (1) запуск от администратора, (2) версия DLL = версия VM, (3) VM в этой же сессии");
                exitCode = 1;
            }
            else
            {
                foreach (var p in new[] { "Strip[0].Gain", "Strip[0].Mute", "Bus[0].Gain" })
                    Line(vm.TryGet(p, out var v) ? $"{p} = {v:F2}" : $"{p} unavailable");

                if (vm.TryGet("Strip[0].Gain", out var original))
                {
                    vm.TrySet("Strip[0].Gain", -6f);
                    // Remote API отдаёт снапшот с задержкой: сначала дренируем dirty, потом читаем
                    Thread.Sleep(1200);
                    vm.IsDirty();
                    Thread.Sleep(250);
                    vm.TryGet("Strip[0].Gain", out var after);
                    Line($"wrote -6 dB, read back {after:F2} (lag ~1 cycle is normal)");

                    vm.TrySet("Strip[0].Gain", original);
                    Thread.Sleep(1200);
                    vm.IsDirty();
                    Thread.Sleep(250);
                    vm.TryGet("Strip[0].Gain", out var restored);
                    Line($"restored {restored:F2} (was {original:F2})");
                }
            }
        }
        catch (Exception ex)
        {
            Line("exception: " + ex);
            exitCode = 1;
        }

        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "vmtest-result.txt"),
                string.Join(Environment.NewLine, result) + Environment.NewLine +
                "data root: " + Paths.Root + Environment.NewLine,
                new UTF8Encoding(false));
        }
        catch { }

        return exitCode;
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static string DescribeDll()
    {
        foreach (var dir in new[]
                 {
                     @"C:\Program Files (x86)\VB\Voicemeeter",
                     @"C:\Program Files\VB\Voicemeeter"
                 })
        {
            foreach (var name in new[] { "VoicemeeterRemote64.dll", "VoicemeeterRemote.dll" })
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                var info = FileVersionInfo.GetVersionInfo(path);
                return $"{path} (v{info.FileVersion})";
            }
        }
        return "не найдена";
    }
}
