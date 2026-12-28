<p align="center">
  <a href="README.md">English</a> | <b>简体中文</b> | <a href="docs/i18n/README.ru.md">Русский</a> | <a href="docs/i18n/README.ja.md">日本語</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/skydesk-banner.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/skydesk-banner-light.png">
    <img src="docs/assets/skydesk-banner.png" alt="SkyDesk: 218 KB 原生 Windows 桌面控制 MCP 与 CLI 驱动" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://pypi.org/project/skydesk/"><img src="https://img.shields.io/pypi/v/skydesk?style=flat-square&color=0EA5E9&v=5.2.0" alt="PyPI"></a>
  <a href="https://github.com/Apartman36/skydesk/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/Apartman36/skydesk/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-0F172A?style=flat-square" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/Windows%2010%2F11-Local%20%2B%20SSH-1E293B?style=flat-square" alt="Windows 10/11">
  <a href="https://www.bestpractices.dev/en/projects/18632"><img src="https://img.shields.io/badge/OpenSSF-Best%20Practices-10B981?style=flat-square" alt="OpenSSF"></a>
  <a href="https://glama.ai/mcp/servers/Apartman36/skydesk"><img src="https://img.shields.io/badge/MCP-Glama-0284C7?style=flat-square" alt="Glama"></a>
</p>

<p align="center">
  <b>为 Claude Code、Codex、Cursor、LM Studio 和 Antigravity 打造的原生 Windows 桌面控制驱动。</b><br>
  零第三方 pip 依赖，仅 <b>218 KB</b> 原生可执行文件与 Fluent 2 托盘熔断开关，支持本机回环、OpenSSH 远程集群与本地 4B-35B 视觉模型。
</p>

<p align="center">
  <img src="docs/assets/skydesk-v51-demo.gif" alt="SkyDesk Fluent 2 亚克力托盘演示: 深浅色切换、仅观察安全模式、连接配置与运动预览" width="88%"><br>
  <sub>Fluent 2 亚克力托盘面板: 一键切换 Control / Watch only / Stop、快速连接配置与截图自动隐藏。</sub>
</p>

## 快速开始

仅需 Python 3.11+（`0` 个第三方 pip 依赖，国内网络无需下载 158 MB 依赖包也不会超时）。首次调用 `--auto-init` 会通过系统自带的 `csc.exe` 编译并启动 `218 KB` 原生服务与 Fluent 2 托盘（加 `--no-tray` 可无界面运行）。

**1. 让你的 AI 编码助手自动配置**（运行 `npx skills add Apartman36/skydesk` 或直接粘贴到 Claude Code / Codex / Cursor / Antigravity）:

```text
Read https://raw.githubusercontent.com/Apartman36/skydesk/main/SKILL.md and set up SkyDesk locally with --profile frontier, then verify with a screenshot.
```

**2. 一行命令接入（Claude Code 与 Codex）:**

```powershell
claude mcp add --scope user skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
```

**Cursor** (`~/.cursor/mcp.json`)、**Antigravity** (`~/.gemini/config/mcp_config.json`) 与 **LM Studio** (`~/.lmstudio/mcp.json`，本地 4B-35B 视觉模型请将 `"frontier"` 改为 `"local-sgr"`):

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
<summary><strong>3. 远程 SSH (macOS/Linux 控制 Windows)、并发集群、独立 CLI、5 套配置档与旧版兼容</strong></summary>

- **远程 OpenSSH（穿透 Session 0 隔离）:** 先执行一次 `uvx skydesk init`，然后在 MCP 配置中去掉 `--local --auto-init`，执行 `uvx skydesk doctor` 验证连通性。
- **多机并发 SSH 集群:** 传入 `--targets fleet.json`，通过单个 MCP 进程并发调度多台 Windows 主机或虚拟机，具备按目标隔离的 FIFO 锁与缓存。
- **独立 CLI 与旧版别名:** 通过 `pip install skydesk` 安装（同时提供 `skydesk` / `skydesk-mcp` 与向后兼容的 `win-ssh-gui` / `win-ssh-gui-mcp` 命令、`WIN_SSH_GUI_*` 环境变量及 `win_gui_*` 工具名；旧 PyPI 包 `win-ssh-gui` 冻结在 `v4.0.0`）。
- **5 套 MCP 配置档（共 `15` 个核心工具）:** `frontier`（`7` 个工具，`~1,006` tok）、`local-sgr`（`7` 个工具，`~1,275` tok，首字段必填 `reason` + 紧凑 `e1..eN` 元素行）、`core`（`7` 个工具，`~2,100` tok）、`realtime`（`6` 个工具，`~1,858` tok）和 `full`（`15` 个工具，`~4,424` tok）。

</details>

## 实测对比

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/chart_v520_overview_dark.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/chart_v520_overview.png">
    <img src="docs/assets/chart_v520_overview.png" alt="SkyDesk v5.2.0 对比 DeskDive v0.5.2 与 Windows-MCP 0.9.1: 体积、MCP Token 占用、本地 4B VLM 通过率与 OpenSSH" width="100%">
  </picture>
</p>

