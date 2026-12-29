<p align="center">
  <a href="../../README.md">English</a> | <a href="../../README.zh-CN.md">简体中文</a> | <b>Русский</b> | <a href="README.ja.md">日本語</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/skydesk-banner.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/skydesk-banner-light.png">
    <img src="../../docs/assets/skydesk-banner.png" alt="SkyDesk: нативный Windows драйвер MCP и CLI на 222 KB" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://pypi.org/project/skydesk/"><img src="https://img.shields.io/pypi/v/skydesk?style=flat-square&color=0EA5E9&v=5.2.1" alt="PyPI"></a>
  <a href="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/Apartman36/skydesk/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="../../LICENSE"><img src="https://img.shields.io/badge/License-MIT-0F172A?style=flat-square" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/Windows%2010%2F11-Local%20%2B%20SSH-1E293B?style=flat-square" alt="Windows 10/11">
  <a href="https://www.bestpractices.dev/en/projects/18632"><img src="https://img.shields.io/badge/OpenSSF-Best%20Practices-10B981?style=flat-square" alt="OpenSSF"></a>
  <a href="https://glama.ai/mcp/servers/Apartman36/skydesk"><img src="https://img.shields.io/badge/MCP-Glama-0284C7?style=flat-square" alt="Glama"></a>
</p>

<p align="center">
  <b>Нативное управление Windows для Claude Code, Codex, Cursor, LM Studio и Antigravity.</b><br>
  Дает любому ИИ-агенту или локальной VLM быстрые глаза и руки на Windows локально или через OpenSSH в одном бинарнике на <b>222 KB</b> без pip-зависимостей и с треем Fluent 2.
</p>

<p align="center">
  <img src="../../docs/assets/skydesk-v51-demo.gif" alt="Демо Fluent 2 Glass трея SkyDesk: светлая и темная темы, режим Watch-Only, Connect и превью движения" width="88%"><br>
  <sub>Трей Fluent 2 Glass: мгновенный переключатель Control / Watch only / Stop, сетка Connect, темный/светлый акрил и скрытие окна на скриншотах.</sub>
</p>

## Быстрый старт

Требуется Python 3.11+ (`0` сторонних pip-зависимостей). Флаг `--auto-init` сам компилирует встроенным `csc.exe` и запускает `222 KB` службу Windows с треем Fluent 2 при первом вызове (для фонового режима передайте `--no-tray`). Единый профиль `default` (`7` компактных инструментов, `~1,249` tok) работает из коробки для облачных моделей и локальных 4B-35B VLM.

**1. Автонастройка через вашего агента** (`npx skills add Apartman36/skydesk` или вставьте в Claude Code / Codex / Cursor / Antigravity):

```text
Read https://raw.githubusercontent.com/Apartman36/skydesk/main/SKILL.md and set up SkyDesk locally, then verify with a screenshot.
```

**2. Подключение одной командой (Claude Code и Codex CLI `0.180.0+`):**

```powershell
claude mcp add --scope user skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
```

**Cursor** (`~/.cursor/mcp.json`), **Antigravity** (`~/.gemini/config/mcp_config.json`) и **LM Studio** (`~/.lmstudio/mcp.json`):

```json
{
  "mcpServers": {
    "skydesk": {
      "command": "uvx",
      "args": ["--from", "skydesk", "skydesk-mcp", "--local", "--auto-init"]
    }
  }
}
```

<details>
<summary><strong>3. Удаленный SSH (с macOS/Linux на Windows), флот машин, CLI, 2 профиля (`default` | `full`), `--fast` и опциональный `--allow-launch`</strong></summary>

