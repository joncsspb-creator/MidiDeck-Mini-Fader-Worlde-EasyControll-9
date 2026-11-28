using MidiDeck.Midi;

namespace MidiDeck.App;

public sealed class RouteRule
{
    /// <summary>"cc:3", "cc1:3", "note:36"</summary>
    public string Control { get; set; } = "";

    /// <summary>log | obs.volume | obs.mute | obs.scene | ha.brightness | ha.toggle</summary>
    public string Target { get; set; } = "log";

    /// <summary>OBS input name or Home Assistant entity_id</summary>
    public string Arg { get; set; } = "";

    /// <summary>lin | sq (perceptual for volume/brightness)</summary>
    public string Curve { get; set; } = "lin";

    public double Min { get; set; }
    public double Max { get; set; } = 1;

    /// <summary>abs | toggle (для кнопок)</summary>
    public string Mode { get; set; } = "abs";

    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => Control.Trim().ToLowerInvariant();
}

public static class Transform
{
    public static double Apply(double normalized, string curve, double min, double max)
    {
        normalized = Math.Clamp(normalized, 0, 1);
        if (string.Equals(curve, "sq", StringComparison.OrdinalIgnoreCase))
            normalized *= normalized;
        return min + normalized * (max - min);
    }

    public static string Describe(RouteRule r, int value127)
        => $"{r.Control} → {r.Target}({r.Arg}) = {Apply(value127 / 127.0, r.Curve, r.Min, r.Max):F3}";
}

public sealed class Router : IDisposable
{
    private readonly AppConfig _cfg;
    private readonly ObsClient _obs;
    private readonly HaClient _ha;
    private readonly VoicemeeterClient _vm;
    private readonly IdlerClient _idler;
    private volatile Dictionary<string, List<RouteRule>> _rules;
    private readonly Dictionary<string, bool> _toggleState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastLog = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastMomentary = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Кнопка попросила показать/спрятать окно приложения.</summary>
    public event Action? ToggleWindowRequested;

    public Router(AppConfig cfg, ObsClient obs, HaClient ha, VoicemeeterClient vm, IdlerClient idler)
    {
        _cfg = cfg;
        _obs = obs;
        _ha = ha;
        _vm = vm;
        _idler = idler;
        _rules = BuildRules(cfg.Routes);
        Paths.Log($"router: {cfg.Routes.Count} правил, {_rules.Count} контролов");
    }

