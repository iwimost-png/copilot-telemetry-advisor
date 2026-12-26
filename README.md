# Copilot Telemetry Advisor（完全ノンコンテナ Windows 構成）

GitHub Copilot（VS Code Chat / Copilot CLI）の OpenTelemetry（OTel）テレメトリを、**Docker・WSL2 を一切使わず Windows 環境のみで安全に収集・浄化・蓄積**し、現行の `copilot-instructions.md` や `SKILL.md`、モデル使い分け方針に対する改善提案を AI で定期生成するための軽量プラットフォームです。

---

## 特徴とライセンス方針

使用する OSS はすべて **寛容型ライセンス（MIT / Apache 2.0 / BSD / Public Domain）のみ** を採用しています（Docker Desktop・AGPL・SSPL 系ツール不使用）。

| 層 | 技術 / コンポーネント | ライセンス |
| :--- | :--- | :--- |
| 1. 収集層 | VS Code GitHub Copilot Chat / Copilot CLI（OTLP/HTTP 出力） | — |
| 2. 浄化・受信層 | OpenTelemetry Collector Contrib Windows 単一バイナリ（`otelcol-contrib.exe`） | Apache 2.0 |
| 3. 蓄積・検索層 | SQLite（WAL モード + FTS5）＋ `Microsoft.Data.Sqlite` | Public Domain / Apache 2.0 / MIT |
| 4. 抽出・改善提案層 | C# / .NET 10 LTS コンソールアプリ（`Microsoft.Extensions.AI` 等） | MIT |
| 5. 可視化層（ハイブリッド UI） | 単一オフライン HTML レポート ＋ 軽量 ASP.NET Core Minimal API Web UI ＋ ローカル同梱 `Chart.js`（CDN 不要、[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)） | MIT |

---

## セキュリティ・集計上の厳守事項

- **外部非公開・Direct TLS 1.3 保護**: OTel Collector の受信口は既定で `127.0.0.1:4318`（ローカル限定）、ローカル Web UI（`serve`）は既定で `127.0.0.1:5000` のみにバインド。社内集約サーバ運用時は Direct TLS オーバーレイ（[otel-collector/config.tls.yaml](otel-collector/config.tls.yaml) ＋ [scripts/setup-server-tls.bat](scripts/setup-server-tls.bat)）により、リバースプロキシ・OpenSSL なしで **TLS 1.3（既定強制・`-TlsMinVersion 1.2` で TLS 1.2 互換フォールバック可）** 暗号化通信・Windows ファイアウォール送信元サブネット制限・秘密鍵 NTFS ACL 制限を一括構成します。また Phase 4 Web UI（`serve`）も `--tls-cert` / `--tls-key` による HTTPS（TLS 1.3 既定）に対応しています。
- **事前マスキング＋多層防御（Defense-in-Depth）**: JSONL 出力前に OTel Collector の `transform` プロセッサで `ghp_*` / `github_pat_*` / `sk-*` / `Bearer *` / `Basic *` / AWS・Google・Slack キー / Azure SAS `sig=` / 秘密鍵 / URL 認証情報 / 接続文字列パスワード（クォート付き含む）等を `[REDACTED]` に置換（Span Attributes / Span Events / Status Message のすべてを対象）。さらに C# 側の `SecretRedactor` により、SQLite 取り込み時および LLM 送信直前（リポジトリ指示書・Skill 含む）にも二重にマスキングを実施します。
- **肥大化防止**: `gen_ai.tool.definitions` 属性を削除した上で、サイズ・世代・日数ローテーション付き JSONL へ保存。
- **機密・収集データの非追跡**: `.env`、`data/`、`tools/`、`output/`、`dist/`、`certs/`、`*.pfx`、`*.key` は `.gitignore` で除外。
- **メトリクス二重計上防止（Phase 2）**: トークン集計は `gen_ai.operation.name == "chat"` のスパンのみを対象とし、親スパン `invoke_agent` との二重計上を防止。
- **トークン加重キャッシュヒット率（Phase 2）**: `SUM(cache_read_input_tokens) / SUM(input_tokens) * 100` で算出。
- **可視化層の安全性（Phase 4）**: チーム共有用単一 HTML レポートにはチャット本文・ツール入出力・セッション ID 等の個人識別子を一切出力せず、ローカル Web UI は `Mode=ReadOnly`（WAL 併用・書き込み非競合）＋ 厳格な CSP / XSS 無害化（`textContent` ベース DOM 構築＆ホワイトリスト Markdown レンダリング）を徹底。

---

## ディレクトリ構成

