# MessengerLoc

Serverless peer-to-peer мессенджер для локальной сети на C# (`.NET 10`) с современным **TUI** — кастомным double-buffered ANSI/TrueColor терминальным клиентом (`MessengerLoc.Tui`).

## Возможности
- Автоматическое обнаружение пиров в локальной сети (UDP Multicast `239.255.42.99:45888` + Subnet Broadcast).
- Поддержка одновременного запуска нескольких клиентов на одном ПК (раздельные профили `--profile`).
- Личные и групповые чаты (приватные P2P-группы и открытые LAN-комнаты) в реальном времени поверх length-prefixed TCP-фрейминга.
- Локальная БД истории сообщений, групп и контактов на **SQLite** (`%LocalApplicationData%/MessengerLoc/history_<slot>.db`) — история, статусы доставки и непрочитанные сохраняются между перезапусками.
- Статусы присутствия (`Online`, `Away`, `Busy`, `Offline`), кастомный статус-текст и смена имени.
- Индикатор «печатает...» и статусы доставки сообщений (`○` → `✓` → `✓✓` доставлено / `✓✓` прочитано).
- Полная поддержка мыши и клавиатуры в TUI.

- Автоматический выбор набора символов (`--glyphs auto|rich|compat|ascii`, `--compat`, `--ascii`) для идеального отображения как в современных терминалах, так и в старом `conhost.exe`.
- Готовая сборка под **NativeAOT** (`MessengerLoc.exe`) и одиночный Windows-установщик (`MessengerLoc-Setup-win-x64.exe`) со встроенным шрифтом `Cascadia Mono`, профилем Windows Terminal, добавлением в `PATH` и удалением через Windows.

## Сборка и установщик (Windows)

```pwsh
# Запуск тестов, публикация NativeAOT TUI и сборка одиночного установщика:
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/build-installer.ps1
```

Готовый установщик появится в `artifacts/MessengerLoc-Setup-win-x64.exe` (поддерживает и тихий режим `--silent` / `--uninstall`).

## Запуск из исходников

Сборка и тесты:
```pwsh
dotnet build MessengerLoc.slnx
dotnet test MessengerLoc.slnx
```

Запуск двух клиентов на одном ПК:
```pwsh
# Терминал 1
dotnet run --project src/MessengerLoc.Tui -- --profile alice --name "Alice"

# Терминал 2
dotnet run --project src/MessengerLoc.Tui -- --profile bob --name "Bob"
```

### Горячие клавиши в TUI
- `Tab` — переключение фокуса между списком контактов и полем ввода
- `↑` / `↓`, `Enter` — выбор контакта и открытие чата
- `/` — поиск/фильтр контактов (`Esc` сбрасывает)
- `PgUp` / `PgDn` или `Alt+↑` / `Alt+↓` — прокрутка истории сообщений
- `F2` — смена имени, статуса и статус-текста
- `F3` — создание группы или вход в открытую LAN-комнату
- `Ctrl+Q` / `F10` — выход

## Roadmap
- **Следующая фаза**: передача файлов по TCP (`IFileTransferService`, `PacketType 0x10..0x13`).