    private static Dictionary<string, List<RouteRule>> BuildRules(IEnumerable<RouteRule> rules)
    {
        var map = new Dictionary<string, List<RouteRule>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Control)) continue;
            if (!map.TryGetValue(rule.Key, out var list))
                map[rule.Key] = list = new List<RouteRule>();
            list.Add(rule);
        }
        return map;
    }

    /// <summary>Перестраивает таблицу маршрутов без перезапуска приложения.</summary>
    public void Reload()
    {
        _rules = BuildRules(_cfg.Routes);
        Paths.Log($"router: перезагружено, {_cfg.Routes.Count} правил");
    }

    public int RuleCount => _cfg.Routes.Count;

    /// <summary>Текущие состояния переключателей (mute и т.п.).</summary>
    public IReadOnlyDictionary<string, bool> Toggles => _toggleState;

    public void RestoreToggles(IReadOnlyDictionary<string, bool> state)
    {
        foreach (var kv in state) _toggleState[kv.Key] = kv.Value;
    }

    public IReadOnlyList<RouteRule> RulesForKey(MidiEvent e)
    {
        var rules = _rules;
        var keys = new[] { $"{e.Kind}:{e.Data1}", $"{(e.Kind == "cc" ? "cc" + e.Channel : e.Kind)}:{e.Data1}" };
        foreach (var k in keys)
            if (rules.TryGetValue(k, out var list)) return list;
        return Array.Empty<RouteRule>();
    }

    public async Task HandleAsync(MidiEvent e)
    {
        var rules = _rules;
        List<RouteRule>? byNumber;
        if (!rules.TryGetValue($"{e.Kind}:{e.Data1}", out byNumber) &&
            !rules.TryGetValue($"{(e.Kind == "cc" ? "cc" + e.Channel : e.Kind)}:{e.Data1}", out byNumber))
            return;

        foreach (var rule in byNumber)
        {
            try
            {
                await ApplyAsync(rule, e);
            }
            catch (Exception ex)
            {
                Paths.Log($"route {rule.Control}→{rule.Target} failed: {ex.Message}");
            }
        }
    }

    private async Task ApplyAsync(RouteRule rule, MidiEvent e)
    {
        switch (rule.Target.ToLowerInvariant())
        {
            case "vm.gain":
                if (!_cfg.Vm.Enabled) return;
                _vm.TrySet(rule.Arg + ".Gain", (float)Value(rule, e.Data2, -60, 12));
                break;

            case "vm.bus":
                if (!_cfg.Vm.Enabled) return;
                _vm.TrySet(rule.Arg + ".Gain", (float)Value(rule, e.Data2, -60, 12));
                break;

            case "vm.mute":
                if (!_cfg.Vm.Enabled) return;
                if (rule.Mode == "toggle")
                {
                    if (e.Data2 < 64) return;
                    var vmKey = "vm-mute:" + rule.Arg;
                    _toggleState[vmKey] = !_toggleState.GetValueOrDefault(vmKey);
                    _vm.TrySet(rule.Arg + ".Mute", _toggleState[vmKey] ? 1 : 0);
                }
                else
                {
                    _vm.TrySet(rule.Arg + ".Mute", e.Data2 >= 64 ? 1 : 0);
                }
                break;

            case "log":
                LogThrottled(rule.Arg + rule.Control, Transform.Describe(rule, e.Data2));
                break;

            case "app.toggle-window":
                if (e.Data2 < 64) return;
                if (!MomentaryAllowed(rule.Control)) return;
                ToggleWindowRequested?.Invoke();
                break;

            case "idler.press":
                if (!_cfg.Idler.Enabled) return;
                if (e.Data2 < 64) return;
                if (!MomentaryAllowed(rule.Control)) return;
                _ = _idler.PressAsync(rule.Arg);
                break;

            case "idler.value":
                if (!_cfg.Idler.Enabled) return;
                _ = _idler.SetValueAsync(rule.Arg, Value(rule, e.Data2, 0, 1), e.Data2);
                break;

            case "obs.volume":
                if (!_cfg.Obs.Enabled) return;
                await _obs.SetVolumeAsync(rule.Arg, Transform.Apply(e.Data2 / 127.0, rule.Curve, 0, 1));
                break;

            case "obs.mute":
                if (!_cfg.Obs.Enabled) return;
                if (e.Data2 < 64 && rule.Mode == "toggle") return;
                if (rule.Mode == "toggle")
                {
                    var key = "mute:" + rule.Arg;
                    _toggleState[key] = !_toggleState.GetValueOrDefault(key);
                    await _obs.SetMuteAsync(rule.Arg, _toggleState[key]);
                }
                else
                {
                    await _obs.SetMuteAsync(rule.Arg, e.Data2 >= 64);
                }
                break;

            case "obs.scene":
                if (!_cfg.Obs.Enabled) return;
                if (e.Data2 < 64) return;
                await _obs.SetSceneAsync(rule.Arg);
                break;

            case "ha.brightness":
                if (!_cfg.HomeAssistant.Enabled) return;
                await _ha.SetBrightnessAsync(rule.Arg,
                    (int)Math.Round(Transform.Apply(e.Data2 / 127.0, rule.Curve, 0, 100)));
                break;

            case "ha.temp":
                if (!_cfg.HomeAssistant.Enabled) return;
                await _ha.SetTempAsync(rule.Arg,
                    (int)Math.Round(Value(rule, e.Data2, 2000, 6500)));
                break;

            case "ha.toggle":
                if (!_cfg.HomeAssistant.Enabled) return;
                if (e.Data2 < 64) return;
                await _ha.ToggleAsync(rule.Arg);
                break;

            default:
                LogThrottled(rule.Control + rule.Target, $"неизвестная цель {rule.Target}");
                break;
        }
    }

    /// <summary>Кнопки шлют 127 и на нажатие, и на отпускание — гасим дребезг.</summary>
    private bool MomentaryAllowed(string key)
    {
        var now = DateTime.UtcNow;
        if (_lastMomentary.TryGetValue(key, out var last) && (now - last).TotalMilliseconds < 350) return false;
        _lastMomentary[key] = now;
        return true;
    }

    private static double Value(RouteRule rule, int value127, double defaultMin, double defaultMax)
    {
        double min = rule.Min, max = rule.Max;
        if (min == 0 && max == 1) { min = defaultMin; max = defaultMax; }
        return Transform.Apply(value127 / 127.0, rule.Curve, min, max);
    }

    private void LogThrottled(string key, string message)
    {
        var now = DateTime.UtcNow;
        if (_lastLog.TryGetValue(key, out var last) && (now - last).TotalMilliseconds < 400) return;
        _lastLog[key] = now;
        Paths.Log("route: " + message);
    }

    public void Dispose()
    {
        _obs.Dispose();
        _ha.Dispose();
    }
}
