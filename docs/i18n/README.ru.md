<p align="center">
  <a href="../../README.md">English</a> | <a href="../../README.zh-CN.md">简体中文</a> | <b>Русский</b> | <a href="README.ja.md">日本語</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/skydesk-banner.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/skydesk-banner-light.png">
    <img src="../../docs/assets/skydesk-banner.png" alt="SkyDesk: нативный Windows драйвер MCP и CLI на 218 KB" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://pypi.org/project/skydesk/"><img src="https://img.shields.io/pypi/v/skydesk?style=flat-square&color=0EA5E9&v=5.2.0" alt="PyPI"></a>
  <a href="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/Apartman36/skydesk/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="../../LICENSE"><img src="https://img.shields.io/badge/License-MIT-0F172A?style=flat-square" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/Windows%2010%2F11-Local%20%2B%20SSH-1E293B?style=flat-square" alt="Windows 10/11">
  <a href="https://www.bestpractices.dev/en/projects/18632"><img src="https://img.shields.io/badge/OpenSSF-Best%20Practices-10B981?style=flat-square" alt="OpenSSF"></a>
  <a href="https://glama.ai/mcp/servers/Apartman36/skydesk"><img src="https://img.shields.io/badge/MCP-Glama-0284C7?style=flat-square" alt="Glama"></a>
</p>

<p align="center">
  <b>Нативное управление Windows для Claude Code, Codex, Cursor, LM Studio и Antigravity.</b><br>
  Дает любому ИИ-агенту или локальной VLM быстрые глаза и руки на Windows локально или через OpenSSH в одном бинарнике на <b>218 KB</b> без pip-зависимостей и с треем Fluent 2.
</p>

<p align="center">
  <img src="../../docs/assets/skydesk-v51-demo.gif" alt="Демо Fluent 2 Glass трея SkyDesk: светлая и темная темы, режим Watch-Only, Connect и превью движения" width="88%"><br>
  <sub>Трей Fluent 2 Glass: мгновенный переключатель Control / Watch only / Stop, сетка Connect, темный/светлый акрил и скрытие окна на скриншотах.</sub>
</p>

## Быстрый старт

Требуется Python 3.11+ (`0` сторонних pip-зависимостей). Флаг `--auto-init` сам компилирует встроенным `csc.exe` и запускает `218 KB` службу Windows с треем Fluent 2 при первом вызове (для фонового режима передайте `--no-tray`).

**1. Автонастройка через вашего агента** (`npx skills add Apartman36/skydesk` или вставьте в Claude Code / Codex / Cursor / Antigravity):

```text
Read https://raw.githubusercontent.com/Apartman36/skydesk/main/SKILL.md and set up SkyDesk locally with --profile frontier, then verify with a screenshot.
```

**2. Подключение одной командой (Claude Code и Codex):**

```powershell
claude mcp add --scope user skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
```

**Cursor** (`~/.cursor/mcp.json`), **Antigravity** (`~/.gemini/config/mcp_config.json`) и **LM Studio** (`~/.lmstudio/mcp.json`, для локальных 4B-35B VLM замените `"frontier"` на `"local-sgr"`):

```json
{
  "mcpServers": {
    "skydesk": {
      "command": "uvx",
      "args": ["--from", "skydesk", "skydesk-mcp", "--local", "--auto-init", "--profile", "frontier"]
    }
  }
}
```

<details>
<summary><strong>3. Удаленный SSH (с macOS/Linux на Windows), флот машин, CLI, все 5 профилей и старые алиасы</strong></summary>

- **Удаленный OpenSSH в обход Session 0:** выполните один раз `uvx skydesk init`, затем уберите `--local --auto-init` из конфига MCP. Проверка связи: `uvx skydesk doctor`
- **Параллельный SSH-флот:** передайте `--targets fleet.json`, чтобы управлять сразу несколькими Windows-ПК или VM из одного процесса MCP с отдельными FIFO-локами и кэшами
- **Автономный CLI и обратная совместимость:** ставьте пакет через `pip install skydesk` (устанавливает команды `skydesk` / `skydesk-mcp` и старые алиасы `win-ssh-gui` / `win-ssh-gui-mcp`, переменные `WIN_SSH_GUI_*` и инструменты `win_gui_*`; старый пакет `win-ssh-gui` на PyPI заморожен на `v4.0.0`)
- **5 профилей MCP (`15` базовых инструментов):** `frontier` (`7` инструментов, `~1,006` tok), `local-sgr` (`7` инструментов, `~1,275` tok, обязательное поле `reason` и компактные строки `e1..eN`), `core` (`7` инструментов, `~2,100` tok), `realtime` (`6` инструментов, `~1,858` tok) и `full` (`15` инструментов, `~4,424` tok)

</details>

## Бенчмарки

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/chart_v520_overview_dark.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/chart_v520_overview.png">
    <img src="../../docs/assets/chart_v520_overview.png" alt="Сравнение SkyDesk v5.2.0, DeskDive v0.5.2 и Windows-MCP 0.9.1: размер, токены MCP, локальные 4B VLM и OpenSSH" width="100%">
  </picture>
</p>