- **Удаленный OpenSSH в обход Session 0:** выполните один раз `uvx skydesk init`, затем уберите `--local --auto-init` из конфига MCP. Проверка связи: `uvx skydesk doctor`
- **Параллельный SSH-флот:** передайте `--targets fleet.json`, чтобы управлять сразу несколькими Windows-ПК или VM из одного процесса MCP с отдельными FIFO-локами и кэшами
- **Автономный CLI и обратная совместимость:** ставьте пакет через `pip install skydesk` или `pip install win-ssh-gui` (официальный совместимый алиас на PyPI, который ставит `skydesk` `v5.2.1` и предоставляет команды `skydesk` / `skydesk-mcp`, старые алиасы `win-ssh-gui` / `win-ssh-gui-mcp`, переменные `WIN_SSH_GUI_*` и инструменты `win_gui_*`)
- **2 чистых профиля MCP и модификаторы:**
  - `default` (по умолчанию: `7` компактных инструментов, `4,997` символов / `~1,249` tok, `-70.5%` к `full`): `win_gui_shot`, `win_gui_click`, `win_gui_type`, `win_gui_key`, `win_gui_focus` (вкл. `state="close"`), `win_gui_drag_scroll`, `win_gui_status`. Компактные строки `e1..eN` (`-66%` токенов на скриншот), `coord_space="shot"` по умолчанию, автоподстановка `expected_layout_hash` и `annotation_id`, защита `non_editable_element` во всех профилях и без принудительного поля `reason`
  - `full` (`--profile full`: `14` инструментов, `16,914` символов / `~4,228` tok): добавляет `ping`, `uia` (кэш/diff), `wait_for`, `click_uia`, отдельные `drag`/`scroll`, `clipboard` и `batch`
  - `--fast` (или `Fast` в трее): быстрый цикл (`wait_ms=0`, `diff_bbox=true`, `if_changed_from="auto"`, `max_width=960`, `quality=60`, липкий ROI)
  - `--allow-launch` (`SKYDESK_ALLOW_LAUNCH=1`, выключен по умолчанию): опциональный нативный `win_gui_launch` (`CreateProcessW`) с жесткой блокировкой UNC-путей и 13 LOLBin (`powershell`, `cmd`, `mshta`, `rundll32` и др.)
  - Старые флаги `--profile core|frontier|local-sgr|realtime` сохранены как тихие алиасы (`core`/`frontier`/`local-sgr` -> `default`; `realtime` -> `default` + `--fast`)

</details>

## Бенчмарки

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/chart_v520_overview_dark.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/chart_v520_overview.png">
    <img src="../../docs/assets/chart_v520_overview.png" alt="Сравнение SkyDesk v5.2.1, DeskDive v0.5.2 и Windows-MCP 0.9.1: размер, токены MCP, локальные VLM и OpenSSH" width="100%">
  </picture>
</p>

| Метрика | **SkyDesk v5.2.1** | DeskDive v0.5.2 (Rust) | Windows-MCP 0.9.1 (Python) |
| :--- | :--- | :--- | :--- |
| **Размер и зависимости** | **222 KB** (`0` pip-пакетов; в 88x / 714x меньше) | 19.55 MB (`0` зависимостей) | 158.10 MB (83 пакета) |
| **Налог на контекст MCP** | **~1,249 tok** (`default`, `7` шт) / **~4,228** (`full`, `14`) | ~7,309 tok (6 инструментов) | ~7,812 tok (21 инструмент) |
| **Скриншот 1440p / UIA** | **139 ms** / **21 ms** свежий (**6.4 ms** кэш) | 248 ms / 52 ms (без кэша) | 354 ms / 333 ms (без кэша) |
| **Живая Арена (3 модели)** | **7/9 (78%)**, `362.5K` tok, `44` вызова | 3/9 (33%), `1,032.6K` tok | 7/9 (78%), `652.3K` tok, `66` вызовов |
| **Локальные 4B-35B VLM** | **`0/3 -> 2/3`** T4 (`58.3% -> 75.0%` в 44 A/B, `-81%` ошибок) | Обычная схема (T4 FAIL) | Обычная схема (T4 FAIL) |
| **OpenSSH Session 0** | **PASS** (локально + SSH-флот) | FAIL (`os error 5`) | FAIL (пустой `WinDisc`) |

