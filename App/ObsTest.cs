using System.IO;
using System.Text.Json;

namespace MidiDeck.App;

/// <summary>Проверка подключения к OBS и инвентаризация источников/сцен.</summary>
public static class ObsTest
{
    public static int Run()
    {
        var lines = new List<string>();
        void Line(string s) { lines.Add(s); Paths.Log("obstest: " + s); }

        var cfg = AppConfig.Load();
        Line($"config: enabled={cfg.Obs.Enabled} host={cfg.Obs.Host}:{cfg.Obs.Port} password={(cfg.Obs.Password.Length > 0 ? "set" : "empty")}");

        using var obs = new ObsClient(cfg.Obs);
        if (!obs.EnsureConnectedAsync().GetAwaiter().GetResult())
        {
            Line("НЕ ПОДКЛЮЧИЛСЯ — OBS запущен? WebSocket-сервер включён?");
            Write(lines);
            return 1;
        }
        Line("подключено");

        var version = obs.CallAsync("GetVersion").GetAwaiter().GetResult();
        if (version is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty("obsVersion", out var ov))
            Line("OBS " + ov.GetString());

        var scene = obs.CallAsync("GetCurrentProgramScene").GetAwaiter().GetResult();
        if (scene is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("currentProgramSceneName", out var cn))
            Line("текущая сцена: " + cn.GetString());

        var scenes = obs.CallAsync("GetSceneList").GetAwaiter().GetResult();
        if (scenes is { ValueKind: JsonValueKind.Object } sl && sl.TryGetProperty("scenes", out var arr))
        {
            var names = arr.EnumerateArray()
                .Select(x => x.TryGetProperty("sceneName", out var n) ? n.GetString() : "?")
                .ToList();
            Line("сцены: " + string.Join(", ", names));
        }

        var inputs = obs.CallAsync("GetInputList").GetAwaiter().GetResult();
        if (inputs is { ValueKind: JsonValueKind.Object } il && il.TryGetProperty("inputs", out var ia))
        {
            foreach (var item in ia.EnumerateArray())
            {
                var name = item.TryGetProperty("inputName", out var n) ? n.GetString() : "?";
                var kind = item.TryGetProperty("inputKind", out var k) ? k.GetString() : "";
                string volume = "";
                var vol = obs.CallAsync("GetInputVolume", new { inputName = name }).GetAwaiter().GetResult();
                if (vol is { ValueKind: JsonValueKind.Object } vo && vo.TryGetProperty("inputVolumeMul", out var mul))
                    volume = $" vol={mul.GetDouble():F2}";
                Line($"источник: {name} [{kind}]{volume}");
            }
        }

        Write(lines);
        return 0;
    }

    public static int SetScene(string name)
    {
        var cfg = AppConfig.Load();
        using var obs = new ObsClient(cfg.Obs);
        if (!obs.EnsureConnectedAsync().GetAwaiter().GetResult())
        {
            Paths.Log("obsscene: не подключился");
            return 1;
        }
        Paths.Log("obsscene: переключаю на " + name);
        obs.SetSceneAsync(name).GetAwaiter().GetResult();
        Thread.Sleep(400);
        return 0;
    }

    private static void Write(List<string> lines)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "obstest-result.txt"),
                string.Join(Environment.NewLine, lines) + Environment.NewLine,
                new System.Text.UTF8Encoding(false));
        }
        catch { }
    }
}
