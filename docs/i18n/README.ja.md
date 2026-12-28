<p align="center">
  <a href="../../README.md">English</a> | <a href="../../README.zh-CN.md">简体中文</a> | <a href="README.ru.md">Русский</a> | <b>日本語</b>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/skydesk-banner.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/skydesk-banner-light.png">
    <img src="../../docs/assets/skydesk-banner.png" alt="SkyDesk: 218 KB ネイティブ Windows コンピュータ操作 MCP・CLI ドライバー" width="100%">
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
  <b>Claude Code・Codex・Cursor・LM Studio・Antigravity 向けネイティブ Windows GUI ドライバー。</b><br>
  外部 pip 依存ゼロの <b>218 KB</b> ネイティブバイナリと Fluent 2 トレイ緊急停止パネルにより、ローカル実行と OpenSSH 経由のリモート Windows 操作を高速・安全に実現します。
</p>

<p align="center">
  <img src="../../docs/assets/skydesk-v51-demo.gif" alt="SkyDesk Fluent 2 Glass トレイ UI デモ: ダーク・ライト切替、Watch-Only 保護、Connect 設定、動作プレビュー" width="88%"><br>
  <sub>Fluent 2 Glass トレイ UI: Control / Watch only / Stop のワンクリック切替、Connect 設定画面、スクリーンショット自動非表示を搭載。</sub>
</p>

## クイックスタート

Python 3.11 以上（外部 pip パッケージ `0` 個）で動作します。初回呼び出し時に `--auto-init` が Windows 標準の `csc.exe` で `218 KB` のネイティブリスナーと Fluent 2 トレイを自動ビルド・起動します（ヘッドレス実行は `--no-tray`）。

**1. コーディングエージェントに自動セットアップさせる**（`npx skills add Apartman36/skydesk` または Claude Code / Codex / Cursor / Antigravity へ貼り付け）:

```text
Read https://raw.githubusercontent.com/Apartman36/skydesk/main/SKILL.md and set up SkyDesk locally with --profile frontier, then verify with a screenshot.
```

**2. ワンライナー登録（Claude Code・Codex）:**

```powershell
claude mcp add --scope user skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init --profile frontier
```

**Cursor** (`~/.cursor/mcp.json`)・**Antigravity** (`~/.gemini/config/mcp_config.json`)・**LM Studio** (`~/.lmstudio/mcp.json`、ローカル 4B-35B VLM では `"frontier"` を `"local-sgr"` に変更):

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
<summary><strong>3. リモート SSH (macOS/Linux から Windows 操作)、複数台フリート、CLI、全 5 プロファイルと旧互換</strong></summary>

- **リモート OpenSSH（Session 0 分離を回避）:** 最初に `uvx skydesk init` を実行し、MCP 設定から `--local --auto-init` を外します。疎通確認は `uvx skydesk doctor` で実行できます。
- **並列 SSH フリート:** `--targets fleet.json` を指定すると、単一 MCP プロセスから複数台の Windows PC や VM を対象別 FIFO ロック・分離キャッシュで並列操作できます。
- **スタンドアロン CLI と互換エイリアス:** `pip install skydesk` でインストールします（`skydesk` / `skydesk-mcp` と後方互換の `win-ssh-gui` / `win-ssh-gui-mcp` CLI コマンド、`WIN_SSH_GUI_*` 環境変数、`win_gui_*` ツール名を提供。旧 PyPI パッケージ `win-ssh-gui` は `v4.0.0` で凍結）。
- **5 つの MCP プロファイル（コア `15` ツール）:** `frontier`（`7` ツール、`~1,006` tok）、`local-sgr`（`7` ツール、`~1,275` tok、先頭必須 `reason` + 圧縮 `e1..eN` 行）、`core`（`7` ツール、`~2,100` tok）、`realtime`（`6` ツール、`~1,858` tok）、`full`（`15` ツール、`~4,424` tok）。

</details>

## ベンチマーク比較

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/chart_v520_overview_dark.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/chart_v520_overview.png">
    <img src="../../docs/assets/chart_v520_overview.png" alt="SkyDesk v5.2.0 と DeskDive v0.5.2、Windows-MCP 0.9.1 の比較: サイズ、MCP トークン、4B VLM 成功率、OpenSSH" width="100%">
  </picture>
</p>

