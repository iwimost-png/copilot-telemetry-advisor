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

- **外部非公開・Direct TLS 保護**: OTel Collector の受信口は既定で `127.0.0.1:4318`（ローカル限定）、ローカル Web UI（`serve`）は既定で `127.0.0.1:5000` のみにバインド。社内集約サーバ運用時は Direct TLS オーバーレイ（[otel-collector/config.tls.yaml](otel-collector/config.tls.yaml) ＋ [scripts/setup-server-tls.bat](scripts/setup-server-tls.bat)）により、リバースプロキシ・OpenSSL なしで TLS 1.2+ 暗号化通信・Windows ファイアウォール送信元サブネット制限・秘密鍵 NTFS ACL 制限を一括構成します。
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
│   └── config.tls.yaml                 # Direct TLS オーバーレイ設定（TLS 1.2+ / config.yaml と併用）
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
│   ├── setup-server-tls.bat / .ps1     # 社内集約サーバ向け Direct TLS 1クリック構築（CA/SAN証明書・FW・配布キット生成）
│   ├── run-phase2.bat / .ps1           # Phase 2 一括バッチ（build -> ingest -> 自動パージ -> analyze -> stats）
│   ├── test-otlp.ps1                   # 擬似 OTLP トレース送信＆マスキング・属性除去の自動検証
│   └── client/
│       └── install-client.bat / .ps1   # 利用者 PC 向け 1 クリック設定（CA 登録・NODE_EXTRA_CA_CERTS・VS Code・CLI）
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

# Direct TLS (HTTPS) の接続先と公開 CA 証明書を明示指定して検証する場合
.\scripts\test-otlp.ps1 `
  -Endpoint "https://copilot-otel.corp.local:4318/v1/traces" `
  -CaCertPath "C:\ProgramData\copilot-telemetry-advisor\certs\ca.crt"
```

ダミーの `ghp_` / `github_pat_` / `sk-proj-` / `Bearer` / AWS キー / パスワードおよび `gen_ai.tool.definitions` を含む擬似トレース（`invoke_agent` → `chat` / `execute_tool` 構成）を `http://127.0.0.1:4318/v1/traces`（Direct TLS サービス構成時は `https://` ＋ `ca.crt` を自動検出）へ送信し、出力 JSONL 内で以下がすべて成立することを自動検証します：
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

### 4. チーム集約サーバ（Direct TLS / HTTPS）構成で導入する場合

複数名の開発者 PC から 1 台の収集サーバへ暗号化（HTTPS / TLS 1.2 以上）で集約する場合は、**OpenSSL・リバースプロキシ不要の 1 クリック構築スクリプト**を利用します：

```powershell
# 管理者 PowerShell またはエクスプローラでダブルクリック（UAC 自動昇格あり）
.\scripts\setup-server-tls.bat

# 社内 FQDN と許可サブネットを明示指定する場合
.\scripts\setup-server-tls.ps1 `
  -ServerHost "copilot-otel.corp.local" `
  -AllowedSubnets "192.168.10.0/24,10.20.0.0/16"
```

1. プライベートルート CA（`ca.pfx` / `ca.crt`）およびホスト名・FQDN・LAN IPv4 を含む SAN サーバ証明書（`server.crt` / `server.key`）を `C:\ProgramData\copilot-telemetry-advisor\certs\` に自動生成し、秘密鍵の NTFS アクセス権を `SYSTEM` / `Administrators` に限定します（既存 PEM 証明書を使う場合は `-ExistingCertPath` / `-ExistingKeyPath` / `-ExistingCaCertPath` を指定可能）。
2. `otel-collector/config.yaml` ＋ `otel-collector/config.tls.yaml` を重ねて検証・Windows サービス登録し、`0.0.0.0:4318`（TLS 1.2+）で待ち受けます。
3. Windows ファイアウォール受信ルールを作成し、TCP 4318 を社内プライベートサブネット（既定 RFC1918）からのみ許可します。
4. 配布用フォルダ `dist\client-setup\`（`install-client.bat` / `install-client.ps1` / `copilot-otel-ca.crt` / `client-config.json`）を生成します。各開発者は共有された `install-client.bat` をダブルクリック（管理者権限不要）し、VS Code を完全再起動するだけで導入が完了します。
5. 末尾で `scripts/test-otlp.ps1` を HTTPS（`-CaCertPath` 付き）で自動実行し、TLS ハンドシェイク・機密マスキング・JSONL 保存まで一括検証します。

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

主なオプション：`-RawDir` / `-DbPath` / `-OutDir` / `-Days` / `-From` / `-To` / `-TopPercent` / `-RetentionDays` / `-SkipPurge` / `-Vacuum` / `-SkipStats` / `-HtmlOut` / `-AdvicePath` / `-NoAdvice` / `-ExePath` / `-NoBuild` / `-Configuration` / `-ServiceName` / `-LogFile` / `-PauseOnExit`。

### サブコマンド一覧

リポジトリ直下から `dotnet run --project src/CopilotTelemetryAdvisor.Cli -- <command>` で実行できます。設定の既定値は [appsettings.json](src/CopilotTelemetryAdvisor.Cli/appsettings.json) にあり、`appsettings.Local.json` / `.env` / 環境変数（`CTA_RAW_DIR`, `CTA_DB_PATH`, `CTA_OUTPUT_DIR`, `CTA_RETENTION_DAYS`）/ CLI オプションで上書き可能です。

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

#### 2. `analyze`（メトリクス集計・非効率セッション上位抽出）
指定期間の `gen_ai.operation.name == "chat"` スパンのみを対象にモデル別トークン数・トークン加重キャッシュヒット率・応答レイテンシ（平均 / P95）・クライアント別利用状況を集計し、4 ルール（迷走ターン超過／ツール失敗連鎖・連続リトライ／コンテキスト肥大・低キャッシュ率／高単価モデル過剰選択）で上位 5〜10%（既定 10%）のセッションを抽出します。OTel GenAI の構造化メッセージ配列からはシステムプロンプトを除いた実際のユーザー／アシスタント発話を自動抽出します。

```powershell
# 直近 7 日間を分析し output/ に JSON + Markdown サマリーを出力
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- analyze --days 7

