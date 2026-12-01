# MessengerLoc

Serverless peer-to-peer мессенджер для локальной сети на C# (`.NET 10`) с двумя клиентами:
- **TUI** — кастомный double-buffered ANSI/TrueColor терминальный клиент (`MessengerLoc.Tui`)
- **GUI** — кроссплатформенный десктопный клиент на Avalonia UI 11 (`MessengerLoc.Gui`)

## Возможности
- Автоматическое обнаружение пиров в локальной сети (UDP Multicast `239.255.42.99:45888` + Subnet Broadcast).
- Поддержка одновременного запуска нескольких клиентов на одном ПК (раздельные профили `--profile`).
- Личные чаты в реальном времени поверх length-prefixed TCP-фрейминга.
- Локальная БД истории сообщений и контактов на **SQLite** (`%LocalApplicationData%/MessengerLoc/history_<slot>.db`) — история, статусы доставки и непрочитанные сохраняются между перезапусками.
- Статусы присутствия (`Online`, `Away`, `Busy`, `Offline`), кастомный статус-текст и смена имени.
- Индикатор «печатает...» и статусы доставки сообщений (`○` → `✓` → `✓✓` доставлено / `✓✓` прочитано).
- Полная поддержка мыши и клавиатуры в TUI и современный тёмный интерфейс в GUI.

## Запуск

Сборка и тесты:
```pwsh
dotnet build MessengerLoc.slnx
dotnet test MessengerLoc.slnx
```

Запуск двух клиентов на одном ПК (TUI + GUI):
```pwsh
# Терминал 1 — TUI
dotnet run --project src/MessengerLoc.Tui -- --profile alice --name "Alice"

# Терминал 2 — GUI
dotnet run --project src/MessengerLoc.Gui -- --profile bob --name "Bob"
```

### Горячие клавиши в TUI
- `Tab` — переключение фокуса между списком контактов и полем ввода
- `↑` / `↓`, `Enter` — выбор контакта и открытие чата
- `/` — поиск/фильтр контактов (`Esc` сбрасывает)
- `PgUp` / `PgDn` или `Alt+↑` / `Alt+↓` — прокрутка истории сообщений
- `F2` — смена имени, статуса и статус-текста
- `Ctrl+Q` / `F10` — выход

## Roadmap
- **Фаза 2 (часть 2)**: передача файлов по TCP (`IFileTransferService`, `PacketType 0x10..0x13`).
- **Фаза 3**: групповые P2P-чаты и открытые LAN-комнаты (`PacketType 0x20..0x24`).
