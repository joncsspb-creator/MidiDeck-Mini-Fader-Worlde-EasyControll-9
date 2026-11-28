using System.IO;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MidiDeck.App;

public sealed class ObsSettings
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 4455;
    public string Password { get; set; } = "";
}

/// <summary>Минимальный клиент obs-websocket v5 (JSON over WebSocket).</summary>
public sealed class ObsClient : IDisposable
{
    private readonly ObsSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private ClientWebSocket? _socket;
    private Task? _receiveLoop;
    private int _requestId;
    private DateTime _nextAttempt = DateTime.MinValue;

    public ObsClient(ObsSettings settings) => _settings = settings;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    /// <summary>OBS сменил активную сцену (в том числе вручную, из интерфейса OBS).</summary>
    public event Action<string>? SceneChanged;

    public async Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
    {
        if (IsConnected) return true;

        // не чаще одной попытки в 5 секунд: иначе выключенный OBS подвешивает обработку событий
        if (DateTime.UtcNow < _nextAttempt) return false;

        await _gate.WaitAsync(ct);
        try
        {
            if (IsConnected) return true;
            if (DateTime.UtcNow < _nextAttempt) return false;

            _socket?.Dispose();
            _socket = new ClientWebSocket();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));

            await _socket.ConnectAsync(new Uri($"ws://{_settings.Host}:{_settings.Port}"), timeout.Token);

            var hello = await ReceiveAsync(_socket, timeout.Token);
            string? challenge = null, salt = null;
            if (hello.TryGetProperty("d", out var d) && d.TryGetProperty("authentication", out var auth))
            {
                challenge = auth.GetProperty("challenge").GetString();
                salt = auth.GetProperty("salt").GetString();
            }

            var identify = new Dictionary<string, object?> { ["rpcVersion"] = 1 };
            if (!string.IsNullOrEmpty(_settings.Password) && challenge is not null && salt is not null)
            {
                var secret = Sha256B64(_settings.Password + salt);
                identify["authentication"] = Sha256B64(secret + challenge);
            }

            await SendAsync(new { op = 1, d = identify }, timeout.Token);
            var identified = await ReceiveAsync(_socket, timeout.Token);
            if (identified.GetProperty("op").GetInt32() != 2)
                throw new InvalidOperationException("OBS не подтвердил Identify (проверьте пароль)");

