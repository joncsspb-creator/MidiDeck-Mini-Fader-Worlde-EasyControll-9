using System.IO;
using System.Text;

namespace MidiDeck.App;

/// <summary>
/// Только чтение: следит за параметрами Voicemeeter и печатает любые изменения.
/// Ничего не пишет в VM — используется для диагностики «дёргания» громкостей.
/// </summary>
public static class VmWatchTest
{
    public static int Run(int seconds, string? outPath)
    {
        var lines = new List<string>();
        void Say(string s) { lines.Add(s); Console.WriteLine(s); }

        using var vm = new VoicemeeterClient();
        var rc = vm.LoginRaw();
        Say($"{DateTime.Now:HH:mm:ss.fff} login rc={rc}");
        if (rc < 0)
        {
            Say("rc<0 — не подключиться, мониторинг невозможен");
            return 1;
        }

        var names = new List<string>();
        for (var i = 0; i < 8; i++) { names.Add($"Strip[{i}].Gain"); names.Add($"Strip[{i}].Mute"); }
        for (var i = 0; i < 8; i++) names.Add($"Bus[{i}].Gain");

        for (var i = 0; i < 8; i++)
        {
            if (vm.TryGetString($"Strip[{i}].Label", out var l))
                Say($"Strip[{i}].Label = \"{l}\"");
        }

        var last = new Dictionary<string, float>();
        var first = true;
        var end = DateTime.UtcNow.AddSeconds(seconds);
        var changes = 0;

        while (DateTime.UtcNow < end)
        {
            vm.IsDirty();
            foreach (var n in names)
            {
                if (!vm.TryGet(n, out var v)) continue;
                if (last.TryGetValue(n, out var prev) && Math.Abs(prev - v) > 0.0001f)
                {
                    changes++;
                    Say($"{DateTime.Now:HH:mm:ss.fff}  {n}: {prev:F2} → {v:F2}");
                }
                else if (first)
                {
                    Say($"{DateTime.Now:HH:mm:ss.fff}  {n} = {v:F2}");
                }
                last[n] = v;
            }
            first = false;
            Thread.Sleep(200);
        }

        Say($"{DateTime.Now:HH:mm:ss.fff} done, changes={changes}");

        try
        {
            outPath ??= Path.Combine(AppContext.BaseDirectory, "vmwatch-result.txt");
            File.WriteAllText(outPath, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { }

        return 0;
    }
}
