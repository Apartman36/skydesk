<p align="center">
  <a href="README.md">English</a> | <b>简体中文</b> | <a href="docs/i18n/README.ru.md">Русский</a> | <a href="docs/i18n/README.ja.md">日本語</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/skydesk-banner.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/skydesk-banner-light.png">
    <img src="docs/assets/skydesk-banner.png" alt="SkyDesk: 222 KB 原生 Windows 桌面控制 MCP 与 CLI 驱动" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://pypi.org/project/skydesk/"><img src="https://img.shields.io/pypi/v/skydesk?style=flat-square&color=0EA5E9&v=5.2.1" alt="PyPI"></a>
  <a href="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/Apartman36/skydesk/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-0F172A?style=flat-square" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/Windows%2010%2F11-Local%20%2B%20SSH-1E293B?style=flat-square" alt="Windows 10/11">
  <a href="https://www.bestpractices.dev/en/projects/18632"><img src="https://img.shields.io/badge/OpenSSF-Best%20Practices-10B981?style=flat-square" alt="OpenSSF"></a>
  <a href="https://glama.ai/mcp/servers/Apartman36/skydesk"><img src="https://img.shields.io/badge/MCP-Glama-0284C7?style=flat-square" alt="Glama"></a>
</p>

<p align="center">
  <b>为 Claude Code、Codex、Cursor、LM Studio 和 Antigravity 打造的原生 Windows 桌面控制驱动。</b><br>
  零第三方 pip 依赖，仅 <b>222 KB</b> 原生可执行文件与 Fluent 2 托盘熔断开关，支持本机回环、OpenSSH 远程集群与本地 4B-35B 视觉模型。
</p>

<p align="center">
  <img src="docs/assets/skydesk-v51-demo.gif" alt="SkyDesk Fluent 2 亚克力托盘演示: 深浅色切换、仅观察安全模式、连接配置与运动预览" width="88%"><br>
  <sub>Fluent 2 亚克力托盘面板: 一键切换 Control / Watch only / Stop、快速连接配置与截图自动隐藏。</sub>
</p>

## 快速开始

仅需 Python 3.11+（`0` 个第三方 pip 依赖，国内网络无需下载 158 MB 依赖包也不会超时）。首次调用 `--auto-init` 会通过系统自带的 `csc.exe` 编译并启动 `222 KB` 原生服务与 Fluent 2 托盘（加 `--no-tray` 可无界面运行）。统一后的 `default` 配置档（`7` 个精简工具，`~1,249` tok）同时开箱即用适配云端大模型与本地 4B-35B 视觉模型。

**1. 让你的 AI 编码助手自动配置**（运行 `npx skills add Apartman36/skydesk` 或直接粘贴到 Claude Code / Codex / Cursor / Antigravity）:

```text
Read https://raw.githubusercontent.com/Apartman36/skydesk/main/SKILL.md and set up SkyDesk locally, then verify with a screenshot.
```

**2. 一行命令接入（Claude Code 与 Codex CLI `0.180.0+`）:**

```powershell
claude mcp add --scope user skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
```

**Cursor** (`~/.cursor/mcp.json`)、**Antigravity** (`~/.gemini/config/mcp_config.json`) 与 **LM Studio** (`~/.lmstudio/mcp.json`):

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
<summary><strong>3. 远程 SSH (macOS/Linux 控制 Windows)、并发集群、独立 CLI、2 套配置档 (`default` | `full`)、`--fast` 与按需 `--allow-launch`</strong></summary>

