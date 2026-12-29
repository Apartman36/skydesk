<p align="center">
  <a href="../../README.md">English</a> | <a href="../../README.zh-CN.md">简体中文</a> | <a href="README.ru.md">Русский</a> | <b>日本語</b>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/skydesk-banner.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/skydesk-banner-light.png">
    <img src="../../docs/assets/skydesk-banner.png" alt="SkyDesk: 222 KB ネイティブ Windows コンピュータ操作 MCP・CLI ドライバー" width="100%">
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
  <b>Claude Code・Codex・Cursor・LM Studio・Antigravity 向けネイティブ Windows GUI ドライバー。</b><br>
  外部 pip 依存ゼロの <b>222 KB</b> ネイティブバイナリと Fluent 2 トレイ緊急停止パネルにより、ローカル実行と OpenSSH 経由のリモート Windows 操作を高速・安全に実現します。
</p>

<p align="center">
  <img src="../../docs/assets/skydesk-v51-demo.gif" alt="SkyDesk Fluent 2 Glass トレイ UI デモ: ダーク・ライト切替、Watch-Only 保護、Connect 設定、動作プレビュー" width="88%"><br>
  <sub>Fluent 2 Glass トレイ UI: Control / Watch only / Stop のワンクリック切替、Connect 設定画面、スクリーンショット自動非表示を搭載。</sub>
</p>

## クイックスタート

Python 3.11 以上（外部 pip パッケージ `0` 個）で動作します。初回呼び出し時に `--auto-init` が Windows 標準の `csc.exe` で `222 KB` のネイティブリスナーと Fluent 2 トレイを自動ビルド・起動します（ヘッドレス実行は `--no-tray`）。統合された `default` プロファイル（軽量 `7` ツール、`~1,249` tok）はクラウドモデルと 4B-35B ローカル VLM の両方にそのまま最適です。

**1. コーディングエージェントに自動セットアップさせる**（`npx skills add Apartman36/skydesk` または Claude Code / Codex / Cursor / Antigravity へ貼り付け）:

```text
Read https://raw.githubusercontent.com/Apartman36/skydesk/main/SKILL.md and set up SkyDesk locally, then verify with a screenshot.
```

**2. ワンライナー登録（Claude Code・Codex CLI `0.180.0+`）:**

```powershell
claude mcp add --scope user skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
codex mcp add skydesk -- uvx --from skydesk skydesk-mcp --local --auto-init
```

**Cursor** (`~/.cursor/mcp.json`)・**Antigravity** (`~/.gemini/config/mcp_config.json`)・**LM Studio** (`~/.lmstudio/mcp.json`):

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
<summary><strong>3. リモート SSH (macOS/Linux から Windows 操作)、複数台フリート、CLI、2 プロファイル (`default` | `full`)、`--fast` とオプトイン `--allow-launch`</strong></summary>

- **リモート OpenSSH（Session 0 分離を回避）:** 最初に `uvx skydesk init` を実行し、MCP 設定から `--local --auto-init` を外します。疎通確認は `uvx skydesk doctor` で実行できます。
- **並列 SSH フリート:** `--targets fleet.json` を指定すると、単一 MCP プロセスから複数台の Windows PC や VM を対象別 FIFO ロック・分離キャッシュで並列操作できます。
- **スタンドアロン CLI と互換エイリアス:** `pip install skydesk` または `pip install win-ssh-gui` でインストールします（`win-ssh-gui` は PyPI で公開中の公式互換エイリアスとして `skydesk` `v5.2.1` を導入し、`skydesk` / `skydesk-mcp` と後方互換の `win-ssh-gui` / `win-ssh-gui-mcp` CLI コマンド、`WIN_SSH_GUI_*` 環境変数、`win_gui_*` ツール名を提供）。
- **2 つのシンプルな MCP プロファイルとオプション:**
  - `default`（既定、`7` ツール、`4,997` 文字 / `~1,249` tok、`full` 比 `-70.5%`）: `win_gui_shot`、`win_gui_click`、`win_gui_type`、`win_gui_key`、`win_gui_focus`（`state="close"` 対応）、`win_gui_drag_scroll`、`win_gui_status`。圧縮 `e1..eN` 行（ショット当たり `-66%` トークン）、`coord_space="shot"` 既定、`expected_layout_hash`・`annotation_id` 自動付与、全プロファイル有効の `non_editable_element` ガード、必須 `reason` なしの設計です。
  - `full`（`--profile full`、`14` ツール、`16,914` 文字 / `~4,228` tok）: `ping`、`uia`（キャッシュ/差分）、`wait_for`、`click_uia`、個別 `drag`/`scroll`、`clipboard`、`batch` を追加。
  - `--fast`（トレイ `Fast`）: 低遅延ループ設定（`wait_ms=0`、`diff_bbox=true`、`if_changed_from="auto"`、`max_width=960`、`quality=60`、スティッキー ROI）。
  - `--allow-launch`（`SKYDESK_ALLOW_LAUNCH=1`、既定 OFF）: オプトインのネイティブ `win_gui_launch`（`CreateProcessW`）。UNC パスと 13 種の LOLBin（`powershell`、`cmd`、`mshta`、`rundll32` 等）をハードブロックします。
  - 旧 `--profile core|frontier|local-sgr|realtime` はサイレントエイリアスとして 100% 互換を維持します。