```text
copilot-telemetry-advisor/
├── otel-collector/
│   ├── config.yaml                     # OTLP HTTP 受信・マスキング・属性削除・JSONL ローテーション設定
│   ├── config.tls.yaml                 # Direct TLS 1.3 オーバーレイ設定（min/max 1.3 / config.yaml と併用）
│   └── config.tls12-compat.yaml        # 任意 TLS 1.2 互換オーバーレイ（-TlsMinVersion 1.2 指定時に自動適用）
├── docs/
│   ├── guides/                         # HTML 導入・運用手順書（図解＆実キャプチャ付き）
│   │   ├── admin-server-guide.html     # 管理者（サーバ）導入・運用手順書
│   │   ├── client-user-guide.html      # 利用者（クライアント）導入・設定手順書
│   │   └── images/                     # 手順書用 注釈付きキャプチャ画像一式
│   ├── vscode-settings.example.json    # VS Code ユーザー設定テンプレート
│   ├── copilot-cli-otel.md             # Copilot CLI 環境変数ガイド
│   └── examples/                       # HTML サンプル出力集 (index.html) ・HTML レポート実例・生サンプル一式
├── scripts/
│   ├── setup-otelcol.ps1               # otelcol-contrib.exe 取得・SHA256 検証・config validate・Windows サービス登録
│   ├── setup-server-tls.bat / .ps1     # 社内集約サーバ向け Direct TLS 1.3 1クリック構築（CA/SAN証明書・FW・配布キット生成）
│   ├── run-phase2.bat / .ps1           # Phase 2 一括バッチ（build -> ingest -> 自動パージ -> analyze -> stats）
│   ├── run-phase2-to-4.bat / .ps1      # Phase 2〜4 一括バッチ（ingest -> analyze -> AI advise -> HTML report -> stats / 任意 serve）
│   ├── test-otlp.ps1                   # 擬似 OTLP トレース送信＆TLS 1.3・マスキング・属性除去の自動検証
│   └── client/
│       └── install-client.bat / .ps1   # 利用者 PC 向け 1 クリック設定（CA 登録・NODE_EXTRA_CA_CERTS・VS Code・CLI・TLS 1.3 疎通確認）
├── tools/                              # (.gitignore) 取得した otelcol-contrib.exe の配置先
├── data/                               # (.gitignore) raw JSONL および SQLite DB の保存先
├── output/                             # (.gitignore) 分析 JSON・改善レポート出力先
├── dist/                               # (.gitignore) 生成された client-setup 配布パッケージ
└── src/                                # .NET 10 CLI ソリューション（Phase 2〜4）
```

---

## Phase 1: セットアップ・Windows サービス登録・疎通検証手順

### 1. `otelcol-contrib.exe` の導入と Windows サービス登録（推奨：管理者 PowerShell）

**管理者として起動した PowerShell** でリポジトリ直下に移動し、以下を実行します。

```powershell
.\scripts\setup-otelcol.ps1 -RegisterService
```

> **OneDrive 配下にリポジトリを置いている場合の推奨オプション**  
> OneDrive 同期フォルダ配下で常駐サービスが JSONL の書き込み・ローテーションを行うと、同期ロックが発生することがあります。安定運用する場合は `-DataDir` に OneDrive 外のローカルパスを指定することを推奨します（例：`C:\ProgramData\copilot-telemetry-advisor\raw`）。
>
> ```powershell
> .\scripts\setup-otelcol.ps1 -RegisterService -DataDir "C:\ProgramData\copilot-telemetry-advisor\raw"
> ```

このスクリプトは以下を一括で実行します：
1. GitHub 公式リリースから `otelcol-contrib`（Windows amd64）を取得し、SHA-256 チェックサムを検証して `tools\otelcol\otelcol-contrib.exe` に展開
2. `otel-collector\config.yaml` を `otelcol-contrib.exe validate` で構文・コンポーネント検証
3. Windows ネイティブサービス `CopilotOtelCollector` を登録（障害時自動再起動設定＋サービス専用環境変数 `COPILOT_OTEL_OUTPUT_PATH` を注入）し、起動・ポート待受（`127.0.0.1:4318`）を確認

#### フォアグラウンド実行だけで試す場合（管理者権限不要）

```powershell
# 1. バイナリ取得＆設定検証のみ
.\scripts\setup-otelcol.ps1

# 2. フォアグラウンド起動
$env:COPILOT_OTEL_OUTPUT_PATH = "$PWD\data\raw\traces.jsonl"
.\tools\otelcol\otelcol-contrib.exe --config=".\otel-collector\config.yaml"
```

### 2. マスキング・疎通自動検証

Collector（Windows サービスまたはフォアグラウンド）が起動している状態で実行します：

```powershell
.\scripts\test-otlp.ps1

# Direct TLS 1.3 (HTTPS) の接続先と公開 CA 証明書を明示指定して検証する場合
.\scripts\test-otlp.ps1 `
  -Endpoint "https://copilot-otel.corp.local:4318/v1/traces" `
  -CaCertPath "C:\ProgramData\copilot-telemetry-advisor\certs\ca.crt" `
  -RequireTls13
```

ダミーの `ghp_` / `github_pat_` / `sk-proj-` / `Bearer` / AWS キー / パスワードおよび `gen_ai.tool.definitions` を含む擬似トレース（`invoke_agent` → `chat` / `execute_tool` 構成）を `http://127.0.0.1:4318/v1/traces`（Direct TLS サービス構成時は `https://` ＋ `ca.crt` ＋ TLS 1.3 要件を自動検出）へ送信し、出力 JSONL 内で以下がすべて成立することを自動検証します：
- Direct TLS 構成時に **TLS 1.3** でハンドシェイクが成立すること（`-RequireTls13` 指定またはサービス既定時）
- 送信トレースが JSONL へ書き出されること
- 生のダミー機密文字列が一切残存しないこと
- Span Attributes / Span Events / Status Message の機密値が `[REDACTED]` へ置換されていること
- `gen_ai.tool.definitions` 属性が除去されていること
- 通常単語（例：`task-implementation-guide-v2`）が誤爆マスクされないこと
- トークン集計用属性（`gen_ai.operation.name`, `gen_ai.usage.input_tokens`, `gen_ai.usage.cache_read.input_tokens`）が欠損なく保持されていること