| 項目 | **SkyDesk v5.2.0** | DeskDive v0.5.2 (Rust) | Windows-MCP 0.9.1 (Python) |
| :--- | :--- | :--- | :--- |
| **サイズと依存** | **218 KB**（pip 依存 `0`、90x / 725x 小型） | 19.55 MB（依存 `0`） | 158.10 MB（83 パッケージ） |
| **MCP トークン消費** | **~1,006 tok** (`frontier`) / **~1,275** (`local-sgr`) | ~7,309 tok（6 ツール） | ~7,812 tok（21 ツール） |
| **1440p 撮影 / UIA** | **139 ms** / 初回 **21 ms**（キャッシュ **6.4 ms**） | 248 ms / 52 ms（キャッシュなし） | 354 ms / 333 ms（キャッシュなし） |
| **3 モデル実機 Arena** | **7/9 (78%)**、`362.5K` tok、`44` 呼出 | 3/9 (33%)、`1,032.6K` tok | 7/9 (78%)、`652.3K` tok、`66` 呼出 |
| **4B-35B ローカル VLM** | **`0/6 -> 2/3`** Chrome フォーム (`local-sgr`、エラー `0`) | 標準スキーマ (T4 FAIL) | 標準スキーマ (T4 FAIL) |
| **OpenSSH Session 0** | **PASS**（ローカル + 並列 SSH フリート） | FAIL (`os error 5`) | FAIL（空の `WinDisc`） |

同一の Windows 11 Pro 実機で計測（`Ryzen 7 8700F`、`RTX 5060 Ti 16 GB`、`2560x1440`、`223/223` テスト合格、Windows Defender 脅威検出 `0` 件、アイドル CPU `0.06-0.17%`）。JIS 配列・日本語 IME 環境でも `ensure_en_layout` によりホットキー送信時のみ安全に EN-US へ切り替えて復元し、日本語テキストは Unicode `SendInput` で正確に入力します。`--profile local-sgr` と `-66%` 圧縮 `e1..eN` 行により、`Qwen3.5-4B` は 7 ターン（エラー `0`）、`Qwen4-35B-A3B` は 6 コール（エラー `0`）で Chrome フォームを通過しました。トレードオフ: ローカル起動速度（`39.6 ms` 対 `52.6 ms`）とアイドル RAM（`16.1 MB` 対 トレイ展開時 `37.3-38.6 MB`）では DeskDive が有利ですが、1440p 負荷時のピーク RAM は SkyDesk が 30% 低減します（`87.2 MB` 対 `124.1 MB` WS）。詳細は [`docs/BENCHMARKS.md`](../BENCHMARKS.md) を参照してください。

## 適している用途・向いていない用途

- **向いている用途:** Claude Code・Codex・Cursor・LM Studio・Antigravity から Windows ネイティブ速度（1440p `139 ms` / UIA キャッシュ `6.4 ms`）と `7x` 低い MCP トークン消費でデスクトップや OpenSSH 経由のリモート Windows を操作したい場合、JIS IME 環境での確実なホットキー入力や `win_gui_launch` が必要な場合。
- **向いている用途:** コンシューマー GPU 上で 4B-35B ローカル VLM を動かし、`--profile local-sgr`（Chrome フォーム `0/6 -> 2/3`）で高精度に GUI 自動化したい場合。
- **向いていない用途:** チャット欄や音声会話ループを内蔵したコンシューマー向け常駐アシスタントを求めている場合。
- **向いていない用途:** UAC や管理者権限ウィンドウを自動操作したい場合（設計上 Medium Integrity UIPI でフェイルクローズ）、ローカル `csc.exe` 実行を制限する厳格な Smart App Control 環境、または macOS/Linux 自体の GUI 自動化（macOS/Linux は SSH/MCP 制御クライアントとして対応）。

## セキュリティとプライバシー

- **常に人間の操作が最優先:** マウスを `40 px` 以上動かす、`Ctrl+Alt+Pause` / `Ctrl+Alt+Backspace` を押す、またはトレイで `Watch only` / `Stop` を選ぶだけで実行中の入力を即時停止できます（TCP プロトコルにリモート解除コマンドはありません）。
- **テレメトリゼロ・監査可能な構成:** 8 本の可読な C# ソースからローカルビルド（`223,232 B`、pip 依存 `0`、Windows Defender 検出 `0` 件）。ループバック限定バインド、v2 相互 HMAC-SHA256 認証、`WDA_EXCLUDEFROMCAPTURE` による画面キャプチャ除外、パスワード欄・機密クリップボード保護を備えています。

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

## 技術ドキュメント

- [`docs/SPEC.md`](../SPEC.md): JSON プロトコル、CLI オプション、`15` ツール、`5` MCP プロファイル、エラーコード一覧
- [`docs/BENCHMARKS.md`](../BENCHMARKS.md): RTX 5060 Ti `local-sgr` トレース、詳細ベンチマーク、13 モデル Arena（`78` 回実行）
- [`docs/HUMAN_INPUT.md`](../HUMAN_INPUT.md): オプションの生体工学的カーソル移動・タイピング制御（`--human subtle|natural|casual`）
- [`docs/SECURITY.md`](../SECURITY.md): 脅威モデル、NTFS ACL、v2 HMAC-SHA256、`WM_ENDSESSION` 保護、UIPI、CodeQL、Scorecard (`8.1/10`)、SLSA v1.0
- [`SKILL.md`](../../SKILL.md) | [`llms.txt`](../../llms.txt) | [`CONTRIBUTING.md`](../../CONTRIBUTING.md) | [Glama MCP ディレクトリ](https://glama.ai/mcp/servers/Apartman36/skydesk) | [MIT ライセンス](../../LICENSE)