Замеры сняты вживую на Windows 11 Pro (`Ryzen 7 8700F`, `RTX 5060 Ti 16 GB`, `2560x1440`, раскладка `ru-RU`, `227/227` тестов PASS, `0` срабатываний Windows Defender, `0.06-0.17%` CPU в простое). В 44-прогонном A/B стресс-тесте на 5 моделях компактные строки `e1..eN` и защита `non_editable_element` подняли прохождение локальных VLM с `58.3% -> 75.0%` (`7/12 -> 9/12`) и сократили ошибки на `-81.3%` (`16 -> 3`, форма `T4_chrome_form` с `0/3 -> 2/3`), а удаление обязательного `reason` улучшило `Qwen3.5-4B` с `2/4 -> 3/4` и снизило токены `T2_notepad` на `-48.5%`. На русской раскладке `ensure_en_layout` автоматически переключает хоткеи (`Ctrl+C`, `Ctrl+S`) в EN-US и возвращает `ru-RU` обратно, а кириллица вводится точно без потерь. Компромиссы: DeskDive быстрее стартует локально (`39.6 ms` против `52.6 ms`) и держит меньше RAM в простое (`16.1 MB` против `37.3-38.6 MB` с открытым треем), но под нагрузкой 1440p SkyDesk потребляет на 30% меньше пиковой памяти (`87.2 MB` против `124.1 MB` WS). Полные логи: [`docs/BENCHMARKS.md`](../BENCHMARKS.md).

## Когда использовать / когда не подходит

- **Выбирайте SkyDesk:** если нужно управлять локальным ПК на Windows или удаленным парком машин по OpenSSH с Linux/macOS/WSL, работать в Codex `0.180.0+`, не ломать хоткеи на русской раскладке и тратить в `6x` меньше токенов на схему MCP (`~1,249` tok)
- **Выбирайте SkyDesk:** если запускаете локальные 4B-35B VLM на домашней RTX в LM Studio или `llama.cpp` и нужны компактные строки `e1..eN` + защита `non_editable_element` (`0/3 -> 2/3` на формах Chrome, `58.3% -> 75.0%` в сумме)
- **Не подходит:** если нужен голосовой ассистент со встроенным чатом и собственным LLM-циклом
- **Не подходит:** если нужно кликать по окнам UAC и Администратора (намеренно закрыто на уровне Medium Integrity UIPI), если строгий Smart App Control блокирует локальный `csc.exe`, или нужно управлять GUI на macOS/Linux (они выступают клиентами управления по SSH/MCP)

## Безопасность и приватность

- **Человек всегда главнее:** сдвиг мыши `>40 px` (15-секундное окно перехвата после действий ввода, которое не сбрасывается скриншотами), `Ctrl+Alt+Pause` / `Ctrl+Alt+Backspace` или переключатель трея `Watch only` / `Stop` (блокирует `clipboard(get)` и `shutdown`; без удаленной разблокировки по TCP) мгновенно обрывают ввод
- **Усиленная защита и проверяемая сборка:** `win_gui_launch` включается только флагом `--allow-launch` и жестко блокирует UNC-пути и 13 LOLBin; заблокировано нацеливание на собственную панель SkyDesk (`target_self_blocked` и скрытие из списка окон); локальная компиляция из 8 читаемых файлов C# (`226,816 B`, `0` pip-зависимостей, `0` угроз Defender), `127.0.0.1` + v2 HMAC-SHA256, `WDA_EXCLUDEFROMCAPTURE` и маскировка паролей и приватного буфера обмена

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

## Инженерная документация

- [`docs/SPEC.md`](../SPEC.md): JSON-протокол, флаги CLI, профили `default` (`7` инструментов) и `full` (`14` инструментов), `--fast`, `--allow-launch` и коды ошибок
- [`docs/BENCHMARKS.md`](../BENCHMARKS.md): 44-прогонный A/B стресс-тест `v5.2.1` и абляция `reason`, трассы RTX 5060 Ti, микро-бенчмарки и Арена из 13 моделей
- [`docs/HUMAN_INPUT.md`](../HUMAN_INPUT.md): опциональная биомеханика курсора и набора текста (`--human subtle|natural|casual`)
- [`docs/SECURITY.md`](../SECURITY.md): модель угроз, политика UNC/LOLBin для `--allow-launch`, защита `SelfPid`, 15 с перехват мыши, v2 HMAC-SHA256, UIPI, CodeQL, Scorecard (`8.1/10`) и SLSA v1.0
- [`SKILL.md`](../../SKILL.md) | [`llms.txt`](../../llms.txt) | [`CONTRIBUTING.md`](../../CONTRIBUTING.md) | [Каталог Glama MCP](https://glama.ai/mcp/servers/Apartman36/skydesk) | [Лицензия MIT](../../LICENSE)