- **远程 OpenSSH（穿透 Session 0 隔离）:** 先执行一次 `uvx skydesk init`，然后在 MCP 配置中去掉 `--local --auto-init`，执行 `uvx skydesk doctor` 验证连通性。
- **多机并发 SSH 集群:** 传入 `--targets fleet.json`，通过单个 MCP 进程并发调度多台 Windows 主机或虚拟机，具备按目标隔离的 FIFO 锁与缓存。
- **独立 CLI 与旧版别名:** 通过 `pip install skydesk` 或 `pip install win-ssh-gui` 安装（`win-ssh-gui` 为官方兼容别名包，在 PyPI 上实时安装 `skydesk` `v5.2.1`，同时提供 `skydesk` / `skydesk-mcp` 与向后兼容的 `win-ssh-gui` / `win-ssh-gui-mcp` 命令、`WIN_SSH_GUI_*` 环境变量及 `win_gui_*` 工具名）。
- **2 套简洁 MCP 配置档与参数:**
  - `default`（默认，`7` 个精简工具，`4,997` 字符 / `~1,249` tok，比 `full` 节省 `70.5%`）: `win_gui_shot`、`win_gui_click`、`win_gui_type`、`win_gui_key`、`win_gui_focus`（支持 `state="close"`）、`win_gui_drag_scroll`、`win_gui_status`。默认紧凑 `e1..eN` 元素行（截图 token 降低 `66%`）、`coord_space="shot"`、自动附带 `expected_layout_hash` 与 `annotation_id`、全档启用 `non_editable_element` 防误输入保护、零强制 `reason` 开销。
  - `full`（`--profile full`，`14` 个工具，`16,914` 字符 / `~4,228` tok）: 增加 `ping`、`uia`（缓存/差分）、`wait_for`、`click_uia`、独立 `drag`/`scroll`、`clipboard` 与 `batch`。
  - `--fast`（托盘 `Fast`）: 低延迟循环默认（`wait_ms=0`、`diff_bbox=true`、`if_changed_from="auto"`、`max_width=960`、`quality=60`、粘性 ROI）。
  - `--allow-launch`（`SKYDESK_ALLOW_LAUNCH=1`，默认关闭）: 按需启用原生 `win_gui_launch`（`CreateProcessW`），硬拦截 UNC 路径与 13 个高危 LOLBin（`powershell`、`cmd`、`mshta`、`rundll32` 等）。
  - 旧参数 `--profile core|frontier|local-sgr|realtime` 作为静默别名 100% 向下兼容。

</details>

## 实测对比

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/chart_v520_overview_dark.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/chart_v520_overview.png">
    <img src="docs/assets/chart_v520_overview.png" alt="SkyDesk v5.2.1 对比 DeskDive v0.5.2 与 Windows-MCP 0.9.1: 体积、MCP Token 占用、本地 VLM 通过率与 OpenSSH" width="100%">
  </picture>
</p>

| 指标 | **SkyDesk v5.2.1** | DeskDive v0.5.2 (Rust) | Windows-MCP 0.9.1 (Python) |
| :--- | :--- | :--- | :--- |
| **体积与依赖** | **222 KB**（`0` pip 依赖，小 88x / 714x） | 19.55 MB（`0` 依赖） | 158.10 MB（83 个包） |
| **MCP 上下文开销** | **~1,249 tok** (`default`, `7` 工具) / **~4,228** (`full`, `14`) | ~7,309 tok（6 工具） | ~7,812 tok（21 工具） |
| **1440p 截图 / UIA** | **139 ms** / 首次 **21 ms**（缓存 **6.4 ms**） | 248 ms / 52 ms（无缓存） | 354 ms / 333 ms（无缓存） |
| **三模型实时 Arena** | **7/9 (78%)**，`362.5K` tok，`44` 次调用 | 3/9 (33%)，`1,032.6K` tok | 7/9 (78%)，`652.3K` tok，`66` 次调用 |
| **4B-35B 本地 VLM** | **`0/3 -> 2/3`** T4（44 次 A/B `58.3% -> 75.0%`，报错 `-81%`） | 标准 Schema (T4 FAIL) | 标准 Schema (T4 FAIL) |
| **OpenSSH Session 0** | **PASS**（本机 + 并发 SSH 集群） | FAIL (`os error 5`) | FAIL（空 `WinDisc`） |