### 3. VS Code / Copilot CLI の設定

1. VS Code でユーザー設定（`settings.json`）を開き、`docs/vscode-settings.example.json` の内容を追加します。
2. VS Code をリロード（または再起動）し、Copilot Chat でテスト会話を行うと `traces.jsonl` にトレースが蓄積されます。
3. Copilot CLI を併用する場合は `docs/copilot-cli-otel.md` を参照してください。

### 4. チーム集約サーバ（Direct TLS 1.3 / HTTPS）構成で導入する場合

複数名の開発者 PC から 1 台の収集サーバへ暗号化（HTTPS / **TLS 1.3 既定強制**）で集約する場合は、**OpenSSL・リバースプロキシ不要の 1 クリック構築スクリプト**を利用します：

```powershell
# 管理者 PowerShell またはエクスプローラでダブルクリック（UAC 自動昇格あり・TLS 1.3 既定）
.\scripts\setup-server-tls.bat

# 社内 FQDN と許可サブネットを明示指定する場合（TLS 1.3 強制）
.\scripts\setup-server-tls.ps1 `
  -ServerHost "copilot-otel.corp.local" `
  -AllowedSubnets "192.168.10.0/24,10.20.0.0/16"

# Windows 10 SChannel 等のレガシー TLS 1.2 クライアント互換も必要な場合（TLS 1.3 優先＋TLS 1.2 許可）
.\scripts\setup-server-tls.ps1 `
  -ServerHost "copilot-otel.corp.local" `
  -TlsMinVersion 1.2
```

1. プライベートルート CA（`ca.pfx` / `ca.crt`）およびホスト名・FQDN・LAN IPv4 を含む SAN サーバ証明書（`server.crt` / `server.key`、RSA 2048/3072/4096・`-KeySize` 指定可）を `C:\ProgramData\copilot-telemetry-advisor\certs\` に自動生成し、秘密鍵の NTFS アクセス権を `SYSTEM` / `Administrators` に限定します（既存 PEM 証明書を使う場合は `-ExistingCertPath` / `-ExistingKeyPath` / `-ExistingCaCertPath` を指定可能）。
2. `otel-collector/config.yaml` ＋ `otel-collector/config.tls.yaml` を重ねて検証・Windows サービス登録し、`0.0.0.0:4318`（**TLS 1.3 専用: `min_version: "1.3"`, `max_version: "1.3"`**。`-TlsMinVersion 1.2` 指定時のみ `config.tls12-compat.yaml` を重ねて TLS 1.2+ 互換化）で待ち受けます。
3. Windows ファイアウォール受信ルールを作成し、TCP 4318 を社内プライベートサブネット（既定 RFC1918）からのみ許可します。
4. 配布用フォルダ `dist\client-setup\`（`install-client.bat` / `install-client.ps1` / `copilot-otel-ca.crt` / `client-config.json`）を生成します。各開発者は共有された `install-client.bat` をダブルクリック（管理者権限不要）し、VS Code を完全再起動するだけで導入が完了します。
5. 末尾で `scripts/test-otlp.ps1` を HTTPS（`-CaCertPath` ＋ `-RequireTls13` 付き）で自動実行し、TLS 1.3 ハンドシェイク・機密マスキング・JSONL 保存まで一括検証します。

### サービス管理コマンド（管理者 PowerShell）

```powershell
# 状態確認
Get-Service -Name CopilotOtelCollector

# 設定変更後の再検証＆再起動
.\scripts\setup-otelcol.ps1
Restart-Service -Name CopilotOtelCollector

# サービス停止・登録解除
.\scripts\setup-otelcol.ps1 -UnregisterService
```

---

## Phase 2: JSONL 取り込み・SQLite 蓄積・非効率セッション抽出 CLI（.NET 10 LTS）

### 前提条件
- `.NET 10 LTS SDK`（`dotnet --list-sdks` で `10.0.x` が表示されること）

### 一括バッチ実行（`scripts/run-phase2.bat` / `scripts/run-phase2.ps1`）

Phase 3 の LLM API を呼び出さずに、**1 回のビルド → `ingest` → 自動パージ（`--purge-expired`）→ `analyze`（`analysis-*.json` / `summary-*.md` 生成）→ `stats`** をまとめて実行するバッチスクリプトを用意しています。

```powershell
# 基本実行（CopilotOtelCollector サービス設定の RawDir を自動検出し、直近 7 日間を集計）
.\scripts\run-phase2.bat

