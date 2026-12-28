<!-- mcp-name: io.github.Apartman36/skydesk -->

<p align="center">
  <img src="https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/skydesk-banner.png" alt="SkyDesk: Native Windows Computer Use MCP and CLI driver for any LLM" width="100%">
</p>

<p align="center">
  <a href="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml"><img src="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://pypi.org/project/skydesk/"><img src="https://img.shields.io/pypi/v/skydesk?color=0EA5E9&v=5" alt="PyPI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-0F172A.svg" alt="License: MIT"></a>
</p>

**Give Claude Code, Codex, Cursor, LM Studio, or any LLM native Windows eyes and hands — locally or across remote SSH PCs/VMs — in 218 KB with zero dependencies.**

Not a voice clone of OpenAI Skydive — there is no built-in LLM loop or $100/mo paywall. **SkyDesk** (`v5.2.0`) is the fast, auditable Windows execution driver (MCP + CLI + Windows 11 Fluent 2 Acrylic Tray GUI) for the cloud coding agent or local VLM you already use. Compiled locally from 8 modular C# files with built-in Windows `csc.exe` (`0` third-party pip deps, `0` Windows Defender threats, `0.06–0.17%` idle CPU), running over loopback TCP (`--local`) or persistent OpenSSH (`ssh -W`) bypassing Session 0 isolation from macOS, Linux, or WSL control clients.

- **Use SkyDesk when:** you want Claude Code, Codex, Cursor, LM Studio, Antigravity, or a custom bot/harness to drive a local Windows PC or parallel SSH fleet of remote Windows VMs with minimal context tokens.
- **Use SkyDesk when:** you need native `CUIAutomation8` + compact `e1..eN` Set-of-Marks (`-66%` runtime tokens/shot), direct `win_gui_launch`, non-Latin hotkey safety, and fail-closed hardware/tray guardrails in `218 KB` with `0` pip dependencies.
- **Don't use SkyDesk when:** you want a consumer voice-and-video assistant with a floating chat bar or a bundled LLM planner.
- **Don't use SkyDesk when:** you need to click UAC/Administrator prompts (UIPI Medium Integrity fail-closed by design) or automate macOS/Linux GUIs (macOS and Linux are first-class SSH/MCP *control clients*, not GUI targets).

<p align="center">
  <img src="https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/skydesk-v51-demo.gif" alt="SkyDesk Fluent 2 Glass Tray GUI live demo: Dark/Light theme, Watch-Only safety, Connect setup, and Motion preview" width="88%">
</p>

## Quick Start

Install the Python package (Python 3.11+, zero third-party pip dependencies) or run the MCP server directly with `uvx`:

```powershell
pip install skydesk
uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
```