在同台 Windows 11 Pro 实测（`Ryzen 7 8700F`、`RTX 5060 Ti 16 GB`、`2560x1440`、`227/227` 测试全部通过、`0` 次 Windows Defender 报毒、空闲 CPU `0.06-0.17%`）。在 5 模型 44 次实时 A/B 压测中，紧凑 `e1..eN` 行与 `non_editable_element` 防护将本地视觉模型通过率从 `58.3%` 提升至 `75.0%`（`7/12 -> 9/12`），工具报错下降 `81.3%`（`16 -> 3`，`T4_chrome_form` 从 `0/3 -> 2/3`）；消融实验证实移除强制 `reason` 使 `Qwen3.5-4B` 通过率从 `2/4 -> 3/4` 且 `T2_notepad` token 减少 `48.5%`。中文输入法状态下自动切换 EN-US 发送快捷键（`ensure_en_layout`），同时通过 Unicode `SendInput` 精准输入中文文本。权衡说明: DeskDive 在本机冷启动更快（`39.6 ms` vs `52.6 ms`）且空闲内存更低（`16.1 MB` vs 托盘展开时 `37.3-38.6 MB`），而 SkyDesk 在 1440p 负载下峰值内存低 30%（`87.2 MB` vs `124.1 MB` WS）。完整数据见 [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md)。

## 适用与不适用场景

- **适合使用 SkyDesk:** 在 Windows 本机或 macOS/Linux 经 OpenSSH 远程控制 Windows 桌面，追求低至 `~1,249` tok 的 MCP 上下文开销、国内零 pip 依赖快速安装、Codex `0.180.0+` 兼容、中文 IME 快捷键稳定与按需 `--allow-launch` 应用启动。
- **适合使用 SkyDesk:** 在消费级 RTX 显卡上通过 LM Studio / Ollama / `llama.cpp` 运行 `Qwen3.5-4B`、`Qwen4-35B-A3B` 等本地视觉模型，开箱即用紧凑 `e1..eN` 行与 `non_editable_element` 保护（Chrome 表单 `0/3 -> 2/3`，整体 `58.3% -> 75.0%`）。
- **不适合使用 SkyDesk:** 寻找自带语音对话栏或内置大模型循环的消费级桌面助手。
- **不适合使用 SkyDesk:** 需要自动点击 UAC 管理员提权弹窗（设计上严格限制在 Medium Integrity UIPI），或在禁止本地 `csc.exe` 的严格 Smart App Control 环境下运行，或控制 macOS/Linux 图形界面（macOS/Linux 仅作为 SSH/MCP 控制端）。

## 安全与隐私

- **人工接管始终优先:** 物理移动鼠标超过 `40 px`（15 秒操作后接管窗口，只读截图不会误解除）、按下 `Ctrl+Alt+Pause` 或 `Ctrl+Alt+Backspace`，或在托盘切换 `Watch only` / `Stop`（同步拦截 `clipboard(get)` 与 `shutdown`，TCP 不提供远程解锁）即可立刻中断操作。
- **安全加固与可审计构建:** `win_gui_launch` 默认关闭（需 `--allow-launch`）并硬拦截 UNC 路径与 13 个 LOLBin；禁止代理操作 SkyDesk 自身托盘面板（`target_self_blocked` 且从窗口列表隐藏）；本机由 8 个可读 C# 源码直接编译（`226,816 B`、`0` pip 依赖、`0` Defender 报毒），仅监听回环并强制 v2 双向 HMAC-SHA256、`WDA_EXCLUDEFROMCAPTURE` 与密码/私密剪贴板脱敏。

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

## 深度工程文档

- [`docs/SPEC.md`](docs/SPEC.md): JSON 协议、CLI 参数、`default`（`7` 工具）与 `full`（`14` 工具）配置档、`--fast`、`--allow-launch` 与错误码
- [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md): `v5.2.1` 44 次实时 A/B 压测与 `reason` 消融、RTX 5060 Ti 轨迹、微基准与 13 模型 Arena
- [`docs/HUMAN_INPUT.md`](docs/HUMAN_INPUT.md): 可选仿生光标轨迹与打字节奏模型（`--human subtle|natural|casual`）
- [`docs/SECURITY.md`](docs/SECURITY.md): 威胁模型、按需启动 UNC/LOLBin 拦截、`SelfPid` 防护、15 秒鼠标接管锁、v2 HMAC-SHA256、UIPI、CodeQL、Scorecard (`8.1/10`) 与 SLSA v1.0
- [`SKILL.md`](SKILL.md) | [`llms.txt`](llms.txt) | [`CONTRIBUTING.md`](CONTRIBUTING.md) | [Glama MCP 目录](https://glama.ai/mcp/servers/Apartman36/skydesk) | [MIT 许可证](LICENSE)
