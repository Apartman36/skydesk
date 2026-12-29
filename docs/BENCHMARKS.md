# Benchmarks (`SkyDesk` / `win-ssh-gui` v5.2.1)

All measurements were recorded live on **Windows 11 Build 26300** (local `--local` on desktop Windows 11, plus reverse-SSH `Linux -> Windows 11`). GitHub Actions CI (`windows-latest`) runs on Windows Server for automated build (`<= 256 KB` / `262,144 B`, `221.5 KB` / `226,816 B`, `0` warnings) + `--local` smoke checks + `scripts/check_consistency.py` on every push.

- Reusable state-oracle & multi-app E2E suite (all 14 core MCP tools + opt-in `--allow-launch` + `--profile default`/`full`/`--fast` + physical user kill-switch + Win11 Calculator + hung-window + occluded `PrintWindow` + security + 50-op leak burst): [`scripts/bench_e2e.py`](../scripts/bench_e2e.py)
- Historical v1.0.0 10-target real-world suite: [`benchmarks/results-2026-12-20.json`](../benchmarks/results-2026-12-20.json) · [`benchmarks/run_10_services.py`](../benchmarks/run_10_services.py)

---

## `v5.2.1` 44-Run Live A/B Stress-Test & `reason` Ablation

Before simplifying 5 MCP profiles down to 2 (`default` and `full`) in `v5.2.1`, we ran a **44-run live A/B stress-test** on Windows 11 (`2560x1440`, RTX 5060 Ti 16 GB + Codex CLI `0.180.0`) across **5 models** (`gpt-6.1-terra`, `gpt-6-luna`, `Qwen3.5-4B`, `Qwen3.5-9B`, `Qwen4-35B-A3B`) and **4 tasks** (`T1_calc`, `T2_notepad`, `T4_chrome_form`, `T5_paint_house`):

### Empirical Findings That Drove `v5.2.1`

| Experiment | Scope | Result | Design Decision in `v5.2.1` |
| :--- | :--- | :--- | :--- |
| **Codex CLI `0.180.0` probe** | Live stdio MCP | Custom `server/discover` returned an incompatible payload -> `0` tools discovered; returning `-32601 Method not found` restored **100%** tool discovery | Removed custom `server/discover` handler in `win_ssh_gui/mcp/server.py` |
| **Codex `frontier` vs `core`** | 16 runs (2 models x 4 tasks) | Non-drag tasks (`T1`, `T2`, `T4`): tied **`5/6 (83.3%)`** with **`-17.0%` total tokens**, **`-24.6%` uncached input**, **`-15.7%` wall time** (`gpt-6.1-terra`: `3/3`, `-25.1%` tokens, `-18.5%` wall). Omitting drag/scroll caused `T5_paint_house` regression (`7/8 -> 5/8`) | Include `win_gui_drag_scroll` in `default` (`7` tools, `4,997` chars / `~1,249` tok, `-70.5%` vs `full`) |
| **Local VLMs `core` vs `local-sgr`** | 24 runs (3 models x 4 tasks) | Pass rate jumped **`7/12 (58.3%) -> 9/12 (75.0%, +16.7 pp)`**, tool errors dropped **`-81.3%` (`16 -> 3`)**, `Qwen3.5-9B` rose `1/4 (25%) -> 3/4 (75%)` with `0` errors; `e1..eN` lines cut `T4_chrome_form` tokens **`-16.8%` to `-43.2%`** on all 5 models (`3/3` local VLMs passed `T4` after the dropdown hint) | Make compact `e1..eN` lines, `coord_space="shot"`, auto-attached `layout_hash`/`annotation_id`, and `non_editable_element` universal in `default` |
| **`reason` Field Ablation** | 4 runs (`Qwen3.5-4B`, `reason` vs no-`reason`) | Removing `reason` **beat** keeping it: **`3/4 (75%)` vs `2/4 (50%)`** (passing `T1_calc`), **`-48.5%` tokens on `T2_notepad`** (`5,496` vs `10,670`), **`-4.2%` tokens on `T4_chrome_form`** (`34,098` vs `35,601`, same 7-call path, `0` errors) | Removed forced `reason` field from all profiles |

### `v5.2.1` Live MCP Wire Budgets & Verification

| Profile / Modifier | Tools | `tools/list` + `instructions` | Est. Tokens | Notes |
| :--- | :---: | ---: | ---: | :--- |
| **`--profile default`** (default) | **7** | **`4,997` chars** (`4,486` + `511`) | **`~1,249` tok** | **`-70.5%`** vs `full`; compact `e1..eN`, `coord_space="shot"`, universal `non_editable_element`, explicit `readOnlyHint`/`destructiveHint` |
| `--profile default --fast` | 7 | `5,044` chars (`4,486` + `558`) | `~1,261` tok | `wait_ms=0`, `diff_bbox=true`, `if_changed_from=auto`, sticky `--region` |
| `--profile default --allow-launch` | 8 | `5,533` chars (`5,001` + `532`) | `~1,383` tok | Opt-in `win_gui_launch` (UNC & 13 LOLBins hard-blocked) |
| **`--profile full`** | **14** | **`16,914` chars** (`16,460` + `454`) | **`~4,228` tok** | Adds `ping`, `uia`, `wait_for`, `click_uia`, `drag`, `scroll`, `clipboard`, `batch` |
| `--profile full --allow-launch` | 15 | `17,717` chars (`17,238` + `479`) | `~4,429` tok | Full toolset + opt-in `win_gui_launch` |
| Silent legacy aliases (`core`, `frontier`, `local-sgr`, `realtime`) | 7 | `4,997` / `5,044` chars | `~1,249` / `~1,261` | Zero breaking changes for existing user configs |
| Unit + static C# audit tests | — | **`227/227` PASS** | — | Plus `scripts/check_consistency.py` exit `0` (`0` warnings) |

---

## `v5.2.0` Local-SGR Breakthrough (RTX 5060 Ti)

Verified live on **2026-12-28** on the same Windows 11 Pro machine (`DESKTOP-04EV011`, `2560x1440` @ `96 DPI`, `16` logical cores, `NVIDIA GeForce RTX 5060 Ti 16 GB VRAM` + `32 GB` RAM, isolated port `127.0.0.1:18896`, LM Studio bundled `llama-server.exe` CUDA 12, exact same GGUF weights and `temperature=0.0` as `v5.0.0`).

### Build, Defender & Idle GUI Overhead (`v5.2.0`)

| Check | Verified `v5.2.0` Result | Notes |
| :--- | :--- | :--- |
| Compiled `.exe` (`csc.exe /warn:4 /warnaserror /optimize`, 8 `.cs`) | **`223,232` B (`218.00 KB`)** | `0` warnings, `0` errors (`172.7 ms`), SHA-256 `9A7669E6...` |
| Windows Defender (`MpCmdRun.exe -Scan -ScanType 3`, RTP ON) | **`0` threats** (exit `0`) | Sig `1.469.10.0`; zero `Process.Start` or `SetWindowsHookEx` |
| Idle RAM & CPU (Control Panel open, 16 logical cores) | **`37.3–38.6 MB` Private** / **`0.06–0.17%` idle CPU** | Settings overlay **`0.06%`** (`9.3 ms/s`); steady Connect tab **`0.17%`** |
| MCP `--profile frontier` (7 tools, `tools/list` + `instructions`) | **`4,024` chars (`~1,006` tok)** | **`-52.1%` tokens vs `core`** (`8,400` chars / `~2,100` tok) |
| MCP `--profile local-sgr` (7 SGR tools + instructions) | **`5,100` chars (`~1,275` tok)** | Compact `e1..eN` lines (`-66%` runtime tokens/shot vs JSON) |
| Unit + static C# audit tests | **`223/223` PASS** | Includes `win_gui_launch`, `notifications/cancelled`, `frontier`, `local-sgr` |

### `T4_chrome_form` Head-to-Head: `v5.0.0` Baseline (`0/3`) vs `v5.2.0 --profile local-sgr` (`2/3`)

In `v5.0.0`, **0 out of 3** tested local VLMs (and 0 out of 6 across the broader 6-model `v5.0.0` Arena grid) passed `T4_chrome_form` (fill `Full Name = Anton Sarychev`, select `<select> Role = Architect`, check `I agree to terms`, click `Submit Form`, verified deterministically via `RESULT_OK: Anton Sarychev|Architect|yes`). With `v5.2.0 --profile local-sgr` (7 compact SGR tools, compact `e1..eN` element lines, `coord_space="shot"` default, fail-closed `non_editable_element`, silent `layout_hash` + `annotation_id`):

| Model (RTX 5060 Ti 16 GB) | Version / Profile | Pass | Turns (Solved @) | MCP Calls | Errors | Prompt Tokens | Total Tokens | Avg tok/s | Wall Time |
| :--- | :--- | :---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `Qwen3.5-4B (Q8_0)` | `v5.0.0` baseline | FAIL | 8 (`-`) | 8 | 0 | 31,051 | 32,002 | 76.56 | 18.07 s |
| `Qwen3.5-4B (Q8_0)` | **`v5.2.0 local-sgr`** | **PASS** | 10 (**t7**) | 10 (`7` to solve) | **0** | 47,601 (**27,733 @ t7**) | 48,996 (**28,583 @ t7**) | 77.33 | 38.38 s (~21 s @ t7) |
| `Qwen3.5-9B (Q8_0)` | `v5.0.0` baseline | FAIL | 8 (`-`) | 8 | 2 | 24,940 | 25,952 | 45.08 | 28.94 s |
| `Qwen3.5-9B (Q8_0)` | **`v5.2.0 local-sgr`** | FAIL* | 10 (`-`) | 10 | **0** | 47,457 | 48,909 | 44.95 | 50.58 s |
| `Qwen4-35B-A3B (UD-IQ4_NL)` | `v5.0.0` baseline | FAIL | 8 (`-`) | 8 | 1 | 25,755 | 26,193 | 46.40 | 23.57 s |
| `Qwen4-35B-A3B (UD-IQ4_NL)` | **`v5.2.0 local-sgr`** | **PASS** | **7 (t6)** | **6** | **0** | **29,672** | **30,216** | **47.01** | **38.25 s** |