# 出力先・VACUUM・Phase 4 単一 HTML レポート同時出力を指定して実行
.\scripts\run-phase2.ps1 `
  -DbPath "C:\ProgramData\copilot-telemetry-advisor\telemetry.db" `
  -OutDir ".\output" `
  -Days 7 `
  -Vacuum `
  -HtmlOut ".\output\team-report.html"

# 事前 publish 済みバイナリで高速実行＋ログ保存（タスクスケジューラ等での定期実行向け）
.\scripts\run-phase2.bat `
  -ExePath "C:\ProgramData\copilot-telemetry-advisor\bin\CopilotTelemetryAdvisor.Cli.exe" `
  -DbPath "C:\ProgramData\copilot-telemetry-advisor\telemetry.db" `
  -OutDir "C:\ProgramData\copilot-telemetry-advisor\output" `
  -Vacuum `
  -LogFile "C:\ProgramData\copilot-telemetry-advisor\logs\phase2-batch.log"
```

主なオプション：`-RawDir` / `-DbPath` / `-OutDir` / `-Days` / `-From` / `-To` / `-TopPercent` / `-Baseline` / `-RetentionDays` / `-SkipPurge` / `-Vacuum` / `-SkipStats` / `-HtmlOut` / `-AdvicePath` / `-NoAdvice` / `-ExePath` / `-NoBuild` / `-Configuration` / `-ServiceName` / `-LogFile` / `-PauseOnExit`。

### サブコマンド一覧

リポジトリ直下から `dotnet run --project src/CopilotTelemetryAdvisor.Cli -- <command>` で実行できます。設定の既定値は [appsettings.json](src/CopilotTelemetryAdvisor.Cli/appsettings.json) にあり、`appsettings.Local.json` / `.env` / 環境変数（`CTA_RAW_DIR`, `CTA_DB_PATH`, `CTA_OUTPUT_DIR`, `CTA_RETENTION_DAYS`, `CTA_ALLOWED_REPOSITORIES`, `CTA_ADVICE_MODE`）/ CLI オプションで上書き可能です。

#### 1. `ingest`（JSONL の冪等差分取り込み）
OTel Collector が出力した JSONL ファイル群（ローテーション済みファイルおよび `.jsonl.gz` 圧縮アーカイブ含む）を SQLite（WAL モード＋FTS5）へ取り込みます。`trace_id` + `span_id` の一意制約およびファイル先頭ハッシュ＋バイトオフセット管理により、何度実行しても重複しません。取り込み時に C# 側でも多層防御の機密マスキング（`Ingest.EnableDefenseInDepthRedaction`）を適用します。

```powershell
# 既定パス（./data/raw -> ./data/telemetry.db）から取り込み
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- ingest

# OneDrive 外の DataDir を指定して取り込み（保持期限超過データの自動パージ付き）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- ingest `
  --raw-dir "C:\ProgramData\copilot-telemetry-advisor\raw" `
  --db ".\data\telemetry.db" `
  --purge-expired --retention-days 90
```

#### 2. `analyze`（メトリクス集計・横断分析・ベースライン比較・指示書行別効き目集計・非効率セッション上位抽出）
指定期間の `gen_ai.operation.name == "chat"` スパンのみを対象にモデル別トークン数・トークン加重キャッシュヒット率・応答レイテンシ（平均 / P95）・クライアント別利用状況を集計します。さらに全セッション横断の統計（健全 vs 非効率比較、4 ルール該当分布、ツールカテゴリ別集計、**複数セッション横断の再発ツールエラークラスタ**、**Skill / Prompt / Agent / 指示書の利用シグナル観測**）を算出し、4 ルールで上位 5〜10%（既定 10%）のセッションを抽出します。

`--baseline` を指定すると、前回 `analysis-*.json` または直前の同期間 DB ウィンドウ（`--baseline auto`）と比較し、KPI 変化および**前回から未解消・悪化している再発ツールエラー**を可視化します。また `--repo <dir>` を指定すると、対象リポジトリの指示書（`copilot-instructions.md` / `*.instructions.md` / `AGENTS.md`）や `SKILL.md` の**各ルール行（ファイル名:行番号）ごとにテレメトリと決定論的に照合**し、遵守（`followed`）・違反（`violated`）・混在（`mixed`）・未観測（`unobserved`）・抽象方針（`semantic_only`）を集計して `analysis-*.json` / `summary-*.md` に出力します。

```powershell
# 直近 7 日間を分析し output/ に JSON + Markdown サマリーを出力（前回比＋指示書行別効き目付き）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- analyze `
  --days 7 --baseline auto --repo "C:\path\to\target-repo"

# 期間・上位抽出率・明示的な過去ベースライン JSON を指定
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- analyze `
  --from 2026-11-26 --to 2026-12-03 --top-percent 10 `
  --baseline .\output\analysis-20261119_to_20261126.json --out-dir .\output
```

出力ファイル：
- `output/analysis-<from>_to_<to>.json`（Phase 3 AI 改善提案への入力となる構造化 JSON：横断集計・ベースライン比較・行別効き目照合結果含む）
- `output/summary-<from>_to_<to>.md`（全体 KPI・前回比・モデル別／クライアント別集計・再発ツールエラークラスタ・指示書行別効き目サマリー・抽出セッション一覧）

> **特定ワークスペース（リポジトリ）のみを分析対象に絞りたい場合**  
> VS Code 側の `github.copilot.chat.otel.*` 設定はアプリケーション共通（ワークスペース別設定不可）のため、利用者側の手順を変えずに対象リポジトリだけ集計・レポート・Web UI 表示したい場合は、[appsettings.json](src/CopilotTelemetryAdvisor.Cli/appsettings.json)（または `appsettings.Local.json`）の `Analysis.AllowedRepositories`、または `.env` / 環境変数 `CTA_ALLOWED_REPOSITORIES`（カンマ／セミコロン区切り）に許可リポジトリを指定します（空配列 `[]` のままなら全リポジトリ対象）。  
> 指定形式は HTTPS/SSH URL（例: `https://github.com/my-org/target-repo`）、`org/repo`、リポジトリ名、ワイルドカード（例: `my-org/*`）に対応し、Copilot OTel の `github.copilot.git.repository` / `copilot_chat.repo.remote_url` 等でセッション単位に照合します。

