# Muv-Luv Girls Garden X — русская версия

Фанатская локализация **Muv-Luv Girls Garden X** (ПК и Android).

> Игра содержит материалы для взрослых (18+). Оригинальная игра распространяется бесплатно через [Ero Labs](https://www.ero-labs.com/en/game/muv-luv-girls-garden-x).

## Лаунчер (ПК)

`GGXLauncher.exe` сам:
- проверяет версию игры на Ero Labs и скачивает обновления;
- ставит и обновляет русификатор;
- обновляет сам себя.

## Структура установленной игры

```
Muv-Luv Girls Garden X\
├─ GGXLauncher.exe      — лаунчер
├─ Launcher\            — служебные файлы лаунчера
│  ├─ launcher.ini      — настройки (необязательно: GamePath=, Debug=1)
│  ├─ launcher_state.json, launcher.log
│  └─ cache\, downloads\
└─ Game\                — сама игра + BepInEx + перевод
```

## Как устроен репозиторий

| Путь | Что там |
|---|---|
| `manifest.json` | текущие версии лаунчера, BepInEx и перевода — лаунчер читает его при запуске |
| ветка `dist` | сами файлы (zip/exe), на которые ссылается manifest |
| `launcher/` | исходники лаунчера (.NET Framework 4.8, WinForms) |
| `patch/pc_plugin/` | плагин BepInEx для ПК |
| `patch/android_agent/` | агент для Android-версии |

### Каналы
- `manifest.json` — **публичный**: его читают лаунчеры игроков.
- `manifest-dev.json` — **разработка**: его читает лаунчер с `Channel=dev` в `Launcher\launcher.ini` (на экране пометка DEV).
Перевод (и компоненты BepInEx) выкладывается сразу в оба манифеста. В `manifest-dev.json` сначала попадают только новые версии **лаунчера**; после проверки они переносятся в `manifest.json`.

### Выпуск обновления перевода
1. Положить новый `ggx_translation_<версия>.zip` в ветку `dist` (папка `translation/`).
2. В `manifest.json` поменять `translation.version`, `url`, `sha256`, `size`.
3. Лаунчеры игроков подхватят обновление при следующем запуске.