</details>

## ベンチマーク比較

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../../docs/assets/chart_v520_overview_dark.png">
    <source media="(prefers-color-scheme: light)" srcset="../../docs/assets/chart_v520_overview.png">
    <img src="../../docs/assets/chart_v520_overview.png" alt="SkyDesk v5.2.1 と DeskDive v0.5.2、Windows-MCP 0.9.1 の比較: サイズ、MCP トークン、ローカル VLM 成功率、OpenSSH" width="100%">
  </picture>
</p>

| 項目 | **SkyDesk v5.2.1** | DeskDive v0.5.2 (Rust) | Windows-MCP 0.9.1 (Python) |
| :--- | :--- | :--- | :--- |
| **サイズと依存** | **222 KB**（pip 依存 `0`、88x / 714x 小型） | 19.55 MB（依存 `0`） | 158.10 MB（83 パッケージ） |
| **MCP トークン消費** | **~1,249 tok** (`default`, `7` 種) / **~4,228** (`full`, `14`) | ~7,309 tok（6 ツール） | ~7,812 tok（21 ツール） |
| **1440p 撮影 / UIA** | **139 ms** / 初回 **21 ms**（キャッシュ **6.4 ms**） | 248 ms / 52 ms（キャッシュなし） | 354 ms / 333 ms（キャッシュなし） |
| **3 モデル実機 Arena** | **7/9 (78%)**、`362.5K` tok、`44` 呼出 | 3/9 (33%)、`1,032.6K` tok | 7/9 (78%)、`652.3K` tok、`66` 呼出 |
| **4B-35B ローカル VLM** | **`0/3 -> 2/3`** T4（44 回 A/B `58.3% -> 75.0%`、エラー `-81%`） | 標準スキーマ (T4 FAIL) | 標準スキーマ (T4 FAIL) |
| **OpenSSH Session 0** | **PASS**（ローカル + 並列 SSH フリート） | FAIL (`os error 5`) | FAIL（空の `WinDisc`） |

同一の Windows 11 Pro 実機で計測（`Ryzen 7 8700F`、`RTX 5060 Ti 16 GB`、`2560x1440`、`227/227` テスト合格、Windows Defender 脅威検出 `0` 件、アイドル CPU `0.06-0.17%`）。5 モデル・44 回の実機 A/B テストでは、圧縮 `e1..eN` 行と `non_editable_element` ガードによりローカル VLM の通過率が `58.3% -> 75.0%`（`7/12 -> 9/12`）へ向上しツールエラーが `-81.3%`（`16 -> 3`、`T4_chrome_form` は `0/3 -> 2/3`）減少しました。また必須 `reason` 削除のアブレーションで `Qwen3.5-4B` が `2/4 -> 3/4` へ改善し `T2_notepad` のトークンを `-48.5%` 削減しました。JIS 配列・日本語 IME 環境でも `ensure_en_layout` によりホットキー送信時のみ安全に EN-US へ切り替えて復元し、日本語テキストは Unicode `SendInput` で正確に入力します。トレードオフ: ローカル起動速度（`39.6 ms` 対 `52.6 ms`）とアイドル RAM（`16.1 MB` 対 トレイ展開時 `37.3-38.6 MB`）では DeskDive が有利ですが、1440p 負荷時のピーク RAM は SkyDesk が 30% 低減します（`87.2 MB` 対 `124.1 MB` WS）。詳細は [`docs/BENCHMARKS.md`](../BENCHMARKS.md) を参照してください。