#### 3. `stats`（SQLite DB の稼働統計・容量確認）
DB / WAL ファイルサイズ、ジャーナルモード、追跡済みファイル数、総セッション／スパン／エラー数、収集期間、全体トークン・加重キャッシュ率、クライアント・上位モデル内訳を確認できます（`--json` で機械可読 JSON 出力にも対応）。

```powershell
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- stats
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- stats --json
```

#### 4. `purge`（保持期間超過レコードの削除・最適化）
保持日数（既定 90 日）より古いセッション・スパン・ツール呼び出しを削除し、FTS5 インデックスも整合的に更新します。

```powershell
# まず影響件数のみ確認（ドライラン）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- purge --retention-days 90 --dry-run

# 実削除＋WAL チェックポイント＆VACUUM でファイルサイズ回収
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- purge --retention-days 90 --vacuum
```

#### 5. `search`（チャット本文の全文検索：FTS5 trigram）
SQLite FTS5（`trigram` トークナイザー／2文字以下は `LIKE` 自動フォールバック）でマスク済みチャット本文・エラーメッセージを高速検索できます。`--session` / `--op` / `--from` / `--to` による絞り込みおよび `--json` 出力に対応しています。

```powershell
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- search --query "テスト失敗" --limit 20

# セッション・操作種別・期間で絞り込み（JSON 出力）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- search `
  --query "エラー" --op chat --from 2026-11-26 --to 2026-12-03 --json
```

### テスト実行

```powershell
dotnet test src/CopilotTelemetryAdvisor.sln
```

---

## Phase 3: AI 改善提案ジェネレーター (`advise` / `weekly` サブコマンド)

Phase 2 で抽出した構造化 JSON（`output/analysis-*.json`）と、対象リポジトリ配下の `.github/copilot-instructions.md`・`AGENTS.md`・`.github/instructions/**/*.instructions.md`・`.github/agents/**/*.agent.md`・`.github/prompts/**/*.prompt.md`・`**/SKILL.md` を突き合わせ、LLM 呼び出し前に以下の**決定論的な静的診断 ＆ 行別効き目照合**を実施した上で、コンテキストを文字数予算内に自動最適化して週次改善レポート（Markdown）を生成します：

- **ハイブリッド行別効き目分析（決定論照合 ＋ LLM 意味判定）**: コマンド・必須フラグ・ツール名・ファイルパス・コード識別子を含む具体的なルール行は決定論的に機械照合（`followed` / `violated` / `mixed` / `unobserved`）し、具体的なアンカーを持たない抽象判断ルール（`semantic_only`）は健全・非効率バランスの代表セッション行動ダイジェストと共に LLM へ渡して意味判定を実施。`advice-*.md` には **ハイブリッド行別効き目分析表（`ファイル:行` 単位）** と決定論照合サマリー付録が出力されます（`advise --db <path>` または `analyze --repo` 済み JSON 経由で全セッション照合に対応）。
- **肥大化検出**: 常時注入指示書（`copilot-instructions.md` / `AGENTS.md` / 広域 `applyTo`）の個別・合計文字数／行数／推定トークンおよび大型 `SKILL.md` を自動検出
- **重複・競合検出**: 日本語・英語対応の正規化ルール行一致・4-gram 類似度・重複見出し・同一 Skill 名・`applyTo` 重複を検出
- **死蔵 Skill の可視化**: 全セッションのツール呼出・ファイル読込・スラッシュコマンド・エージェントメンション（システムプロンプトを除外して誤検出防止）と突き合わせ、期間内観測 0 回の Skill / Prompt / Agent を死蔵候補として抽出（`description` 不備等の原因ヒント付き）
- **ベースライン比較（`--baseline <path|auto>`）**: 前回期間から継続・悪化している「何度言っても直らないツールエラー」を最優先対象として強調
- **2 段階呼び出しモード（`--two-stage` / `--advice-mode TwoStage` / `CTA_ADVICE_MODE=TwoStage`）**: 既定の 1 段階（`SingleStage`）に加え、**Stage 1（既存資産の棚卸し・行別効き目診断・肥大/重複整理・死蔵 Skill 判定）→ Stage 2（Stage 1 の整理方針に沿った再発エラー根絶・新規 Skill 候補・モデル最適化）** に分割して深い分析を行うオプションを提供

LLM 呼び出し口は `Microsoft.Extensions.AI` の `IChatClient`（MIT ライセンス）で抽象化しており、設定で切り替えられます。また、`Advice.RedactPromptSecrets`（既定 `true`）によりリポジトリ指示書や分析データ内の機密文字列を送信直前に自動マスクし、一時的な HTTP 429 / 5xx / タイムアウトに対しては指数バックオフ＋ジッター（`Retry-After` 考慮）で自動リトライします（`Advice.MaxRetries` / `Advice.RetryBaseDelayMs` / `Advice.RequestTimeoutSeconds` で調整可能）。

### 1. 接続先設定（`.env` または `appsettings.Local.json`）

`.env.example` を `.env` にコピーし、利用するプロバイダーを設定してください（`.env` は `.gitignore` 対象です）。

- **OpenAI 互換 API（OpenAI / LiteLLM / Ollama 等）**:
  ```env
  CTA_LLM_PROVIDER=OpenAICompatible
  CTA_OPENAI_ENDPOINT=https://api.openai.com/v1
  CTA_OPENAI_API_KEY=sk-...
  CTA_OPENAI_MODEL=gpt-4.1-mini
  # 2段階分析を既定にする場合:
  # CTA_ADVICE_MODE=TwoStage
  ```
  ※ `http://localhost:11434/v1`（Ollama 等）のようなループバック接続の場合は `CTA_OPENAI_API_KEY` を空のままでも動作します。

