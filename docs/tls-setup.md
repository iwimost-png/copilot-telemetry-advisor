# チーム共有サーバー向け TLS（HTTPS）受信＆クライアント 1 クリック配布ガイド

本ガイドでは、既存のローカル HTTP 検証環境（`otel-collector/config.yaml`）や C# 分析アプリ・SQLite スキーマを一切変更せずに、**方式 3（独自ルート CA ＋ `otelcol-contrib.exe` 直接 TLS 終端 ＋ クライアント 1 クリック配布）** でチーム共有 OTel 収集サーバーを構築・運用する手順を説明します。

- **IIS / Nginx / リバースプロキシ / Docker / OpenSSL 不要**：Windows 標準機能（Windows PowerShell 5.1 / PowerShell 7+ / .NET）と `otelcol-contrib.exe`（Apache 2.0）のみで完結します。
- **クライアント管理者権限不要**：メンバー PC は配布パッケージの `.cmd`（または `.ps1`）を実行するだけで信頼設定が完了します。
- **正規 TLS 検証を厳守**：`NODE_TLS_REJECT_UNAUTHORIZED=0` や `-SkipCertificateCheck` / `curl -k` による検証回避は一切使用しません。

---

## 全体構成

```text
[メンバー PC（管理者権限不要）]
  ├─ %USERPROFILE%\.copilot-otel\ca.pem
  ├─ ユーザー環境変数: OTEL_EXPORTER_OTLP_CERTIFICATE = %USERPROFILE%\.copilot-otel\ca.pem
  ├─ Cert:\CurrentUser\Root に ca.pem を登録（VS Code http.systemCertificates 向け）
  └─ VS Code / Copilot CLI ── HTTPS (TLS 1.2+, SAN 検証) ──► TCP 4318（社内サブネット限定）
                                                                │
[チーム共有 Windows サーバー]                                    ▼
  ├─ C:\ProgramData\copilot-telemetry-advisor\certs\
  │    ├─ ca.pem / ca.key          （独自ルート CA：ca.key はサーバー厳重保管・配布禁止）
  │    └─ server.crt / server.key  （SAN 付きサーバー証明書：server.key は配布禁止）
  ├─ otelcol-contrib.exe --config=otel-collector\config.tls.yaml
  │    （直接 TLS 終端 → 15×3 機密マスキング＆tool.definitions 除去 → JSONL ローテーション出力）
  └─ C:\ProgramData\copilot-telemetry-advisor\raw\traces.jsonl → 既存 .NET 10 CLI で集計・AI 提案
```

---

## 1. サーバー側構築手順

### 1-1. 独自ルート CA と SAN 付きサーバー証明書の生成

サーバー上で PowerShell（Windows PowerShell 5.1 または PowerShell 7+）を開き、リポジトリ直下で `scripts\server\generate-certs.ps1` を実行します。  
**接続に使用するすべてのホスト名（DNS 名）と IP アドレスを必ず `-DnsNames` / `-IpAddresses` に含めてください**（ローカル自己完結検証も行うため `localhost` / `127.0.0.1` も含めることを推奨します）。

```powershell
# 推奨：Windows サービス運用時は C:\ProgramData 配下へ出力し、-RestrictKeyAcl で秘密鍵の NTFS 権限を制限
.\scripts\server\generate-certs.ps1 `
  -DnsNames "copilot-otel.internal","localhost" `
  -IpAddresses "192.168.1.50","127.0.0.1" `
  -OutDir "C:\ProgramData\copilot-telemetry-advisor\certs" `
  -RestrictKeyAcl
```

> **安全ガード（既存 CA の誤上書き防止）**  
> すでに `ca.pem` / `ca.key` が存在する場合、デフォルトでは安全のため実行を中断します。
> - **ホスト名／IP 追加や有効期限更新でサーバー証明書だけ再発行する場合（推奨）**: `-ServerOnly` を指定します（`ca.pem` は変わらないため、クライアント PC への再配布は不要です）。
> - **ルート CA から完全に作り直す場合**: `-Force` を明示指定します（全クライアントへの `ca.pem` 再配布が必要になります）。
>
> ```powershell
> # サーバー証明書のみ再発行（既存 CA を維持）
> .\scripts\server\generate-certs.ps1 -ServerOnly `
>   -DnsNames "copilot-otel.internal","copilot-otel-02.internal","localhost" `
>   -IpAddresses "192.168.1.50","127.0.0.1" `
>   -OutDir "C:\ProgramData\copilot-telemetry-advisor\certs" `
>   -RestrictKeyAcl
> ```

