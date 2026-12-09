# GitHub Copilot CLI 向け OpenTelemetry 設定ガイド

ローカルで常駐する `otelcol-contrib.exe`（`http://127.0.0.1:4318`）または社内の Direct TLS 収集サーバ（`https://<サーバホスト>:4318`）へ Copilot CLI のトレースを送信する場合、PowerShell セッションまたはユーザー環境変数に以下を設定します。

> **配布パッケージ（`client-setup`）を受け取った場合**: フォルダ内の `install-client.bat` を実行すると、以下のユーザー環境変数および社内プライベート CA 用の `NODE_EXTRA_CA_CERTS` がすべて自動で設定されます（手動設定は不要です）。

## PowerShell（セッション単位で有効化する場合：ローカル検証）

```powershell
$env:COPILOT_OTEL_ENABLED = "true"
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "http://127.0.0.1:4318"
$env:OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf"
$env:OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT = "true"
$env:COPILOT_OTEL_CAPTURE_CONTENT = "true"
```

## 社内 Direct TLS サーバへ手動接続する場合

```powershell
$env:COPILOT_OTEL_ENABLED = "true"
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "https://copilot-otel.corp.local:4318"
$env:OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf"
$env:OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT = "true"
$env:COPILOT_OTEL_CAPTURE_CONTENT = "true"
# 社内プライベート CA を Node.js (Copilot CLI) に信頼させる
$env:NODE_EXTRA_CA_CERTS = "$env:LOCALAPPDATA\CopilotTelemetryAdvisor\certs\extra-ca-bundle.pem"
```

## 注意事項

- ローカル検証時は `http://127.0.0.1:4318`、社内チーム集約時は Direct TLS 1.3 有効化済みの `https://<社内サーバ>:4318` を指定してください（Node.js ベースの Copilot CLI は TLS 1.3 にネイティブ対応しています。平文 HTTP を社内ネットワーク外へ送信しないでください）。
- `captureContent` を有効にするとプロンプト本文やツール引数が送信されますが、OTel Collector の `transform/sanitize` プロセッサで API キー・トークン類は `[REDACTED]` にマスクされ、`gen_ai.tool.definitions` は削除された上で JSONL に保存されます。
- 収集された JSONL ファイル（`data/raw/traces.jsonl` 等）はローカル専用とし、Git にはコミットしないでください。