- **Azure OpenAI Service**:
  ```env
  CTA_LLM_PROVIDER=AzureOpenAI
  CTA_AZURE_OPENAI_ENDPOINT=https://your-resource.openai.azure.com/
  CTA_AZURE_OPENAI_API_KEY=...
  CTA_AZURE_OPENAI_DEPLOYMENT=gpt-4.1-mini
  ```

- **ローカル CLI 実行（Copilot CLI 等、`.env` または `appsettings.Local.json` で指定）**:
  `CTA_LLM_PROVIDER=CopilotCli`（または `Advice.Provider = "CopilotCli"`）とし、`CTA_COPILOT_CLI_EXECUTABLE` / `CTA_COPILOT_CLI_ARGUMENTS` / `CTA_COPILOT_CLI_TIMEOUT_SECONDS`（または `Advice.CopilotCli.*`）を設定します。

### 2. 事前プロンプト確認（API キー不要のドライラン）

LLM へ送信する前に、静的診断結果・行別効き目マトリクス・コンテキスト圧縮後のプロンプト内容（2 段階モード時は Stage 1 / Stage 2 両方）・参照されたファイル・推定トークン数を確認できます。

```powershell
# 1段階（標準）のプロンプトプレビュー
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise `
  --repo "C:\path\to\target-repo" `
  --baseline auto `
  --dry-run-prompt

# 2段階モード（Stage 1 資産整理 → Stage 2 課題対策）のプロンプトプレビュー
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise `
  --repo "C:\path\to\target-repo" `
  --baseline auto `
  --two-stage `
  --dry-run-prompt
```

### 3. AI 改善提案レポートの生成

```powershell
# output/ 配下の最新 analysis-*.json を自動選択し、対象リポジトリと突き合わせて提案を生成
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise `
  --repo "C:\path\to\target-repo"

# ベースライン比較＋2段階呼び出し（資産整理 → 課題対策）で生成する場合
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise `
  --input .\output\analysis-20261126_to_20261203.json `
  --baseline .\output\analysis-20261119_to_20261126.json `
  --repo "C:\path\to\target-repo" `
  --two-stage `
  --provider AzureOpenAI `
  --model gpt-4.1-mini `
  --out .\output\weekly-advice.md
```

### 4. ワンショット週次パイプライン（`weekly` サブコマンド）

`ingest` →（任意で `--purge-expired`）→ `analyze`（`--baseline auto` で直前同期間と比較可、`--repo` で行別効き目照合付き）→ `advise`（`--two-stage` 可）を 1 コマンドで連続実行できます。タスクスケジューラ等での週次定期実行に便利です。

```powershell
# 直近 7 日間の取り込み・前回比分析・2段階 AI 改善提案を一括実行
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- weekly `
  --days 7 --baseline auto --two-stage --repo "C:\path\to\target-repo" --purge-expired

# LLM API を呼ばずにプロンプトプレビュー確認までを一括実行
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- weekly `
  --days 7 --baseline auto --two-stage --repo "C:\path\to\target-repo" --dry-run-prompt
```

生成されるレポートには以下が含まれます：
1. エグゼクティブサマリー（根拠メトリクス・前回比・セッション ID 付きボトルネック Top 3）
2. 既存 `copilot-instructions.md` / `SKILL.md` の健全性診断・**ハイブリッド行別効き目分析表（`ファイル:行` 単位）**・肥大／重複削減の差分案および**死蔵 Skill の棚卸し判定表**（維持 / 発火改善 / 統合 / 廃止候補）
3. 何度言っても直らない再発ツールエラー・手戻り作業に対する強制力のある検証手順と新規 `SKILL.md` / `.prompt.md` 候補
4. モデル使い分け・加重キャッシュヒット率改善ガイドライン見直し案
5. 優先アクションチェックリスト（P0 / P1）＋ 決定論的テレメトリ照合サマリー付録

---

## Phase 4: ハイブリッド可視化 UI（単一 HTML レポート ＋ 軽量 Web UI）

Langfuse 代替となる可視化機能を用途別の 2 層（完全オフライン・CDN 不使用・MIT ライセンス同梱 `Chart.js`）で提供します。

### 1. チーム共有用・単一オフライン HTML レポート生成（`report` / `--html-out`）

チャット本文・ツール引数/結果・個別セッション ID を一切含まない統計情報と AI 改善提案のみを、オフラインのブラウザ（Edge / Chrome）でそのまま開ける単一 `.html` ファイルとして生成します（ファイルサイズ約 220〜260 KB）。`--repo <dir>` を指定すると、プライバシー安全な**指示書・Skill 行別効き目サマリー（集計値・行番号・ルール抜粋のみ、ID/本文非掲載）**も併載されます。

```powershell
# SQLite を読み取り専用で集計し、output/ 配下の最新 advice-*.md も組み込んで単一 HTML を生成
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- report --days 7 --repo "C:\path\to\target-repo"

