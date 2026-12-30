using System.Collections.Concurrent;

namespace MidiDeck.App;

/// <summary>
/// Единственный владелец VoicemeeterRemote64.dll. Все вызовы DLL идут строго
/// из одного выделенного потока через очередь — API не потокобезопасна.
/// Сама следит за подключением, но никогда не пишет параметры по своей инициативе.
/// </summary>
public sealed class VmService : IDisposable
{
    private readonly VoicemeeterClient _vm = new();
    private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>());
    private readonly Thread _thread;
    private volatile bool _running = true;
    private volatile bool _ready;
    private volatile bool _needsRestart;
    private bool _hadConnection;
    private long _lostSince;
    private long _nextCheck;
    private long _failLogAt;

    public VmService()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "VmWorker" };
        _thread.Start();
    }

    /// <summary>Voicemeeter запущена и отвечает.</summary>
    public bool IsReady => _ready;

    /// <summary>Сессия мертва и войти заново в этом процессе нельзя — нужен перезапуск.</summary>
    public bool NeedsRestart => _needsRestart;

    public int Edition => _vm.Edition;

    private void Loop()
    {
        while (_running)
        {
            try
            {
                var now = Environment.TickCount64;
                if (now >= _nextCheck)
                {
                    _nextCheck = now + 2000;
                    CheckConnection();
                }

                if (_queue.TryTake(out var action, 40))
                {
                    try { action(); }
                    catch (Exception ex) { Paths.Log("vm worker action: " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                Paths.Log("vm worker: " + ex.Message);
                Thread.Sleep(500);
            }
        }
    }

    private void CheckConnection()
    {
        if (!_running) return;
        var now = Environment.TickCount64;

        if (_vm.IsAlive())
        {
            if (!_ready)
            {
                _ready = true;
                _hadConnection = true;
                _lostSince = 0;
                Paths.Log("vm: Voicemeeter на связи");
            }
            return;
        }

        if (_ready)
        {
            _ready = false;
            _lostSince = now;
            Paths.Log("vm: связь потеряна");
        }

        if (_vm.TryLogin(out var info))
        {
            _ready = true;
            _hadConnection = true;
            _lostSince = 0;
            Paths.Log("vm: подключено — " + info);
            return;
        }

        // Локально закрываем подвисшую сессию (VBVMR_Logout не вызываем — роняет процесс).
        if (_vm.HasSession) _vm.Reset();

        // Была рабочая связь, VM снова запущена, но DLL не пускает — лечится только перезапуском.
        if (_hadConnection && VoicemeeterClient.VmProcessRunning())
        {
            if (_lostSince == 0) _lostSince = now;
            if (now - _lostSince > 60000)
            {
                if (!_needsRestart) Paths.Log("vm: войти заново не удаётся — нужен перезапуск приложения");
                _needsRestart = true;
            }
        }
        else if (now > _failLogAt)
        {
            _failLogAt = now + 30000;
            Paths.Log("vm: Voicemeeter не запущена, ждём");
        }
    }

    /// <summary>Поставить вызов DLL в очередь (выполнится на рабочем потоке).</summary>
    public void Post(Action action)
    {
        if (!_running) return;
        try { _queue.Add(action); } catch { }
    }

    public void SetGain(string parameter, float value)
    {
        Post(() => { if (_ready) _vm.TrySet(parameter, value); });
    }

    public void SetMute(string parameter, bool muted)
    {
        Post(() => { if (_ready) _vm.TrySet(parameter, muted ? 1f : 0f); });
    }

    /// <summary>Синхронное чтение (call нельзя звать с рабочего потока — только с других).</summary>
    public bool TryGet(string parameter, out float value)
    {
        value = 0;
        if (!_ready) return false;

        var result = 0f;
        var ok = false;
        var done = new ManualResetEventSlim(false);
        Post(() =>
        {
            try { ok = _vm.TryGet(parameter, out result); }
            finally { done.Set(); }
        });
        if (!done.Wait(500)) return false;
        value = result;
        return ok;
    }

    public bool TryGetString(string parameter, out string value)
    {
        value = "";
        if (!_ready) return false;

        var result = "";
        var ok = false;
        var done = new ManualResetEventSlim(false);
        Post(() =>
        {
            try { ok = _vm.TryGetString(parameter, out result); }
            finally { done.Set(); }
        });
        if (!done.Wait(500)) return false;
        value = result;
        return ok;
    }

    public void Dispose()
    {
        _running = false;
        try { _queue.CompleteAdding(); } catch { }
        try { _thread.Join(600); } catch { }
        try { _vm.Dispose(); } catch { }
        _queue.Dispose();
    }
}
