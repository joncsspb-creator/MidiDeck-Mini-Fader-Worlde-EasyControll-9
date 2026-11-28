using System.IO;

namespace MidiDeck.App;

/// <summary>Перебирает имена параметров Voicemeeter и пишет в лог, какие поддерживаются.</summary>
public static class VmParams
{
    public static int Run()
    {
        var lines = new List<string>();

        using var vm = new VoicemeeterClient();
        if (!vm.TryLogin(out var info))
        {
            Paths.Log("vmparams: login failed — " + info);
            return 1;
        }

        lines.Add("login ok: " + info);

        var candidates = new List<string>();
        for (int i = 0; i < 13; i++) candidates.Add($"Strip[{i}].Gain");
        for (int i = 0; i < 13; i++) candidates.Add($"Strip[{i}].Mute");
        for (int i = 0; i < 8; i++) candidates.Add($"Bus[{i}].Gain");
        for (int i = 0; i < 8; i++) candidates.Add($"Bus[{i}].Mute");

        candidates.AddRange(new[]
        {
            "Strip[0].Solo", "Strip[0].Mono", "Strip[0].Comp", "Strip[0].Gate", "Strip[0].Limit",
            "Strip[0].A1", "Strip[0].A2", "Strip[0].B1", "Strip[0].B2",
            "Bus[0].Mono", "Bus[0].EQ", "Bus[0].Sel",
            "Command.Restart", "Command.Save"
        });

        var supported = new List<string>();
        foreach (var name in candidates)
        {
            if (vm.TryGet(name, out var value))
            {
                supported.Add(name);
                lines.Add($"OK   {name,-20} = {value:F2}");
            }
        }

        lines.Insert(0, $"supported: {supported.Count} of {candidates.Count}");

        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "vmparams-result.txt"),
            string.Join(Environment.NewLine, lines) + Environment.NewLine, new System.Text.UTF8Encoding(false));

        foreach (var line in lines) Paths.Log("vmparams: " + line);
        return 0;
    }
}
