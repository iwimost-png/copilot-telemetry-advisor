# GitHub Copilot CLI 向け OpenTelemetry 設定ガイド

ローカルで常駐する `otelcol-contrib.exe`（`http://127.0.0.1:4318`）へ Copilot CLI のトレースを送信する場合、PowerShell セッションまたはユーザー環境変数に以下を設定します。

## PowerShell（セッション単位で有効化する場合）

```powershell
$env:COPILOT_OTEL_ENABLED = "true"
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "http://127.0.0.1:4318"
$env:OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf"
$env:OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT = "true"
$env:COPILOT_OTEL_CAPTURE_CONTENT = "true"
```

## チーム共有サーバー（HTTPS / 独自 CA）へ送信する場合

事前にクライアント配布パッケージの `setup-copilot-otel.cmd`（または `scripts\client\setup-copilot-otel.ps1`）を実行してユーザー環境変数 `OTEL_EXPORTER_OTLP_CERTIFICATE` を設定した上で、エンドポイントを `https://` に切り替えます（詳細：[docs/tls-setup.md](tls-setup.md)）。

```powershell
$env:COPILOT_OTEL_ENABLED = "true"
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "https://copilot-otel.internal:4318"
$env:OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf"
$env:OTEL_EXPORTER_OTLP_CERTIFICATE = "$env:USERPROFILE\.copilot-otel\ca.pem"
$env:OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT = "true"
$env:COPILOT_OTEL_CAPTURE_CONTENT = "true"
```

## 注意事項

- ローカル単体運用の場合はループバック（`http://127.0.0.1:4318`）、チーム共有サーバーへ送信する場合は必ず `https://`（独自 CA による正規 TLS 検証）を指定してください。
- **HTTP 混在の罠に注意**: `OTEL_EXPORTER_OTLP_CERTIFICATE` が設定された状態で `OTEL_EXPORTER_OTLP_ENDPOINT` を `http://...` に戻すと、OTel 送信が無音で停止します。ローカル HTTP へ戻す場合は先に `uninstall-copilot-otel.ps1` で環境変数を解除してください。
- `captureContent` を有効にするとプロンプト本文やツール引数が送信されますが、OTel Collector の `transform/sanitize` プロセッサで API キー・トークン類は `[REDACTED]` にマスクされ、`gen_ai.tool.definitions` は削除された上で JSONL に保存されます。
- 収集された JSONL ファイル（`data/raw/traces.jsonl` 等）はローカル専用とし、Git にはコミットしないでください。
