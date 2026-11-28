using System.IO;

namespace MidiDeck.App;

/// <summary>Проверка Home Assistant: доступность, сущности, запись яркости.</summary>
public static class HaTest
{
    public static int Run()
    {
        var lines = new List<string>();
        void Line(string s) { lines.Add(s); Paths.Log("hatest: " + s); }

        var cfg = AppConfig.Load();
        Line($"config: enabled={cfg.HomeAssistant.Enabled} url={cfg.HomeAssistant.BaseUrl} token={(cfg.HomeAssistant.Token.Length > 0 ? "set" : "empty")}");

        using var ha = new HaClient(cfg.HomeAssistant);
        if (!ha.PingAsync().GetAwaiter().GetResult())
        {
            Line("НЕ ОТВЕЧАЕТ — проверь адрес и токен");
            Write(lines);
            return 1;
        }
        Line("API отвечает");

        var entities = ha.GetEntitiesAsync().GetAwaiter().GetResult();
        Line($"сущностей: {entities.Count}");
        foreach (var e in entities.Take(40))
            Line($"  • {e.Id} — {e.Label}");

        Write(lines);
        return 0;
    }

    /// <summary>Проверка дебаунса: 15 быстрых значений → должно уйти 1–2 команды.</summary>
    public static int Debounce()
    {
        var cfg = AppConfig.Load();
        using var ha = new HaClient(cfg.HomeAssistant);
        var before = ha.SentCount;

        for (var i = 1; i <= 15; i++)
        {
            ha.SetBrightnessAsync("light.lampa1", i * 6).GetAwaiter().GetResult();
            Thread.Sleep(40);
        }

        Thread.Sleep(1200);
        var sent = ha.SentCount - before;
        Paths.Log($"hadebounce: 15 значений за 600 мс → отправок: {sent}");

        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "hadebounce-result.txt"),
                $"отправок: {sent} из 15 значений\n", new System.Text.UTF8Encoding(false));
        }
        catch { }

        return sent <= 2 ? 0 : 1;
    }

    private static void Write(List<string> lines)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "hatest-result.txt"),
                string.Join(Environment.NewLine, lines) + Environment.NewLine,
                new System.Text.UTF8Encoding(false));
        }
        catch { }
    }
}
