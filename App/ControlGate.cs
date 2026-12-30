namespace MidiDeck.App;

/// <summary>Настройки фильтра непрерывных контролов (0..127).</summary>
public sealed class GateSettings
{
    /// <summary>Мёртвая зона: изменения меньше этого числа единиц игнорируются.</summary>
    public int Deadband { get; set; } = 4;

    /// <summary>Сколько миллисекунд значение должно устояться, прежде чем уйти в устройство.</summary>
    public int StabilityMs { get; set; } = 50;

    /// <summary>Минимальный интервал между двумя записями для одного контрола.</summary>
    public int MinIntervalMs { get; set; } = 40;

    /// <summary>Скачок больше этого числа единиц отправляется сразу, без ожидания стабильности.</summary>
    public int FastDelta { get; set; } = 12;

    /// <summary>Захват: фейдер не действует, пока не пройдёт текущее значение устройства (±допуск).</summary>
    public bool Pickup { get; set; } = true;

    /// <summary>Допуск захвата в единицах 0..127.</summary>
    public int PickupTolerance { get; set; } = 2;
}

/// <summary>
/// Фильтр одного непрерывного контрола.
/// Убирает дребезг потенциометра (мёртвая зона), не даёт спамить устройство (интервал)
/// и может работать в режиме захвата (pickup), как фейдеры в DAW.
/// Не зависит от потоков и времени — всё детерминировано и покрыто самотестами.
/// </summary>
public sealed class ControlGate
{
    private readonly GateSettings _cfg;
    private int _lastSent;
    private bool _hasSent;
    private int _candidate = -1;
    private long _candidateAt;
    private long _lastSentAt;
    private int _pickupTarget = -1;
    private bool _caught;

    public ControlGate(GateSettings cfg) => _cfg = cfg;

    public bool Caught => _caught;

    /// <summary>
    /// Подготовить контрол. deviceRaw — текущее положение параметра устройства в единицах 0..127
    /// (для захвата); null — захват не используется.
    /// </summary>
    public void Arm(int? deviceRaw)
    {
        _hasSent = false;
        _candidate = -1;
        _lastSentAt = 0;
        if (_cfg.Pickup && deviceRaw.HasValue)
        {
            _pickupTarget = Math.Clamp(deviceRaw.Value, 0, 127);
            _caught = false;
        }
        else
        {
            _pickupTarget = -1;
            _caught = true;
        }
    }

    public void Disarm()
    {
        _hasSent = false;
        _candidate = -1;
        _caught = false;
        _pickupTarget = -1;
    }

    /// <summary>Подать сырое значение. Возвращает значение для записи в устройство или null.</summary>
    public int? Feed(int raw, long nowMs)
    {
        raw = Math.Clamp(raw, 0, 127);

        // Захват: ждём, пока физический фейдер пройдёт текущее значение устройства.
        if (_cfg.Pickup && !_caught)
        {
            if (_pickupTarget < 0)
            {
                _caught = true;
            }
            else if (Math.Abs(raw - _pickupTarget) <= Math.Max(0, _cfg.PickupTolerance))
            {
                _caught = true;
                _lastSent = raw;
                _hasSent = true;
                _lastSentAt = nowMs;
                _candidate = -1;
                return null;   // значение уже совпадает с устройством
            }
            else
            {
                return null;
            }
        }

        if (!_hasSent)
        {
            // Первое значение — только точка отсчёта, ничего не пишем.
            _lastSent = raw;
            _hasSent = true;
            _lastSentAt = nowMs;
            _candidate = -1;
            return null;
        }

        var delta = Math.Abs(raw - _lastSent);
        if (delta < Math.Max(1, _cfg.Deadband))
        {
            _candidate = -1;
            return null;
        }

        if (_candidate != raw)
        {
            _candidate = raw;
            _candidateAt = nowMs;
        }

        if (nowMs - _lastSentAt < Math.Max(0, _cfg.MinIntervalMs)) return null;

        var stable = nowMs - _candidateAt >= Math.Max(0, _cfg.StabilityMs);
        var fast = delta >= Math.Max(1, _cfg.FastDelta);
        if (!stable && !fast) return null;

        _lastSent = raw;
        _lastSentAt = nowMs;
        _candidate = -1;
        return raw;
    }
}

/// <summary>
/// Защита от «схода с ума» всего контроллера: если за короткое окно сразу несколько
/// разных непрерывных контролов прыгают на большое значение — считаем это сбоем
/// и глушим непрерывные события на время.
/// </summary>
public sealed class BurstGuard
{
    private readonly long _windowMs;
    private readonly int _bigDelta;
    private readonly int _minControls;
    private readonly int _blockMs;
    private readonly Dictionary<string, (int Last, long At)> _jumps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _last = new(StringComparer.OrdinalIgnoreCase);
    private long _blockedUntil;