- **Pass rate jumped from `0/3` (`0/6` in v5.0.0) to `2/3 (66.7%)`**, and both passing models solved `T4_chrome_form` inside the original 8-turn budget: dense 4B **`Qwen3.5-4B`** solved in **7 turns (`0` errors)**, and **`Qwen4-35B-A3B`** executed a clean 6-call, 7-turn run with **`0` errors**.
- **MCP tool errors fell `-100%`** (`3 -> 0` across all 3 models).
- *\*`Qwen3.5-9B` filled `Full Name` (`e22`) on turn 2 with `0` errors, then clicked `<select>` `e23` without `want_shot=true, shot_annotate=true`, looping on the closed/re-opened dropdown until turn 10; the final `v5.2.0` release directly adds `For dropdowns/menus pass want_shot=true, shot_annotate=true.` to `local-sgr` instructions.*

---

## `v5.1.0` Native Fluent 2 Tray GUI & Binary Evolution

Verified live on **2026-12-28** on the same Windows 11 Pro machine (`Ryzen 7 8700F`, `32 GB` RAM, `RTX 5060 Ti 16 GB`, `2560x1440`) after adding the native Fluent 2 Acrylic System Tray GUI (`windows/TrayUi.cs`, `--tray` default on in `--local`, `--no-tray` default in SSH). All `v5.0.0` Arena and Head-to-Head rows in Sections `0` and `0.5` below remain untouched and reflect the `v5.0.0` headless (`112.5 KB`) run.

| Metric | `v5.0.0` (headless) | `v5.1.0` (with Fluent 2 Tray GUI) | Notes |
| :--- | ---: | ---: | :--- |
| Compiled `.exe` (`csc.exe /warn:4 /warnaserror /optimize`) | `115,200` B (`112.5 KB`, 7 `.cs`) | **`184,320` B (`180.0 KB`, 8 `.cs`)** | `+67.5 KB` for `TrayUi.cs` (`0` warnings, still **111x smaller** than DeskDive) |
| Third-party pip dependencies | `0` | **`0`** | Zero WPF/NuGet/external deps |
| Windows Defender (`MpCmdRun -ScanType 3`, RTP ON) | `0` threats | **`0` threats** | Clean scan; zero `Process.Start`, `SetWindowsHookEx`, or `ToolTip` HWNDs |
| Idle Private RAM (`PROCESS_MEMORY_COUNTERS_EX`) | `19.11 MB` | **`25.13 MB`** (`25.1 MB` rounded) | **`31.6 MB`** Private RAM with Control Panel open |
| Warm local `ping` (`win_exec_ms`) | `0 ms` (`0.83 ms` TCP p50) | **`0 ms`** (`<1 ms` TCP loopback) | No tray overhead on TCP dispatch path |
| Unit + static C# audit tests | `203/203` PASS | **`212/212` PASS** | `+9` tests covering Tray GUI, `CheckMutatingAllowed`, and macOS/Linux hardening |

---

## 0. `v5.0.0` vs `v4.0.0` Full Benchmark (Transport, 7/7 Live Feature Smoke, 13-Model Arena)

Recorded on **2026-12-27** on the same Windows 11 Pro machine (`AMD Ryzen 7 8700F`, `32 GB` RAM, `NVIDIA GeForce RTX 5060 Ti 16 GB`, `2560x1440` @ `96 DPI`, `ru-RU` keyboard layout) comparing baseline `v4.0.0` (`ae986f9`) against release candidate `v5.0.0` (`7986b28`).

### 0.1 Build, Footprint & Windows Defender Verification

| Metric | `v4.0.0` (`ae986f9`) | `v5.0.0` (final RC) | Delta |
| :--- | ---: | ---: | ---: |
| Compiled `.exe` (`csc.exe /warn:4 /warnaserror /optimize`) | `87,552` B (`85.5 KB`, 6 `.cs`) | **`115,200` B (`112.5 KB`, 7 `.cs`)** | `+27.0 KB` (`0` warnings) |
| Third-party pip dependencies | `0` | **`0`** | `0` |
| Windows Defender (`MpCmdRun -ScanType 3`, RTP ON) | RTP active | **`0` threats** (rc=`0`, sig `1.467.201.0` on `c0affc1`) | Clean |
| MCP `--profile realtime` (6 tools) | N/A | **`7,024` chars (`~1,756` tok)** | New low-latency profile |
| MCP `--profile core` (7 tools) | `7,840` chars (`~1,960` tok) | **`7,887` chars (`~1,972` tok)** | `+0.6%` (`+47` c) |
| MCP `--profile full` (14 tools) | `15,299` chars (`~3,825` tok) | **`15,316` chars (`~3,829` tok)** | `+0.1%` (`+17` c, `< 15,350` c) |
| Idle Working Set / Private RAM* | `71.93` / `106.61 MB` (warm resident) | **`23.70` / `19.11 MB`** (fresh `c0affc1`, pre-diet `30.20 / 20.74 MB`) | `-21.5%` WS vs `7986b28` |
| Peak Working Set / Private RAM (1440p burst)* | `140.46` / `133.94 MB` (warm resident) | **`87.20` / `53.26 MB`** (OS Peak WS **`98.98 MB`**, post-burst `87.18 / 53.23 MB`) | **`-36.6%` WS / `-49.5%` Priv** vs `7986b28` (`137.48 / 105.44 MB`) |
| Unit + static C# audit tests | `183/183` PASS | **`203/203` PASS** | `+20` tests |

*SHA-256 of verified `c0affc1` binary: `8CE15E7E2D985F72355538EBC76312B52280EB3F97CD7C5123C44BDEC9352723` (`115,200` B / `112.5 KB`, `0` compiler warnings, `0` Windows Defender threats). Post-RAM-diet live verification on `c0affc1` (2026-12-28, same Windows 11 RTX host, isolated Session 2 port `18895`, 13x 1440p shots including `diff_bbox=true` + `annotate=true` and 10x fresh + 10x cached UIA): eliminating eager `DibSurface.HashBuf` LOH arrays (64 KB streaming `_scanBuf`), switching `diff_bbox` to a 4x downsampled 3-byte BGR grid (`~0.66 MB` vs `14.75 MB` LOH), disposing `_winSurface` immediately after `PrintWindow` blit, and skipping `>64 KB` read-only entries in `_reqDedup` cut Peak WS from `137.48 MB` to **`87.20 MB`** (`-36.6%`), OS Peak WS from `152.11 MB` to **`98.98 MB`** (`-34.9%`), and Peak Private from `105.44 MB` to **`53.26 MB`** (`-49.5%`), with local TCP p50 cold start `52.64 ms`, `ping` `0.94 ms`, 1440p JPEG `shot` `138.57 ms` (`190.2 KB`), `diff_bbox` `140.59 ms`, `annotate+diff_bbox` `188.46 ms`, UIA fresh `21.04 ms`, and UIA cached `6.41 ms` (`10/10` hits). Note that the `2026-12-27` `v4.0.0` baseline was measured on a warm resident listener (port `18799`), whereas `v5.0.0` (`7986b28` and `c0affc1`) ran on fresh isolated processes (port `18895`).*

### 0.2 Transport Comparison: SSH Linux->Win vs Local Windows (`v4.0.0` vs `v5.0.0`)

| Metric (p50 / p95) | SSH `v4.0.0` | SSH `v5.0.0` (delta) | Local `v4.0.0` | Local `v5.0.0` (delta) | Local vs SSH (`v5`) |
| :--- | ---: | ---: | ---: | ---: | ---: |
| Cold start (`tools/list`, 3x) | `59.25` / `112.40 ms` | **`35.46`** / `41.21 ms` (`-40.2%`) | `50.91` / `123.52 ms` | `54.10` / `125.63 ms` (`+6.3%`) | `0.7x` (Linux fork) |
| `ping` (10x) | `45.05` / `94.96 ms` | **`41.06`** / `100.95 ms` (`-8.9%`) | **`0.83`** / `1.09 ms` | **`0.83`** / `0.93 ms` (`0.0%`) | **`49.5x` faster** |
| `shot` 1440p JPEG (7x, ~192 KB) | `277.22` / `294.71 ms` | `303.92` / `312.92 ms` (`+9.6%`) | `144.54` / `145.62 ms` | **`144.42`** / `145.04 ms` (`-0.1%`) | **`2.1x` faster** |
| `uia` fresh (7x, 40 elems) | `81.63` / `84.67 ms` | **`65.45`** / `101.23 ms` (`-19.8%`) | `20.62` / `22.08 ms` | `20.95` / `22.62 ms` (`+1.6%`) | **`3.1x` faster** |
| `uia` cached `ttl=5s` (10x) | `51.79` / `57.95 ms` | **`46.61`** / `120.87 ms` (`-10.0%`) | `6.00` / `6.71 ms` | `6.33` / `7.22 ms` (`+5.5%`) | **`7.4x` faster** |
| `type` Unicode+Emoji 30c (5x) | `653.48` / `654.87 ms` | **`644.51`** / `654.23 ms` (`-1.4%`) | `606.33` / `610.09 ms` | **`605.37`** / `610.94 ms` (`-0.2%`) | `1.1x` |

![Transport latency, Peak Private RAM, and 7/7 live v5 feature smoke verification](assets/chart-v4-vs-v5-transport.png)

### 0.3 Deterministic Ground-Truth Suite (`5/5` PASS) & Live `v5.0.0` Feature Smoke (`7/7` PASS)

All 5 deterministic ground-truth tasks passed in both `v4.0.0` and `v5.0.0`: `T1` SSH+Local micro-transport (`100%` exact Unicode+Emoji), `T2` WinUI3 Notepad Unicode+hotkey (`3,922 ms` v4 / `4,165 ms` v5), `T3` Calculator UIA `137 * 42 = 5754` (`2,873 ms` / `2,832 ms`), `T4` Chrome form (`10,280 ms` / `12,890 ms`), `T5` MS Paint 12-stroke house (`0.724%` ink, `523x461`, `12,275 ms` / `12,494 ms`).

