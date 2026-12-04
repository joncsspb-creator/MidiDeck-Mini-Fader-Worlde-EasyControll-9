using System.Text.Json;
using System.Windows;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MidiDeck.App;
using MidiDeck.Midi;

namespace MidiDeck;

public sealed class MainWindow : Window
{
    private readonly WebView2 _web = new();
    private readonly System.Windows.Controls.TextBlock _fallback = new();
    private readonly System.Windows.Controls.Grid _root = new();
    private readonly NotifyIcon _tray;
    private readonly MidiInput _midi = new();
    private readonly AppConfig _cfg = AppConfig.Load();
    private readonly ObsClient _obs;
    private readonly HaClient _ha;
    private readonly VoicemeeterClient _vm;
    private readonly IdlerClient _idler;
    private readonly Router _router;
    private readonly StateStore _state = StateStore.Load();
    private readonly Catalog _catalog = new();
    private System.Timers.Timer? _catalogTimer;
    private readonly System.Timers.Timer _stateTimer;
    private bool _restored;
    private readonly bool _startHidden;
    private bool _reallyExit;
    private bool _vmHadConnection;
    private DateTime _continuousReadyAt = DateTime.MinValue;
    private DateTime _lastRestart = DateTime.MinValue;

    /// <summary>Непрерывные контролы: фейдеры, крутилки (не кнопки и не транспорт).</summary>
    private static bool IsContinuous(int cc) => cc is >= 3 and <= 11 || cc is >= 14 and <= 21 || cc == 60;
    private bool _webReady;

    public MainWindow(bool startHidden = false, EventWaitHandle? showEvent = null)
    {
        _startHidden = startHidden;
        _obs = new ObsClient(_cfg.Obs);
        _obs.SceneChanged += scene =>
        {
            Paths.Log("obs scene: " + scene);
            Send(new { type = "obs-scene", scene });
        };
        _ha = new HaClient(_cfg.HomeAssistant);
        _vm = new VoicemeeterClient();
        if (_cfg.Vm.Enabled) _vm.TryLogin(out _);
        _idler = new IdlerClient(_cfg.Idler);
        _router = new Router(_cfg, _obs, _ha, _vm, _idler);
        _router.ToggleWindowRequested += ToggleWindow;
        _router.RestoreToggles(_state.Toggles);
        _ = VmWatchAsync();

        _stateTimer = new System.Timers.Timer(2000) { AutoReset = true };
        _stateTimer.Elapsed += (_, _) =>
        {
            foreach (var kv in _router.Toggles) _state.SetToggle(kv.Key, kv.Value);
            if (_state.Dirty) _state.Save();
        };
        _stateTimer.Start();
        Title = "MidiDeck Mini — WORLDE EasyControl.9";
        try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/assets/app.ico")); }
        catch { }
        Width = 1520;
        Height = 940;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = WindowState.Maximized;
        MinWidth = 1100;
        MinHeight = 700;
        Background = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(12, 15, 20));

