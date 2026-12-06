# 収集データ・出力レポート サンプル集 (`docs/examples/`)

このディレクトリには、Phase 1〜4 を通して **実際にどのようなデータが収集され、どの形式の JSON / Markdown / 単一オフライン HTML レポートが出力されるか** を確認できるサンプルファイルを一式まとめています。

> **ブラウザでまとめて閲覧したい場合**: [index.html](index.html)（HTML 版サンプル出力集）または [team-report.example.html](team-report.example.html)（Phase 4 チーム共有用 HTML レポート実例）を開いてください。
> すべてのサンプルデータはダミーの匿名化データであり、機密文字列は `[REDACTED]` に置換済みです。

---

## データフローとファイル一覧

| 段階 | ファイル | 生成元 | 内容の見どころ |
| :--- | :--- | :--- | :--- |
| **1. 収集・浄化（Phase 1）** | [traces.example.jsonl](traces.example.jsonl) | `otelcol-contrib` `file` エクスポーター | VS Code Chat / Copilot CLI から受信した 10 セッション・46 スパンの OTLP JSONL。`[REDACTED]` マスキング済み、`gen_ai.tool.definitions` 除去済み、`invoke_agent`（親）と `chat` / `execute_tool`（子）の親子構造を含む |
| **2. ルール抽出 JSON（Phase 2）** | [analysis.example.json](analysis.example.json) | `cli analyze`（実 CLI で生成） | `gen_ai.operation.name == "chat"` のみで集計した全体 KPI・モデル別メトリクス・失敗ツール統計・4 ルールでスコア化された非効率セッション詳細（Phase 3 への入力） |
| **3. 週次サマリー MD（Phase 2）** | [summary.example.md](summary.example.md) | `cli analyze`（実 CLI で生成） | 人間がそのまま読める週次レポート（全体 KPI・モデル別加重キャッシュヒット率表・エラーツール上位・抽出セッション 3 件の根拠一覧） |
| **4. AI 改善提案 MD（Phase 3）** | [advice.example.md](advice.example.md) | `cli advise`（出力イメージ） | 上記の `analysis.example.json` を根拠にした具体的な `copilot-instructions.md` 差分提案（`diff`）、新規 `SKILL.md` / `.prompt.md` 候補、モデル使い分け表、P0/P1 チェックリスト |
| **5. チーム共有用単一 HTML（Phase 4）** | [team-report.example.html](team-report.example.html) | `cli report`（実 CLI で生成） | ブラウザで直接開ける完全オフライン単一 HTML（Chart.js MIT 同梱・CDN なし）。KPI カード・日別モデル別トークン推移・加重キャッシュ率比較・ツールランキング・非効率 4 パターン集計（チャット本文＆ツール入出力なし）・[advice.example.md](advice.example.md) の安全整形掲載 |

---

## サンプルに含まれる 4 つの非効率パターン

`traces.example.jsonl` には **健全な通常セッション 7 件** に加え、以下の **非効率セッション 3 件** を含めています（サンプルは 10 セッション規模のため、`--top-percent 30` で 3 件すべてを抽出して全ルールの出力例を確認できるようにしています。実運用時は既定の `--top-percent 10` で上位 5〜10% に絞られます）。

1. **`sess-20261201-auth-refactor`**（スコア **73**）
   - `R1_HIGH_TURN_COUNT`（`chat` 9 ターン超過）＋ `R2_TOOL_FAILURE_CHAIN`（`run_in_terminal` を 4 回連続実行・3 回連続エラー）
   - プロンプト内にマスク済みの `Authorization: Bearer [REDACTED]`・`PAT [REDACTED]` を含む
2. **`sess-20261201-legacy-migration`**（スコア **65**）
   - `R3_CONTEXT_BLOAT_OR_LOW_CACHE`（総入力 182,000 tokens・単一ターン最大 62,000 tokens・加重キャッシュヒット率 18.68%）＋ `R2_TOOL_FAILURE_CHAIN`（`apply_patch` 2 回連続エラー）
3. **`sess-20261202-typo-fix`**（スコア **35**）
   - `R4_OVERPROVISIONED_MODEL`（1 ターン・ツール 0 回・出力 140 tokens の単純 typo 修正に高単価モデル `claude-opus-4` を使用）

---

## 手元でサンプルを再現実行してみる

`traces.example.jsonl` をそのまま自分の CLI に食わせて、SQLite 取り込み・分析・プロンプト事前確認・単一 HTML レポート生成・Web UI 閲覧を体験できます（テスト用の一時フォルダを使うため本番 `data/` は汚しません）。

```powershell
# 1. 一時ディレクトリにサンプル JSONL を配置
$tmp = "$env:TEMP\cta-demo"
New-Item -ItemType Directory -Force -Path "$tmp\raw", "$tmp\out" | Out-Null
Copy-Item .\docs\examples\traces.example.jsonl "$tmp\raw\traces.jsonl"

# 2. Phase 2: 取り込み・分析・日本語全文検索
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- ingest --raw-dir "$tmp\raw" --db "$tmp\demo.db"
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- analyze --from 2026-12-01 --to 2026-12-03 --top-percent 30 --db "$tmp\demo.db" --out-dir "$tmp\out"
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- search --query "トークン検証" --db "$tmp\demo.db"

# 3. Phase 3: API キー不要で LLM 投入プロンプトを事前確認
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- advise --repo . --out-dir "$tmp\out" --dry-run-prompt

# 4. Phase 4: チーム共有用・単一オフライン HTML レポート生成 / ローカル Web UI 起動
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- report --db "$tmp\demo.db" --from 2026-12-01 --to 2026-12-03 --advice .\docs\examples\advice.example.md --out "$tmp\out\team-report.html"
dotnet run --project src/CopilotTelemetryAdvisor.Cli -- serve --db "$tmp\demo.db" --reports-dir .\docs\examples --port 5000 --open
```
