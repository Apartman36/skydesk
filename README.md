<!-- mcp-name: io.github.Apartman36/skydesk -->

<p align="center">
  <img src="https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/skydesk-banner.png" alt="SkyDesk: Open-source Windows alternative to OpenAI Skydive for any LLM" width="100%">
</p>

<p align="center">
  <a href="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml"><img src="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://pypi.org/project/skydesk/"><img src="https://img.shields.io/pypi/v/skydesk?color=0EA5E9&v=5" alt="PyPI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-0F172A.svg" alt="License: MIT"></a>
</p>

**SkyDesk** is an open-source `180.0 KB` native Windows desktop automation bridge with MCP, CLI, and a Windows 11 Fluent 2 Acrylic Tray GUI, built as a model-agnostic alternative to OpenAI Skydive for any cloud or local LLM/VLM.
Zero third-party pip dependencies, compiled locally from 8 C# source files with built-in Windows `csc.exe`, running locally over loopback TCP, over OpenSSH bypassing Session 0 isolation from macOS or Linux control clients, or across parallel multi-host SSH fleets with opt-in human-like input.

<p align="center">
  <img src="https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/skydesk-v51-demo.gif" alt="SkyDesk v5.1.0 Fluent 2 Glass Tray GUI live demo: Dark/Light theme, Watch-Only safety, Connect setup, and Motion preview" width="88%">
</p>

## Quick Start

Install the Python package (Python 3.9+, zero third-party pip dependencies) or run the MCP server directly with `uvx`:

```powershell
pip install skydesk
uvx --from skydesk skydesk-mcp --local --auto-init
```

