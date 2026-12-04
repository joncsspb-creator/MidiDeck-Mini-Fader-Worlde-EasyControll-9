# MidiDeck Mini — пульт для WORLDE EasyControl.9

Хаб для MIDI-контроллера **WORLDE EasyControl.9**: читает фейдеры, крутилки и кнопки и раздаёт их
по разным API — Voicemeeter, OBS, Home Assistant, Idler. Каждому контролу
действие назначается в самом приложении, без правки кода.

> **EN:** Desktop hub for the WORLDE EasyControl.9 MIDI controller — map faders,
> knobs and buttons to Voicemeeter, OBS, Home Assistant and Idler, and assign
> every action right in the mirror UI.

![Интерфейс](docs/screenshot-deck.png)

## Что умеет

| Направление | Как |
|---|---|
| Вход MIDI | WinMM, коалесинг 20 мс (last-value-wins), мультиклиент |
| Voicemeeter | Remote API: громкость и mute стрипов и шин, точные dB |
| OBS | obs-websocket v5: громкость/mute источников, сцены с подсветкой активной |
| Home Assistant | REST: яркость (0–100) и цветовая температура (Кельвины) |
| Idler | WebSocket: нажатие «внешней кнопки» и передача значений |
| Само приложение | действие «окно поверх всех / в трей» |
| Состояние | позиции фейдеров и крутилок переживают перезапуск |

Всё общение идёт через окно-зеркало устройства: клик по контролу → выбор
действия и объекта из живого списка (стрипы Voicemeeter, источники и сцены
OBS, сущности Home Assistant).

![Редактор назначений](docs/screenshot-editor.png)

## Требования

- Windows 10/11 x64
- .NET 9 Desktop Runtime — [скачать](https://dotnet.microsoft.com/download/dotnet/9.0)
  (не нужно для self-contained сборки)
- WebView2 Runtime — на Windows 11 предустановлен вместе с системой, на Windows 10
  может отсутствовать: [установщик](https://developer.microsoft.com/microsoft-edge/webview2/)

Проверить, есть ли WebView2 Runtime:

```powershell
Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}' |
    Select-Object name, pv
```

Если рантайма нет, приложение не падает: вместо интерфейса показывается заглушка
с текстом ошибки и путём к `Ui\index.html`.

## Установка

1. Скачать релиз или собрать самому (см. ниже).
2. Распаковать в любую папку, например `C:\Apps\MidiDeck`.
3. Запустить `MidiDeck.exe` — приложение живёт в трее.
4. В трее включить **«Запускать с Windows»**, если нужно.

Данные хранятся в `%APPDATA%\MidiDeck`:

```
config.json   — что делает каждый контрол
state.json    — позиции фейдеров/крутилок и состояния mute
log.txt       — журнал подключений и отправок
```

### Что происходит при старте

- Позиции контролов показываются в интерфейсе, чтобы пульт на экране совпадал
  с железом. Для Voicemeeter берутся **фактические** громкости из VM, а не
  сохранённые — иначе фейдеры на экране врут.
- В устройства (Voicemeeter, OBS, Home Assistant) при старте **ничего не
  записывается**: Voicemeeter сама помнит свои громкости. Иначе сохранённая
  позиция может неожиданно уронить гейн, например микрофон в −50 дБ.
  Если такое поведение нужно, включи в `config.json`:

```json
"RestorePositions": true,
"RestoreIntoDevices": false
```

- Первые 1.5 секунды после открытия MIDI-порта непрерывные контролы (фейдеры,
  крутилки) только запоминаются: контроллер может прислать текущие позиции,
  и они не должны срабатывать как действие пользователя.

## Сборка

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained false -o out
```

Для сборки без зависимости от установленного .NET:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o out-selfcontained
```

## Устройство и коды CC

Проверено на **WORLDE EasyControl.9** (канал 1):

| Контрол | CC |
|---|---|
| Фейдеры 1–9 | 3–11 |
| Крутилки 1–8 / 9 | 14–21 / 60 |
| Кнопки 1–9 | 23–31 |
| Транспорт | 44 rec, 45 play, 46 stop, 47 start, 48 end, 49 loop |

Кнопки присылают `127` и на нажатие, и на отпускание — для мгновенных действий
в приложении стоит антидребезг 350 мс.

## Формат правила

```json
{
  "Control": "cc:3",
  "Target": "vm.gain",
  "Arg": "Strip[0]",
  "Curve": "lin",
  "Min": -60,
  "Max": 12,
  "Mode": "abs"
}
```

| Target | Arg | Смысл |
|---|---|---|
| `vm.gain` | `Strip[0..7]` | громкость стрипа, дБ |
| `vm.bus` | `Bus[0..7]` | громкость шины, дБ |
| `vm.mute` | `Strip[i]` / `Bus[i]` | mute, `Mode: toggle` |
| `obs.volume` | имя источника | громкость 0..1 |
| `obs.mute` | имя источника | mute |
| `obs.scene` | имя сцены | переключение по нажатию |
| `ha.brightness` | `light.x` или список через запятую | яркость 0..100 |
| `ha.temp` | то же | цветовая температура, Кельвины |
| `ha.toggle` | сущность | включить/выключить |
| `idler.press` | код кнопки | нажать «внешнюю кнопку» в Idler |
| `idler.value` | имя переменной | отдать значение 0..1 |
| `app.toggle-window` | — | окно поверх всех / в трей |
| `log` | любой текст | только в журнал |

### Home Assistant

```json
"HomeAssistant": {
  "Enabled": true,
  "BaseUrl": "http://192.168.0.175:8123",
  "Token": "<long-lived token>",
  "SendDebounceMs": 300,
  "MinGapMs": 500,
  "Retries": 3
}
```

Отправка идёт **по фиксации значения** (300 мс без изменений), не чаще
`MinGapMs` на сущность, с повторами при ошибке. Для Zigbee-групп надёжнее
указывать список ламп одной строкой:
`light.lampa1, light.lampa2, light.lampa3`.

### OBS

```json
"Obs": { "Enabled": true, "Host": "127.0.0.1", "Port": 4455, "Password": "..." }
```

### Idler

```json
"Idler": { "Enabled": true, "Url": "ws://127.0.0.1:8765/ws", "Token": "" }
```

Кнопка отправляет в Idler `button.press` — бот находит команду с триггером
«внешняя кнопка» и этим кодом и выполняет её. Фейдеры могут отправлять
`variable.set` (имя + значение), обработку на стороне Idler нужно добавить
отдельно.

## Диагностика

```
MidiDeck.exe --selftest      проверки окружения
MidiDeck.exe --vmtest        Voicemeeter: вход, чтение, запись
MidiDeck.exe --vmparams      какие параметры Voicemeeter поддерживает
MidiDeck.exe --obstest       OBS: версия, сцены, источники с громкостью
MidiDeck.exe --obsscene "x"  переключить сцену
MidiDeck.exe --hatest        Home Assistant: доступ и список сущностей
MidiDeck.exe --hadebounce    проверка дебаунса
MidiDeck.exe --demo cc:3     открыть редактор для контрола
MidiDeck.exe --tray          старт свёрнутым в трей
```

## Ограничения

- Светодиоды контроллера не управляются по MIDI (проверено: CC 23–31, 44–49,
  ноты 36–51 — реакции нет). Состояние показывается в окне.
- Второй экземпляр не запускается: повторный запуск поднимает окно первого.
- Виртуальные MIDI-порты не создаются — при необходимости используется
  отправка в существующий порт.

## Лицензия

MIT — см. [LICENSE](LICENSE).