| Метрика | **SkyDesk v5.2.0** | DeskDive v0.5.2 (Rust) | Windows-MCP 0.9.1 (Python) |
| :--- | :--- | :--- | :--- |
| **Размер и зависимости** | **218 KB** (`0` pip-пакетов; в 90x / 725x меньше) | 19.55 MB (`0` зависимостей) | 158.10 MB (83 пакета) |
| **Налог на контекст MCP** | **~1,006 tok** (`frontier`) / **~1,275** (`local-sgr`) | ~7,309 tok (6 инструментов) | ~7,812 tok (21 инструмент) |
| **Скриншот 1440p / UIA** | **139 ms** / **21 ms** свежий (**6.4 ms** кэш) | 248 ms / 52 ms (без кэша) | 354 ms / 333 ms (без кэша) |
| **Живая Арена (3 модели)** | **7/9 (78%)**, `362.5K` tok, `44` вызова | 3/9 (33%), `1,032.6K` tok | 7/9 (78%), `652.3K` tok, `66` вызовов |
| **Локальные 4B-35B VLM** | **`0/6 -> 2/3`** форма Chrome (`local-sgr`, `0` ошибок) | Обычная схема (T4 FAIL) | Обычная схема (T4 FAIL) |
| **OpenSSH Session 0** | **PASS** (локально + SSH-флот) | FAIL (`os error 5`) | FAIL (пустой `WinDisc`) |

Замеры сняты вживую на Windows 11 Pro (`Ryzen 7 8700F`, `RTX 5060 Ti 16 GB`, `2560x1440`, раскладка `ru-RU`, `223/223` тестов PASS, `0` срабатываний Windows Defender, `0.06-0.17%` CPU в простое). На русской раскладке `ensure_en_layout` автоматически переключает хоткеи (`Ctrl+C`, `Ctrl+S`) в EN-US и возвращает `ru-RU` обратно, а кириллица и Unicode вводятся точно без потерь. Профиль `--profile local-sgr` с компактными строками `e1..eN` (`-66%` токенов на скриншот) позволил `Qwen3.5-4B` пройти многопольную форму Chrome за 7 ходов (`0` ошибок), а `Qwen4-35B-A3B` за 6 вызовов (`0` ошибок). Компромиссы: DeskDive быстрее стартует локально (`39.6 ms` против `52.6 ms`) и держит меньше RAM в простое (`16.1 MB` против `37.3-38.6 MB` с открытым треем), но под нагрузкой 1440p SkyDesk потребляет на 30% меньше пиковой памяти (`87.2 MB` против `124.1 MB` WS). Полные логи: [`docs/BENCHMARKS.md`](../BENCHMARKS.md).

## Когда использовать / когда не подходит

- **Выбирайте SkyDesk:** если нужно управлять локальным ПК на Windows или удаленным парком машин по OpenSSH с Linux/macOS/WSL, не ломать хоткеи на русской раскладке, тратить в `7x` меньше токенов на схему MCP и запускать приложения напрямую через `win_gui_launch`
- **Выбирайте SkyDesk:** если запускаете локальные 4B-35B VLM на домашней RTX в LM Studio или `llama.cpp` и нужен профиль `--profile local-sgr` (`0/6 -> 2/3` на формах Chrome)
- **Не подходит:** если нужен голосовой ассистент со встроенным чатом и собственным LLM-циклом
- **Не подходит:** если нужно кликать по окнам UAC и Администратора (намеренно закрыто на уровне Medium Integrity UIPI), если строгий Smart App Control блокирует локальный `csc.exe`, или нужно управлять GUI на macOS/Linux (они выступают клиентами управления по SSH/MCP)

## Безопасность и приватность

- **Человек всегда главнее:** сдвиг мыши `>40 px`, сочетание `Ctrl+Alt+Pause` или `Ctrl+Alt+Backspace`, либо переключение трея в `Watch only` / `Stop` мгновенно обрывает ввод (в TCP-протоколе нет команд удаленной разблокировки)
- **Нулевая телеметрия и проверяемая сборка:** локальная компиляция из 8 читаемых файлов C# (`223,232 B`, `0` pip-зависимостей, `0` угроз Defender), строгий биндинг на `127.0.0.1`, взаимная аутентификация v2 HMAC-SHA256, `WDA_EXCLUDEFROMCAPTURE` и маскировка полей паролей и приватного буфера обмена

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

## Инженерная документация

- [`docs/SPEC.md`](../SPEC.md): JSON-протокол, флаги CLI, `15` инструментов, `5` профилей MCP и коды ошибок
- [`docs/BENCHMARKS.md`](../BENCHMARKS.md): трассы `local-sgr` на RTX 5060 Ti, микро-бенчмарки и Арена из 13 моделей (`78` прогонов)
- [`docs/HUMAN_INPUT.md`](../HUMAN_INPUT.md): опциональная биомеханика курсора и набора текста (`--human subtle|natural|casual`)
- [`docs/SECURITY.md`](../SECURITY.md): модель угроз, NTFS ACL, v2 HMAC-SHA256, защита `WM_ENDSESSION`, UIPI, CodeQL, Scorecard (`8.1/10`) и SLSA v1.0
- [`SKILL.md`](../../SKILL.md) | [`llms.txt`](../../llms.txt) | [`CONTRIBUTING.md`](../../CONTRIBUTING.md) | [Каталог Glama MCP](https://glama.ai/mcp/servers/Apartman36/skydesk) | [Лицензия MIT](../../LICENSE)