> **セキュリティ注意**
> - `ca.key` と `server.key` は絶対に Git にコミットせず、クライアントへ配布しないでください（`.gitignore` で `certs/`, `dist/`, `*.key`, `*.pfx`, `*.pem`, `*.crt` 等を除外済みです）。
> - 理想的には `ca.key` はサーバー証明書発行後、オフラインの安全な保管場所へ移すか管理者のみ読み取り可能にしてください（`otelcol-contrib.exe` の実行に必要なのは `server.crt` と `server.key` のみです）。

---

### 1-2. `otelcol-contrib.exe validate` による TLS 設定の構文検証

`otel-collector/config.tls.yaml` は既存の `otel-collector/config.yaml` の全マスキングルール（15×3）・`gen_ai.tool.definitions` 削除・ローテーション設定をそのまま踏襲し、`receivers.otlp.protocols.http` に直接 TLS（`0.0.0.0:4318`、`min_version: "1.2"`）を設定しています。

#### 方法 A：`setup-otelcol.ps1 -UseTls` を使う（推奨：バイナリ取得＋SHA-256 検証＋validate を一括実行）

```powershell
.\scripts\setup-otelcol.ps1 -UseTls `
  -DataDir "C:\ProgramData\copilot-telemetry-advisor\raw" `
  -CertFile "C:\ProgramData\copilot-telemetry-advisor\certs\server.crt" `
  -KeyFile "C:\ProgramData\copilot-telemetry-advisor\certs\server.key"
```

#### 方法 B：`otelcol-contrib.exe validate` を手動実行する場合

```powershell
$env:COPILOT_OTEL_OUTPUT_PATH   = "C:\ProgramData\copilot-telemetry-advisor\raw\traces.jsonl"
$env:COPILOT_OTEL_TLS_CERT_FILE = "C:\ProgramData\copilot-telemetry-advisor\certs\server.crt"
$env:COPILOT_OTEL_TLS_KEY_FILE  = "C:\ProgramData\copilot-telemetry-advisor\certs\server.key"

.\tools\otelcol\otelcol-contrib.exe validate --config=".\otel-collector\config.tls.yaml"
```

エラーが出ず終了コード `0` で完了すれば、YAML 構文・環境変数展開・TLS 設定がすべて正常です。  
※ ポートを `4318` 以外に変更したい場合は、`otel-collector\config.tls.yaml` の `receivers.otlp.protocols.http.endpoint`（既定 `0.0.0.0:4318`）を編集してください。

---

### 1-3. Windows サービス登録と起動（管理者 PowerShell）

```powershell
.\scripts\setup-otelcol.ps1 -UseTls -RegisterService `
  -DataDir "C:\ProgramData\copilot-telemetry-advisor\raw" `
  -CertFile "C:\ProgramData\copilot-telemetry-advisor\certs\server.crt" `
  -KeyFile "C:\ProgramData\copilot-telemetry-advisor\certs\server.key"
```

これにより Windows サービス `CopilotOtelCollector` が登録され、サービス専用環境変数として `COPILOT_OTEL_OUTPUT_PATH` / `COPILOT_OTEL_TLS_CERT_FILE` / `COPILOT_OTEL_TLS_KEY_FILE` が自動注入されます。

---

### 1-4. Windows ファイアウォール許可（TCP 4318・社内サブネット限定）

**管理者 PowerShell** で、社内／チーム用サブネットからのみ TCP 4318 への着信を許可してください（インターネットや不特定サブネットへの全面開放は禁止）。

```powershell
# 例：社内サブネット 192.168.1.0/24 からのみ TCP 4318 を許可（環境のサブネットに合わせて変更）
New-NetFirewallRule `
  -DisplayName "Copilot OTel Collector (HTTPS 4318 - Internal Subnet Only)" `
  -Direction Inbound `
  -Protocol TCP `
  -LocalPort 4318 `
  -RemoteAddress "192.168.1.0/24" `
  -Profile Domain,Private `
  -Action Allow