Register with Claude Code or Codex on Windows without SSH (`--auto-init` builds and starts the `180.0 KB` C# listener with the Fluent 2 Tray GUI on first call; pass `--no-tray` for headless mode):

```powershell
claude mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
```

JSON config for Cursor, Antigravity (`~/.gemini/config/mcp_config.json` / `%USERPROFILE%\.gemini\config\mcp_config.json`), or any stdio MCP client:

```json
{
  "mcpServers": {
    "skydesk": {
      "command": "uvx",
      "args": ["--from", "skydesk", "skydesk-mcp", "--local", "--auto-init", "--profile", "core"]
    }
  }
}
```

*Backward compatibility: SkyDesk was previously published as `win-ssh-gui`. Existing commands (`pip install win-ssh-gui`, `win-ssh-gui`, `win-ssh-gui-mcp`), `WIN_SSH_GUI_*` environment variables as fallback for `SKYDESK_*`, `~/.config/win-ssh-gui/config.json`, and `win_gui_*` MCP tool names remain 100% supported as aliases.*

## Key Features

- **Native Fluent 2 Acrylic Tray GUI (`--tray` / `--no-tray`):** Default on in `--local` and off in SSH; `180.0 KB` total binary (still 111x smaller than DeskDive) with Dark/Light Acrylic glass, `Overview` + `Connect` tabs, unified `Control | Watch only | Stop` safety switcher, live latency sparkline, 1-click MCP config, interactive GDI+ motion preview (`?`), and `WDA_EXCLUDEFROMCAPTURE` invisibility to agent screenshots.
- **Parallel Multi-Host SSH Fleet (`--targets`):** Drive multiple Windows desktops or VMs concurrently from one MCP process with per-target FIFO locks, isolated caches, and native OpenSSH Session 0 bypass from macOS or Linux SSH/MCP control clients.
- **Biomechanical Human-Like Input (`--human`):** Opt-in `subtle`, `natural`, and `casual` profiles (default `off`) with Sigma-Lognormal pointer velocity, Meyer submovements, 8-12 Hz OU tremor, and per-key QWERTY cadence for canvas strokes, hover menus, and natural demos.
- **Realtime MCP Profile + UIA Cache:** 6-tool `--profile realtime` (`~1,756` tokens), sticky `--region` ROI, `--if-changed-from auto`, 4x BGR `diff_bbox`, and `6.4 ms` cached `CUIAutomation8` queries (`--profile core` `~1,972` tok, `full` `~3,829` tok).
- **Native COM Patterns + Non-Latin Hotkeys:** Direct `Invoke`/`Toggle`/`ExpandCollapse`/`SelectionItem` patterns, deep Chrome/Electron `RootWebArea` traversal, `redact_passwords`, and automatic EN-US layout switching (`ensure_en_layout`) so `Ctrl+C`/`Ctrl+V`/`Ctrl+S` never break on RU or other non-Latin layouts.
- **180.0 KB Native C# + Hardware Kill-Switch:** 8-file C# bridge (`184,320 B`), zero third-party pip dependencies, compiled locally via built-in `csc.exe` (`0` warnings, `0` Defender threats, `25.1 MB` idle Private RAM with tray, `212/212` tests PASS), with `Ctrl+Alt+Pause` and physical mouse yank (`>40 px`) fail-closed interruption.

## Head-to-Head Benchmark: SkyDesk v5.0.0 vs DeskDive v0.5.2 vs Windows-MCP 0.9.1

Measured live on the same Windows 11 Pro machine (`Ryzen 7 8700F`, `32 GB` RAM, `RTX 5060 Ti 16 GB`, `2560x1440`, `ru-RU` keyboard layout). DeskDive and Windows-MCP were benchmarked locally inside Interactive Session 2 for their best-case latency; Layer 2 ran 3 models (`Qwen3.5-4B Q8_0`, `Qwen4-35B-A3B UD-IQ4_NL`, `gpt-6.1-terra`) across 3 ground-truth tasks (`T2` Notepad Unicode+Emoji, `T4` Chrome multi-field form, `T5` MS Paint house = 9 runs per server).

| Metric | SkyDesk v5.0.0 (local / SSH) | DeskDive v0.5.2 (local Rust) | Windows-MCP 0.9.1 (local Py 3.14) |
| :--- | ---: | ---: | ---: |
| Disk footprint | **0.11 MB** (`112.5 KB`, 0 deps) | 19.55 MB (Rust exe, 0 deps) | 158.10 MB (venv, 83 pkgs) |
| Idle RAM (WS / Private) | 23.70 / 19.11 MB | **16.12 / 5.14 MB** | 142.35 / 115.01 MB |
| Peak RAM (WS / Private) | **87.20 / 53.26 MB** (OS Peak WS **98.98 MB**) | 124.12 / 127.87 MB (OS Peak 138.31 MB) | 210.87 / 663.60 MB (OS Peak 238.15 MB) |
| MCP cold start (`tools/list`, p50) | 52.64 ms (SSH Linux: **35.46 ms**) | **39.62 ms** (local Rust) | 1,933.38 ms |
| MCP context tax (`tools/list` + `instructions`) | **~3,829 tok** full (`core` **~1,972**, `realtime` **~1,756**) | ~7,309 tok (6 tools) | ~7,812 tok (21 tools) |
| 1440p screenshot (p50 / size) | **138.57 ms** / **190 KB** JPEG (SSH: 303.9 ms) | 248.17 ms / 235 KB JPEG | 354.27 ms / 367 KB PNG (1080p*) |
| UIA / snapshot fresh (p50) | **21.04 ms** (40 elems) | 52.32 ms (4 nodes) | 333.30 ms |
| UIA / snapshot repeat / cache (p50) | **6.41 ms** (`ttl=5s`, 10/10 hits) | 52.51 ms (no cache) | 328.12 ms (no cache) |
| Unicode+Emoji type (30 chars, p50) | **605.37 ms** (`exact=True`) | 742.06 ms (`exact=True`) | 733.06 ms (`exact=True`) |
| Pure OpenSSH (Session 0) | **PASS** (native Session 2 bridge) | **FAIL** (`os error 5`) | **FAIL** (empty `WinDisc`) |
| Layer 2 Arena (3 models x 3 tasks) | **7/9 (77.8%)**, **44** calls, **1** err | 3/9 (33.3%), 56 calls, 35 errs | **7/9 (77.8%)**, 66 calls, 2 errs |
| Layer 2 total tokens / wall time | **362.5K tok** / **207.0s** | 1,032.6K tok / 350.0s | 652.3K tok / 286.3s |

*\*Windows-MCP 0.9.1 downscales 2560x1440 captures to 1920x1080 PNG. This head-to-head table was measured on **`v5.0.0` headless (`112.5 KB`)**: RAM-diet numbers (`23.70 / 19.11 MB` idle, `87.20 / 53.26 MB` peak WS/Private, `98.98 MB` OS Peak WS, `87.18 / 53.23 MB` post-burst, `138.57 ms` 1440p shot, `52.64 ms` cold start, `21.04 / 6.41 ms` UIA) and schema counts (`15,316` / `7,887` / `7,024` chars) were verified on `v5.0.0` commit `c0affc1` (`115,200 B`, `0` Defender threats) on the exact same machine; SSH latency, Unicode typing, and Layer 2 Arena ran on `v5.0.0` RC `7986b28`. **`v5.1.0`** adds the native Fluent 2 Acrylic Tray GUI (`180.0 KB` / `184,320 B`, `25.1 MB` idle Private RAM, `0` Defender threats, `212/212` tests PASS, still **111x smaller** than DeskDive). Full raw traces and methodology: [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md).*

Where competitors beat SkyDesk:
- **DeskDive v0.5.2** starts faster on local Windows (`39.6 ms` vs `52.6 ms`) and holds less idle RAM (`16.1 / 5.1 MB` vs `23.7 / 19.1 MB`) because native Rust has no `.NET` CLR baseline (under active 1440p screenshot + UIA burst, SkyDesk's streaming DIB/BGR RAM diet uses **-29.7% less Peak WS** and **-58.3% less Peak Private** than DeskDive).
- **Windows-MCP 0.9.1** tied SkyDesk at `7/9` overall and finished `T4` Chrome form faster on `gpt-6.1-terra` (`21.4s` / 8 calls vs `24.8s` / 14 calls) thanks to numbered DOM labels.

![Head-to-Head Benchmark: SkyDesk v5.0.0 vs DeskDive v0.5.2 vs Windows-MCP 0.9.1](https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/chart-v5-vs-deskdive-windowsmcp.png)

![Transport Latency and Memory: v4.0.0 vs v5.0.0 SSH and Local Windows](https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/chart-v4-vs-v5-transport.png)

In an extended 13-model Arena (4 Gemini Antigravity models, 3 GPT-6 Codex models, and 6 local GGUF VLMs, 78 live task runs), all 7 cloud models scored `3/3` (`21/21`, `100%`) on `v5.0.0`, while Antigravity token usage dropped `-15.8%` and local VLM wall time dropped `-11.6%`.

## Modes and Configuration

- **`local` (`--local --auto-init`):** Connects over keep-alive loopback TCP (`127.0.0.1:18799`, `<1 ms` p50 ping, mutual v2 HMAC-SHA256 auth). No SSH setup needed; enables the Fluent 2 Tray GUI by default in interactive sessions.
- **`ssh` (default without `--local`):** Persistent `ssh -T -W 127.0.0.1:18799` tunnel from macOS or Linux into Interactive Session 1+ on Windows, bypassing OpenSSH Session 0 isolation (`41.1 ms` ping, `35.5 ms` cold start). Works behind NAT and reverse-SSH tunnels; headless by default unless `--tray` is passed.
- **`fleet` (`--targets targets.json`):** One MCP process drives multiple Windows desktops or VMs concurrently over a bounded worker pool with strict per-target FIFO locks, isolated caches, `--tray`/`--no-tray` propagation, and `unknown_target` fail-closed routing.
- **Native Tray GUI (`--tray` / `--no-tray`):** Default on in `--local` and off in SSH (`SKYDESK_TRAY=1|0`). Provides Dark/Light Windows 11 Fluent 2 Acrylic glass (`Overview` + `Connect` + `?` interactive GDI+ motion preview), `WDA_EXCLUDEFROMCAPTURE` screenshot exclusion, and unified `Control | Watch only | Stop` safety controls.
- **Context profiles (`--profile core|realtime|full`):**
  - `core`: 7 essential tools (`7,887` chars / `~1,972` tokens with instructions), balanced default for everyday coding and desktop tasks.
  - `realtime`: 6 low-latency tools (`7,024` chars / `~1,756` tokens), `wait_ms=0`, `960px` JPEG, `diff_bbox=true`, sticky `--region` ROI, and `--if-changed-from auto`.
  - `full`: all 14 tools (`15,316` chars / `~3,829` tokens), including `win_gui_batch`, `win_gui_wait_for`, `win_gui_clipboard`, `win_gui_uia` caching/diffs, and fleet routing.
- **Biomechanical human-like input (`--human off|subtle|natural|casual`):** Defaults to `off` for instant execution. Opt-in profiles add Sigma-Lognormal pointer velocity, Meyer corrective submovements, 8-12 Hz Ornstein-Uhlenbeck tremor, and per-key QWERTY timing for hover menus, canvas strokes, and readable recordings. Uses transparent Win32 `SendInput` with `LLMHF_INJECTED` preserved; see [`docs/HUMAN_INPUT.md`](docs/HUMAN_INPUT.md).

## Core Capabilities

- **Auditable 8-file C# bridge (`180.0 KB` / `184,320 B`):** Compiles locally from source (`windows/*.cs`, including `TrayUi.cs`) with built-in `.NET 4.x csc.exe /warn:4 /warnaserror /optimize` (`0` warnings, `0` WPF/NuGet deps, `0` Windows Defender threats, `25.1 MB` idle Private RAM with tray, `212/212` unit + static C# audit tests PASS).
- **Fluent 2 Acrylic Tray GUI (`--tray` / `--no-tray`):** Native Windows 11 Acrylic/Mica flyout (automatic Windows 10 rounded fallback) with `Overview` latency sparkline and run history, guided `Connect` setup, `?` interactive GDI+ motion preview, `WDA_EXCLUDEFROMCAPTURE` screenshot exclusion, and `Control | Watch only | Stop` fail-closed mode switching.
- **Native `CUIAutomation8` + 32bpp DIB capture:** Direct COM `Invoke`/`Toggle`/`ExpandCollapse`/`SelectionItem` patterns, deep Chrome/Electron `RootWebArea` traversal, `PrintWindow` occluded capture, Set-of-Marks annotations, `redact_passwords` masking, 4x BGR `diff_bbox` (`+2 ms` overhead), and automatic EN-US layout switching (`ensure_en_layout`) for chord hotkeys on non-Latin keyboards.
- **Guardrails and kill-switch:** Hardware (`Ctrl+Alt+Pause`) and physical mouse (`>40 px`) kill-switch returning fail-closed `user_interrupted`, tray `Watch only` in-flight `Read-Only` abort (`read_only_mode`), `strict_window_bounds`, `expect_process`/`expect_hwnd`, `preserve_user_focus`, `--read-only`, `--disable-tools`, and zero external telemetry.

## Limitations

- **No elevated or UAC windows (UIPI):** The bridge runs strictly at Medium Integrity (`RunLevel Limited`) so a prompt-injected agent cannot silently click UAC prompts, Task Manager, or Administrator tools (`target_elevated`).
- **Local `csc.exe` vs strict enterprise EDR:** Compiling an unsigned `.exe` locally in `%LOCALAPPDATA%` that invokes `SendInput` and screen capture scans clean in Windows Defender (`0` threats), but locked-down corporate EDR policies may block programmatic `csc.exe` execution. Built for developer workstations, home labs, and VMs.
- **Cold start and idle RAM vs Rust:** Native Rust tools like DeskDive start faster on local Windows (`39.6 ms` vs `52.6 ms`) and hold less idle RAM (`16.1 / 5.1 MB` vs `23.7 / 19.1 MB` headless in `v5.0.0`, or `25.1 MB` idle Private RAM with the `v5.1.0` Tray GUI). SkyDesk trades ~13 ms local startup for zero Rust toolchain, lower peak RAM under 1440p load (`87.2 MB` vs `124.1 MB` WS), OpenSSH Session 0 support from macOS and Linux clients, parallel SSH fleets, native Fluent 2 Tray GUI, UIA caching/patterns, and a smaller MCP schema.
- **Unlocked desktop required:** Standard Windows desktop automation constraint; detects lock screens cleanly via `OpenInputDesktop` in `<0.02 ms`.

## Documentation

- [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md) : full head-to-head and 13-model Arena results
- [`docs/SPEC.md`](docs/SPEC.md) : JSON protocol, CLI commands, and MCP tool schema
- [`docs/SECURITY.md`](docs/SECURITY.md) : threat model, NTFS ACLs, v2 HMAC, and UIPI boundaries
- [`docs/HUMAN_INPUT.md`](docs/HUMAN_INPUT.md) : biomechanical input model and limits
- [`SKILL.md`](SKILL.md) / [`CONTRIBUTING.md`](CONTRIBUTING.md)
- [Glama MCP Server Directory](https://glama.ai/mcp/servers/Apartman36/skydesk)

## Security

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

See [`docs/SECURITY.md`](docs/SECURITY.md) for the full threat model, NTFS ACL hardening, mutual v2 HMAC-SHA256 authentication, and supply-chain verification (CodeQL, OpenSSF Scorecard, ClusterFuzzLite, Sigstore + SLSA v1.0).

## License

[MIT](LICENSE)

Built by Antonii Sarychev ([Apartman36](https://github.com/Apartman36))