| 指标 | **SkyDesk v5.2.0** | DeskDive v0.5.2 (Rust) | Windows-MCP 0.9.1 (Python) |
| :--- | :--- | :--- | :--- |
| **体积与依赖** | **218 KB**（`0` pip 依赖，小 90x / 725x） | 19.55 MB（`0` 依赖） | 158.10 MB（83 个包） |
| **MCP 上下文开销** | **~1,006 tok** (`frontier`) / **~1,275** (`local-sgr`) | ~7,309 tok（6 工具） | ~7,812 tok（21 工具） |
| **1440p 截图 / UIA** | **139 ms** / 首次 **21 ms**（缓存 **6.4 ms**） | 248 ms / 52 ms（无缓存） | 354 ms / 333 ms（无缓存） |
| **三模型实时 Arena** | **7/9 (78%)**，`362.5K` tok，`44` 次调用 | 3/9 (33%)，`1,032.6K` tok | 7/9 (78%)，`652.3K` tok，`66` 次调用 |
| **4B-35B 本地 VLM** | **`0/6 -> 2/3`** Chrome 表单 (`local-sgr`，`0` 报错) | 标准 Schema (T4 FAIL) | 标准 Schema (T4 FAIL) |
| **OpenSSH Session 0** | **PASS**（本机 + 并发 SSH 集群） | FAIL (`os error 5`) | FAIL（空 `WinDisc`） |

在同台 Windows 11 Pro 实测（`Ryzen 7 8700F`、`RTX 5060 Ti 16 GB`、`2560x1440`、`223/223` 测试全部通过、`0` 次 Windows Defender 报毒、空闲 CPU `0.06-0.17%`）。借助 `--profile local-sgr` 与 `-66%` 紧凑 `e1..eN` 元素行，本地量化 `Qwen3.5-4B` 在 7 轮内零报错通过 Chrome 多字段表单测试，`Qwen4-35B-A3B` 仅用 6 次工具调用零报错通过。中文输入法状态下自动切换 EN-US 发送快捷键（`ensure_en_layout`），同时通过 Unicode `SendInput` 精准输入中文文本。权衡说明: DeskDive 在本机冷启动更快（`39.6 ms` vs `52.6 ms`）且空闲内存更低（`16.1 MB` vs 托盘展开时 `37.3-38.6 MB`），而 SkyDesk 在 1440p 负载下峰值内存低 30%（`87.2 MB` vs `124.1 MB` WS）。完整数据见 [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md)。

## 适用与不适用场景

- **适合使用 SkyDesk:** 在 Windows 本机或 macOS/Linux 经 OpenSSH 远程控制 Windows 桌面，追求低至 `~1,006` tok 的 MCP 上下文开销、国内零 pip 依赖快速安装、中文 IME 快捷键稳定与原生 `win_gui_launch` 应用启动。
- **适合使用 SkyDesk:** 在消费级 RTX 显卡上通过 LM Studio / Ollama / `llama.cpp` 运行 `Qwen3.5-4B`、`Qwen4-35B-A3B` 等本地视觉模型，使用 `--profile local-sgr` 将复杂表单通过率从 `0/6 -> 2/3`。
- **不适合使用 SkyDesk:** 寻找自带语音对话栏或内置大模型循环的消费级桌面助手。
- **不适合使用 SkyDesk:** 需要自动点击 UAC 管理员提权弹窗（设计上严格限制在 Medium Integrity UIPI），或在禁止本地 `csc.exe` 的严格 Smart App Control 环境下运行，或控制 macOS/Linux 图形界面（macOS/Linux 仅作为 SSH/MCP 控制端）。

## 安全与隐私

- **人工接管始终优先:** 物理移动鼠标超过 `40 px`、按下 `Ctrl+Alt+Pause` 或 `Ctrl+Alt+Backspace`，或在托盘切换 `Watch only` / `Stop` 即可立刻中断正在执行的操作（TCP 协议不提供任何远程解锁或恢复接口）。
- **零遥测与可审计构建:** 本机由 8 个可读 C# 源码文件直接编译（`223,232 B`、`0` pip 依赖、`0` Windows Defender 报毒），仅监听回环地址并强制 v2 双向 HMAC-SHA256 认证，支持 `WDA_EXCLUDEFROMCAPTURE` 截图隐身与密码框/私密剪贴板脱敏。

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

## 深度工程文档

- [`docs/SPEC.md`](docs/SPEC.md): JSON 协议、CLI 参数、`15` 个核心工具、`5` 套 MCP 配置档与错误码说明
- [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md): RTX 5060 Ti `local-sgr` 轨迹、微基准对比与 13 模型 Arena（`78` 次运行）
- [`docs/HUMAN_INPUT.md`](docs/HUMAN_INPUT.md): 可选仿生光标轨迹与打字节奏模型（`--human subtle|natural|casual`）
- [`docs/SECURITY.md`](docs/SECURITY.md): 威胁模型、NTFS ACL、v2 HMAC-SHA256、`WM_ENDSESSION` 防护、UIPI、CodeQL、Scorecard (`8.1/10`) 与 SLSA v1.0
- [`SKILL.md`](SKILL.md) | [`llms.txt`](llms.txt) | [`CONTRIBUTING.md`](CONTRIBUTING.md) | [Glama MCP 目录](https://glama.ai/mcp/servers/Apartman36/skydesk) | [MIT 许可证](LICENSE)
