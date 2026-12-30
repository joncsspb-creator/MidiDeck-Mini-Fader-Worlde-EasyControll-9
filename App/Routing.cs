using MidiDeck.Midi;

namespace MidiDeck.App;

public sealed class RouteRule
{
    /// <summary>"cc:3", "cc1:3", "note:36"</summary>
    public string Control { get; set; } = "";

    /// <summary>log | obs.volume | obs.mute | obs.scene | ha.brightness | ha.toggle | ha.temp | vm.gain | vm.bus | vm.mute | idler.press | idler.value | app.toggle-window</summary>
    public string Target { get; set; } = "log";

    /// <summary>OBS input name, Voicemeeter Strip[n]/Bus[n] or Home Assistant entity_id</summary>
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

/// <summary>
/// Маршрутизация MIDI → устройства. Непрерывные контролы проходят через
/// фильтр шума (ControlGate) и защиту от массового сбоя (BurstGuard).
/// В Voicemeeter пишет только через VmService (один поток-владелец DLL).
/// </summary>
public sealed class Router : IDisposable
{
    private readonly AppConfig _cfg;
    private readonly ObsClient _obs;
    private readonly HaClient _ha;
    private readonly VmService? _vm;
    private readonly IdlerClient _idler;
    private volatile Dictionary<string, List<RouteRule>> _rules;
    private readonly Dictionary<string, bool> _toggleState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastLog = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastMomentary = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gateLock = new();
    private readonly Dictionary<string, ControlGate> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _gateEpoch = new(StringComparer.OrdinalIgnoreCase);
    private readonly BurstGuard _burst = new();
    private long _epoch;
    private bool _vmArmed;

    private readonly Dictionary<string, int> _dropped = new(StringComparer.OrdinalIgnoreCase);
    private long _lastDropLog;

    /// <summary>Кнопка попросила показать/спрятать окно приложения.</summary>
    public event Action? ToggleWindowRequested;

    public Router(AppConfig cfg, ObsClient obs, HaClient ha, VmService? vm, IdlerClient idler)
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
        lock (_gateLock)
        {
            _gates.Clear();
            _gateEpoch.Clear();
            _vmArmed = false;
            _epoch++;
        }
        if (_vm is { IsReady: true }) ArmVmGates();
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

    private static bool IsContinuous(int cc) => cc is >= 3 and <= 11 || cc is >= 14 and <= 21 || cc == 60;

    private static bool IsVmTarget(string target) => target is "vm.gain" or "vm.bus";

    private static bool IsGatedTarget(string target) =>
        target is "vm.gain" or "vm.bus" or "obs.volume" or "ha.brightness" or "ha.temp" or "idler.value";

    private int? ReadVmRaw(RouteRule rule)
    {
        if (_vm is null) return null;
        if (!_vm.TryGet(rule.Arg + ".Gain", out var gain)) return null;
        var span = rule.Max - rule.Min;
        if (Math.Abs(span) < 0.001) return null;
        var raw = (gain - rule.Min) / span * 127.0;
        return (int)Math.Round(Math.Clamp(raw, 0, 127));
    }

    /// <summary>Вызывается, когда Voicemeeter подключилась: включаем захват для её фейдеров.</summary>
    public void ArmVmGates()
    {
        if (_vm is null) return;
        lock (_gateLock)
        {
            _epoch++;
            _vmArmed = _vm.IsReady;
            if (!_vmArmed) return;

            foreach (var rule in _cfg.Routes)
            {
                if (!IsVmTarget(rule.Target)) continue;
                var ctrl = rule.Key;
                var raw = ReadVmRaw(rule);
                if (raw is null) continue;

                var gate = GetOrCreateGate(ctrl, rule);
                gate.Arm(raw);
                _gateEpoch[ctrl] = _epoch;
                Paths.Log($"filter: {ctrl} → {rule.Arg}.Gain захват у позиции {raw} " +
                          $"({Transform.Apply(raw.Value / 127.0, "lin", rule.Min, rule.Max):F2} дБ)");
            }
        }
    }