# 期間・上位抽出率を明示指定
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- analyze `
  --from 2026-11-26 --to 2026-12-03 --top-percent 10 --out-dir .\output
```

出力ファイル：
- `output/analysis-<from>_to_<to>.json`（Phase 3 AI 改善提案への入力となる構造化 JSON）
- `output/summary-<from>_to_<to>.md`（全体 KPI・モデル別集計・クライアント別集計・失敗ツール上位・抽出セッション一覧）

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

Phase 2 で抽出した構造化 JSON（`output/analysis-*.json`）と、対象リポジトリ配下の `.github/copilot-instructions.md`・`AGENTS.md`・`.github/instructions/**/*.instructions.md`・`.github/agents/**/*.agent.md`・`.github/prompts/**/*.prompt.md`・`**/SKILL.md` を突き合わせ、コンテキストを文字数予算内に自動最適化した上で週次改善レポート（Markdown）を生成します。

LLM 呼び出し口は `Microsoft.Extensions.AI` の `IChatClient`（MIT ライセンス）で抽象化しており、設定で切り替えられます。また、`Advice.RedactPromptSecrets`（既定 `true`）によりリポジトリ指示書や分析データ内の機密文字列を送信直前に自動マスクし、一時的な HTTP 429 / 5xx / タイムアウトに対しては指数バックオフ＋ジッター（`Retry-After` 考慮）で自動リトライします（`Advice.MaxRetries` / `Advice.RetryBaseDelayMs` / `Advice.RequestTimeoutSeconds` で調整可能）。

### 1. 接続先設定（`.env` または `appsettings.Local.json`）

`.env.example` を `.env` にコピーし、利用するプロバイダーを設定してください（`.env` は `.gitignore` 対象です）。

- **OpenAI 互換 API（OpenAI / LiteLLM / Ollama 等）**:
  ```env
  CTA_LLM_PROVIDER=OpenAICompatible
  CTA_OPENAI_ENDPOINT=https://api.openai.com/v1
  CTA_OPENAI_API_KEY=sk-...
  CTA_OPENAI_MODEL=gpt-4.1-mini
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

LLM へ送信する前に、コンテキスト圧縮後のプロンプト内容・参照されたファイル・推定トークン数を確認できます。

```powershell
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise `
  --repo "C:\path\to\target-repo" `
  --dry-run-prompt
```

### 3. AI 改善提案レポートの生成

```powershell
# output/ 配下の最新 analysis-*.json を自動選択し、対象リポジトリと突き合わせて提案を生成
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise `
  --repo "C:\path\to\target-repo"

# 入力 JSON・プロバイダー・モデルを明示指定する場合
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise `
  --input .\output\analysis-20261126_to_20261203.json `
  --repo "C:\path\to\target-repo" `
  --provider AzureOpenAI `
  --model gpt-4.1-mini `
  --out .\output\weekly-advice.md
```

### 4. ワンショット週次パイプライン（`weekly` サブコマンド）

`ingest` →（任意で `--purge-expired`）→ `analyze` → `advise` を 1 コマンドで連続実行できます。タスクスケジューラ等での週次定期実行に便利です。

```powershell
# 直近 7 日間の取り込み・分析・AI 改善提案を一括実行
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- weekly `
  --days 7 --repo "C:\path\to\target-repo" --purge-expired

# LLM API を呼ばずにプロンプトプレビュー確認までを一括実行
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- weekly `
  --days 7 --repo "C:\path\to\target-repo" --dry-run-prompt
