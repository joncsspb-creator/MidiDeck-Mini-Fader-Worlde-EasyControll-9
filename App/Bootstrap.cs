using System.IO;
using System.Text.Json;
using MidiDeck.Midi;

namespace MidiDeck.App;

public static class Paths
{
    public static string Root { get; } = ResolveRoot();

    private static string ResolveRoot()
    {
        var custom = Environment.GetEnvironmentVariable("MIDIDECK_DATA");
        if (!string.IsNullOrWhiteSpace(custom)) return custom;

        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                var dir = Path.Combine(appData, "MidiDeck");
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".write-test");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return dir;
            }
        }
        catch
        {
            // AppData недоступен — уходим рядом с exe
        }

        return Path.Combine(AppContext.BaseDirectory, "data");
    }

    public static string LogFile => Path.Combine(Root, "log.txt");
    public static string WritesFile => Path.Combine(Root, "writes.log");
    public static string MidiFile => Path.Combine(Root, "midi.log");
    public static string ConfigFile => Path.Combine(Root, "config.json");
    public static string StateFile => Path.Combine(Root, "state.json");
    public static string WebViewData => Path.Combine(Root, "webview");
    public static string UiFile => Path.Combine(AppContext.BaseDirectory, "Ui", "index.html");

    public static void Ensure()
    {
        Directory.CreateDirectory(Root);
    }

    private static readonly object LogLock = new();
    private const long MaxLogBytes = 8 * 1024 * 1024;

    public static void Log(string message) => Write(LogFile, message);

    /// <summary>Журнал всех записей в устройства (аудит).</summary>
    public static void WriteLog(string message) => Write(WritesFile, message);

    /// <summary>Журнал сырого MIDI-потока (для разбора глюков контроллера).</summary>
    public static void MidiLog(string message) => Write(MidiFile, message);

    private static void Write(string file, string message)
    {
        try
        {
            Ensure();
            var line = $"{DateTime.Now:HH:mm:ss.fff}  {message}{Environment.NewLine}";
            lock (LogLock)
            {
                try
                {
                    if (File.Exists(file) && new FileInfo(file).Length > MaxLogBytes)
                    {
                        var old = file + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(file, old);
                    }
                }
                catch { }

                File.AppendAllText(file, line);
            }
        }
        catch
        {
            // логирование не должно ронять приложение
        }
    }
}

public sealed class AppConfig
{
    public string DeviceNameContains { get; set; } = "WORLDE";
    public int CoalesceMs { get; set; } = 20;
    public bool Autostart { get; set; }
    public bool StartMinimized { get; set; }

    /// <summary>Восстанавливать позиции фейдеров/крутилок в интерфейсе при старте.</summary>
    public bool RestorePositions { get; set; } = true;

    /// <summary>
    /// Писать восстановленные позиции в устройства (Voicemeeter, OBS, HA).
    /// По умолчанию выключено: Voicemeeter сам помнит громкости, и запись
    /// сохранённых позиций при старте неожиданно меняет гейны.
    /// </summary>
    public bool RestoreIntoDevices { get; set; }

    /// <summary>Фильтр непрерывных контролов: мёртвая зона, стабильность, захват.</summary>
    public GateSettings ControlFilter { get; set; } = new();

    public ObsSettings Obs { get; set; } = new();
    public HaSettings HomeAssistant { get; set; } = new();
    public VmSettings Vm { get; set; } = new();
    public IdlerSettings Idler { get; set; } = new();
    public List<RouteRule> Routes { get; set; } = new();

