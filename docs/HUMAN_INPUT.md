# Human-Like Input Pacing (Experimental, Opt-In)

SkyDesk (`skydesk`, legacy alias `win-ssh-gui`) defaults to fast, instant synthetic input (`human="off"`). An optional, experimental **human-like input pacing** mode (`subtle`, `natural`, `casual`) is available for UI workflows where smooth cursor traversal and paced keystrokes improve reliability or observability.

> **Opt-In (Default `off`):** This feature is disabled by default (`off`). When disabled or omitted, the listener executes the exact fast path with zero extra latency or behavioral changes. Developed on `feat/human-input` / `feat/human-biomech` and shipped in `v5.0.0`.

---

## Purpose

- **Hover-driven UIs:** Dropdown menus, tooltips, CSS `:hover` flyouts, and reveal-on-hover controls that require intermediate `WM_MOUSEMOVE` events along the pointer path rather than an instant teleport.
- **Drag-and-drop physics:** Canvas tools, sliders, resizable splitters, and drag-reorderable lists that react more reliably to eased acceleration, grab/drop settle pauses, and overshoot-free drag strokes.
- **Demos and recordings:** Live walkthroughs, bug reproductions, and training videos where smooth cursor arcs and readable typing cadence make automated actions easy to follow.
- **Paced UI interaction:** Applications whose event loops, animations, or input handlers expect realistic dwell and inter-keystroke intervals.

---

## Profiles

| Profile | Mouse Fitts `a / b / c` & Clamp | Arc / Overshoot / OU Drift & Tremor | Hover & Click Dwell (med) | Drag Speed & Grab/Drop | Typing WPM & Dwell (med) | Think Pauses |
|---|---|---|---|---|---|---|
| `off` *(default)* | Instant (existing fast path) | None | None | Explicit `steps` / `step_ms` | Batched Unicode | None |
| `subtle` | `110 / 45 / 0.18`, `120..650 ms` | `k=0.06` (`<=24px`), `p=0.05` (`D>=250`, `2..4%`), OU `6.0/3.0/2.5px`, tremor `0.20px` | `25 ms` (`12..50`) / `55 ms` (`35..95`) | `1.20x`, grab `40 ms`, drop `35 ms` | `150 WPM`, dwell `35 ms` (`20..60`) | None |
| `natural` | `260 / 85 / 0.40`, `280..1500 ms` | `k=0.10` (`<=42px`), `p=0.20` (`D>=120`, `2..6%`), OU `4.5/7.5/6.5px`, tremor `0.35px` | `55 ms` (`25..110`) / `85 ms` (`50..145`) | `1.35x`, grab `75 ms`, drop `65 ms` | `95 WPM`, dwell `68 ms` (`38..115`) | Every ~12 words (`+250..450 ms`) |
| `casual` | `340 / 110 / 0.55`, `380..2100 ms` | `k=0.14` (`<=65px`), `p=0.35` (`D>=100`, `3..7%`), OU `3.5/12.5/11.0px`, tremor `0.65px` | `95 ms` (`45..190`) / `105 ms` (`60..190`) | `1.50x`, grab `110 ms`, drop `95 ms` | `62 WPM`, dwell `92 ms` (`50..155`) | Every ~8 words (`+350..650 ms`) |

### Motion & Rhythm Model

- **Pointer trajectories (biomechanical model):** Cubic Bezier path with single-segment soft overshoot (`C1 = S + 0.28*delta + A*n`, calibrated `C2` extension bounded to `min(0.22*D, 3.5*O)` on free moves), driven by Plamondon's **Sigma-Lognormal** asymmetric velocity profile (`mu1` in `[-0.88, -0.68]`, `s1` in `[0.44, 0.56]`, peaking at ~30–42% of movement duration with a longer deceleration tail, pre-integrated into normalized `uProg[0..steps]` with strict `0.0 -> 1.0` endpoints). Eligible free moves that trigger overshoot add a **Meyer corrective sub-movement** secondary lognormal pulse (`t0_2` in `[0.62, 0.70]`, `mu2 = -1.45`, `s2 = 0.35`, weight `0.14..0.22`, strictly `0` during `drag`). Lateral hand motion combines **Ornstein-Uhlenbeck (OU) lateral drift** (`dX = -theta*X*dt + sigma*sqrt(dt)*N(0,1)`, clamped to `[-ouCap, +ouCap]`, `0.75x` cap during `drag`) with **8–12 Hz physiological muscle tremor** (`J_amp * sin(2*pi*f*t + phi)`), both tapered by `sin(pi*u) * min(1, D*(1-u)/R_settle)` along the path normal so drift and tremor are strictly `0` at start `S` and target `T`. Includes exact arrival at target `T`, pre-send nearest-monitor clamping for L-shaped multi-monitor layouts (`MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_MOVE`), and wall-clock `Stopwatch` pacing under `winmm.dll` `timeBeginPeriod(1)` / `timeEndPeriod(1)`.
- **Safe inner-box UIA landing offset:** In human mode, UIA-targeted clicks (`click_uia` and `uia_index` `click`/`type`) apply a small bounded Gaussian offset inside the element's inner box (`dim >= 12`, capped at `4 / 8 / 10 px` and `dim / 5`), verified to stay on-monitor and hit the exact same `WindowFromPoint` as the element center (otherwise falling back to exact center). Explicit `(x, y)` coordinate clicks are never offset.
- **Timing distributions:** SplitMix64 PRNG (seeded from `Stopwatch.GetTimestamp()` + counter, or an optional integer `human_seed` in raw JSON / CLI `--human-seed` for deterministic tests) with Box-Muller log-normal sampling for hover settle, click dwell, double-click gap (capped at `min(170, 0.5 * GetDoubleClickTime())`), key dwell, key flight time, and brief inter-step pauses in `batch` (`30..60 ms` / `70..150 ms` / `130..260 ms` between consecutive action steps, skipped around `wait_for`).
- **Drag & scroll:** Drag always forces `overshoot = 0` (no Meyer corrective pulse), dampens arc curvature (`0.4x`) and OU drift cap (`0.75x`) for narrow sliders and text selections, pauses briefly after `mouseDown` (`grab`) and before `mouseUp` (`drop`), and scales duration by the profile drag multiplier. Scroll flies smoothly to `(x, y)`, splits large wheel deltas into smaller paced notches summing to the exact requested delta, and inserts a brief inter-axis pause when scrolling both vertically and horizontally.
- **Typing & hotkeys:** Typing executes sequentially (`down -> dwell -> up -> flight`, no key rollover) with per-word burst scaling `U(0.85, 1.15)`, repeat (`0.80x`) and common digraph (`0.85x`) speedup, uppercase/Shift (`1.20x`) and space/punctuation (`1.35x`) slowdown, sentence-end pauses, and profile think pauses. `paste=true` inserts a human pre-paste pause before paced `Ctrl+V`. Hotkey combos (`key`) press modifiers sequentially, dwell on the primary key, and release modifiers in reverse order.