        _fallback.Text = "";
        _fallback.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(139, 152, 171));
        _fallback.FontSize = 14;
        _fallback.Margin = new Thickness(28);
        _fallback.TextWrapping = TextWrapping.Wrap;
        _fallback.Visibility = Visibility.Collapsed;

        _root.Children.Add(_web);
        _root.Children.Add(_fallback);
        Content = _root;

        _tray = new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true,
            Text = "MidiDeck"
        };
        _tray.DoubleClick += (_, _) => Restore();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => Restore());
        var autoItem = new ToolStripMenuItem("Запускать с Windows")
        {
            Checked = Autostart.IsEnabled,
            CheckOnClick = true
        };
        autoItem.CheckedChanged += (_, _) =>
        {
            if (autoItem.Checked) Autostart.Enable();
            else Autostart.Disable();
            Paths.Log($"autostart={(autoItem.Checked ? "on" : "off")}");
        };
        menu.Items.Add(autoItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Exit());
        _tray.ContextMenuStrip = menu;

        _midi.Log += Paths.Log;
        _midi.Batch += OnBatch;

        System.Windows.Application.Current.ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose;
        Loaded += async (_, _) => await InitAsync();
        Closing += OnClosing;

        if (_cfg.Autostart && !Autostart.IsEnabled) Autostart.Enable();

        if (showEvent is not null)
        {
            var thread = new Thread(() =>
            {
                while (!_reallyExit)
                {
                    showEvent.WaitOne();
                    if (_reallyExit) break;

                    Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            Show();
                            WindowState = WindowState.Normal;
                            Topmost = true;
                            Activate();
                            Paths.Log("window: показано по повторному запуску");
                        }
                        catch (Exception ex)
                        {
                            Paths.Log("window: показать не удалось — " + ex.Message);
                        }
                    });
                }
            })
            { IsBackground = true };
            thread.Start();
        }
    }

    private async Task InitAsync()
    {
        _midi.CoalesceMs = _cfg.CoalesceMs;
        if (!_midi.Open(_cfg.DeviceNameContains))
            Paths.Log("input not opened");
        else
            _continuousReadyAt = DateTime.UtcNow.AddMilliseconds(1500);

        if (_vm.IsLoggedIn)
        {
            LogVmGains();
            await RestoreAsync();
        }
        if (_cfg.Idler.Enabled) _ = _idler.EnsureConnectedAsync();

        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Paths.WebViewData);
            await _web.EnsureCoreWebView2Async(env);
            Paths.Log("webview ready: " + Paths.WebViewData);
            _web.ZoomFactor = 1.0;
            Paths.Log($"webview zoom={_web.ZoomFactor} dpi={System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX}");
            _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _web.CoreWebView2.WebMessageReceived += OnWebMessage;
            _web.CoreWebView2.Navigate(new Uri(Paths.UiFile).AbsoluteUri);
            _web.NavigationCompleted += async (_, _) =>
            {
                _webReady = true;
                Send(new
                {
                    type = "hello",
                    devices = MidiInput.EnumerateDevices(),
                    device = _midi.DeviceName,
                    coalesceMs = _cfg.CoalesceMs,
                    autostart = Autostart.IsEnabled
                });
                Send(StatePayload());
                await RefreshCatalogAsync();
                Send(StatePayload());

                var argv = Environment.GetCommandLineArgs();
                var demoIdx = Array.IndexOf(argv, "--demo");
                if (demoIdx >= 0)
                {
                    var control = argv.Length > demoIdx + 1 && argv[demoIdx + 1].StartsWith("cc:")
                        ? argv[demoIdx + 1]
                        : "cc:14";
                    Send(new { type = "open-editor", control });
                }

                if (argv.Any(a => a == "--demo-toggle"))
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(3000);
                        ToggleWindow();
                        await Task.Delay(3000);
                        ToggleWindow();
                    });
                }

                _catalogTimer ??= new System.Timers.Timer(20000) { AutoReset = true };
                _catalogTimer.Elapsed += (_, _) => _ = RefreshCatalogAsync();
                _catalogTimer.Start();
            };

            if (_startHidden) Hide();
        }
        catch (Exception ex)
        {
            Paths.Log($"init failed: {ex.Message}");
            _web.Visibility = Visibility.Collapsed;
            _fallback.Visibility = Visibility.Visible;
            _fallback.Text =
                "Не удалось запустить WebView2.\n\n" +
                ex.Message + "\n\n" +
                "Убедитесь, что установлен WebView2 Runtime (Evergreen).\n" +
                "Разметка интерфейса лежит здесь: " + Paths.UiFile;
        }
    }

    private void OnBatch(IReadOnlyList<MidiEvent> batch)
    {
        _ = RouteAsync(batch);
        if (!_webReady) return;
        Send(new
        {
            type = "batch",
            events = batch.Select(e => new
            {
                kind = e.Kind,
                channel = e.Channel,
                data1 = e.Data1,
                data2 = e.Data2
            }).ToArray()
        });
    }

    /// <summary>Перезапуск самого приложения (единственный способ переоткрыть сессию VM).</summary>
    private void RestartSelf(string why)
    {
        if ((DateTime.UtcNow - _lastRestart).TotalMinutes < 10)
        {
            Paths.Log("vm: перезапуск уже был недавно, жду дальше");
            return;
        }

        _lastRestart = DateTime.UtcNow;
        Paths.Log("vm: " + why + " — перезапускаю приложение");

        try
        {
            var exe = Environment.ProcessPath ?? "";
            var dll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";
            var args = _startHidden ? "--restart --tray" : "--restart";

            if (exe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) && dll.Length > 0)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, $"\"{dll}\" {args}"));
            else
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args));
        }
        catch (Exception ex)
        {
            Paths.Log("vm: перезапуск не удался — " + ex.Message);
            return;
        }

        _reallyExit = true;
        Dispatcher.BeginInvoke(() =>
        {
            try { Close(); } catch { }
            System.Windows.Application.Current.Shutdown();
        });
    }

    private async Task VmWatchAsync()
    {
        var waiting = false;
        var tick = 0;
        DateTime? lostAt = null;

        while (!_reallyExit)
        {
            await Task.Delay(5000);
            if (_reallyExit || !_cfg.Vm.Enabled) continue;
            tick++;

            if (_vm.IsAlive())
            {
                lostAt = null;
                if (waiting)
                {
                    waiting = false;
                    Paths.Log("vm: Voicemeeter на связи");
                    await RestoreAsync();
                }
                _vmHadConnection = true;
                continue;
            }

            if (!_vm.HasSession)
            {
                // сессии нет — пробуем войти (внутри проверяется, запущен ли процесс)
                if (_vm.TryLogin(out var info))
                {
                    waiting = false;
                    lostAt = null;
                    _vmHadConnection = true;
                    Paths.Log("vm: подключено — " + info);
                    await RestoreAsync();
                }
                else
                {
                    if (!waiting)
                    {
                        waiting = true;
                        Paths.Log("vm: Voicemeeter не готова, ждём (проверка раз в 5 с)");
                    }

                    // Была рабочая связь, VM снова запущена, но DLL не пускает в этом
                    // процессе (после потери сессии Login возвращает -1). Лечится только
                    // перезапуском приложения.
                    if (_vmHadConnection && VoicemeeterClient.VmProcessRunning())
                    {
                        lostAt ??= DateTime.UtcNow;
                        if ((DateTime.UtcNow - lostAt.Value).TotalSeconds > 60)
                        {
                            RestartSelf("Voicemeeter не пускает в этом процессе");
                            return;
                        }
                    }
                }
                continue;
            }

            // Сессия открыта, но VM не отвечает — закрываем и войдём заново на следующем шаге.
            _vm.Reset();
            if (!waiting)
            {
                waiting = true;
                lostAt ??= DateTime.UtcNow;
                Paths.Log("vm: связь потеряна, переподключаюсь");
            }

            if (tick % 12 == 0)
                Paths.Log($"vm: ожидание — процесс={VoicemeeterClient.VmProcessRunning()} " +
                          $"сессия={_vm.HasSession} логин={_vm.IsLoggedIn}");
        }
    }

    private async Task RouteAsync(IReadOnlyList<MidiEvent> batch)
    {
        try
        {
            foreach (var e in batch)
            {
                // Сразу после открытия порта контроллер может прислать текущие позиции.
                // Не считаем их действием пользователя: обновляем только состояние.
                if (e.Kind == "cc" && IsContinuous(e.Data1) && DateTime.UtcNow < _continuousReadyAt)
                {
                    _state.SetControl($"cc:{e.Data1}", e.Data2);
                    continue;
                }

                await _router.HandleAsync(e);
                if (e.Kind == "cc" && IsContinuous(e.Data1))
                    _state.SetControl($"cc:{e.Data1}", e.Data2);
            }
            foreach (var kv in _router.Toggles) _state.SetToggle(kv.Key, kv.Value);
        }
        catch (Exception ex)
        {
            Paths.Log($"routing failed: {ex.Message}");
        }
    }

    private static MidiEvent? ParseControl(string key, int value)
    {
        var parts = key.Split(':');
        if (parts.Length != 2) return null;
        if (!int.TryParse(parts[1], out var data1)) return null;

        var kind = parts[0].ToLowerInvariant();
        var channel = 1;
        if (kind.StartsWith("cc") && kind.Length > 2 && int.TryParse(kind.Substring(2), out var ch))
        {
            channel = ch;
            kind = "cc";
        }

        return new MidiEvent { Kind = kind, Channel = channel, Data1 = data1, Data2 = value };
    }

    private async Task RefreshCatalogAsync()
    {
        try
        {
            _catalog.Strips = Enumerable.Range(0, 8).Select(i => new CatalogItem(
                $"Strip[{i}]",
                _vm.TryGetString($"Strip[{i}].Label", out var l) && l.Length > 0
                    ? $"{l} ({i})"
                    : (i < 5 ? $"HW {i + 1}" : new[] { "VAIO", "AUX", "VAIO3" }[Math.Max(0, i - 5)]) + $" · Strip[{i}]"
            )).ToList();

            _catalog.Buses = Enumerable.Range(0, 8).Select(i => new CatalogItem(
                $"Bus[{i}]",
                (_vm.TryGetString($"Bus[{i}].Label", out var l) && l.Length > 0
                    ? l
                    : (i < 5 ? $"A{i + 1}" : $"B{i - 4}")) + $" · Bus[{i}]"
            )).ToList();

            if (_cfg.Obs.Enabled)
            {
                var inputs = await _obs.GetInputsAsync();
                var scenes = await _obs.GetScenesAsync();
                _catalog.ObsConnected = _obs.IsConnected;
                if (inputs.Count > 0) _catalog.ObsInputs = inputs.ToList();
                if (scenes.Count > 0) _catalog.ObsScenes = scenes.ToList();

                var current = await _obs.CallAsync("GetCurrentProgramScene");
                if (current is { ValueKind: JsonValueKind.Object } cur &&
                    cur.TryGetProperty("currentProgramSceneName", out var cn))
                    _catalog.CurrentScene = cn.GetString() ?? _catalog.CurrentScene;
            }

            if (_cfg.HomeAssistant.Enabled)
            {
                var entities = await _ha.GetEntitiesAsync();
                _catalog.HaConnected = entities.Count > 0;
                if (entities.Count > 0) _catalog.HaEntities = entities.ToList();
            }

            _catalog.UpdatedAt = DateTime.Now;
            Paths.Log($"catalog: strips={_catalog.Strips.Count} buses={_catalog.Buses.Count} " +
                      $"obsInputs={_catalog.ObsInputs.Count} obsScenes={_catalog.ObsScenes.Count} " +
                      $"ha={_catalog.HaEntities.Count} obsConnected={_catalog.ObsConnected}");
            Send(new { type = "catalog", catalog = _catalog });
        }
        catch (Exception ex)
        {
            Paths.Log("catalog failed: " + ex.Message);
        }
    }

    /// <summary>Диагностика: что сейчас в Voicemeeter до каких-либо записей.</summary>
    private void LogVmGains()
    {
        for (var i = 0; i < 8; i++)
        {
            if (_vm.TryGet($"Strip[{i}].Gain", out var g))
                Paths.Log($"vm: Strip[{i}].Gain = {g:F2} dB");
        }
    }

    /// <summary>Позиции контролов по фактическим громкостям Voicemeeter (обратное преобразование).</summary>
    private Dictionary<string, int> VmPositions()
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in _cfg.Routes)
        {
            if (rule.Target is not ("vm.gain" or "vm.bus")) continue;
            if (!_vm.TryGet(rule.Arg + ".Gain", out var gain)) continue;

            var span = rule.Max - rule.Min;
            if (Math.Abs(span) < 0.001) continue;

            var raw = (gain - rule.Min) / span * 127.0;
            result[rule.Control] = (int)Math.Round(Math.Clamp(raw, 0, 127));
        }
        return result;
    }

    private async Task RestoreAsync()
    {
        if (_restored) return;
        _restored = true;

        // Позиции отдаём в интерфейс. Для контролов Voicemeeter берём фактические
        // громкости из VM, а не сохранённые — иначе фейдеры на экране врут.
        var values = new Dictionary<string, int>(_state.Controls, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in VmPositions()) values[kv.Key] = kv.Value;
        if (values.Count > 0) Send(new { type = "restore", values });

        if (!_cfg.RestorePositions || _state.Controls.Count == 0) return;

        // А вот в устройства пишем только по явному разрешению: Voicemeeter сама
        // помнит свои громкости, и запись сохранённых позиций при старте неожиданно
        // меняет гейны (например, микрофон уезжает в −36 дБ).
        if (!_cfg.RestoreIntoDevices)
        {
            Paths.Log($"restore: {_state.Controls.Count} позиций только в интерфейс (restoreIntoDevices=false)");
            return;
        }

        Paths.Log($"restore: {_state.Controls.Count} позиций в устройства");
        foreach (var kv in _state.Controls)
        {
            var ev = ParseControl(kv.Key, kv.Value);
            if (ev is null) continue;
            try { await _router.HandleAsync(ev); }
            catch (Exception ex) { Paths.Log($"restore {kv.Key} failed: {ex.Message}"); }
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private void Send(object payload)
    {
        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_webReady) return;
                _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOpts));
            });
        }
        catch (Exception ex)
        {
            Paths.Log($"post failed: {ex.Message}");
        }
    }

    private object StatePayload() => new
    {
        type = "state",
        catalog = _catalog,
        values = _state.Controls,
        vm = new
        {
            strips = Enumerable.Range(0, 8).Select(i => new
            {
                id = $"Strip[{i}]",
                label = _vm.TryGetString($"Strip[{i}].Label", out var l) && l.Length > 0
                    ? l
                    : (i < 5 ? $"HW {i + 1}" : new[] { "VAIO", "AUX", "VAIO3" }[Math.Max(0, i - 5)])
            }).ToArray(),
            buses = Enumerable.Range(0, 8).Select(i => new
            {
                id = $"Bus[{i}]",
                label = _vm.TryGetString($"Bus[{i}].Label", out var l) && l.Length > 0
                    ? l
                    : (i < 5 ? $"A{i + 1}" : $"B{i - 4}")
            }).ToArray()
        },
        routes = _cfg.Routes.Select(r => new
        {
            control = r.Control,
            target = r.Target,
            arg = r.Arg,
            min = r.Min,
            max = r.Max,
            curve = r.Curve,
            mode = r.Mode
        }).ToArray()
    };

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string raw;
        try
        {
            raw = e.TryGetWebMessageAsString();
        }
        catch
        {
            raw = e.WebMessageAsJson;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

            switch (type)
            {
                case "assign":
                {
                    var control = root.GetProperty("control").GetString() ?? "";
                    var rule = System.Text.Json.JsonSerializer.Deserialize<RouteRule>(
                        root.GetProperty("rule").GetRawText(),
                        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (rule is null) return;

                    rule.Control = control;
                    _cfg.Routes.RemoveAll(r => string.Equals(r.Control, control, StringComparison.OrdinalIgnoreCase));
                    _cfg.Routes.Add(rule);
                    _cfg.Save();
                    _router.Reload();
                    Send(StatePayload());
                    Paths.Log($"ui: {control} → {rule.Target}({rule.Arg})");
                    break;
                }
                case "unassign":
                {
                    var control = root.GetProperty("control").GetString() ?? "";
                    _cfg.Routes.RemoveAll(r => string.Equals(r.Control, control, StringComparison.OrdinalIgnoreCase));
                    _cfg.Save();
                    _router.Reload();
                    Send(StatePayload());
                    Paths.Log($"ui: {control} → снято");
                    break;
                }
                case "need-catalog":
                    _ = RefreshCatalogAsync();
                    break;
                default:
                    Paths.Log($"ui: {raw}");
                    break;            }
        }
        catch (Exception ex)
        {
            Paths.Log($"ui message failed: {ex.Message} — {raw}");
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_reallyExit) return;
        e.Cancel = true;
        Hide();
    }

    /// <summary>Показать окно поверх всех приложений (удобно в игре) или свернуть в трей.</summary>
    private void ToggleWindow()
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (IsVisible && WindowState != WindowState.Minimized)
                {
                    Paths.Log("window: hide");
                    Topmost = false;
                    Hide();
                }
                else
                {
                    Paths.Log("window: show");
                    Show();
                    WindowState = WindowState.Normal;
                    Topmost = true;
                    Activate();
                    Focus();
                }
            }
            catch (Exception ex)
            {
                Paths.Log("window toggle failed: " + ex.Message);
            }
        });
    }

    private void Restore()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void Exit()
    {
        _reallyExit = true;
        try { _state.SavedAt = DateTime.Now; _state.Save(); } catch { }
        _idler.Dispose();
        _router.Dispose();
        _vm.Dispose();
        _midi.Dispose();
        _tray.Visible = false;
        System.Windows.Application.Current.Shutdown();
    }
}