    public void OnVmLost()
    {
        lock (_gateLock)
        {
            _vmArmed = false;
            _epoch++;
        }
    }

    private ControlGate GetOrCreateGate(string ctrl, RouteRule rule)
    {
        if (_gates.TryGetValue(ctrl, out var existing)) return existing;
        var settings = new GateSettings
        {
            Deadband = _cfg.ControlFilter.Deadband,
            StabilityMs = _cfg.ControlFilter.StabilityMs,
            MinIntervalMs = _cfg.ControlFilter.MinIntervalMs,
            FastDelta = _cfg.ControlFilter.FastDelta,
            PickupTolerance = _cfg.ControlFilter.PickupTolerance,
            Pickup = _cfg.ControlFilter.Pickup && IsVmTarget(rule.Target)
        };
        var gate = new ControlGate(settings);
        _gates[ctrl] = gate;
        return gate;
    }

    private bool PassFilter(RouteRule rule, MidiEvent e, out int value)
    {
        value = e.Data2;
        var ctrl = rule.Key;
        var target = rule.Target.ToLowerInvariant();
        if (!IsGatedTarget(target)) return true;

        var now = Environment.TickCount64;

        if (IsVmTarget(target))
        {
            if (_vm is null || !_cfg.Vm.Enabled) return false;
            lock (_gateLock)
            {
                if (!_vmArmed || !_vm.IsReady) return false;
                var gate = GetOrCreateGate(ctrl, rule);
                if (_gateEpoch.GetValueOrDefault(ctrl) != _epoch)
                {
                    var raw = ReadVmRaw(rule);
                    gate.Arm(raw);
                    _gateEpoch[ctrl] = _epoch;
                }
                var send = gate.Feed(e.Data2, now);
                if (send is null) { CountDrop(ctrl, target); return false; }
                value = send.Value;
                return true;
            }
        }

        lock (_gateLock)
        {
            var gate = GetOrCreateGate(ctrl, rule);
            if (_gateEpoch.GetValueOrDefault(ctrl) != _epoch)
            {
                gate.Arm(null);
                _gateEpoch[ctrl] = _epoch;
            }
            var send = gate.Feed(e.Data2, now);
            if (send is null) { CountDrop(ctrl, target); return false; }
            value = send.Value;
            return true;
        }
    }

    private void CountDrop(string ctrl, string target)
    {
        var now = Environment.TickCount64;
        lock (_dropsLock)
        {
            _dropped[ctrl] = _dropped.GetValueOrDefault(ctrl) + 1;
            if (now - _lastDropLog < 10000) return;
            _lastDropLog = now;
            var text = string.Join(", ", _dropped.Select(kv => $"{kv.Key}×{kv.Value}"));
            _dropped.Clear();
            Paths.Log($"filter: отброшено шумовых/незахваченных событий: {text}");
        }
    }

    private readonly object _dropsLock = new();

    public async Task HandleAsync(MidiEvent e)
    {
        var rules = RulesForKey(e);
        if (rules.Count == 0) return;

        if (e.Kind == "cc" && IsContinuous(e.Data1))
        {
            var ctrl = rules[0].Key;
            var now = Environment.TickCount64;
            if (_burst.ShouldSuppress(ctrl, e.Data2, now))
            {
                Paths.Log($"filter: {ctrl} подавлен guard (массовый сбой контроллера)");
                return;
            }
        }

        foreach (var rule in rules)
        {
            var value = e.Data2;
            if (e.Kind == "cc" && IsContinuous(e.Data1))
            {
                if (!PassFilter(rule, e, out value)) continue;
            }

            try
            {
                await ApplyAsync(rule, e, value);
            }
            catch (Exception ex)
            {
                Paths.Log($"route {rule.Control}→{rule.Target} failed: {ex.Message}");
            }
        }
    }