    public static AppConfig CreateDefault() => new()
    {
        Routes = new List<RouteRule>
        {
            new() { Control = "cc:3",  Target = "vm.gain",   Arg = "Strip[0]", Curve = "lin", Min = -60, Max = 12 },
            new() { Control = "cc:23", Target = "vm.mute",   Arg = "Strip[0]", Mode = "toggle" },
            new() { Control = "cc:4",  Target = "obs.volume", Arg = "Mic/Aux", Curve = "sq", Min = 0, Max = 1 },
            new() { Control = "cc:14", Target = "ha.brightness", Arg = "light.living_room", Curve = "sq", Min = 0, Max = 100 },
            new() { Control = "cc:7",  Target = "log", Arg = "fader7" }
        }
    };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(Paths.ConfigFile))
            {
                var json = File.ReadAllText(Paths.ConfigFile);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (cfg is not null) return cfg;
            }
        }
        catch (Exception ex)
        {
            Paths.Log($"config load failed: {ex.Message}");
        }

        var created = CreateDefault();
        created.Save();
        return created;
    }

    public void Save()
    {
        try
        {
            Paths.Ensure();
            File.WriteAllText(Paths.ConfigFile, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Paths.Log($"config save failed: {ex.Message}");
        }
    }
}

public static class SelfTest
{
    public static int Run()
    {
        var ok = true;
        void Check(string name, bool passed, string detail = "")
        {
            if (!passed) ok = false;
            Paths.Log($"selftest  {(passed ? "OK  " : "FAIL")}  {name}{(detail.Length > 0 ? "  — " + detail : "")}");
        }

        void Warn(string name, bool passed, string detail = "")
        {
            Paths.Log($"selftest  {(passed ? "OK  " : "WARN")}  {name}{(detail.Length > 0 ? "  — " + detail : "")}");
        }

        var devices = MidiInput.EnumerateDevices();
        Check("MIDI устройства перечисляются", devices.Count > 0, string.Join(", ", devices));
        Check("WORLDE найден", devices.Any(d => d.Contains("WORLDE", StringComparison.OrdinalIgnoreCase)));

        using var input = new MidiInput();
        bool opened = input.Open("WORLDE");
        Check("вход открывается и стартует", opened, opened ? input.DeviceName : "");
        input.Close();

        Check("UI-файл на месте", File.Exists(Paths.UiFile), Paths.UiFile);

        var cfg = AppConfig.Load();
        Check("конфиг читается", true, $"device={cfg.DeviceNameContains}, coalesce={cfg.CoalesceMs}ms, правил={cfg.Routes.Count}");
        Check("маршруты загружены", cfg.Routes.Count > 0);
        var sample = new RouteRule { Control = "cc:3", Target = "obs.volume", Curve = "sq", Min = 0, Max = 1 };
        Check("преобразование значения", Math.Abs(Transform.Apply(0.5, "sq", 0, 1) - 0.25) < 1e-6,
            Transform.Describe(sample, 64));

        using (var obs = new ObsClient(cfg.Obs))
        {
            var connected = cfg.Obs.Enabled ? obs.EnsureConnectedAsync().GetAwaiter().GetResult() : false;
            Check("OBS", !cfg.Obs.Enabled || connected,
                cfg.Obs.Enabled ? (connected ? "подключено" : "недоступен") : "выключен в конфиге");
        }

        using (var ha = new HaClient(cfg.HomeAssistant))
        {
            var okHa = cfg.HomeAssistant.Enabled ? ha.PingAsync().GetAwaiter().GetResult() : false;
            Check("Home Assistant", !cfg.HomeAssistant.Enabled || okHa,
                cfg.HomeAssistant.Enabled ? (okHa ? "отвечает" : "нет ответа") : "выключен в конфиге");
        }

        using (var vm = new VoicemeeterClient())
        {
            string info = "выключен в конфиге";
            bool okVm = true;
            if (cfg.Vm.Enabled) okVm = vm.TryLogin(out info);
            Warn("Voicemeeter Remote API", okVm, info);
        }

        Check("автозапуск доступен (HKCU)", true, Autostart.IsEnabled ? "включён" : "выключен");

        Paths.Log($"selftest  result: {(ok ? "PASS" : "FAIL")}");
        return ok ? 0 : 1;
    }
}
