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
        sb.AppendLine($"| 総セッション数 | {o.TotalSessions:N0} |");
        sb.AppendLine($"| 総 `chat` ターン数 | {o.TotalChatTurns:N0} |");
        sb.AppendLine($"| 総ツール呼び出し数 / エラー数 | {o.TotalToolCalls:N0} / {o.TotalToolErrors:N0} |");
        sb.AppendLine($"| 総入力トークン数 | {o.TotalInputTokens:N0} |");
        sb.AppendLine($"| 総出力トークン数 | {o.TotalOutputTokens:N0} |");
        sb.AppendLine($"| 総キャッシュ読込トークン数 | {o.TotalCacheReadInputTokens:N0} |");
        sb.AppendLine($"| **加重キャッシュヒット率** | **{o.WeightedCacheHitRatePct.ToString("F2", CultureInfo.InvariantCulture)}%** |");
        sb.AppendLine();

        sb.AppendLine("## 2. モデル別利用状況");
        sb.AppendLine();
        if (report.Models.Count == 0)
        {
            sb.AppendLine("_対象期間内に `chat` スパンのデータがありません。_");
        }
        else
        {
            sb.AppendLine("| モデル | 区分 | ターン数 | セッション数 | 入力トークン | 出力トークン | キャッシュ読込 | 加重キャッシュ率 | 平均入力/ターン |");
            sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var m in report.Models)
            {
                sb.AppendLine(
                    $"| `{m.Model}` | {m.Tier} | {m.ChatTurns:N0} | {m.SessionCount:N0} | {m.InputTokens:N0} | {m.OutputTokens:N0} | {m.CacheReadInputTokens:N0} | {m.WeightedCacheHitRatePct.ToString("F2", CultureInfo.InvariantCulture)}% | {m.AvgInputTokensPerTurn:N1} |");
            }
        }
        sb.AppendLine();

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
                sb.AppendLine(
                    $"| `{t.ToolName}` | {t.TotalCalls:N0} | {t.ErrorCount:N0} | {t.ErrorRatePct.ToString("F2", CultureInfo.InvariantCulture)}% |");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## 4. 非効率セッション抽出結果（AI 改善提案対象）");
        sb.AppendLine();
        sb.AppendLine(
            $"分析対象 **{report.Selection.AnalyzedSessions:N0}** セッション中、ルール該当 **{report.Selection.FlaggedSessions:N0}** 件から上位 **{report.Selection.SelectedSessions:N0}** 件（設定上位 {report.Selection.ConfiguredTopPercent.ToString("F1", CultureInfo.InvariantCulture)}%）を抽出しました。");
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
                sb.AppendLine($"### #{rank}: `{s.SessionId}`（スコア: **{s.InefficiencyScore}**）");
                sb.AppendLine();
                sb.AppendLine($"- **クライアント / モデル**: `{s.SourceClient}` / `{s.PrimaryModel}`（{s.PrimaryModelTier}）");
                sb.AppendLine($"- **期間 (UTC)**: `{s.StartedAtUtc}` 〜 `{s.EndedAtUtc}`");
                sb.AppendLine(
                    $"- **指標**: `chat`={s.ChatTurns}ターン / ツール={s.ToolCallCount}回（エラー {s.ToolErrorCount}回） / 入力={s.TotalInputTokens:N0} / 出力={s.TotalOutputTokens:N0} / 加重キャッシュ率={s.WeightedCacheHitRatePct.ToString("F2", CultureInfo.InvariantCulture)}%");
                sb.AppendLine("- **該当ルール**:");
                foreach (var r in s.TriggeredRules)
                {
                    sb.AppendLine($"  - `[{r.RuleId}]` **{r.Category}** (+{r.Score}点): {r.Reason}");
                }
                if (s.FailedTools.Count > 0)
                {
                    sb.AppendLine("- **主な失敗ツール**:");
                    foreach (var ft in s.FailedTools.Take(5))
                    {
                        var errInfo = string.IsNullOrWhiteSpace(ft.ErrorType) ? "ERROR" : ft.ErrorType;
                        sb.AppendLine($"  - `{ft.ToolName}` ({ft.StartTimeUtc}): {errInfo}");
                    }
                }
                sb.AppendLine();
                rank++;
            }
        }

        return sb.ToString();
    }
}
