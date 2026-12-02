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

## 注意事項

- 送信先は必ずローカルループバック（`http://127.0.0.1:4318`）を指定してください。
- `captureContent` を有効にするとプロンプト本文やツール引数が送信されますが、OTel Collector の `transform/sanitize` プロセッサで API キー・トークン類は `[REDACTED]` にマスクされ、`gen_ai.tool.definitions` は削除された上で JSONL に保存されます。
- 収集された JSONL ファイル（`data/raw/traces.jsonl` 等）はローカル専用とし、Git にはコミットしないでください。