All 7 new `v5.0.0` live feature checks passed on Windows 11:

| Feature Check | Status | Verified Result |
| :--- | :-: | :--- |
| `human_natural_and_casual_paint` | PASS | `natural` win_exec `2,919 ms` (`3,337 ms` wall), `casual` `3,669 ms` (`4,254 ms` wall), `3,167` ink px (`523x131`) |
| `ensure_en_layout_ru_hotkey` | PASS | RU layout `0x0419` active before & restored after; `Ctrl+A`/`Ctrl+C` exact readback |
| `click_uia_pattern_invoke` | PASS | `5/5` native `CUIAutomation8` `invoke` (`pattern_fallback=false`), Calculator `7 + 5 = 12` |
| `wait_for_stable_frames_2` | PASS | 2 identical consecutive frames: CLI win_exec `264 ms`, MCP `388.7 ms` |
| `shot_diff_bbox` | PASS | Drawn stroke `[1060,903,1500,943]` -> `diff_bbox=[1060,904,444,44]` (`ratio=0.0005`), static `0.0` |
| `shot_redact_passwords` | PASS | `redacted_passwords=1`, `redact_incomplete=false`, win_exec `50 ms` |
| `profile_realtime_mcp` | PASS | `6` tools, `7,024` chars (`~1,756` tok), cold `31.46 ms`, `960x540` JPEG `33.05 KB`, warm `130.84 ms` |

### 0.4 13-Model GUI Agent Arena (`v4.0.0` vs `v5.0.0`, 78 Live Task Runs)

Each model executed 3 live Windows 11 tasks (`T2` WinUI3 Notepad Unicode, `T4` Chrome multi-field form, `T5` MS Paint house) against `v4.0.0` and `v5.0.0` (`28/39` -> **`29/39`**, zero regressions):

| Model | Harness | Score `v4 -> v5` | Wall `v4 -> v5` | Tokens `v4 -> v5` | Avg tok/s (`v5`) | Errs `v4 -> v5` |
| :--- | :--- | :---: | ---: | ---: | ---: | :---: |
| `Gemini Neon (Low)` | antigravity | `3/3 -> 3/3` | `13.0s -> 31.9s` | `459K -> 283K` (**`-38.3%`**) | `165.7` | `0 -> 1` |
| `Gemini Neon (Medium)` | antigravity | `3/3 -> 3/3` | `36.4s -> 48.0s` | `558K -> 503K` (**`-9.8%`**) | `165.7` | `0 -> 1` |
| `Gemini Helium (Low)` | antigravity | `3/3 -> 3/3` | `65.2s -> 45.3s` (**`-30.6%`**) | `352K -> 323K` (**`-8.1%`**) | `101.8` | `1 -> 0` |
| `Gemini Helium (Medium)` | antigravity | `3/3 -> 3/3` | `15.7s -> 57.9s` | `441K -> 416K` (**`-5.9%`**) | `130.1` | `0 -> 0` |
| `gpt-6.1-terra` | codex | `3/3 -> 3/3` | `58.8s -> 64.6s` | `247K -> 259K` (`+4.8%`) | `16.7` | `0 -> 0` |
| `gpt-6.1-sol` | codex | `3/3 -> 3/3` | `82.2s -> 70.8s` (**`-13.8%`**) | `297K -> 261K` (**`-12.0%`**) | `15.2` | `1 -> 2` |
| `gpt-6-luna` | codex | **`2/3 -> 3/3`** | `73.4s -> 92.3s` | `307K -> 664K` (`+116.2%`) | `20.9` | `2 -> 1` |
| `Qwen3.5-4B (Q8_0)` | local-vlm | `2/3 -> 2/3` | `63.2s -> 65.3s` | `51K -> 63K` (`+24.6%`) | `78.0` | `0 -> 0` |
| `Qwen3.5-9B (Q8_0)` | local-vlm | `2/3 -> 2/3` | `125.8s -> 70.6s` (**`-43.9%`**) | `45K -> 37K` (**`-17.0%`**) | `45.5` | `1 -> 2` |
| `Qwen4-35B-A3B (UD-IQ4_NL)` | local-vlm | `2/3 -> 2/3` | `71.6s -> 77.1s` | `38K -> 40K` (`+5.0%`) | `48.0` | `1 -> 1` |
| `Qwen3.5-4B-MTP (UD-Q4_K_XL)` | local-vlm | `1/3 -> 1/3` | `26.1s -> 26.6s` | `35K -> 35K` (`+0.0%`) | `185.1` | `0 -> 0` |
| `Qwen3.8-27B (UD-Q4_K_M)` | local-vlm | `1/3 -> 1/3` | `304.9s -> 279.8s` (**`-8.3%`**) | `39K -> 39K` (`+0.3%`) | `9.1` | `0 -> 0` |
| `MiniCPM-V-4.7-1B-DSpark` | local-vlm | `0/3 -> 0/3` | `14.5s -> 16.7s` | `41K -> 43K` (`+5.4%`) | `239.2` | `9 -> 7` |

![13-Model GUI Agent Arena v4.0.0 vs v5.0.0](assets/chart-v4-vs-v5-arena-13models.png)

Key takeaways:
- **Codex jumped to `9/9 (100.0%)` (up from `8/9`):** `gpt-6-luna` solved `T4_chrome_form` in `v5.0.0` (in `v4.0.0` it submitted `Anton Sarychev||yes` missing the dropdown) thanks to deeper Chrome `RootWebArea` UIA traversal (`depth=14` + wrapper pass-through + DOM-aware AXTree retry).
- **Antigravity stayed `12/12 (100.0%)` while reducing tokens across all 4 models (`-15.8%` aggregate, `1,810,465 -> 1,525,223`):** `Neon Low` dropped `-38.3%`, `Neon Medium` `-9.8%`, `Helium Low` `-8.1%` (wall `-30.6%`, errors `1 -> 0`), and `Helium Medium` `-5.9%`. Wall-time shifts on `Neon Low` and `Helium Medium` reflect cloud API `tok/s` variance (`592 -> 166` and `515 -> 130 tok/s`).
- **Local VLMs cut total wall time by `-11.6%` (`606.2s -> 536.0s`):** `Qwen3.5-9B` ran `-43.9%` faster (`125.8s -> 70.6s`, tokens `-17.0%`) and `Qwen3.8-27B` `-8.3%` faster (`304.9s -> 279.8s`). All 6 local quantized VLMs still scored `0/6` on `T4_chrome_form` within 8 turns, showing multi-control browser forms remain harder for 1B-35B local VLMs than frontier cloud models (`7/7` cloud models passed `T4` in `v5.0.0`).
- **Strata CLI note:** `strata 0.2.44` (`strata launch --plan`) rejected the local custom 2-shard `Qwen4-35B-A3B` `UD-IQ4_NL` GGUF with exit code `5`, so `Qwen4-35B-A3B` ran cleanly via `llama-server.exe` CUDA 12 in both `v4.0.0` and `v5.0.0`.

### 0.5 Head-to-Head: SkyDesk v5.0.0 vs DeskDive v0.5.2 vs Windows-MCP 0.9.1

Recorded on **2026-12-28** on the same Windows 11 Pro machine (`AMD Ryzen 7 8700F`, `32 GB` RAM, `NVIDIA GeForce RTX 5060 Ti 16 GB`, `2560x1440`, `ru-RU` keyboard layout) using the exact same ground-truth verifiers as `0.3` and `0.4`.

- **SkyDesk v5.0.0:** `115,200 B` (`112.5 KB` / `0.11 MB`) compiled C# `.NET 4.x` bridge, `0` third-party pip dependencies, Python stdlib MCP client.
- **DeskDive v0.5.2:** `19.50 MB` standalone native Rust binary (`19.55 MB` folder, `0` external deps), launched as `deskdive.exe mcp --headless --review-policy unattended`.
- **Windows-MCP 0.9.1:** `158.10 MB` Python `3.14.3` venv (`83` packages, `7,488` files including FastMCP `4.2.11`, Pillow, `uiautomation`), launched as `windows-mcp.exe serve --transport stdio --no-control` with `ANONYMIZED_TELEMETRY=false`.

![Head-to-Head Benchmark: SkyDesk v5.0.0 vs DeskDive v0.5.2 vs Windows-MCP 0.9.1](assets/chart-v5-vs-deskdive-windowsmcp.png)

#### Layer 1: Micro-Metrics, Footprint & OpenSSH Session 0 (Local Windows 11, 2560x1440)

To give both competitors their best case, DeskDive and Windows-MCP were benchmarked natively inside Interactive Session 2 over direct stdio pipes (zero TCP bridge, zero SSH latency) against SkyDesk `--local` (with SSH Linux->Win shown in parentheses).