## 適している用途・向いていない用途

- **向いている用途:** Claude Code・Codex (`0.180.0+`)・Cursor・LM Studio・Antigravity から Windows ネイティブ速度（1440p `139 ms` / UIA キャッシュ `6.4 ms`）と `6x` 低い MCP トークン消費（`~1,249` tok）でデスクトップや OpenSSH 経由のリモート Windows を操作したい場合、JIS IME 環境での確実なホットキー入力やオプトイン `--allow-launch` が必要な場合。
- **向いている用途:** コンシューマー GPU 上で 4B-35B ローカル VLM を動かし、圧縮 `e1..eN` 行と `non_editable_element` 保護（Chrome フォーム `0/3 -> 2/3`、全体 `58.3% -> 75.0%`）で高精度に GUI 自動化したい場合。
- **向いていない用途:** チャット欄や音声会話ループを内蔵したコンシューマー向け常駐アシスタントを求めている場合。
- **向いていない用途:** UAC や管理者権限ウィンドウを自動操作したい場合（設計上 Medium Integrity UIPI でフェイルクローズ）、ローカル `csc.exe` 実行を制限する厳格な Smart App Control 環境、または macOS/Linux 自体の GUI 自動化（macOS/Linux は SSH/MCP 制御クライアントとして対応）。

## セキュリティとプライバシー

- **常に人間の操作が最優先:** マウスを `40 px` 以上動かす（読み取り専用ショットで解除されない 15 秒間の操作後テイクオーバー監視）、`Ctrl+Alt+Pause` / `Ctrl+Alt+Backspace` を押す、またはトレイで `Watch only` / `Stop`（`clipboard(get)` と `shutdown` も遮断、TCP リモート解除なし）を選ぶだけで即時停止できます。
- **強化された実行保護と監査可能なビルド:** `win_gui_launch` はオプトイン（`--allow-launch`）で UNC パスと 13 種の LOLBin をハードブロックし、SkyDesk 自身のコントロールパネル操作も遮断・非表示化（`target_self_blocked`）します。8 本の可読な C# ソースからローカルビルド（`226,816 B`、pip 依存 `0`、Defender 検出 `0` 件）、ループバック限定 v2 相互 HMAC-SHA256、`WDA_EXCLUDEFROMCAPTURE`、パスワード欄・機密クリップボード保護を備えています。

[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)

## 技術ドキュメント

- [`docs/SPEC.md`](../SPEC.md): JSON プロトコル、CLI オプション、`default`（`7` ツール）と `full`（`14` ツール）プロファイル、`--fast`、`--allow-launch`、エラーコード一覧
- [`docs/BENCHMARKS.md`](../BENCHMARKS.md): `v5.2.1` 44 回実機 A/B テストと `reason` アブレーション、RTX 5060 Ti トレース、詳細ベンチマーク、13 モデル Arena
- [`docs/HUMAN_INPUT.md`](../HUMAN_INPUT.md): オプションの生体工学的カーソル移動・タイピング制御（`--human subtle|natural|casual`）
- [`docs/SECURITY.md`](../SECURITY.md): 脅威モデル、UNC/LOLBin 起動保護、`SelfPid` 遮断、15 秒マウステイクオーバー、v2 HMAC-SHA256、UIPI、CodeQL、Scorecard (`8.1/10`)、SLSA v1.0
- [`SKILL.md`](../../SKILL.md) | [`llms.txt`](../../llms.txt) | [`CONTRIBUTING.md`](../../CONTRIBUTING.md) | [Glama MCP ディレクトリ](https://glama.ai/mcp/servers/Apartman36/skydesk) | [MIT ライセンス](../../LICENSE)