            _receiveLoop = Task.Run(ReceiveLoopAsync);
            _nextAttempt = DateTime.MinValue;
            Paths.Log("obs: подключено");
            return true;
        }
        catch (Exception ex)
        {
            _nextAttempt = DateTime.UtcNow.AddSeconds(5);
            Paths.Log($"obs: connect failed — {ex.Message}");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetVolumeAsync(string input, double mul)
    {
        await RequestAsync("SetInputVolume", new { inputName = input, inputVolumeMul = Math.Clamp(mul, 0, 1) });
    }

    public async Task SetMuteAsync(string input, bool muted)
    {
        await RequestAsync("SetInputMute", new { inputName = input, inputMuted = muted });
    }

    public async Task SetSceneAsync(string scene)
    {
        await RequestAsync("SetCurrentProgramScene", new { sceneName = scene });
    }

    public async Task<IReadOnlyList<CatalogItem>> GetInputsAsync()
    {
        var result = new List<CatalogItem>();
        var res = await CallAsync("GetInputList");
        if (res is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("inputs", out var arr))
        {
            foreach (var item in arr.EnumerateArray())
            {
                var name = item.TryGetProperty("inputName", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(name)) continue;
                var kind = item.TryGetProperty("inputKind", out var k) ? k.GetString() ?? "" : "";

                // оставляем только те источники, у которых реально есть громкость
                var vol = await CallAsync("GetInputVolume", new { inputName = name });
                if (vol is not { ValueKind: JsonValueKind.Object } v || !v.TryGetProperty("inputVolumeMul", out var mul))
                    continue;

                var kindLabel = ShortKind(kind);
                var label = string.Equals(name, kindLabel, StringComparison.OrdinalIgnoreCase)
                    ? $"{Clip(name!)} · {mul.GetDouble():F2}"
                    : $"{Clip(name!)} · {kindLabel} {mul.GetDouble():F2}";
                result.Add(new CatalogItem(name!, label));
            }
        }
        return result;
    }

    private static string Clip(string value, int max = 44)
        => value.Length <= max ? value : value.Substring(0, max - 1) + "…";

    private static string ShortKind(string kind) => kind switch
    {
        "wasapi_input_capture" => "микрофон",
        "wasapi_output_capture" => "системный звук",
        "wasapi_process_output_capture" => "звук приложения",
        _ => kind
    };

    public async Task<IReadOnlyList<CatalogItem>> GetScenesAsync()
    {
        var result = new List<CatalogItem>();
        var res = await CallAsync("GetSceneList");
        if (res is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("scenes", out var arr))
        {
            foreach (var item in arr.EnumerateArray())
            {
                var name = item.TryGetProperty("sceneName", out var n) ? n.GetString() : null;
                if (!string.IsNullOrEmpty(name)) result.Add(new CatalogItem(name!, name!));
            }
        }
        return result;
    }

    /// <summary>Произвольный запрос obs-websocket v5; возвращает responseData.</summary>
    public async Task<System.Text.Json.JsonElement?> CallAsync(string type, object? data = null)
    {
        if (!await EnsureConnectedAsync()) return null;

        var id = Interlocked.Increment(ref _requestId).ToString();
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await SendAsync(new { op = 6, d = new { requestType = type, requestId = id, requestData = data ?? new { } } },
                CancellationToken.None);
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(2000));
            if (completed != tcs.Task) return null;
            var response = tcs.Task.Result;
            return response.TryGetProperty("responseData", out var rd) ? rd : default;
        }
        catch (Exception ex)
        {
            Paths.Log($"obs: {type} failed — {ex.Message}");
            return null;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task RequestAsync(string type, object data)
    {
        if (!await EnsureConnectedAsync()) return;
        var id = Interlocked.Increment(ref _requestId).ToString();
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await SendAsync(new { op = 6, d = new { requestType = type, requestId = id, requestData = data } }, CancellationToken.None);
            await Task.WhenAny(tcs.Task, Task.Delay(1500));
        }
        catch (Exception ex)
        {
            Paths.Log($"obs: {type} failed — {ex.Message}");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var socket = _socket;
        if (socket is null) return;
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var doc = await ReceiveAsync(socket, CancellationToken.None);
                if (!doc.TryGetProperty("op", out var opEl)) continue;
                var op = opEl.GetInt32();

                if (op == 7 && doc.TryGetProperty("d", out var d))
                {
                    var rid = d.TryGetProperty("requestId", out var r) ? r.GetString() : null;
                    if (rid is not null && _pending.TryRemove(rid, out var tcs))
                        tcs.TrySetResult(d);
                }
                else if (op == 5)
                {
                    var eventType = doc.TryGetProperty("d", out var ev) && ev.TryGetProperty("eventType", out var et)
                        ? et.GetString()
                        : null;

                    if (eventType == "CurrentProgramSceneChanged" &&
                        ev.TryGetProperty("eventData", out var ed) &&
                        ed.TryGetProperty("sceneName", out var sn))
                    {
                        SceneChanged?.Invoke(sn.GetString() ?? "");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Paths.Log($"obs: receive loop stopped — {ex.Message}");
        }
    }

    private async Task SendAsync(object payload, CancellationToken ct)
    {
        var socket = _socket ?? throw new InvalidOperationException("obs: нет соединения");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }

    private async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("OBS закрыл соединение");
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static string Sha256B64(string value)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public void Dispose()
    {
        try { _socket?.Dispose(); } catch { }
        _gate.Dispose();
    }
}