```

複数サブネットを許可する場合は `-RemoteAddress @("192.168.1.0/24", "10.20.0.0/16")` のように配列で指定します。ルールを削除する場合は `Remove-NetFirewallRule -DisplayName "Copilot OTel Collector (HTTPS 4318 - Internal Subnet Only)"` を実行します。

---

## 2. サーバーローカルでの自己完結 HTTPS 疎通テスト手順

クライアント PC へ配布する前に、サーバー自身のローカル環境だけで **証明書生成 → validate → HTTPS 起動 → 正規 TLS 検証付き OTLP 送信 → マスキング確認** までを一気通貫で検証できます（管理者権限なし・フォアグラウンドでも検証可能）。

```powershell
# 1. ローカル検証用の独自 CA + サーバー証明書を生成（.\certs は .gitignore 対象）
.\scripts\server\generate-certs.ps1 -DnsNames "localhost" -IpAddresses "127.0.0.1"

# 2. otelcol-contrib.exe 取得 & config.tls.yaml 検証
.\scripts\setup-otelcol.ps1 -UseTls

# 3. 別ターミナルで Collector を TLS モードでフォアグラウンド起動
$env:COPILOT_OTEL_OUTPUT_PATH   = "$PWD\data\raw\traces.jsonl"
$env:COPILOT_OTEL_TLS_CERT_FILE = "$PWD\certs\server.crt"
$env:COPILOT_OTEL_TLS_KEY_FILE  = "$PWD\certs\server.key"
.\tools\otelcol\otelcol-contrib.exe --config=".\otel-collector\config.tls.yaml"

# 4. 元のターミナルで正規 TLS 検証付きの HTTPS 疎通＋マスキング自動検証を実行
#    （-CaCertPath で ca.pem に対して厳格なチェーン・SAN 検証を実施。検証回避は一切なし）
.\scripts\test-otlp.ps1 `
  -Endpoint "https://localhost:4318/v1/traces" `
  -CaCertPath ".\certs\ca.pem" `
  -OutputPath "$PWD\data\raw\traces.jsonl"
```

すべての `[PASS]` 項目（HTTPS POST 成功、JSONL 書出、全ダミー機密文字列の完全除去、`[REDACTED]` 置換、`gen_ai.tool.definitions` 除去、メトリクス保持）が緑色で表示されれば完了です。

---

## 3. クライアント配布パッケージの生成

サーバー上で `scripts\server\build-client-bundle.ps1` を実行すると、配布用フォルダおよび ZIP アーカイブ（既定 `dist\copilot-otel-client.zip`）が自動生成されます。

```powershell
.\scripts\server\build-client-bundle.ps1 `
  -ServerUrl "https://copilot-otel.internal:4318" `
  -CaCertPath "C:\ProgramData\copilot-telemetry-advisor\certs\ca.pem"
```

- **同梱ファイル（厳格な許可リスト方式）**:
  - `ca.pem`（公開ルート証明書のみ）
  - `setup-copilot-otel.cmd` / `setup-copilot-otel.ps1`
  - `uninstall-copilot-otel.cmd` / `uninstall-copilot-otel.ps1`
  - `vscode-settings.example.json`（`-ServerUrl` 埋め込み済み）
  - `README.md`（メンバー向け簡易手順書）
- **秘密鍵混入防止チェック**: 入力ファイル検証・ステージング後検証・ZIP エントリ展開検証の 3 段階で `*.key` / `*.pfx` / `*.p12` および `BEGIN ... PRIVATE KEY` の混入を検査し、違反があれば自動削除して異常終了します。

---

## 4. クライアント PC 側：1 クリック導入＆解除手順

### 導入手順（管理者権限不要・Windows PowerShell 5.1 対応）

1. 配布された `copilot-otel-client.zip` を任意のローカルフォルダへ展開します。
2. **`setup-copilot-otel.cmd` をダブルクリック**します（PowerShell から直接実行する場合は `.\setup-copilot-otel.ps1 -TestEndpoint "https://copilot-otel.internal:4318/v1/traces"`）。
   - Windows の「ルート証明書のインストール」確認ダイアログが表示されたら **「はい」** をクリックします。
   - 以下が自動設定され、サーバーへの正規 TLS 疎通テストまで実行されます：
     - `%USERPROFILE%\.copilot-otel\ca.pem` への配置
     - ユーザー環境変数 `OTEL_EXPORTER_OTLP_CERTIFICATE` の設定（※ `NODE_EXTRA_CA_CERTS` は使用しません）
     - `Cert:\CurrentUser\Root` へのルート CA 登録
