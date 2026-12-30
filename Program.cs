using System.Windows;

namespace MidiDeck;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        if (Has("--selftest"))
            return App.SelfTest.Run();

        if (Has("--coretest"))
            return App.CoreTests.Run();

        if (Has("--vmtest"))
            return App.VmTest.Run();

        if (Has("--vmparams"))
            return App.VmParams.Run();

        var vmWatchIndex = Array.IndexOf(args, "--vmwatch");
        if (vmWatchIndex >= 0)
        {
            var secs = vmWatchIndex + 1 < args.Length && int.TryParse(args[vmWatchIndex + 1], out var s) ? s : 60;
            var outIdx = Array.IndexOf(args, "--out");
            var outPath = outIdx >= 0 && outIdx + 1 < args.Length ? args[outIdx + 1] : null;
            return App.VmWatchTest.Run(secs, outPath);
        }

        if (Has("--obstest"))
            return App.ObsTest.Run();

        if (Has("--hatest"))
            return App.HaTest.Run();

        if (Has("--hadebounce"))
            return App.HaTest.Debounce();

        var sceneIndex = Array.IndexOf(args, "--obsscene");
        if (sceneIndex >= 0 && args.Length > sceneIndex + 1)
            return App.ObsTest.SetScene(args[sceneIndex + 1]);

        var valueIndex = Array.IndexOf(args, "--idlervalue");
        if (valueIndex >= 0 && args.Length > valueIndex + 2)
        {
            var cfg = App.AppConfig.Load();
            using var client = new App.IdlerClient(cfg.Idler);
            if (!client.EnsureConnectedAsync().GetAwaiter().GetResult())
            {
                App.Paths.Log("idlervalue: не подключился");
                return 1;
            }
            var name = args[valueIndex + 1];
            var value = double.Parse(args[valueIndex + 2], System.Globalization.CultureInfo.InvariantCulture);
            client.SetValueAsync(name, value, (int)Math.Round(value * 127)).GetAwaiter().GetResult();
            Thread.Sleep(500);
            App.Paths.Log($"idlervalue: отправлено {name}={value}");
            return 0;
        }

        var idlerIndex = Array.IndexOf(args, "--idlertest");
        if (idlerIndex >= 0 && args.Length > idlerIndex + 1)
        {
            var cfg = App.AppConfig.Load();
            using var client = new App.IdlerClient(cfg.Idler);
            if (!client.EnsureConnectedAsync().GetAwaiter().GetResult())
            {
                App.Paths.Log("idlertest: не подключился");
                return 1;
            }
            client.PressAsync(args[idlerIndex + 1]).GetAwaiter().GetResult();
            Thread.Sleep(700);
            App.Paths.Log("idlertest: отправлено " + args[idlerIndex + 1]);
            return 0;
        }

        App.Paths.Ensure();
        App.Paths.Log($"start args=[{string.Join(' ', args)}] root={App.Paths.Root}");

        // один экземпляр: второй просто будит окно первого
        var mutex = new System.Threading.Mutex(true, "MidiDeck.SingleInstance", out var isFirst);
        var restart = Has("--restart");
        if (!isFirst && restart)
        {
            // самовосстановление: ждём, пока прежний экземпляр завершится
            for (var i = 0; i < 60 && !isFirst; i++)
            {
                Thread.Sleep(250);
                try { mutex.Dispose(); } catch { }
                mutex = new System.Threading.Mutex(true, "MidiDeck.SingleInstance", out isFirst);
            }
        }

        if (!isFirst)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting("MidiDeck.ShowWindow", out var existing))
                    existing.Set();
            }
            catch { }
            return 0;
        }

        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "MidiDeck.ShowWindow");
        try
        {
            var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            bool elevated = new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            App.Paths.Log($"env: user={Environment.UserName} identity={id.Name} elevated={elevated} " +
                          $"appdata='{Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)}' " +
                          $"session={System.Diagnostics.Process.GetCurrentProcess().SessionId}");
        }
        catch (Exception ex)
        {
            App.Paths.Log("env: " + ex.Message);
        }

        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow(startHidden: Has("--tray"), showEvent: showEvent);
        app.Run(window);
        return 0;
    }
}
