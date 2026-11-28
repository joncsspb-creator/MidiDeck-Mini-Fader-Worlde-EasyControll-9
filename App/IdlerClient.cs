using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MidiDeck.App;

public sealed class IdlerSettings
{
    public bool Enabled { get; set; }
    public string Url { get; set; } = "ws://127.0.0.1:8765/ws";
    public string Token { get; set; } = "";

    /// <summary>Не чаще этого интервала отправлять изменения значений.</summary>
    public int ValueIntervalMs { get; set; } = 100;
}

/// <summary>
/// Клиент к Idler (WsGateway). Отправляет «внешнюю кнопку»:
/// {type:"button.press", code, pressed}. Idler находит команду с триггером
/// «внешняя кнопка» и этим кодом и выполняет её.
/// </summary>
public sealed class IdlerClient : IDisposable
{
    private readonly IdlerSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private ClientWebSocket? _socket;
    private DateTime _nextAttempt = DateTime.MinValue;
    private Task? _receive;
    private int _requestId;

    private readonly ConcurrentDictionary<string, (double Value, int Raw, DateTime At)> _pendingValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastValueLog = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Timers.Timer _valueTimer;

    public IdlerClient(IdlerSettings settings)
    {
        _settings = settings;
        _valueTimer = new System.Timers.Timer(Math.Clamp(settings.ValueIntervalMs, 40, 2000)) { AutoReset = true };
        _valueTimer.Elapsed += (_, _) => FlushValues();
        _valueTimer.Start();
    }

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public async Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
    {
        if (IsConnected) return true;
        if (DateTime.UtcNow < _nextAttempt) return false;

        await _gate.WaitAsync(ct);
        try
        {
            if (IsConnected) return true;
            if (DateTime.UtcNow < _nextAttempt) return false;

            _socket?.Dispose();
            _socket = new ClientWebSocket();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));

            var url = BuildUrl();
            await _socket.ConnectAsync(new Uri(url), timeout.Token);
            _nextAttempt = DateTime.MinValue;
            _receive = Task.Run(ReceiveLoopAsync);
            Paths.Log("idler: подключено " + url);
            return true;
        }
        catch (Exception ex)
        {
            _nextAttempt = DateTime.UtcNow.AddSeconds(5);
            Paths.Log($"idler: connect failed — {ex.Message}");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string BuildUrl()
    {
        var url = _settings.Url;
        if (string.IsNullOrWhiteSpace(_settings.Token)) return url;
        return url + (url.Contains('?') ? "&" : "?") + "token=" + Uri.EscapeDataString(_settings.Token);
    }

    /// <summary>Значение «переменной» для Idler: имя + число (0..1) + сырое 0..127.</summary>
    public Task SetValueAsync(string name, double value, int raw)
    {
        if (string.IsNullOrWhiteSpace(name)) return Task.CompletedTask;
        _pendingValues[name] = (value, raw, DateTime.UtcNow);
        return Task.CompletedTask;
    }

    private void FlushValues()
    {
        if (_pendingValues.IsEmpty) return;
        if (!IsConnected)
        {
            _ = EnsureConnectedAsync();
            return;
        }

        foreach (var pair in _pendingValues.ToArray())
        {
            if (!_pendingValues.TryRemove(pair.Key, out var item)) continue;
            _ = SendAsync(new
            {
                type = "variable.set",
                name = pair.Key,
                value = Math.Round(item.Value, 4),
                raw = item.Raw,
                requestId = Interlocked.Increment(ref _requestId).ToString()
            });

            var now = DateTime.UtcNow;
            if (!_lastValueLog.TryGetValue(pair.Key, out var last) || (now - last).TotalMilliseconds > 1000)
            {
                _lastValueLog[pair.Key] = now;
                Paths.Log($"idler: {pair.Key} = {item.Value:F3} (raw {item.Raw})");
            }
        }
    }

    /// <summary>Нажатие внешней кнопки: press + release.</summary>
    public async Task PressAsync(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        if (!await EnsureConnectedAsync()) return;

        var id = Interlocked.Increment(ref _requestId).ToString();
        await SendAsync(new { type = "button.press", code, pressed = true, requestId = id });
        await Task.Delay(40);
        await SendAsync(new { type = "button.press", code, pressed = false, requestId = id });
        Paths.Log($"idler: кнопка {code}");
    }

    private async Task SendAsync(object payload)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
    }

    private async Task ReceiveLoopAsync()
    {
        var socket = _socket;
        if (socket is null) return;
        var buffer = new byte[16 * 1024];
        var ms = new MemoryStream();

        try
        {
            while (socket.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, _cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                using var doc = JsonDocument.Parse(ms.ToArray());
                if (!doc.RootElement.TryGetProperty("type", out var typeElement)) continue;
                var type = typeElement.GetString();

                switch (type)
                {
                    case "hello":
                        var events = doc.RootElement.TryGetProperty("events", out var ev)
                            ? string.Join(", ", ev.EnumerateArray().Select(x => x.GetString()))
                            : "";
                        Paths.Log("idler: hello, события: " + events);
                        break;
                    case "button.ack":
                        var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : "?";
                        var state = doc.RootElement.TryGetProperty("state", out var s) ? s.GetString() : "?";
                        Paths.Log($"idler: ack {code} ({state})");
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested) Paths.Log("idler: receive stopped — " + ex.Message);
        }
    }

    public void Dispose()
    {
        _valueTimer.Stop();
        _valueTimer.Dispose();
        _cts.Cancel();
        try { _socket?.Dispose(); } catch { }
    }
}