3. VS Code のユーザー設定（`settings.json`）に同梱の `vscode-settings.example.json` の項目を追加します。
4. **VS Code を完全に終了（全ウィンドウを閉じる）してから再起動**します。
   - ※ コマンドパレットの `Reload Window` だけでは新しいユーザー環境変数 `OTEL_EXPORTER_OTLP_CERTIFICATE` が VS Code プロセスに反映されません。

### クライアント PC からのフル OTLP 送信テスト（任意）

導入完了後、クライアント PC 上からリポジトリの `scripts\test-otlp.ps1` を使って（Windows 証明書ストアの正規検証を通して）チームサーバーへ擬似トレースを送信確認できます：

```powershell
.\scripts\test-otlp.ps1 `
  -Endpoint "https://copilot-otel.internal:4318/v1/traces" `
  -SkipOutputCheck
```

### 解除手順（＆ローカル HTTP 検証へ戻す場合）

> **重要（HTTP 混在の罠）**  
> ユーザー環境変数 `OTEL_EXPORTER_OTLP_CERTIFICATE` が設定されたまま送信先 URL を `http://127.0.0.1:4318`（平文 HTTP）に変更すると、Copilot 側の OTel エクスポーターがエラーを出さずに**無音で送信を停止**します。

ローカル HTTP 検証環境へ戻す場合や、チーム収集から離脱する場合は必ず以下を実施してください：
1. **`uninstall-copilot-otel.cmd` をダブルクリック**（または `.\uninstall-copilot-otel.ps1` を実行）。
   - ユーザー環境変数 `OTEL_EXPORTER_OTLP_CERTIFICATE` 削除
   - `Cert:\CurrentUser\Root` から該当 CA 証明書（サムプリント一致のみ）削除
   - `%USERPROFILE%\.copilot-otel\ca.pem` 削除
2. VS Code の `settings.json` の `github.copilot.chat.otel.otlpEndpoint` を必要に応じて `http://127.0.0.1:4318` 等へ変更。
3. **VS Code を完全終了→再起動**。

---

## 5. トラブルシューティング

| 症状 | 主な原因と対処 |
| :--- | :--- |
| **VS Code からトレースが全く届かない（エラーも出ない）** | ① 導入後に VS Code を **完全終了→再起動** していない（`Reload Window` は不可）。<br>② **HTTP 混在の罠**：`OTEL_EXPORTER_OTLP_CERTIFICATE` が設定された状態で `otlpEndpoint` が `http://...` になっている → `https://...` に統一するか、`uninstall-copilot-otel.ps1` 実行後に VS Code を完全再起動。<br>③ `OTEL_EXPORTER_OTLP_CERTIFICATE` ではなく `NODE_EXTRA_CA_CERTS` のみ設定している → `setup-copilot-otel.ps1` を再実行。 |
| **`証明書エラー` / `x509: certificate is valid for ..., not ...`** | 接続先 URL のホスト名または IP がサーバー証明書の **SAN** に含まれていません。サーバー側で `generate-certs.ps1 -ServerOnly -DnsNames ... -IpAddresses ...` を実行してサーバー証明書を再発行し、`Restart-Service CopilotOtelCollector` を実行してください（`ca.pem` の再配布は不要です）。 |
| **疎通テストがタイムアウト / 接続拒否になる** | ① サーバー側で `Get-Service CopilotOtelCollector` が `Running` か確認。<br>② サーバー側 Windows ファイアウォールでクライアント PC のサブネットから TCP 4318 が許可されているか確認（`Test-NetConnection -ComputerName copilot-otel.internal -Port 4318`）。 |
| **Windows サービスが起動直後に停止する** | `otelcol-contrib.exe`（`LocalSystem` で動作）が `server.key` を読み取れない、またはパス設定ミス。Windows イベントビューアー（Application ログ）を確認し、`icacls "<server.key>" /grant "*S-1-5-18:(R)"` で `SYSTEM` の読み取り権限を付与した上で `setup-otelcol.ps1 -UseTls -RegisterService ...` を再実行してください。 |
| **クライアント導入時にセキュリティ警告ダイアログが出る** | `Cert:\CurrentUser\Root` へのルート証明書追加時に Windows が表示する正規の仕様です。表示されたサムプリントが配布 `README.md` のサムプリントと一致することを確認し「はい」を選択してください。 |