    private async Task ApplyAsync(RouteRule rule, MidiEvent e, int value)
    {
        switch (rule.Target.ToLowerInvariant())
        {
            case "vm.gain":
            case "vm.bus":
                if (!_cfg.Vm.Enabled || _vm is null) return;
                {
                    var db = (float)Value(rule, value, -60, 12);
                    _vm.SetGain(rule.Arg + ".Gain", db);
                    Paths.WriteLog($"{rule.Control} → {rule.Arg}.Gain = {db:F2} дБ (raw {value})");
                }
                break;

            case "vm.mute":
                if (!_cfg.Vm.Enabled || _vm is null) return;
                if (rule.Mode == "toggle")
                {
                    if (value < 64) return;
                    if (!MomentaryAllowed(rule.Control)) return;
                    var vmKey = "vm-mute:" + rule.Arg;
                    _toggleState[vmKey] = !_toggleState.GetValueOrDefault(vmKey);
                    _vm.SetMute(rule.Arg + ".Mute", _toggleState[vmKey]);
                    Paths.WriteLog($"{rule.Control} → {rule.Arg}.Mute = {_toggleState[vmKey]}");
                }
                else
                {
                    _vm.SetMute(rule.Arg + ".Mute", value >= 64);
                    Paths.WriteLog($"{rule.Control} → {rule.Arg}.Mute = {value >= 64}");
                }
                break;

            case "log":
                LogThrottled(rule.Arg + rule.Control, Transform.Describe(rule, value));
                break;

            case "app.toggle-window":
                if (value < 64) return;
                if (!MomentaryAllowed(rule.Control)) return;
                ToggleWindowRequested?.Invoke();
                break;

            case "idler.press":
                if (!_cfg.Idler.Enabled) return;
                if (value < 64) return;
                if (!MomentaryAllowed(rule.Control)) return;
                _ = _idler.PressAsync(rule.Arg);
                break;

            case "idler.value":
                if (!_cfg.Idler.Enabled) return;
                _ = _idler.SetValueAsync(rule.Arg, Value(rule, value, 0, 1), value);
                break;

            case "obs.volume":
                if (!_cfg.Obs.Enabled) return;
                Paths.WriteLog($"{rule.Control} → obs.volume {rule.Arg} = {Transform.Apply(value / 127.0, rule.Curve, 0, 1):F3}");
                await _obs.SetVolumeAsync(rule.Arg, Transform.Apply(value / 127.0, rule.Curve, 0, 1));
                break;

            case "obs.mute":
                if (!_cfg.Obs.Enabled) return;
                if (value < 64 && rule.Mode == "toggle") return;
                if (rule.Mode == "toggle")
                {
                    if (!MomentaryAllowed(rule.Control)) return;
                    var key = "mute:" + rule.Arg;
                    _toggleState[key] = !_toggleState.GetValueOrDefault(key);
                    await _obs.SetMuteAsync(rule.Arg, _toggleState[key]);
                }
                else
                {
                    await _obs.SetMuteAsync(rule.Arg, value >= 64);
                }
                break;

            case "obs.scene":
                if (!_cfg.Obs.Enabled) return;
                if (value < 64) return;
                if (!MomentaryAllowed(rule.Control)) return;
                Paths.WriteLog($"{rule.Control} → obs.scene {rule.Arg}");
                await _obs.SetSceneAsync(rule.Arg);
                break;

            case "ha.brightness":
                if (!_cfg.HomeAssistant.Enabled) return;
                {
                    var pct = (int)Math.Round(Transform.Apply(value / 127.0, rule.Curve, 0, 100));
                    Paths.WriteLog($"{rule.Control} → ha.brightness {rule.Arg} = {pct}%");
                    await _ha.SetBrightnessAsync(rule.Arg, pct);
                }
                break;

            case "ha.temp":
                if (!_cfg.HomeAssistant.Enabled) return;
                {
                    var k = (int)Math.Round(Value(rule, value, 2000, 6500));
                    Paths.WriteLog($"{rule.Control} → ha.temp {rule.Arg} = {k}K");
                    await _ha.SetTempAsync(rule.Arg, k);
                }
                break;

            case "ha.toggle":
                if (!_cfg.HomeAssistant.Enabled) return;
                if (value < 64) return;
                if (!MomentaryAllowed(rule.Control)) return;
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