Register with Claude Code or Codex on Windows without SSH (`--auto-init` compiles and starts the `218 KB` C# listener + Fluent 2 Tray GUI on first call; pass `--no-tray` for headless mode):

```powershell
claude mcp add --scope user skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
```

JSON config for Cursor (`~/.cursor/mcp.json`), Antigravity (`~/.gemini/config/mcp_config.json` / `%USERPROFILE%\.gemini\config\mcp_config.json`), or LM Studio (`~/.lmstudio/mcp.json` — swap `"frontier"` for `"local-sgr"` for 4B–35B local VLMs):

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

*Backward compatibility: SkyDesk was previously published as `win-ssh-gui`. Existing commands (`pip install win-ssh-gui`, `win-ssh-gui`, `win-ssh-gui-mcp`), `WIN_SSH_GUI_*` environment variables as fallback for `SKYDESK_*`, `~/.config/win-ssh-gui/config.json`, and `win_gui_*` MCP tool names remain 100% supported as aliases.*

## Key Features (`v5.2.0`)

- **Model-Tier MCP Profiles (`frontier` & `local-sgr`) + Compact `e1..eN` Lines:**
  - `--profile frontier`: 7 minimalist tools (`3,976` chars / `~994` tokens, **`-52.7%` tokens vs `core`**) with `coord_space='shot'|'norm1000'` and zero `outputSchema` bloat.
  - `--profile local-sgr`: 7 SGR-guided tools (`5,076` chars / `~1,269` tokens) with required first-field `reason`, fail-closed `non_editable_element`, and shot-pixel defaults — took local VLMs on RTX 5060 Ti from **`0/6` -> `2/3`** on `T4_chrome_form` (including 4B **`Qwen3.5-4B`** solving in **7 turns with 0 errors**, and `Qwen4-35B-A3B` in 6 calls / 7 turns with 0 errors).
  - Compact `e1..eN` element lines (`--elements-format auto|lines|json`, default `lines` in `frontier`/`local-sgr`) cut annotated shot runtime element tokens by **`-66%`** vs JSON arrays.
- **`218 KB` Fluent 2 Glass Tray GUI (`0` Defender Threats, `0.06–0.17%` Idle CPU):** 8-file native C# `.exe` (`223,232 B`, compiled locally via built-in `csc.exe /warn:4 /warnaserror /optimize`), Dark/Light Win11 Acrylic glass, `Overview` + 2x3 Client Grid `Connect` tab + `Settings` overlay (`Theme`, `Mouse takeover latch`, `Pin on top`, session-only `Visible for recording`), unified `Control | Watch only | Stop` safety switcher, `WDA_EXCLUDEFROMCAPTURE` screenshot exclusion, `WM_ENDSESSION` spoof protection, and `Ctrl+Alt+Pause` / `Ctrl+Alt+Backspace` kill-switch.
- **Direct Native App Launch (`win_gui_launch`):** Launches Windows executables cleanly via native Win32 `CreateProcessW` (zero `Process.Start`/`cmd.exe`, sanitized Win32 quoting, UAC `launch_blocked` detection), eliminating `Win+R` quoted-path truncation.
- **Resilient SSH `ControlMaster` Auto-Recovery & Parallel Fleets (`--targets`):** Automatic zombie `ControlMaster` eviction and reconnect, structured transport error codes (`transport_unreachable`, `listener_down`, `ssh_auth_failed`, `ssh_forwarding_disabled`, `truncated_frame`), pipelined v2 HMAC auth, WSL `--local` auto-discovery, MCP `notifications/cancelled` cooperative cancellation, and parallel multi-host Windows fleets bypassing OpenSSH Session 0 from macOS/Linux.
- **Native COM Patterns, Non-Latin Hotkeys & Biomechanical Input (`--human`):** Direct `CUIAutomation8` `Invoke`/`Toggle`/`ExpandCollapse`/`SelectionItem` patterns, `6.4 ms` cached UIA queries, `PrintWindow` occluded window capture, `redact_passwords`, automatic EN-US layout switching (`ensure_en_layout`), and opt-in `subtle`/`natural`/`casual` Sigma-Lognormal + Meyer + 8–12 Hz OU tremor input.

## Head-to-Head Benchmark: SkyDesk vs DeskDive v0.5.2 vs Windows-MCP 0.9.1

Measured live on the same Windows 11 Pro machine (`Ryzen 7 8700F`, `32 GB` RAM, `RTX 5060 Ti 16 GB`, `2560x1440`, `ru-RU` keyboard layout). DeskDive and Windows-MCP were benchmarked locally inside Interactive Session 2 for their best-case latency; Layer 2 ran 3 models (`Qwen3.5-4B Q8_0`, `Qwen4-35B-A3B UD-IQ4_NL`, `gpt-6.1-terra`) across 3 ground-truth tasks (`T2` Notepad Unicode+Emoji, `T4` Chrome multi-field form, `T5` MS Paint house = 9 runs per server).

| Metric | SkyDesk v5.0.0 (local / SSH) | DeskDive v0.5.2 (local Rust) | Windows-MCP 0.9.1 (local Py 3.14) |
| :--- | ---: | ---: | ---: |
| Disk footprint | **0.11 MB** (`112.5 KB`, 0 deps) | 19.55 MB (Rust exe, 0 deps) | 158.10 MB (venv, 83 pkgs) |
| Idle RAM (WS / Private) | 23.70 / 19.11 MB | **16.12 / 5.14 MB** | 142.35 / 115.01 MB |
| Peak RAM (WS / Private) | **87.20 / 53.26 MB** (OS Peak WS **98.98 MB**) | 124.12 / 127.87 MB (OS Peak 138.31 MB) | 210.87 / 663.60 MB (OS Peak 238.15 MB) |
| MCP cold start (`tools/list`, p50) | 52.64 ms (SSH Linux: **35.46 ms**) | **39.62 ms** (local Rust) | 1,933.38 ms |
| MCP context tax (`tools/list` + `instructions`) | **~3,829 tok** full (`core` **~1,972**, `realtime` **~1,756**; `v5.2` `frontier` **~994**) | ~7,309 tok (6 tools) | ~7,812 tok (21 tools) |
| 1440p screenshot (p50 / size) | **138.57 ms** / **190 KB** JPEG (SSH: 303.9 ms) | 248.17 ms / 235 KB JPEG | 354.27 ms / 367 KB PNG (1080p*) |
| UIA / snapshot fresh (p50) | **21.04 ms** (40 elems) | 52.32 ms (4 nodes) | 333.30 ms |
| UIA / snapshot repeat / cache (p50) | **6.41 ms** (`ttl=5s`, 10/10 hits) | 52.51 ms (no cache) | 328.12 ms (no cache) |
| Unicode+Emoji type (30 chars, p50) | **605.37 ms** (`exact=True`) | 742.06 ms (`exact=True`) | 733.06 ms (`exact=True`) |
| Pure OpenSSH (Session 0) | **PASS** (native Session 2 bridge) | **FAIL** (`os error 5`) | **FAIL** (empty `WinDisc`) |
| Layer 2 Arena (3 models x 3 tasks) | **7/9 (77.8%)**, **44** calls, **1** err | 3/9 (33.3%), 56 calls, 35 errs | **7/9 (77.8%)**, 66 calls, 2 errs |
| Layer 2 total tokens / wall time | **362.5K tok** / **207.0s** | 1,032.6K tok / 350.0s | 652.3K tok / 286.3s |

*\*Windows-MCP 0.9.1 downscales 2560x1440 captures to 1920x1080 PNG. The head-to-head table above was measured on **`v5.0.0` headless (`112.5 KB`)** on the exact same machine. **`v5.2.0`** ships the upgraded **`218.0 KB` (`223,232 B`)** Fluent 2 Glass Tray GUI (`0` Defender threats, `0.06–0.17%` idle CPU, still **90x smaller** than DeskDive), **`--profile frontier`** (`~994` tok, `-52.7%` vs `core`), **`--profile local-sgr`** (lifted RTX 5060 Ti local VLMs from **`0/6` -> `2/3`** on `T4_chrome_form` including 4B `Qwen3.5-4B` in 7 turns with `0` errors), compact `e1..eN` lines (`-66%` runtime tokens/shot), `win_gui_launch`, and resilient SSH `ControlMaster` auto-recovery (`223/223` tests PASS). Full raw traces and `v5.2.0` RTX local-VLM benchmark: [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md).*

Where competitors beat SkyDesk:
- **DeskDive v0.5.2** starts faster on local Windows (`39.6 ms` vs `52.6 ms`) and holds less idle RAM (`16.1 / 5.1 MB` vs `23.7 / 19.1 MB`) because native Rust has no `.NET` CLR baseline (under active 1440p screenshot + UIA burst, SkyDesk's streaming DIB/BGR RAM diet uses **-29.7% less Peak WS** and **-58.3% less Peak Private** than DeskDive).
- **Windows-MCP 0.9.1** tied SkyDesk `v5.0.0` at `7/9` overall and finished `T4` Chrome form faster on `gpt-6.1-terra` (`21.4s` / 8 calls vs `24.8s` / 14 calls) thanks to numbered DOM labels.

![Head-to-Head Benchmark: SkyDesk v5.0.0 vs DeskDive v0.5.2 vs Windows-MCP 0.9.1](https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/chart-v5-vs-deskdive-windowsmcp.png)

![Transport Latency and Memory: v4.0.0 vs v5.0.0 SSH and Local Windows](https://raw.githubusercontent.com/Apartman36/skydesk/main/docs/assets/chart-v4-vs-v5-transport.png)

In an extended 13-model Arena (`78` live task runs), all 7 cloud models scored `3/3` (`21/21`, `100%`), while `v5.2.0 --profile local-sgr` broke the `T4_chrome_form` ceiling for local quantized VLMs (`0/6` -> **`2/3`**, `0` MCP errors).

## Modes and Configuration

- **`local` (`--local --auto-init`):** Keep-alive loopback TCP (`127.0.0.1:18799`, `<1 ms` p50 ping, pipelined mutual v2 HMAC-SHA256 auth, automatic WSL `--local` path discovery). Enables the Fluent 2 Tray GUI by default in interactive sessions.
- **`ssh` (default without `--local`):** Persistent `ssh -T -W 127.0.0.1:18799` tunnel from macOS or Linux into Interactive Session 1+ on Windows, bypassing OpenSSH Session 0 isolation (`41.1 ms` ping, `35.5 ms` cold start) with automatic zombie `ControlMaster` eviction and recovery. Headless by default unless `--tray` is passed.
- **`fleet` (`--targets targets.json`):** One MCP process drives multiple Windows desktops or VMs concurrently over a bounded worker pool with strict per-target FIFO locks, isolated caches, `--tray`/`--no-tray` propagation, and `unknown_target` fail-closed routing.
- **Native Tray GUI (`--tray` / `--no-tray`):** Default on in `--local` and off in SSH (`SKYDESK_TRAY=1|0`). Fluent 2 Acrylic glass (`Overview`, 2x3 Client Grid `Connect`, `Settings` overlay, `?` interactive GDI+ motion preview), `WDA_EXCLUDEFROMCAPTURE` screenshot exclusion (with session-only `Visible for recording`), `Control | Watch only | Stop` switcher, and `Mouse takeover latch`.
- **Context profiles (`--profile frontier|local-sgr|core|realtime|full`):**
  - `frontier`: 7 minimalist tools (`3,976` chars / `~994` tok, **`-52.7%` vs `core`**), compact `e1..eN` lines, `coord_space='shot'|'norm1000'`, zero `outputSchema` bloat — recommended for Claude Code, Codex, and frontier cloud models.
  - `local-sgr`: 7 SGR-guided tools (`5,076` chars / `~1,269` tok), required first-field `reason`, `win_gui_drag_scroll`, compact `e1..eN` lines, `coord_space='shot'` default, fail-closed `non_editable_element` — recommended for 4B–35B local VLMs (LM Studio / Ollama / `llama.cpp`).
  - `core`: 7 balanced tools (`8,400` chars / `~2,100` tok) including `win_gui_batch`.
  - `realtime`: 6 low-latency tools (`7,433` chars / `~1,858` tok), `wait_ms=0`, `960px` JPEG, `diff_bbox=true`, sticky `--region` ROI, and `--if-changed-from auto`.
  - `full` (default): all 15 tools (`17,697` chars / `~4,424` tok), including `win_gui_launch`, `win_gui_wait_for`, `win_gui_clipboard`, `win_gui_uia` caching/diffs, and opt-in `--recipes`/`--targets`.
- **Biomechanical human-like input (`--human off|subtle|natural|casual`):** Defaults to `off` for instant execution. Opt-in profiles add Sigma-Lognormal pointer velocity, Meyer corrective submovements, 8–12 Hz Ornstein-Uhlenbeck tremor, and per-key QWERTY cadence. Transparent Win32 `SendInput` with `LLMHF_INJECTED` preserved; see [`docs/HUMAN_INPUT.md`](docs/HUMAN_INPUT.md).

## Limitations

- **No elevated or UAC windows (UIPI):** The bridge runs strictly at Medium Integrity (`RunLevel Limited`) so a prompt-injected agent cannot silently click UAC prompts, Task Manager, or Administrator tools (`target_elevated`, `launch_blocked`).
- **Local `csc.exe` vs strict enterprise EDR / Smart App Control:** Compiling an unsigned `.exe` locally in `%LOCALAPPDATA%` scans clean in Windows Defender (`0` threats), but locked-down corporate EDR or Windows 11 Smart App Control policies may block programmatic `csc.exe` execution. Built for developer workstations, home labs, and VMs.
- **Cold start and idle RAM vs Rust:** Native Rust tools like DeskDive start faster on local Windows (`39.6 ms` vs `52.6 ms`) and hold less idle RAM (`16.1 / 5.1 MB` vs `23.7 / 19.1 MB` headless, or `~37–38 MB` Private RAM with the Fluent 2 Control Panel open at `0.06–0.17%` CPU). SkyDesk trades ~13 ms local startup for zero Rust toolchain, lower peak RAM under 1440p load (`87.2 MB` vs `124.1 MB` WS), OpenSSH Session 0 support from macOS/Linux/WSL, parallel SSH fleets, native `CUIAutomation8` patterns + `e1..eN` SGR, and 4–7x smaller MCP schemas (`frontier` `~994` tok).
- **Unlocked desktop required:** Standard Windows desktop automation constraint; detects lock screens cleanly via `OpenInputDesktop` in `<0.02 ms`.

## Documentation

- [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md) : `v5.2.0` RTX local-SGR breakthrough, head-to-head, and 13-model Arena results
- [`docs/SPEC.md`](docs/SPEC.md) : JSON protocol, CLI commands, and 15-tool / 5-profile MCP spec
- [`docs/SECURITY.md`](docs/SECURITY.md) : threat model, NTFS ACLs, v2 HMAC, `WM_ENDSESSION` hardening, and UIPI boundaries
- [`docs/HUMAN_INPUT.md`](docs/HUMAN_INPUT.md) : biomechanical input model and limits
- [`SKILL.md`](SKILL.md) / [`llms.txt`](llms.txt) / [`CONTRIBUTING.md`](CONTRIBUTING.md)
- [Glama MCP Server Directory](https://glama.ai/mcp/servers/Apartman36/skydesk)

## Security

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

See [`docs/SECURITY.md`](docs/SECURITY.md) for the full threat model, NTFS ACL hardening, mutual v2 HMAC-SHA256 authentication, and supply-chain verification (CodeQL, OpenSSF Scorecard, ClusterFuzzLite, Sigstore + SLSA v1.0).

## License

[MIT](LICENSE)

Built by Antonii Sarychev ([Apartman36](https://github.com/Apartman36))