| Metric | SkyDesk v5.0.0 (local / SSH) | DeskDive v0.5.2 (local Rust) | Windows-MCP 0.9.1 (local Py 3.14) |
| :--- | ---: | ---: | ---: |
| Disk footprint | **0.11 MB** (`112.5 KB`, 0 deps) | 19.55 MB (Rust exe, 0 deps) | 158.10 MB (venv, 83 pkgs, 7,488 files) |
| Idle RAM (WS / Private) | 23.70 / 19.11 MB | **16.12 / 5.14 MB** | 142.35 / 115.01 MB (3-proc tree) |
| Peak RAM (WS / OS Peak WS / Private) | **87.20 / 98.98 / 53.26 MB** | 124.12 / 138.31 / 127.87 MB | 210.87 / 238.15 / 663.60 MB |
| MCP cold start (`tools/list`, 3x p50) | 52.64 ms (SSH Linux: **35.46 ms**) | **39.62 ms** (Rust local win) | 1,933.38 ms (36.7x slower) |
| MCP context tax (`tools/list` + `instructions`) | **14 tools / 15,316 ch (~3,829 tok)** (`core`: 7 / ~1,972; `realtime`: 6 / ~1,756) | 6 tools / 29,235 ch (~7,309 tok, **1.91x**) | 21 tools / 31,249 ch (~7,812 tok, **2.04x**) |
| 1440p screenshot (7x p50 / size) | **138.57 ms** / **190.2 KB** JPEG (SSH: 303.92 ms) | 248.17 ms / 235.48 KB JPEG | 354.27 ms / 367.47 KB PNG (1080p*) |
| UIA / snapshot fresh (Calc, 7x p50) | **21.04 ms** (40 elems) | 52.32 ms (4 nodes, 2.5x slower) | 333.30 ms (15.8x slower) |
| UIA / snapshot repeat / cache (10x p50) | **6.41 ms** (`ttl=5s`, 10/10 hits) | 52.51 ms (no cache, 8.2x slower) | 328.12 ms (no cache, 51.2x slower) |
| Unicode+Emoji type (30 chars, 5x p50) | **605.37 ms** (`exact=True`; SSH: 644.51 ms) | 742.06 ms (`exact=True`, needs prior observe) | 733.06 ms (`exact=True`, requires `loc`/`label`) |
| Pure OpenSSH (Session 0) | **PASS** (native Session 2 bridge) | **FAIL** (`exit_code=1`, `os error 5`) | **FAIL** (`screen grab failed` / empty `WinDisc`) |

*\*Windows-MCP 0.9.1 downscales 2560x1440 captures to 1920x1080 PNG (`scale 1.333`). SkyDesk RAM-diet numbers (`23.70 / 19.11 MB` idle, `87.20 / 53.26 MB` peak WS/Private, `98.98 MB` OS Peak WS, `138.57 ms` 1440p shot, `52.64 ms` cold start, `21.04 / 6.41 ms` UIA) and schema counts (`15,316 / 7,887 / 7,024` chars) were verified on final commit `c0affc1` (`115,200 B`); SSH latency, Unicode typing, and Layer 2 Arena ran on `v5.0.0` RC `7986b28`.*

Technical notes:
- DeskDive rejects consecutive `desktop_act` calls without an intervening observation (`nack: Stale observation`) and blocks 3+ identical consecutive actions.
- Windows-MCP `Type` requires an explicit `loc=[x,y]` or `label` argument; over pure OpenSSH Session 0, stdio fails because Session 0 only sees the empty `WinDisc` desktop.

#### Layer 2: Multi-Model GUI Agent Arena (3 Models x 3 Tasks = 9 Runs Each)

Tasks: `T2_notepad` (Unicode + emoji exact readback), `T4_chrome_form` (Incognito Chrome form -> `RESULT_OK: Anton Sarychev|Architect|yes`), `T5_paint_house` (MS Paint house, strict `frame_hash` + `0.4% <= ink_pct <= 25.0%` + `bbox >= 60x60`). Because DeskDive and Windows-MCP fail under OpenSSH Session 0, Layer 2 bridged both via a byte-transparent Interactive Session-2 TCP-to-stdio multiplexer over SSH `-L`. On `Qwen4-35B-A3B`, `llama-server` context was raised to `-c 16384 -ctk q8_0 -ctv q8_0` so DeskDive's `~9.1K` Turn-1 prompt would not auto-fail on `8K` context.

| Model | Tool Server | Score | T2 Notepad | T4 Chrome | T5 Paint | Calls | Errs | Turn-1 PT (local) | Total Tokens | Wall |
| :--- | :--- | :---: | :---: | :---: | :---: | ---: | ---: | ---: | ---: | ---: |
| `Qwen3.5-4B (Q8_0)` | SkyDesk v5.0.0 | **2/3** | PASS | FAIL | PASS (0.849%) | **15** | **0** | **~1,350** | **63,216** | **65.3s** |
| `Qwen3.5-4B (Q8_0)` | DeskDive v0.5.2 | 1/3 | PASS | FAIL | FAIL (0.0%) | 18 | 13 | 9,164-9,222 | 228,024 | 78.7s |
| `Qwen3.5-4B (Q8_0)` | Windows-MCP 0.9.1 | **2/3** | PASS | FAIL | PASS (0.413%) | 18 | **0** | 6,878-6,950 | 179,389 | 72.6s |
| `Qwen4-35B-A3B (UD-IQ4_NL)` | SkyDesk v5.0.0 | **2/3** | PASS | FAIL | PASS (0.809%) | **12** | **1** | **~1,240** | **40,083** | **77.1s** |
| `Qwen4-35B-A3B (UD-IQ4_NL)` | DeskDive v0.5.2 | 1/3 | PASS | FAIL | FAIL (0.136%) | 18 | 6 | 9,066-9,124 | 231,184 | 177.0s |
| `Qwen4-35B-A3B (UD-IQ4_NL)` | Windows-MCP 0.9.1 | **2/3** | PASS | FAIL | PASS (0.986%) | 26 | 2 | 6,780-6,852 | 138,750 | 145.7s |
| `gpt-6.1-terra` (Codex 0.180) | SkyDesk v5.0.0 | **3/3** | PASS | PASS | PASS (1.014%) | **17** | **0** | (full 14 tools) | **259,250** | **64.6s** |
| `gpt-6.1-terra` (Codex 0.180) | DeskDive v0.5.2 | 1/3 | PASS | FAIL | FAIL (0.0%) | 20 | 16 | (full 6 tools) | 573,411 | 94.3s |
| `gpt-6.1-terra` (Codex 0.180) | Windows-MCP 0.9.1 | **3/3** | PASS | PASS | PASS (0.959%) | 22 | **0** | (full 21 tools) | 334,162 | 68.1s |

**Aggregate Layer 2 Totals (3 Models x 3 Tasks = 9 Runs Each):**

| Tool Server | Total Score | Pass Rate | Total Calls | Total Errors | Total Tokens | Total Wall |
| :--- | :---: | ---: | ---: | ---: | ---: | ---: |
| **SkyDesk v5.0.0** | **7/9** | **77.8%** | **44** | **1** | **362,549** | **207.0s** |
| **Windows-MCP 0.9.1** | **7/9** | **77.8%** | 66 (1.50x) | 2 | 652,301 (1.80x) | 286.3s (1.38x) |
| **DeskDive v0.5.2** | 3/9 | 33.3% | 56 (1.27x) | **35** | 1,032,619 (2.85x) | 350.0s (1.69x) |

*Fairness note: On `gpt-6.1-terra` (Codex CLI), all three servers exposed their unmodified full native MCP `tools/list` (14 vs 6 vs 21 tools), and SkyDesk finished fastest (`64.6s`), with fewest calls (`17`), `0` errors, and `22%` fewer tokens than Windows-MCP (`55%` fewer than DeskDive). On local VLMs, SkyDesk used its compact 9-tool core schema (`~1.3K` Turn-1 tokens), while DeskDive (6 tools, no smaller profile) and Windows-MCP (21 default tools) exposed their native tool lists verbatim.*

