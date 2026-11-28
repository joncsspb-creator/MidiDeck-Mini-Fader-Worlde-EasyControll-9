using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MidiDeck.App;

public sealed class HaSettings
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "http://homeassistant.local:8123";
    public string Token { get; set; } = "";

    /// <summary>Сколько миллисекунд значение должно не меняться, чтобы уйти в HA.</summary>
    public int SendDebounceMs { get; set; } = 300;

    /// <summary>Минимальный интервал между командами одной сущности (Zigbee не успевает чаще).</summary>
    public int MinGapMs { get; set; } = 350;

    /// <summary>Сколько раз повторять команду, если HA ответил ошибкой.</summary>
    public int Retries { get; set; } = 2;

    /// <summary>Устарело, оставлено для совместимости конфигов.</summary>
    public int SendIntervalMs { get; set; } = 500;
}

/// <summary>
/// Home Assistant REST. Команды не дублируются: на сущность и тип значения
/// (яркость, температура) держится одна «последняя» цель, отправка — после
/// остановки движения и не чаще MinGapMs, при ошибке — повтор.
/// </summary>
public sealed class HaClient : IDisposable
{
    private sealed record Pending(
        string Service,
        object Payload,
        string What,
        string Signature,
        DateTime ChangedAt);

    private readonly HaSettings _settings;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastSent = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastSendAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _inFlightLock = new();
    private readonly System.Timers.Timer _flush;

    /// <summary>Сколько команд реально ушло (для диагностики).</summary>
    public int SentCount { get; private set; }

    public HaClient(HaSettings settings)
    {
        _settings = settings;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        if (!string.IsNullOrWhiteSpace(settings.Token))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);

        _flush = new System.Timers.Timer(50) { AutoReset = true };
        _flush.Elapsed += (_, _) => Flush();
        _flush.Start();
        Paths.Log($"ha: отправка по фиксации {settings.SendDebounceMs} мс, пауза между {settings.MinGapMs} мс");
    }

    /// <summary>Яркость 0..100 (0 — выключить). Уйдёт, когда движение прекратится.</summary>
    public Task SetBrightnessAsync(string entityId, int percent)
    {
        var pct = Math.Clamp(percent, 0, 100);
        _pending[entityId + "|b"] = pct == 0
            ? new Pending("light/turn_off", new { entity_id = Target(entityId) },
                $"{entityId} → выключить", "off", DateTime.UtcNow)
            : new Pending("light/turn_on", new { entity_id = Target(entityId), brightness_pct = pct },
                $"{entityId} → {pct}%", "b:" + pct, DateTime.UtcNow);
        return Task.CompletedTask;
    }

    /// <summary>Цветовая температура в Кельвинах (2000 — тёплый, 6500 — холодный).</summary>
    public Task SetTempAsync(string entityId, int kelvin)
    {
        var k = Math.Clamp(kelvin, 1000, 10000);
        _pending[entityId + "|t"] = new Pending("light/turn_on",
            new { entity_id = Target(entityId), color_temp_kelvin = k },
            $"{entityId} → {k}K", "t:" + k, DateTime.UtcNow);
        return Task.CompletedTask;
    }

    public Task ToggleAsync(string entityId)
    {
        var domain = entityId.Contains('.') ? entityId.Split(',')[0].Trim().Split('.')[0] : "light";
        return PostAsync($"{domain}/toggle", new { entity_id = Target(entityId) }, $"переключить {entityId}");
    }

    /// <summary>Одна сущность или список через запятую — HA принимает массив.</summary>
    private static object Target(string entityId)
    {
        if (!entityId.Contains(',')) return entityId;
        var list = entityId.Split(',')
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToArray();
        return list.Length == 1 ? list[0] : list;
    }

    private void Flush()
    {
        var now = DateTime.UtcNow;
        foreach (var pair in _pending.ToArray())
        {
            var key = pair.Key;

            lock (_inFlightLock)
            {
                if (_inFlight.Contains(key)) continue;
            }

            var item = pair.Value;
            if ((now - item.ChangedAt).TotalMilliseconds < Math.Clamp(_settings.SendDebounceMs, 80, 2000)) continue;
            if (_lastSendAt.TryGetValue(key, out var last) &&
                (now - last).TotalMilliseconds < Math.Clamp(_settings.MinGapMs, 100, 2000)) continue;

            if (_lastSent.TryGetValue(key, out var previous) && previous == item.Signature && _attempts.GetValueOrDefault(key) == 0)
            {
                _pending.TryRemove(key, out _);
                continue;
            }

            if (!_pending.TryRemove(key, out var taken)) continue;

            lock (_inFlightLock) _inFlight.Add(key);
            _ = SendAsync(key, taken);
        }
    }

    private async Task SendAsync(string key, Pending item)
    {
        _lastSendAt[key] = DateTime.UtcNow;
        var ok = await PostAsync(item.Service, item.Payload, item.What);

        lock (_inFlightLock) _inFlight.Remove(key);

        if (ok)
        {
            _lastSent[key] = item.Signature;
            _attempts[key] = 0;
            return;
        }

        var attempt = _attempts.AddOrUpdate(key, 1, (_, v) => v + 1);
        if (attempt <= Math.Max(0, _settings.Retries))
        {
            _pending.TryAdd(key, item with { ChangedAt = DateTime.UtcNow });
            Paths.Log($"ha: {item.What.Split('→')[0].Trim()} — повтор {attempt}/{_settings.Retries}");
        }
        else
        {
            _attempts[key] = 0;
            Paths.Log($"ha: {item.What} — сдался после {attempt} попыток");
        }
    }

    public async Task<bool> PingAsync()
    {
        try
        {
            using var response = await _http.GetAsync(Trim(_settings.BaseUrl) + "/api/");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Paths.Log($"ha: ping failed — {ex.Message}");
            return false;
        }
    }

    public async Task<IReadOnlyList<CatalogItem>> GetEntitiesAsync()
    {
        var result = new List<CatalogItem>();
        try
        {
            using var resp = await _http.GetAsync(Trim(_settings.BaseUrl) + "/api/states");
            if (!resp.IsSuccessStatusCode) return result;

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var id = e.TryGetProperty("entity_id", out var i) ? i.GetString() : null;
                if (string.IsNullOrEmpty(id)) continue;

                var domain = id!.Split('.')[0];
                if (domain is not ("light" or "switch" or "media_player" or "fan" or "cover")) continue;

                var name = "";
                if (e.TryGetProperty("attributes", out var a) && a.TryGetProperty("friendly_name", out var fn))
                    name = fn.GetString() ?? "";

                result.Add(new CatalogItem(id, string.IsNullOrEmpty(name) ? id : $"{name} ({id})"));
            }
        }
        catch (Exception ex)
        {
            Paths.Log("ha: entities failed — " + ex.Message);
        }
        return result;
    }

    private async Task<bool> PostAsync(string service, object payload, string what)
    {
        SentCount++;
        var url = Trim(_settings.BaseUrl) + "/api/services/" + service;
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(url, content);

            Paths.Log(response.IsSuccessStatusCode
                ? $"ha: {what}"
                : $"ha: {what} — HTTP {(int)response.StatusCode}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Paths.Log($"ha: {what} — {ex.Message}");
            return false;
        }
    }

    private static string Trim(string url) => url.TrimEnd('/');

    public void Dispose()
    {
        _flush.Stop();
        _flush.Dispose();
        _http.Dispose();
    }
}