---

## Safety Guarantees Preserved

- **Physical user kill-switch:** Cursor drift (`> 40 px` Euclidean distance) is checked on every pointer microstep, between wheel notches, and during typing/pauses, aborting fail-closed with `user_interrupted`.
- **Pre-click target re-check:** After cursor flight and hover settle, `PerformPointHitCheck` (`expect_process` / `expect_pid` / `expect_hwnd`) and target access checks (`target_elevated` / `target_hung`) run again immediately before `mouseDown` so a popup or window switch during flight fails closed instead of clicking the wrong window. `click_uia` as well as `click`/`type` with `uia_index` also re-verify that the foreground window did not change during flight (`stale_element`).
- **Guaranteed release:** `mouseUp` (on `click` and `drag`) and `keyUp` (on `type` and `key`) always execute inside `try/finally` blocks.
- **Timeout scaling:** Python CLI and MCP automatically expand `read_timeout` via `calc_action_timeout` and `estimate_batch_timeout` when `human != "off"`, and the listener's `ReqDedupCache` in-flight wait accommodates long paced typing and batch sequences (`300 s`).

---

## Usage

### Precedence Order

1. Per-call `human` parameter (MCP tool call or batch step — including `"off"` to force fast mode for a single call)
2. CLI / MCP server flag (`--human off|subtle|natural|casual`)
3. Environment variable (`SKYDESK_HUMAN`, legacy alias `WIN_SSH_GUI_HUMAN`)
4. Config file (`"human"` key in `~/.config/skydesk/config.json`, legacy fallback `~/.config/win-ssh-gui/config.json`)
5. Default: `"off"`

### CLI (`skydesk` / `win-ssh-gui`)

```bash
# Single command
skydesk --local click 640 420 --human natural
skydesk --local drag 120 300 620 300 --human subtle
skydesk --local type "Hello, world!" --human casual

# Environment default for a session (WIN_SSH_GUI_HUMAN also supported)
export SKYDESK_HUMAN=natural
skydesk --local click 640 420

# Deterministic seed for reproducible testing
skydesk --local click 640 420 --human natural --human-seed 42
```

### MCP Server (`skydesk-mcp` / `win-ssh-gui-mcp`)

Set a server-wide default via CLI flag or environment variable:

```bash
skydesk-mcp --local --human natural
# or
SKYDESK_HUMAN=subtle skydesk-mcp --local
```

Or override per tool call on any of the 8 input tools (`win_gui_click`, `win_gui_click_uia`, `win_gui_drag`, `win_gui_drag_scroll`, `win_gui_scroll`, `win_gui_type`, `win_gui_key`, `win_gui_batch`):

```json
{
  "name": "win_gui_click",
  "arguments": { "x": 640, "y": 420, "human": "subtle" }
}
```

In `win_gui_batch`, a top-level `"human"` value applies to all input steps unless an individual step specifies its own `"human"` override (e.g., `"human": "off"` for a fast hotkey step inside an otherwise paced batch).

---

## Platform & Windows `SendInput` Limitations

- **OS injection flags (`LLMHF_INJECTED` / `LLKHF_INJECTED`) & transparent tagging:** All mouse and keyboard events are injected through the documented Win32 `SendInput` API from a standard limited-privilege user-mode process, carrying the standard `dwExtraInfo = 0x57534732` tag documented in `docs/SPEC.md`. The Windows kernel automatically sets `LLMHF_INJECTED` on low-level mouse hooks and `LLKHF_INJECTED` on low-level keyboard hooks for every `SendInput` event. Human pacing changes event kinematics and timing only; it does not and cannot clear Windows kernel injection flags.
- **Security boundaries unchanged:** UIPI / elevated Admin windows (`target_elevated`), lock screens and UAC secure desktops (`locked`), and applications using exclusive hardware raw input remain governed by standard Windows isolation rules.
- **Not a kernel driver:** No drivers, hooks, or undocumented OS interfaces are used.
- **Latency trade-off:** Paced actions intentionally take longer than fast mode (hundreds of milliseconds per pointer move, seconds for multi-sentence typing). Use `"off"` (or `"subtle"`) for high-throughput automation loops where hover physics or visual pacing are not required.