```

生成されるレポートには以下が含まれます：
1. エグゼクティブサマリー（根拠メトリクス・セッション ID 付きボトルネック Top 3）
2. `copilot-instructions.md` / `SKILL.md` への具体的な追記・削除・分割差分案（未整備リポジトリの場合は初回作成テンプレート）
3. 頻出パターン・ツール失敗連鎖からの新規 `SKILL.md` / `.prompt.md` 候補
4. モデル使い分け・加重キャッシュヒット率改善ガイドライン見直し案
5. 優先アクションチェックリスト（P0 / P1）

---

## Phase 4: ハイブリッド可視化 UI（単一 HTML レポート ＋ 軽量 Web UI）

Langfuse 代替となる可視化機能を用途別の 2 層（完全オフライン・CDN 不使用・MIT ライセンス同梱 `Chart.js`）で提供します。

### 1. チーム共有用・単一オフライン HTML レポート生成（`report` / `--html-out`）

チャット本文・ツール引数/結果・個別セッション ID を一切含まない統計情報と AI 改善提案のみを、オフラインのブラウザ（Edge / Chrome）でそのまま開ける単一 `.html` ファイルとして生成します（ファイルサイズ約 220〜260 KB）。

```powershell
# SQLite を読み取り専用で集計し、output/ 配下の最新 advice-*.md も組み込んで単一 HTML を生成
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- report --days 7

# 期間・AI 改善提案ファイル・出力先を明示指定（--no-advice で提案セクション省略も可能）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- report `
  --db .\data\telemetry.db `
  --from 2026-12-01 --to 2026-12-03 `
  --advice .\output\advice-20261203.md `
  --out .\output\team-report.html

# analyze / weekly 実行と同時に単一 HTML を書き出すことも可能
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- analyze --days 7 --html-out .\output\team-report.html
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- weekly --days 7 --repo "C:\path\to\target-repo" --html-out .\output\team-report.html
```

### 2. 推進担当向け・ローカル Read-Only Web UI（`serve` サブコマンド）

SQLite に **`Mode=ReadOnly`**（WAL モード併用・`ingest`/`purge` 非競合）で接続し、既定でローカルホスト限定（`http://127.0.0.1:5000`）の軽量 ASP.NET Core Minimal API Web UI を起動します。

```powershell
# 127.0.0.1:5000 で起動（--open を付けると既定ブラウザを自動起動）
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- serve `
  --db .\data\telemetry.db `
  --port 5000 `
  --reports-dir .\output `
  --open
```

Web UI には以下の 4 画面を備えています：
1. **Overview（KPI ダッシュボード）**: 期間（直近 7 日 / 30 日 / 全期間 / 任意期間）・モデル・クライアント・リポジトリ絞り込み、日別モデル別トークン消費＆加重キャッシュ率推移、Skill / MCP・ツール別利用回数＆エラー率ランキング
2. **Anomalies（非効率セッション一覧）**: 4 パターン（迷走ターン・ツール失敗連鎖・キャッシュ崩れ・モデル過剰選択）の種別フィルタ・ソート・クリックによる詳細画面遷移
3. **Trace & Chat Viewer**: `invoke_agent` → `chat` → `execute_tool` の親子階層・ウォーターフォールタイムライン、ロール別（`system` / `user` / `assistant` / `tool`）色分け会話履歴（長い `system` メッセージ・ツール引数/結果はデフォルト折りたたみ展開）
4. **Search & Advice**: `spans_fts` 全文検索（3 文字以上 `MATCH` / 2 文字以下 `LIKE` 自動フォールバック、Trace Viewer へのワンクリック遷移）＋ 生成済み AI 改善提案 Markdown の安全プレビュー

---

## HTML 導入手順書（図解・実キャプチャ付き）

ブラウザでそのまま開けるオフライン完結型の HTML 手順書を、管理者（サーバ側）と利用者（クライアント側）に分けて用意しています。

- **管理者（サーバ側）**: [docs/guides/admin-server-guide.html](docs/guides/admin-server-guide.html) — OTel Collector 導入・Windows サービス登録・20項目マスキング検証・Direct TLS 社内集約サーバ構築（`setup-server-tls.bat`）・Phase 2 一括バッチ（`run-phase2.bat`）＆ SQLite 分析・AI 改善提案レポート生成・週次自動化
- **利用者（クライアント側）**: [docs/guides/client-user-guide.html](docs/guides/client-user-guide.html) — プライバシー保護・`install-client.bat` による 1 クリック TLS CA 登録＆自動設定・VS Code User `settings.json` 設定・Copilot CLI 環境変数設定・HTTPS/HTTP 疎通確認・FAQ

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