    public BurstGuard(long windowMs = 300, int bigDelta = 8, int minControls = 3, int blockMs = 1500)
    {
        _windowMs = windowMs;
        _bigDelta = bigDelta;
        _minControls = minControls;
        _blockMs = blockMs;
    }

    /// <summary>true — событие подавлено как часть сбоя.</summary>
    public bool ShouldSuppress(string key, int value, long nowMs)
    {
        if (nowMs < _blockedUntil) return true;

        if (!_last.TryGetValue(key, out var prev))
        {
            _last[key] = value;
            return false;
        }

        if (Math.Abs(value - prev) >= _bigDelta)
        {
            _jumps[key] = (value, nowMs);
            _last[key] = value;
        }

        foreach (var stale in _jumps.Where(kv => nowMs - kv.Value.At > _windowMs).Select(kv => kv.Key).ToList())
            _jumps.Remove(stale);

        if (_jumps.Count >= _minControls)
        {
            _blockedUntil = nowMs + _blockMs;
            _jumps.Clear();
            return true;
        }

        return false;
    }
}

public static class CoreTests
{
    public static int Run()
    {
        var failures = 0;
        void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? " — " + detail : "")}");
            if (!ok) failures++;
        }

        // 1. Дребезг ±3 не проходит
        {
            var g = new ControlGate(new GateSettings { Pickup = false });
            g.Arm(null);
            int? last = null;
            var raws = new[] { 120, 117, 120, 123, 120, 117, 123, 120, 117, 123, 120, 117, 120 };
            for (var i = 0; i < raws.Length; i++) last = g.Feed(raws[i], i * 300L);
            Check("шум ±3 отбрасывается", last is null, $"последний выход = {last?.ToString() ?? "нет"}");
        }

        // 2. Осмысленное движение проходит
        {
            var g = new ControlGate(new GateSettings { Pickup = false });
            g.Arm(null);
            g.Feed(120, 0);
            var outv = g.Feed(108, 100);
            Check("скачок 12 единиц проходит сразу", outv == 108, $"вышло {outv?.ToString() ?? "нет"}");
        }

        // 3. Плавное движение: маленькие шаги накапливаются
        {
            var g = new ControlGate(new GateSettings { Pickup = false });
            g.Arm(null);
            g.Feed(120, 0);
            int? outv = null;
            var t = 100L;
            for (var v = 118; v >= 100; v -= 2)
            {
                outv = g.Feed(v, t);
                t += 20;
                if (outv.HasValue) break;
            }
            Check("плавное движение накапливается до мёртвой зоны", outv.HasValue && outv <= 116, $"вышло {outv}");
        }

        // 4. Захват: не действует, пока не пройдёт текущее значение
        {
            var g = new ControlGate(new GateSettings { Pickup = true, PickupTolerance = 2 });
            g.Arm(70);
            var a = g.Feed(120, 0);
            var b = g.Feed(90, 50);
            var c = g.Feed(60, 100);
            Check("pickup: до захвата молчит", a is null && b is null && c is null && !g.Caught, $"{a},{b},{c}");
            var d = g.Feed(71, 150);
            Check("pickup: вход в допуск захватывает", d is null && g.Caught);
        }

        // 5. Захват → движение
        {
            var g = new ControlGate(new GateSettings { Pickup = true, PickupTolerance = 2, Deadband = 4, StabilityMs = 50, FastDelta = 12 });
            g.Arm(70);
            g.Feed(120, 0);
            g.Feed(70, 100);          // захват
            var x = g.Feed(60, 200);  // |60-70|=10 (не fast), стабильности нет
            var y = g.Feed(60, 300);  // стабильно 100 мс — уходит
            Check("pickup: после захвата движение уходит", x is null && y == 60, $"x={x} y={y}");
        }

        // 6. Буст-гвард: массовый прыжок трёх контролов глушится
        {
            var guard = new BurstGuard(300, 8, 3, 1500);
            var s1 = guard.ShouldSuppress("a", 10, 0);
            var s2 = guard.ShouldSuppress("b", 10, 0);
            var s3 = guard.ShouldSuppress("c", 10, 0);
            var j1 = guard.ShouldSuppress("a", 100, 10);
            var j2 = guard.ShouldSuppress("b", 100, 20);
            var j3 = guard.ShouldSuppress("c", 100, 30);
            var after = guard.ShouldSuppress("a", 101, 2000);
            Check("burst guard: первые значения приняты", !s1 && !s2 && !s3);
            Check("burst guard: третий массовый прыжок подавлен", !j1 && !j2 && j3);
            Check("burst guard: после блокировки пропускает", !after);
        }

        // 7. Преобразование
        {
            var v = Transform.Apply(0.5, "lin", -60, 12);
            Check("transform lin", Math.Abs(v - (-24)) < 0.001, $"{v}");
        }

        Console.WriteLine(failures == 0 ? "coretest: OK" : $"coretest: FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }
}