Honest summary:
- **Where SkyDesk v5.0.0 wins:** Smallest footprint (`0.11 MB` / `112.5 KB`, `0` pip deps), only server passing pure OpenSSH Session 0 natively, lowest Peak RAM under 1440p load (`87.2 / 53.3 MB` vs DeskDive `124.1 / 127.9 MB` and Windows-MCP `210.9 / 663.6 MB`), fastest 1440p capture (`138.6 ms`), fastest UIA (`21.0 ms` fresh / `6.4 ms` cached), flat LLM-friendly schemas (`1` error vs DeskDive's `35` schema/state errors), and lowest Layer 2 tokens (`362.5K` vs `652.3K` / `1,032.6K`) and wall time (`207.0s`).
- **Where competitors beat SkyDesk v5.0.0:** DeskDive v0.5.2 wins local Windows cold start (`39.6 ms` vs `52.6 ms`) and idle RAM (`16.1 / 5.1 MB` vs `23.7 / 19.1 MB`) thanks to native Rust with no `.NET` CLR baseline. Windows-MCP 0.9.1 tied SkyDesk `7/9` overall and finished `T4_chrome_form` faster on `gpt-6.1-terra` (`21.4s` / `8` calls / `116.5K` tok vs `24.8s` / `14` calls / `146.5K` tok) thanks to concise numbered DOM labels (`Snapshot(use_dom=True)` -> `Click(label=...)` / `Type(label=...)`).

---

## 1. Head-to-Head Benchmark: `win-ssh-gui v4.0.0` vs Windows Computer-Use MCP Servers

Reproducible apples-to-apples benchmark on a single Windows 11 desktop machine in the active interactive console session (`win-ssh-gui v4.0.0` measured fresh on **2026-12-25**; competitor baselines preserved from **2026-12-23** on the exact same machine).

### 1.1 Test Hardware & Methodology

- **OS:** Windows 11 Pro `10.0.26300` (Build 26300)
- **CPU / RAM / GPU:** AMD Ryzen 7 8700F (8-Core) / 32 GB RAM / NVIDIA GeForce RTX 5060 Ti 16 GB
- **Display:** Single primary monitor `2560x1440` @ `96 DPI` (`100%` scale, 1:1 physical/logical pixels)
- **Session:** Active interactive Windows console (`Session 7` for `v4.0.0`, `Session 3` for competitor baselines), executed windowlessly via Windows Task Scheduler (`LogonType Interactive`, `pythonw.exe`) so no console window obstructed focus, DXGI/GDI capture, UIA, or `SendInput`
- **Keyboard layout:** `ru-RU` (`HKL 0x0419`), reflecting a real bilingual Windows 11 desktop
- **Target app (Oracle):** Custom `PER_MONITOR_AWARE_V2` C# WinForms window (`WSG H2H Bench Oracle`, `820x560` at `(200,150)`, ~18 Win32/UIA controls) exposing a local TCP verifier (`127.0.0.1:18819`) to confirm exact click counts (`5/5`) and exact character-for-character Unicode text delivery
- **Typing payload (131 chars, 55 Cyrillic + Latin + digits + symbols):**
  `Привет, мир! Тест ввода кириллицы и Latin text 12345: ёжик, съешь ещё этих мягких булок, email@test.com, path C:\tmp\bench_01 [ok]!`
- **Protocol fairness:**
  - All 4 contenders installed fresh from official PyPI / GitHub Releases into isolated directories under `C:\tmp` (deleted after the run).
  - **Cold start:** 3 fresh process spawns (`spawn -> initialize -> notifications/initialized -> tools/list`), reporting median (`p50`).
  - **Context tax:** compact JSON serialization of `tools/list` (`separators=(",",":")`) + `initialize.result.instructions`, tokens estimated as `round(chars / 4)`.
  - **Memory:** Win32 `GetProcessMemoryInfo` (`PROCESS_MEMORY_COUNTERS_EX`: `WorkingSetSize` RSS and `PrivateUsage` commit) summed across the entire spawned process tree. For `win-ssh-gui`, both the native C# bridge alone and the combined C# bridge + Python MCP total are reported.
  - **Live latency:** 5 runs per operation, reporting median (`p50`).
  - **Competitor-specific fairness adjustments:**
    - Slept **12 s** with zero input before `Windows-MCP` so its default `--control-idle-timeout=10.0s` did not distort steady-state clicks (runs 2-5 ran at steady 560-574 ms; run 1 still saw the 10.9 s idle gate, so `p50` reflects true steady speed).
    - Ran `DeskDive` with `--headless` (hides HUD overlay) and issued an untimed `desktop_observe` before each `desktop_act` so its fresh-observation gate succeeded `5/5` (consecutive `desktop_act` calls without re-observing return `nack: Stale observation`).

### 1.2 Contenders Tested

| Contender | Version | Source | GitHub Stars (2026-12-23) | Runtime / Stack |
| --- | --- | --- | ---: | --- |
| **`win-ssh-gui` (`--profile core`)** | `4.0.0` | PyPI `win-ssh-gui==4.0.0` | - | Python 3.12 (0 pip deps) + `85.5 KB` modular 6-file C# `csc.exe` bridge |
| **`win-ssh-gui` (`--profile full`)** | `4.0.0` | PyPI `win-ssh-gui==4.0.0` | - | Python 3.12 (0 pip deps) + `85.5 KB` modular 6-file C# `csc.exe` bridge |
| **`CursorTouch/Windows-MCP`** | `0.9.1` | PyPI `windows-mcp==0.9.1` | 13,176 | Python 3.14 (`>=3.14`), FastMCP, `comtypes`, `dxcam`, Pillow, PostHog |
| **`lymvista/DeskDive`** | `0.4.2` | GitHub Release (`x86_64-pc-windows-msvc.zip`) | 5,784 | Native Rust binary (`deskdive.exe`, vision-only MCP) |
| **`AB498/computer-control-mcp`** | `0.3.18` | PyPI `computer-control-mcp==0.3.18` | 179 | Python 3.12, OpenCV, ONNX Runtime, RapidOCR, PyAutoGUI |

### 1.3 Summary Comparison Table

| Metric | `win-ssh-gui v4.0.0` (`core` / `full`) | `Windows-MCP 0.9.1` | `DeskDive v0.4.2` | `computer-control-mcp 0.3.18` |
| --- | --- | --- | --- | --- |
| **Disk footprint (venv / release dir)** | **0.67 MB** (`0.47 MB` site-pkg) | 159.57 MB (+124.1 MB Py 3.14*) | 14.92 MB | 325.50 MB |
| **Native Windows binary size** | **85.5 KB** (`87,552 B`, 6 C# files) | None (Python + wheels) | 14.87 MB (`15.6 MB`) | None (Python + wheels) |
| **Installed pip packages (3rd-party deps)** | **1 (0 pip deps)** | 83 (82 deps) | **0** (standalone Rust) | 76 (75 deps) |
| **Python version requirement** | `>=3.9` | **`>=3.14`** | None | `>=3.10` |
| **Cold start to `tools/list` (p50, 3x)** | **94.3 ms** (`full`) / **96.2 ms** (`core`)† | 1,635.4 ms (17.4x slower) | **28.7 ms** (Rust) | 1,217.6 ms (12.9x slower) |
| **MCP tools exposed** | **7** (`core`) / 14 (`full`) | 21 | 6 | 16 |
| **MCP context tax (`tools` + `instructions`)** | **7,840 c / ~1,960 tok** (`core`)<br>15,299 c / ~3,825 tok (`full`) | 29,710 c / **~7,428 tok** (3.8x `core`) | 13,257 c / ~3,314 tok | 13,621 c / ~3,405 tok |
| **Idle RAM: RSS / Private (MB)** | Bridge: **24.5 / 19.6**<br>Combined tree: **57.3 / 33.3**‡ | 155.7 / 120.5 | **20.0 / 4.9** (`exe`: 12.5 / 3.6) | 168.1 / 605.1 |
| **Active RAM after 5x shots: RSS / Private (MB)** | Bridge: **76.1 / 45.7**<br>Combined tree: 115.4 / 63.1 | 226.8 / **670.9** | **92.2 / 63.1** (`exe`: 84.6 / 61.9) | 206.7 / 612.2 (OCR peak: 655.7 RSS) |
| **UIA / state snapshot, text-only (p50)** | **29.9 ms** fresh / **1.3 ms** cached (`win_gui_uia`)<br>1.36 ms (`win_gui_status`) | 127.8 ms (`Snapshot`, 4.3x slower) | N/A (vision-only; `session_status` 0.13 ms) | N/A (no UIA; `list_windows` 3.5 ms; RapidOCR **3,213 ms**) |
| **Screenshot 2560x1440 (p50 + payload)** | **37.6 ms** (JPEG, **127 KB**)<br>65.1 ms (`annotate=true` SoM) | 125.7 ms (PNG, 567 KB)<br>273.0 ms (`Snapshot` vision+SoM) | 91.1 ms (JPEG, 444 KB) | 327.0 ms (PNG, 303 KB) |
| **Real click on Oracle button (p50, verified)** | **5.0 ms** (`wait_ms=0`, `5/5`)<br>367.5 ms (default `wait_ms=200`, `5/5`) | 570.0 ms (`5/5`) | 101.9 ms (`client_managed`, `5/5`)<br>135.7 ms (default, `5/5`) | 107.4 ms (`5/5`) |
| **Type 131 chars RU+EN (p50)** | **83.2 ms** (`SendInput`, `wait_ms=0`)<br>166.5 ms (`paste=true`)<br>245.3 ms (default `wait_ms=150`) | 749.6 ms (9.0x slower) | 2,243.8 ms (27.0x slower) | 123.5 ms |
| **Typing accuracy (RU + EN, verified)** | **100.0% (`5/5` exact, `55/55` RU)** | **100.0% (`5/5` exact, `55/55` RU)** | **100.0% (`5/5` exact, `55/55` RU)** | **FAILED: 0/5 exact, `0/55` (0%) RU, 44.0% sim** |
| **External telemetry** | **None (0)** | **PostHog ON by default (opt-out)** | **None (local ledger only)** | **None (0)** |

*\* `Windows-MCP` requires Python `>=3.14`; `uv` downloaded an additional `124.1 MB` CPython 3.14.3 runtime (`283.7 MB` total on a Python 3.12 machine).*
*† One-time cold boot of `win-ssh-gui.exe` itself took `158.3 ms` to open its loopback port (`~253 ms` combined cold start if bridge was not already running).*
*‡ Full process tree includes Windows `conhost.exe` (`7.0 MB` RSS) and `uv` console launcher shims (`9.3 MB` RSS) identically across all Python contenders. Long-running idle `win-ssh-gui.exe` (port 18799) trims to `~14.3 MB` RSS.*

![Head-to-head benchmark: win-ssh-gui 4.0.0 vs Windows-MCP, DeskDive, and computer-control-mcp](../assets/chart-head-to-head.png)

### 1.4 Detailed Findings & Honest Trade-offs

- **Footprint & install friction:**
  - **`win-ssh-gui v4.0.0`** installs in **< 1 second** (`1` package, `0` third-party pip dependencies, `0.67 MB` venv / `0.47 MB` site-packages) and compiles an **`85.5 KB`** native C# bridge from 6 modular `windows/*.cs` files via the `csc.exe` already present on every Windows 10/11 system. Works on any Python `>=3.9`.
  - **`DeskDive v0.4.2`** is a single self-contained **`14.87 MB`** Rust executable (`0` Python deps): clean install, ~178x larger binary than `win-ssh-gui.exe`, no UIA tree or SSH remote transport.
  - **`Windows-MCP 0.9.1`** pulls **83 packages** (`159.6 MB` venv) and requires **Python `>=3.14`**, forcing a `124.1 MB` standalone runtime download on typical Python 3.11/3.12 machines (`283.7 MB` total).
  - **`computer-control-mcp 0.3.18`** pulls **76 packages** (`325.5 MB` venv) including OpenCV, ONNX Runtime, RapidOCR models, NumPy, and SymPy, and had to build 6 sdists from source (`pyautogui`, `pygetwindow`, `pyscreeze`, etc.), taking **~9 minutes** to install.
- **Cold start & MCP context tax:**
  - **Fastest cold start:** **`DeskDive v0.4.2` (`28.7 ms`)** wins outright as a compiled native Rust binary.
  - **`win-ssh-gui v4.0.0`** is the fastest Python MCP server by a wide margin (**`94.3 ms`** `full`, **`96.2 ms`** `core`) because it imports only Python stdlib (`win_ssh_gui/mcp/` modular package + `concurrent.futures`): **12.9x faster** than `computer-control-mcp` (`1,217.6 ms`, loading RapidOCR ONNX models at boot) and **17.4x faster** than `Windows-MCP` (`1,635.4 ms`, importing FastMCP + Pydantic + COM + DXCam).
  - **Lowest MCP context tax:** **`win-ssh-gui --profile core`** (`7` tools, `7,840 chars`, **~1,960 tokens**) beats every competitor, including `DeskDive` (6 tools with a deeply nested `desktop_act` schema = `13,257 chars` / ~3,314 tokens) and cuts context overhead by **73.6%** compared to `Windows-MCP` (`21` tools, `29,710 chars`, ~7,428 tokens).
- **Memory footprint (RSS & Private Commit):**
  - **Lowest idle RAM:** **`DeskDive v0.4.2`** (`12.5 MB` RSS / `3.6 MB` Private for `deskdive.exe`; `20.0 / 4.9 MB` tree with `conhost.exe`).
  - **`win-ssh-gui v4.0.0`** starts at `24.5 MB` RSS / `19.6 MB` Private for `win-ssh-gui.exe` (`57.3 / 33.3 MB` full combined tree with Python MCP + shims + `conhost.exe`). After 5x UIA + 5x `2560x1440` screenshots, the native bridge commits **`45.7 MB` Private** (`76.1 MB` RSS), while the combined tree (`63.1 MB` Private / `115.4 MB` RSS) matches `DeskDive` (`63.1 MB` Private tree / `61.9 MB` exe).
  - **`Windows-MCP 0.9.1`** uses `155.7 MB` RSS / `120.5 MB` Private at idle and jumps to **`226.8 MB` RSS / `670.9 MB` Private commit** (`259.4 MB` OS peak RSS) after 5 snapshots + 5 screenshots: **10.6x** the Private Bytes commit of `win-ssh-gui` combined.
  - **`computer-control-mcp 0.3.18`** commits **`605.1 MB` Private Bytes at idle** (ONNX/RapidOCR runtime loaded on startup) and peaks at **`655.7 MB` RSS** during RapidOCR runs.
- **Live latency & accuracy on Windows 11 (`2560x1440`):**
  - **UIA Snapshot:** `win-ssh-gui` (`win_gui_uia`: **29.9 ms** fresh, `2,702` chars compact JSON; **1.26 ms** cached with `cache_ttl_ms=5000` validated via fast `ping`) is **4.3x faster** fresh (and **101x faster** on cache hit) than `Windows-MCP` (`Snapshot(use_vision=false)`: **127.8 ms**, `5,115` chars). Neither `DeskDive` (vision-only) nor `computer-control-mcp` (window list + 3.2 s RapidOCR) exposes a UIA accessibility tree.
  - **Screenshot (`2560x1440`):** `win-ssh-gui` (`win_gui_shot`: **37.6 ms**, `126.5 KB` JPEG) is **2.4x faster** than `DeskDive` (`91.1 ms`, `444 KB` JPEG), **3.3x faster** than `Windows-MCP` (`125.7 ms`, `567 KB` PNG), and **8.7x faster** than `computer-control-mcp` (`327.0 ms`, `303 KB` PNG). For annotated Set-of-Marks (UIA + labeled screenshot), `win-ssh-gui` (`annotate=true`: **65.1 ms**) is **4.2x faster** than `Windows-MCP` (`Snapshot(use_vision=true, use_annotation=true)`: **273.0 ms**).
  - **Click:** All 4 contenders landed `5/5` verified clicks on the WinForms Oracle button. With `wait_ms=0`, `win-ssh-gui` executes in **5.0 ms** (~20x faster than `DeskDive` `101.9 ms`, ~21x faster than `computer-control-mcp` `107.4 ms`, and ~114x faster than `Windows-MCP` `570.0 ms`). Note that `win-ssh-gui`'s default `win_gui_click` intentionally includes a `wait_ms=200` UI-settle delay (`367.5 ms` total, still faster than `Windows-MCP`'s `570.0 ms`, though slower than `DeskDive`'s `135.7 ms` default). Also note `DeskDive` enforces fresh-observation gating: calling `desktop_act` twice without an intervening `desktop_observe` returns `nack: Stale observation`.
  - **Typing 131 chars (Cyrillic + Latin + symbols):** `win-ssh-gui` completed in **83.2 ms** (`SendInput` Unicode, `wait_ms=0`) with **100.0% accuracy (`5/5`, `55/55` Cyrillic)** (`245.3 ms` default `wait_ms=150`; `166.5 ms` `paste=true`). `Windows-MCP` achieved 100.0% accuracy in **749.6 ms** (9.0x slower). `DeskDive` achieved 100.0% accuracy in **2,243.8 ms** (27.0x slower, ~17 ms/char pacing). `computer-control-mcp` finished in `123.5 ms` but **FAILED (`0/5` exact, `0/55` Cyrillic = `0.0%`)**: only `37/131` chars reached the TextBox because `pyautogui.write()` drops non-ASCII Unicode and mis-types Latin on a `ru-RU` (`0x0419`) keyboard layout.
- **Telemetry & privacy audit:**
  - **`win-ssh-gui v4.0.0`:** Zero telemetry, zero third-party pip dependencies, zero outbound network connections.
  - **`CursorTouch/Windows-MCP 0.9.1`:** Ships **`posthog==8.20.1`** and **`opentelemetry-api==1.46.2`** in its dependency tree with telemetry **enabled by default** (`ANONYMIZED_TELEMETRY` defaults to `"true"`, targeting `https://us.i.posthog.com` and persisting a tracking UUID in `%USERPROFILE%\.windows-mcp\.windows-mcp-user-id` on first run).
  - **`lymvista/DeskDive v0.4.2`:** No external telemetry SDKs (internal `telemetry` strings refer solely to local session usage/ledger files).
  - **`AB498/computer-control-mcp 0.3.18`:** No telemetry SDKs or analytics endpoints in package code.

### 1.5 Where Each Tool Wins (Honest Summary)

- **`win-ssh-gui v4.0.0` wins:** Smallest footprint (`85.5 KB` 6-file modular C# `.exe`, `0` third-party pip deps, `0.67 MB` venv), lowest MCP context tax (`--profile core`: ~1,960 tokens), fastest UIA snapshot (`29.9 ms` fresh / `1.3 ms` cached + structural `diff_only`), fastest screenshot (`37.6 ms`, `127 KB` JPEG) & Set-of-Marks (`65.1 ms`), fastest raw click (`5.0 ms`) and fastest 100%-accurate Unicode typing (`83.2 ms`), zero telemetry, plus parallel multi-target SSH/local control, `PrintWindow` background capture, and physical kill-switch.
- **`DeskDive v0.4.2` wins:** Fastest cold start (`28.7 ms`), lowest idle RAM (`12.5 MB` exe / `20.0 MB` tree), cross-platform (Linux/macOS/Windows) native Rust binary with built-in HUD & local confirmation overlay (trade-off: vision-only without UIA tree, 27x slower typing, strict re-observe gating).
- **`Windows-MCP 0.9.1` wins:** Broadest out-of-the-box system toolset (21 tools including PowerShell, FileSystem, Registry, Process, Scrape) and accurate Unicode typing (trade-off: Python `>=3.14`, 83 packages / 160-284 MB disk, 7,428-token context tax, 671 MB active private memory commit, 3-17x slower GUI ops, PostHog telemetry on by default).
- **`computer-control-mcp 0.3.18`:** Ships built-in local RapidOCR (`take_screenshot_with_ocr`), at the cost of a 325 MB install, 605 MB idle private commit, 3.2 s OCR latency, and broken Unicode/non-US typing via PyAutoGUI (`0%` Cyrillic).

---

## 2. Live Multi-App & State-Oracle Benchmark (`--local` vs Persistent SSH vs One-Shot CLI)

Recorded against compiled `win-ssh-gui.exe` (6 modular `windows/*.cs` files compiled via `csc.exe /warn:4 /warnaserror /optimize`, `0` warnings, **zero WPF refs**, **`87,552` B / `85.5 KB`** in `v4.0.0`) using real persistent MCP stdio JSON-RPC (`win_ssh_gui/mcp/` via shim `mcp/win_ssh_gui_mcp.py`), an independent WinForms state-oracle (`WinSshGui-E2E-Oracle`), an intentionally hung Win32 window (`WinSshGui-E2E-HungWindow`), and real **Windows 11 Calculator (WinUI 3/UWP)**: **63 / 63 local E2E checks PASS + 4 / 4 SSH PASS + 183 / 183 unit tests PASS**.

### Context & Binary Diet (`v2.6.0` -> `v4.0.0`)

| Metric | `v2.6.0` | `v4.0.0` | Improvement |
| :--- | :---: | :---: | :---: |
| Compiled `win-ssh-gui.exe` (`/warn:4 /warnaserror`) | `101,888 B` (`99.5 KB`) | **`87,552 B` (`85.5 KB`)** | **`-14.1%`** (`-14,336 B`, 0 WPF refs, 6 modular `.cs` files) |
| MCP `tools/list` + `instructions` (`--profile full`, 14 tools) | `39,357` chars (~9.8K tok) | **`15,299` chars (~3.8K tok)** | **`-61.1%`** (**2.57x lighter**, incl. UIA cache/diff) |
| MCP `tools/list` + `instructions` (`--profile core`, 7 tools) | - | **`7,840` chars (~1.96K tok)** | **`-80.1%`** (**5.02x lighter**) |

### Transport & Primitive Latencies

| Operation | `--local` MCP Keep-Alive | Live SSH MCP Keep-Alive | Live SSH CLI One-Shot (`ControlMaster`) | Notes |
| :--- | :---: | :---: | :---: | :--- |
| `ping` (p50 / min) | **`0.59 ms` / `0.53 ms`** | **`61.7 ms`** (min `61.6 ms`) | `492.0 ms` / `507.3 ms` | **8.0x faster** (SSH), **834x** (`--local`), `win_exec_ms = 0` |
| `status` (p50 / min) | **`1.11 ms` / `0.92 ms`** | **`64.2 ms` / `64.1 ms`** | - | Single-pass `EnumWindows` + `GetGUIThreadInfo` caret |
| `shot --active-window` (p50) | **`10.6 ms`** (`36.7 KB` Oracle, `exec_ms=8`) | **`167.1 ms`** (`147.7 KB` Chrome) | `570.6 ms` | **3.4x faster** (SSH), 32bpp DIB |
| `shot` full `1280` JPEG | **`78.0 ms`** (`164.2 KB`, `exec_ms=74`) | - | - | 32bpp `CreateDIBSection` + `StretchBlt(HALFTONE)` |
| `shot --region` `400x300` PNG | **`7.5 ms`** | - | - | Exact physical region |
| `shot --window` (`PrintWindow`) | **`17.0 ms`** (`27.4 KB`, `exec_ms=15`) | - | - | Occluded Oracle behind Calculator, 0 focus steal |
| `shot --if-changed-from` skip | **`10.1 ms`** (`unchanged=true`, 0 B image) | - | - | Full-frame BGR hash (1-char edit detected reliably) |
| `uia` (`com_uia8`, Win11 Calculator) | **`23.6 ms`** (`40` controls, `exec_ms=22`) | - | - | Pure native COM `CUIAutomation8` (`TransactionTimeout=500ms`) |
| `shot --annotate` (Win11 Calculator) | **`29.8 ms`** (`40` badges, `58.8 KB` JPEG) | - | - | Set-of-Marks + live `7 + 5 = 12` click verification |
| `uia` (`com_uia8`, Oracle) | **`63.5 ms`** p50 (`IsPassword` redacted) | - | - | Zero password leak |
| `type` 200-char Cyrillic+Latin | **`517.9 ms`** (`200/200` exact, incl. 120 ms wait) | - | - | Batched `SendInput` (5 ms chunk pacing) + `uia_index` |
| `clipboard` Unicode round-trip | **`2.6 ms`** (`set` + `get`) | - | - | Persistent `StaWorker` + verified readback + privacy check |
| `wait_for` (`window_title`) | **`4.9 ms`** | - | - | Event-driven `SetWinEventHook` |
| `batch` 3-step + `want_shot` | **`405.3 ms`** (`38.8 KB` JPEG) | - | - | Single round-trip + physical user kill-switch |

### Reliability & Guardrail Verification (Live Windows 11)

| Check | Result | Latency | Observed Behavior |
| :--- | :-: | :---: | :--- |
| Physical User Kill-Switch (`batch`) | PASS | `576.5 ms` | Session-1 cursor shift `+120 px` during sleep aborted Step 2 (`user_interrupted`, `failed_step_index: 2`, clicks `+1` not `+2`) |
| Physical User Kill-Switch (`drag`) | PASS | `276.1 ms` | Session-1 cursor shift `+140 px` mid-drag aborted (`user_interrupted`) AND released mouse (`left_mouse_down: false`) |
| MCP Context Diet & `--profile core` | PASS | `87.5 ms` | Full `15,299` chars (`<=16,500`), `--profile core` 7 tools `7,840` chars + live `win_gui_status` PASS |
| `req_id` deduplication replay (`click`) | PASS | `102.6 ms` | Second replay returned `deduplicated: true`; Oracle clicks incremented `+1` (not `+2`) |
| Global `expect_process`/`pid`/`hwnd` | PASS | `261.6 ms` | Mismatch rejected (`wrong_target`) across `type`, `key`, `scroll`, `drag`, and `batch`; matching guarded batch succeeded |
| `focus(state="close")` multi-match | PASS | `1.7 ms` | Refused with `ambiguous_match` + `candidates` (`matched_count: 2`) |
| Hung Win32 window (`IsHungAppWindow`) | PASS | **`2.8 ms`** | `uia`, `focus`, `shot --window` all returned `target_hung`, **`0` leaked threads** |
| Pre-5s UI freeze (`1.8s` sleep) | PASS | `505.1 ms` | `CUIAutomation8` `TransactionTimeout=500ms` aborted cleanly and recovered |
| Real Windows 11 Calculator (WinUI 3/UWP) | PASS | `23.6 ms` UIA / `29.8 ms` SoM | 40 controls & 40 Set-of-Marks badges; computed `7 + 5 = 12` via `uia_index` clicks |
| Plaintext v1 rejection by default | PASS | `125.0 ms` | Valid plaintext token rejected (`unauthorized`); wrong CLI token -> `untrusted_listener` |

### Resource & Handle Leak Stability (`50-op` Stress Burst)

Measured inside interactive Session 1 via Win32 `GetGuiResources`, `GetProcessHandleCount`, and `K32GetProcessMemoryInfo` across all 63 checks + a dedicated 50-operation steady-state stress burst (`10x` `shot+annotate`, `shot --window` `PrintWindow`, `uia`, `clipboard`, `status`):

| Snapshot | Working Set RAM | Private Bytes | Process Handles | GDI Objects | USER Objects | Threads |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| Cold start (`before_all`) | `32.1 MB` | `23.9 MB` | `331` | `3` | `8` | `15` |
| Post-warmup (`_capSurface` allocated) | `77.7 MB` | `43.4 MB` | `431` | `5` | `13` | `19` |
| Pre-burst (both DIB surfaces allocated) | `77.7 MB` | `52.4 MB` | `463` | `7` | `15` | `21` |
| Post-50-op burst (`after_all`) | `77.9 MB` | `52.5 MB` | `463` | `7` | `15` | `21` |
| **Steady-state 50-op burst delta** | **`+0.2 MB`** | **`+0.1 MB`** | **`+0`** | **`+0`** | **`+0`** | **`+0`** |

*(The `+2` GDI shift from cold start to post-warmup is the one-time cached `_capSurface` DIB/MemDC pair; the `+2` from post-warmup to pre-burst is the one-time cached `_winSurface` DIB/MemDC pair created on the first `PrintWindow` call. Both are disposed cleanly on shutdown.)*

Fresh idle listener RAM on live Windows 11: **`24.5 MB`** RSS / **`19.6 MB`** Private (long-running resident idle trims to `~14.3 MB` RSS; active after 5x 1440p screenshots `76.1 MB` RSS / `45.7 MB` Private; `57.3 MB` RSS combined tree with Python MCP).

---

## 3. Architecture Evolution (Gen 1 -> v5.2.1)

| Generation | Transport / Execution | `ping` (p50) | `status` (p50) | Active Shot | Binary / RAM |
| :--- | :--- | :---: | :---: | :---: | :---: |
| **Gen 1 (Ad-hoc)** | Temp `.ps1` + `schtasks /Create` + `Add-Type` + `scp` PNG | ~11-12 s | ~12 s | ~12 s (~720 KB) | 0 MB |
| **Gen 2 (On-demand PS1)** | Pre-registered `schtasks /Run` + PowerShell | 4.1 s | 4.5 s | ~5.5 s (~720 KB) | 0 MB |
| **Gen 3 (C# `.exe`, cold SSH)** | 27 KB C# `csc.exe` + `ssh -W` | 1.89 s | 2.1 s | 3.11 s (~180 KB) | 27 KB / ~8-21 MB |
| **Gen 4 (`v1.0.0`, ControlMaster)** | 27 KB C# `.exe` + `ssh -W` + `ControlMaster` + `batch` | 529 ms | ~600 ms | 1.05 s (JPEG) | 27 KB / ~8-24 MB |
| **Gen 5 (`v2.5.0`, Persistent SSH)** | 97.0 KB C# `.exe` + Persistent `ssh -W` + v2-only HMAC | **61.7 ms** | **64.2 ms** | **167 ms (JPEG)** | 97.0 KB / ~24 MB active |
| **Gen 6 (`v4.0.0`, `--local` TCP & Parallel MCP)** | 85.5 KB 6-file C# `.exe` (0 WPF) + `win_ssh_gui/mcp/` + Parallel Multi-Target + UIA Cache/Diff + Kill-Switch | **0.59 ms** | **1.11 ms** | **9.8 ms (JPEG)** | 85.5 KB / ~24 MB bridge RSS |
| **Gen 7 (`v5.0.0`, Realtime + Patterns + Biomech)** | 112.5 KB 7-file C# `.exe` + `--profile realtime` (`1.76K` tok) + UIA Patterns + `ensure_en_layout` + 4x BGR `diff_bbox` + `redact_passwords` + Opt-In Biomechanical Input + Zero-LOH Hash/Dedup Diet | **0.83 ms** (local) / **41.1 ms** (SSH) | **1.11 ms** | **138.6 ms** (1440p) / **130.8 ms** (realtime 960p) | 112.5 KB / `23.7 MB` fresh WS, `19.1 MB` fresh Private |
| **Gen 8 (`v5.1.0`, Fluent 2 Tray GUI + macOS/Linux Hardening)** | 180.0 KB (`184,320` B) 8-file C# `.exe` (`TrayUi.cs`) + Windows 11 Acrylic/Mica Tray Panel (`Overview` + `Connect` + `?` GDI+ Motion Preview) + `Control \| Watch only \| Stop` + `WDA_EXCLUDEFROMCAPTURE` + macOS `ControlPath` & Symlink Hardening | `0 ms` warm `win_exec_ms` (`<1 ms` local TCP) | `1.11 ms` | `138.6 ms` (1440p) | 180.0 KB / `25.13 MB` idle Private (`31.6 MB` panel open), `0` Defender threats, `212/212` tests |
| **Gen 9 (`v5.2.0`, Frontier/Local-SGR + `win_gui_launch` + Resilient SSH)** | 218.0 KB (`223,232` B) 8-file C# `.exe` + `--profile frontier` (`~1,006` tok) + `--profile local-sgr` (`0/3 -> 2/3` `T4_chrome_form`, compact `e1..eN` lines `-66%`) + `win_gui_launch` (`CreateProcessW`) + SSH `ControlMaster` Auto-Recovery + MCP `notifications/cancelled` + Settings Overlay & `Ctrl+Alt+Backspace` | `0–5 ms` warm `win_exec_ms` (`<1 ms` local TCP) | `1.11 ms` | `41 ms` (1280x720) / `138.6 ms` (1440p) | 218.0 KB / `37.3–38.6 MB` panel-open Private, `0.06–0.17%` idle CPU, `0` Defender threats, `223/223` tests |
| **Gen 10 (`v5.2.1`, 2-Profile Simplification + P0/P1 Hardening)** | **221.5 KB (`226,816` B) 8-file C# `.exe` + 2 clean profiles (`default` 7t / `~1,249` tok, `full` 14t / `~4,228` tok, `--fast`, 4 silent aliases) + Codex `0.180.0` `-32601` fix + opt-in `--allow-launch` (UNC & 13-LOLBin blocked) + `SelfPid` guard + 15 s `_mutatingInFlightOps` takeover latch + universal `non_editable_element`** | **`0–5 ms`** warm `win_exec_ms` (`<1 ms` local TCP) | **`1.11 ms`** | **`41 ms`** (1280x720) / **`138.6 ms`** (1440p) | **221.5 KB / `0` Defender threats, `227/227` tests, `check_consistency.py` 0 warnings** |

---

## 4. Historical 10-Target Real-World Benchmark (v1.0.0 Baseline, 2026-12-20)

Each web target ran a **6-step `batch`** over reverse-SSH: `Ctrl+L -> type URL -> Enter -> wait -> scroll -700 -> UIA dump -> 1920x1200 JPEG shot`.

| # | Target | Type | Result | Wall Time | Win `exec_ms` | Shot Size | UIA Nodes | Notes |
| :-: | :--- | :--- | :-: | :---: | :---: | :---: | :-: | :--- |
| 1 | **X (Twitter)** | Web SPA | PASS | 18.40 s* | 5,569 ms | 81.5 KB | 4 | *Includes initial cold SSH handshake |
| 2 | **Internet Archive** | Web | PASS | 6.25 s | 4,755 ms | 95.7 KB | 4 | Full catalog loaded & scrolled |
| 3 | **GitHub Trending** | Web | PASS | 5.52 s | 4,489 ms | 209.1 KB | 4 | Clean repo cards captured |
| 4 | **Hacker News** | Web | PASS | 4.88 s | 3,604 ms | 235.8 KB | 4 | Fastest web target |
| 5 | **Wikipedia** | Web | PASS | 6.20 s | 4,367 ms | 367.6 KB | 4 | Dense text article |
| 6 | **Reddit (`old.reddit`)** | Web | PASS | 5.74 s | 4,706 ms | 112.7 KB | 4 | Feed loaded & scrolled |
| 7 | **Stack Overflow** | Web | PASS* | 5.20 s | 4,610 ms | 80.2 KB | 4 | *Cloudflare challenge detected (not bypassed) |
| 8 | **Hugging Face Models** | Web SPA | PASS | 6.92 s | 4,862 ms | 288.5 KB | 4 | Heavy SPA model hub |
| 9 | **Windows Calculator** | Native UWP | PASS | 2.34 s | 754 ms | 175.5 KB | **40** | Full UIA button tree extracted |
| 10 | **Windows Notepad** | Native WinUI | FAIL* | 0.30 s | 28 ms | - | 0 | *WinUI cold-start took >1s before `focus` fired (solved by v2.0 `wait_for`) |

---

## Local VLM Computer Use Benchmark (RTX 5060 Ti 16 GB, 8K Context)

Live end-to-end agent loop (4-task WinForms profile-diet baseline, `--local`, WinForms state-oracle verification, `temperature=0`, max 6 turns per task) running locally on **NVIDIA GeForce RTX 5060 Ti 16 GB** via `llama-server.exe 2.84.0` (CUDA 12, `-c 8192`, zero cloud APIs, zero telemetry):

| Model (GGUF + mmproj) | MCP Profile | Tasks Passed (Oracle) | Turn-1 Prompt Tokens | 8K Context Overflows | Avg Turns | Gen Speed | Peak VRAM |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **`Qwen3.5-4B-Q8_0`** (4B, thinking) | **`--profile core` (7 tools)** | **3 / 4 (75%)** | **2,314** | **0** | 3.50 | **76.6 tok/s** | **7.1 GiB** |
| `Qwen3.5-4B-Q8_0` (4B, thinking) | `--profile full` (14 tools) | 2 / 4 (50%) | 3,977 (+72%) | 2 (HTTP 400) | 3.50 | 75.8 tok/s | 7.1 GiB |
| **`Qwen3VL-8B-Instruct-Q8_0`** (8B) | **`--profile core` (7 tools)** | **2 / 4 (50%)** | **2,193** | **0** | 4.50 | **45.1 tok/s** | **11.4 GiB** |
| `Qwen3VL-8B-Instruct-Q8_0` (8B) | `--profile full` (14 tools) | 1 / 4 (25%) | 3,856 (+76%) | 1 (HTTP 400) | 4.75 | 44.0 tok/s | 11.4 GiB |

![Local VLM Computer Use benchmark on RTX 5060 Ti 16 GB: win-ssh-gui 3.4.0 profile diet and 8-app real-apps canary](../assets/chart-local-vlm.png)

Key takeaways:
- **`--profile core` beat `--profile full` on both models**, cutting Turn-1 prompt tokens by **~42%** (`-1,663` tokens) and eliminating 8K context overflows (`0/8` vs `3/8`).
- **Set-of-Marks (`T4`: `shot --annotate` -> `uia_index` click):** **4 / 4 (100%)** across all runs in exactly 3 turns (`3.56-7.99 s` wall clock, of which MCP tool calls took `< 2.3 s` total across all 4 tasks).
- **Single-batch Cyrillic + click (`T3`):** **2 / 2 (100%)** in `--profile core` on both models.
- **4B thinking beat 8B non-thinking** on accuracy (`75%` vs `50%`), throughput (`1.7x` faster), and VRAM (`-4.3 GiB`).

### Real-Apps Canary Before vs After (`v3.3.1` -> `v3.4.0`, 8 Native Windows 11 Apps)

Live end-to-end stress test conducted on **2026-12-24** on the same RTX 5060 Ti 16 GB desktop (`--local --profile core`, `7` tools, `max_turns=8`, `per_task_timeout=45s`, `temperature=0`, `-c 8192`, `llama-server.exe 2.89.0`, `only_n_most_recent_images=1`) across `8` real Windows 11 apps (`WinUI3 Notepad`, `Calculator`, `File Explorer`, `Chrome Incognito`, `Command Prompt`, `Modal Save Dialog`, `Microsoft Paint`, `Multi-App Focus Notepad -> Calculator`):

| Model (GGUF + mmproj) | Version | Oracle PASS | Clean PASS (No 8K OVF) | 8K Overflows (`HTTP 400`) | Max Peak Prompt | Paint (`T7`) | Explorer (`T3`) / Save (`T6`) OVF |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **`qwen3.5-4b`** (`4B Q8_0`) | `v3.3.1` | 5 / 8 (62.5%) | 3 / 8 | 4 *(2 post-solve)* | 8,062 | FAIL (OVF T3) | 1 OVF (`>11K` Explorer) |
| **`qwen3.5-4b`** (`4B Q8_0`) | **`v3.4.0`** | **5 / 8 (62.5%)** | **4 / 8 (+1)** | **2 (-50%)** *(1 post-solve)* | **6,941 (-1,121)** | FAIL (OVF T5)* | **0 OVFs** (Explorer Clean PASS) |
| **`gemma-4-12b-it`** (`12B Q4_K_S`) | `v3.3.1` | 4 / 8 (50.0%) | 4 / 8 | 2 *(+1 ceiling trunc)* | 8,064 | FAIL (`8,192` trunc) | 2 OVFs (`8.3K` / `11.0K`) |
| **`gemma-4-12b-it`** (`12B Q4_K_S`) | **`v3.4.0`** | **4 / 8 (50.0%)** | **4 / 8** | **0 (-100%)** | **7,852 (-212)** | **PASS (`17.9s`, `3,951` pk)** | **0 OVFs** |

*\* On `v3.4.0` Paint (`T7`), `qwen3.5-4b` survived Shot 1 (`+2,871` tokens vs `>+5,622` OVF in `v3.3.1`) and attempted `win_gui_batch(drag)` before corrupting its tool-call JSON tail and taking a second annotated shot.*

Key `v3.4.0` verification highlights:
- **66.7% fewer 8K context overflows (`6 -> 2` across 16 live runs):** `gemma-4-12b-it` dropped to **`0` 8K overflows** across all 8 apps, and `qwen3.5-4b` cut overflows in half (`4 -> 2`) while raising Clean PASS from `3/8` to `4/8`.
- **Compact SoM JSON diet (`-35%` to `-55%` tokens per annotated shot):** Calculator shot delta fell `-35.4%` (`qwen3.5-4b`: `+3,733 -> +2,410`) and `-38.5%` / `-43.4%` (`gemma-4-12b-it`), File Explorer fell `-55.3%` (`+4,721 -> +2,109`), Common Save Dialog fell `-55.5%` (`11,015` OVF -> `+2,117` / `7,075`), and Paint fell `-48.9%` (`8,865` OVF -> `+2,871`).
- **First-ever Microsoft Paint (`T7`) PASS:** `gemma-4-12b-it` completed a verified canvas drag stroke in 4 turns (`174` delta pixels, `used_batch_drag=true`, `peak_pt=3,951` vs `8,049` truncation in `v3.3.1`), enabled by compact SoM JSON and `--profile core` `win_gui_batch` drag docs.
- **Chromium lazy AXTree warm-up (`T4` Chrome Incognito):** `qwen3.5-4b` received DOM buttons (`Enable Mode`, `index=5`) on the very first annotated shot (vs 0 DOM controls on Shot 1 across all models in `v3.3.1`), cutting T4 wall time by `35.1%` (`23.80s -> 15.44s`). On a colder Chrome launch (`gemma-4-12b-it` T4), Shot 1 still caught frame-only controls before Shot 2 returned full DOM, leaving a clean follow-up to extend the retry window beyond `150 ms`.