# 期間・AI 改善提案ファイル・出力先を明示指定（--no-advice で提案セクション省略も可能）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- report `
  --db .\data\telemetry.db `
  --from 2026-12-01 --to 2026-12-03 `
  --repo "C:\path\to\target-repo" `
  --advice .\output\advice-20261203.md `
  --out .\output\team-report.html

# analyze / weekly 実行と同時に単一 HTML を書き出すことも可能
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- analyze --days 7 --repo "C:\path\to\target-repo" --html-out .\output\team-report.html
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- weekly --days 7 --repo "C:\path\to\target-repo" --html-out .\output\team-report.html
```

### 2. 推進担当向け・ローカル Read-Only Web UI（`serve` サブコマンド・HTTPS TLS 1.3 対応）

SQLite に **`Mode=ReadOnly`**（WAL モード併用・`ingest`/`purge` 非競合）で接続し、既定でローカルホスト限定（`http://127.0.0.1:5000`）の軽量 ASP.NET Core Minimal API Web UI を起動します。`--repo <dir>` を指定すると、対象リポジトリの指示書・Skill に対するライブ行別効き目分析が有効になります（未指定時は `--reports-dir` 内の最新 `analysis-*.json` キャッシュを自動参照）。PEM 証明書（`--tls-cert` / `--tls-key`）を指定すると **HTTPS（既定 TLS 1.3 強制・HSTS 付与）** で待受可能です。

```powershell
# 127.0.0.1:5000 で起動（--repo でライブ行別効き目分析を有効化、--open でブラウザ自動起動）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- serve `
  --db .\data\telemetry.db `
  --port 5000 `
  --reports-dir .\output `
  --repo "C:\path\to\target-repo" `
  --open

# HTTPS (TLS 1.3 強制) で起動する場合（Direct TLS 構築時の PEM 証明書を再利用可能）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- serve `
  --db "C:\ProgramData\copilot-telemetry-advisor\telemetry.db" `
  --reports-dir .\output `
  --repo "C:\path\to\target-repo" `
  --port 5443 `
  --tls-cert "C:\ProgramData\copilot-telemetry-advisor\certs\server.crt" `
  --tls-key "C:\ProgramData\copilot-telemetry-advisor\certs\server.key" `
  --tls-min-version 1.3
```

Web UI には以下の 5 画面を備えています：
1. **Overview（KPI ダッシュボード）**: 期間（直近 7 日 / 30 日 / 全期間 / 任意期間）・モデル・クライアント・リポジトリ絞り込み、日別モデル別トークン消費＆加重キャッシュ率推移、Skill / MCP・ツール別利用回数＆エラー率ランキング
2. **Anomalies（非効率セッション一覧）**: 4 パターン（迷走ターン・ツール失敗連鎖・キャッシュ崩れ・モデル過剰選択）の種別フィルタ・ソート・クリックによる詳細画面遷移
3. **Trace & Chat Viewer**: `invoke_agent` → `chat` → `execute_tool` の親子階層・ウォーターフォールタイムライン、ロール別（`system` / `user` / `assistant` / `tool`）色分け会話履歴（長い `system` メッセージ・ツール引数/結果はデフォルト折りたたみ展開）
4. **Search & Advice**: `spans_fts` 全文検索（3 文字以上 `MATCH` / 2 文字以下 `LIKE` 自動フォールバック、Trace Viewer へのワンクリック遷移）＋ 生成済み AI 改善提案 Markdown の安全プレビュー
5. **Rules & Skills（効き目分析）**: `copilot-instructions.md` / `*.instructions.md` / `AGENTS.md` / `SKILL.md` のファイル別効き目バー、行別判定（効いた / 違反 / 混在 / 未観測 / 抽象(LLM)）の絞り込み、根拠イベントの展開表示と **Trace Viewer への 1 クリック遷移**、および最新 AI 意味判定レポートへのショートカット

### 3. Phase 2〜4 一括バッチ実行（`scripts/run-phase2-to-4.bat` / `scripts/run-phase2-to-4.ps1`）

Phase 2（`ingest` → 自動パージ → `analyze` + 前回比 `--baseline auto`）→ Phase 3（`advise`：単一段階 / `-TwoStage` 2 段階 / `-DryRunPrompt` / `-SkipAdvise`）→ Phase 4A（単一オフラインチーム HTML レポート `team-report-*.html` 自動生成・任意で `-OpenHtml`）→ `stats` → 任意で Phase 4B（`-Serve` ローカル Web UI 起動・`-UseCollectorTlsCert` で TLS 1.3 HTTPS 対応）までを、**1 回のビルド・1 コマンド**で一括実行できます。

```powershell
# 標準実行（Phase 2 取込・前回比分析 -> Phase 3 AI 改善提案 -> Phase 4 HTML レポート -> stats）
.\scripts\run-phase2-to-4.bat -RepoDir "C:\path\to\target-repo"

