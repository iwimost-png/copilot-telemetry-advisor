using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Models;

namespace CopilotTelemetryAdvisor.Core.Analysis;

public static class WeeklySummaryMarkdownRenderer
{
    public static string Render(AnalysisReport report)
    {
        var sb = new StringBuilder();
        var o = report.Overall;
        var inv = CultureInfo.InvariantCulture;

        sb.AppendLine("# GitHub Copilot 利用分析サマリー");
        sb.AppendLine();
        sb.AppendLine($"- **集計期間 (UTC)**: `{report.FromUtc}` 〜 `{report.ToUtc}`");
        sb.AppendLine($"- **生成日時 (UTC)**: `{report.GeneratedAtUtc}`");
        sb.AppendLine("- **集計対象スパン**: `gen_ai.operation.name == \"chat\"` のみ（`invoke_agent` 親スパンとの二重計上を除外）");
        sb.AppendLine("- **キャッシュヒット率定義**: トークン加重平均 `SUM(cache_read_input_tokens) / SUM(input_tokens) * 100`");
        sb.AppendLine();

        sb.AppendLine("## 1. 全体 KPI");
        sb.AppendLine();
        sb.AppendLine("| 指標 | 値 |");
        sb.AppendLine("| :--- | ---: |");
        sb.AppendLine(string.Create(inv, $"| 総セッション数 | {o.TotalSessions:N0} |"));
        sb.AppendLine(string.Create(inv, $"| 総 `chat` ターン数 | {o.TotalChatTurns:N0} |"));
        sb.AppendLine(string.Create(inv, $"| 総ツール呼び出し数 / エラー数 | {o.TotalToolCalls:N0} / {o.TotalToolErrors:N0} |"));
        sb.AppendLine(string.Create(inv, $"| 総入力トークン数 | {o.TotalInputTokens:N0} |"));
        sb.AppendLine(string.Create(inv, $"| 総出力トークン数 | {o.TotalOutputTokens:N0} |"));
        sb.AppendLine(string.Create(inv, $"| 総キャッシュ読込トークン数 | {o.TotalCacheReadInputTokens:N0} |"));
        if (o.TotalCacheCreationInputTokens > 0)
        {
            sb.AppendLine(string.Create(inv, $"| 総キャッシュ作成トークン数 | {o.TotalCacheCreationInputTokens:N0} |"));
        }
        sb.AppendLine(string.Create(inv, $"| **加重キャッシュヒット率** | **{o.WeightedCacheHitRatePct:F2}%** |"));
        if (o.TotalChatDurationMs > 0)
        {
            sb.AppendLine(string.Create(inv, $"| 平均 `chat` 応答レイテンシ | {o.AvgChatLatencyMs:N1} ms |"));
        }
        sb.AppendLine();

        sb.AppendLine("## 2. モデル別利用状況");
        sb.AppendLine();
        if (report.Models.Count == 0)
        {
            sb.AppendLine("_対象期間内に `chat` スパンのデータがありません。_");
        }
        else
        {
            sb.AppendLine("| モデル | 区分 | ターン数 | セッション数 | 入力トークン | 出力トークン | キャッシュ読込 | 加重キャッシュ率 | 平均入力/ターン | 平均応答(ms) | P95応答(ms) |");
            sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var m in report.Models)
            {
                var safeModel = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell(m.Model));
                var safeTier = TextSafety.EscapeMarkdownTableCell(m.Tier);
                sb.AppendLine(string.Create(inv,
                    $"| {safeModel} | {safeTier} | {m.ChatTurns:N0} | {m.SessionCount:N0} | {m.InputTokens:N0} | {m.OutputTokens:N0} | {m.CacheReadInputTokens:N0} | {m.WeightedCacheHitRatePct:F2}% | {m.AvgInputTokensPerTurn:N1} | {m.AvgLatencyMs:N1} | {m.P95LatencyMs:N0} |"));
            }
        }
        sb.AppendLine();

        if (report.Clients is { Count: > 0 })
        {
            sb.AppendLine("### クライアント別利用状況");
            sb.AppendLine();
            sb.AppendLine("| クライアント | セッション数 | `chat` ターン数 | ツール呼出 / エラー | 入力トークン | 加重キャッシュ率 |");
            sb.AppendLine("| :--- | ---: | ---: | ---: | ---: | ---: |");
            foreach (var c in report.Clients)
            {
                var safeClient = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell(c.SourceClient));
                sb.AppendLine(string.Create(inv,
                    $"| {safeClient} | {c.SessionCount:N0} | {c.ChatTurns:N0} | {c.ToolCalls:N0} / {c.ToolErrors:N0} | {c.InputTokens:N0} | {c.WeightedCacheHitRatePct:F2}% |"));
            }
            sb.AppendLine();
        }

        sb.AppendLine("## 3. エラー発生ツール上位");
        sb.AppendLine();
        if (report.TopFailedTools.Count == 0)
        {
            sb.AppendLine("_対象期間内にツールエラーは検出されませんでした。_");
        }
        else
        {
            sb.AppendLine("| ツール名 | 呼び出し回数 | エラー回数 | エラー率 |");
            sb.AppendLine("| :--- | ---: | ---: | ---: |");
            foreach (var t in report.TopFailedTools)
            {
                var safeTool = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell(t.ToolName));
                sb.AppendLine(string.Create(inv,
                    $"| {safeTool} | {t.TotalCalls:N0} | {t.ErrorCount:N0} | {t.ErrorRatePct:F2}% |"));
            }
        }
        sb.AppendLine();

        sb.AppendLine("## 4. 非効率セッション抽出結果（AI 改善提案対象）");
        sb.AppendLine();
        sb.AppendLine(string.Create(inv,
            $"分析対象 **{report.Selection.AnalyzedSessions:N0}** セッション中、ルール該当 **{report.Selection.FlaggedSessions:N0}** 件から上位 **{report.Selection.SelectedSessions:N0}** 件（設定上位 {report.Selection.ConfiguredTopPercent:F1}%）を抽出しました。"));
        sb.AppendLine();

        if (report.InefficientSessions.Count == 0)
        {
            sb.AppendLine("_閾値を超過した非効率セッションはありませんでした。_");
        }
        else
        {
            int rank = 1;
            foreach (var s in report.InefficientSessions)
            {
                sb.AppendLine(string.Create(inv, $"### #{rank}: {TextSafety.FormatInlineCode(s.SessionId)}（スコア: **{s.InefficiencyScore}**）"));
                sb.AppendLine();
                sb.AppendLine($"- **クライアント / モデル**: {TextSafety.FormatInlineCode(s.SourceClient)} / {TextSafety.FormatInlineCode(s.PrimaryModel)}（{TextSafety.SanitizeInlineMarkdown(s.PrimaryModelTier)}）");
                sb.AppendLine($"- **期間 (UTC)**: `{s.StartedAtUtc}` 〜 `{s.EndedAtUtc}`");
                sb.AppendLine(string.Create(inv,
                    $"- **指標**: `chat`={s.ChatTurns}ターン / ツール={s.ToolCallCount}回（エラー {s.ToolErrorCount}回） / 入力={s.TotalInputTokens:N0} / 出力={s.TotalOutputTokens:N0} / 加重キャッシュ率={s.WeightedCacheHitRatePct:F2}%"));
                sb.AppendLine("- **該当ルール**:");
                foreach (var r in s.TriggeredRules)
                {
                    sb.AppendLine(string.Create(inv,
                        $"  - `[{r.RuleId}]` **{TextSafety.SanitizeInlineMarkdown(r.Category)}** (+{r.Score}点): {TextSafety.SanitizeInlineMarkdown(r.Reason)}"));
                }
                if (s.FailedTools.Count > 0)
                {
                    sb.AppendLine("- **主な失敗ツール**:");
                    foreach (var ft in s.FailedTools.Take(5))
                    {
                        var errInfo = string.IsNullOrWhiteSpace(ft.ErrorType) ? "ERROR" : TextSafety.SanitizeInlineMarkdown(ft.ErrorType);
                        sb.AppendLine($"  - {TextSafety.FormatInlineCode(ft.ToolName)} ({ft.StartTimeUtc}): {errInfo}");
                    }
                }
                sb.AppendLine();
                rank++;
            }
        }

        return sb.ToString();
    }
}