# 2 段階 LLM 分析（資産整理 -> 課題対策）＋完了後にチーム HTML レポートを自動で開く
.\scripts\run-phase2-to-4.bat -RepoDir "C:\path\to\target-repo" -TwoStage -OpenHtml

# API キーなしでプロンプト確認（ドライラン）＋ Phase 4 HTML レポート出力
.\scripts\run-phase2-to-4.bat -RepoDir "C:\path\to\target-repo" -TwoStage -DryRunPrompt

# バッチ完了後に Phase 4 Read-Only Web UI を HTTPS (TLS 1.3) でそのまま起動
.\scripts\run-phase2-to-4.ps1 `
  -RepoDir "C:\path\to\target-repo" `
  -TwoStage `
  -Serve -ServePort 5443 -UseCollectorTlsCert -OpenBrowser

# 週次タスクスケジューラ向け（publish 済み EXE・VACUUM・UTF-8 ログ出力）
.\scripts\run-phase2-to-4.bat `
  -ExePath "C:\ProgramData\copilot-telemetry-advisor\bin\CopilotTelemetryAdvisor.Cli.exe" `
  -DbPath "C:\ProgramData\copilot-telemetry-advisor\telemetry.db" `
  -OutDir "C:\ProgramData\copilot-telemetry-advisor\output" `
  -RepoDir "C:\path\to\target-repo" `
  -TwoStage -Vacuum `
  -LogFile "C:\ProgramData\copilot-telemetry-advisor\logs\phase2-to-4.log"
```

---

## HTML 導入手順書（図解・実キャプチャ付き）

ブラウザでそのまま開けるオフライン完結型の HTML 手順書を、管理者（サーバ側）と利用者（クライアント側）に分けて用意しています。

- **管理者（サーバ側）**: [docs/guides/admin-server-guide.html](docs/guides/admin-server-guide.html) — OTel Collector 導入・Windows サービス登録・20項目マスキング検証・Direct TLS 1.3 社内集約サーバ構築（`setup-server-tls.bat`）・Phase 2 / Phase 2〜4 一括バッチ（`run-phase2.bat` / `run-phase2-to-4.bat`）＆ SQLite 分析・AI 改善提案レポート生成・週次自動化
- **利用者（クライアント側）**: [docs/guides/client-user-guide.html](docs/guides/client-user-guide.html) — プライバシー保護・`install-client.bat` による 1 クリック TLS CA 登録＆自動設定・VS Code User `settings.json` 設定・Copilot CLI 環境変数設定・HTTPS (TLS 1.3) 疎通確認・FAQ

---

## 収集データ・出力レポートのサンプル例

実際に収集される JSONL と、Phase 2〜4 で生成されるレポートの具体例は HTML 版サンプル出力集 **[docs/examples/index.html](docs/examples/index.html)**（Markdown 版は [docs/examples/README.md](docs/examples/README.md)）にまとめています。

- [docs/examples/index.html](docs/examples/index.html) — **HTML サンプル出力ギャラリー**（Phase 1〜4 の図解・整形テーブル・再現コマンドをブラウザで閲覧）
- [docs/examples/team-report.example.html](docs/examples/team-report.example.html) — Phase 4 `report` のチーム共有用・完全オフライン単一 HTML レポート出力例（Chart.js 同梱・チャット本文非掲載）
- [docs/examples/traces.example.jsonl](docs/examples/traces.example.jsonl) — マスキング済み OTLP JSONL 収集例（10 セッション・46 スパン）
- [docs/examples/analysis.example.json](docs/examples/analysis.example.json) — Phase 2 `analyze` の構造化 JSON 出力例
- [docs/examples/summary.example.md](docs/examples/summary.example.md) — Phase 2 `analyze` の週次サマリー Markdown 出力例
- [docs/examples/advice.example.md](docs/examples/advice.example.md) — Phase 3 `advise` の AI 改善提案レポート出力例

---

## ロードマップ

- **Phase 1（完了）**: OTel Collector 単一バイナリ導入・Windows サービス化・機密マスキング＆属性除去の疎通検証
- **Phase 2（完了）**: `.NET 10 LTS` CLI（`ingest` / `analyze` / `stats` / `purge` / `search`）と SQLite（WAL + FTS5）による蓄積・非効率セッション抽出
- **Phase 3（完了）**: `advise` / `weekly` サブコマンドによる AI 改善提案レポート生成（`Microsoft.Extensions.AI` `IChatClient` 経由で OpenAI 互換 API / Azure OpenAI / ローカル CLI に対応）
- **Phase 4（完了）**: ハイブリッド可視化 UI（チーム共有用・単一オフライン HTML レポート `report` / `--html-out` ＋ 推進担当向けローカル Read-Only ASP.NET Core Web UI `serve`）
