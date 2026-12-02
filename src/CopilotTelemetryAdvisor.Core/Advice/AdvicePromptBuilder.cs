using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Security;

namespace CopilotTelemetryAdvisor.Core.Advice;

public sealed record BuiltAdvicePrompt(
    string SystemPrompt,
    string UserPrompt,
    int TotalChars,
    int EstimatedTokens,
    int IncludedSessionsCount,
    int IncludedAssetsCount,
    bool WasTruncated);

public sealed class AdvicePromptBuilder
{
    private readonly AdviceOptions _options;

    public AdvicePromptBuilder(AdviceOptions? options = null)
    {
        _options = options ?? new AdviceOptions();
    }

    public BuiltAdvicePrompt Build(AnalysisReport report, IReadOnlyList<CopilotAssetFile> assets)
    {
        var inv = CultureInfo.InvariantCulture;
        var systemPrompt = BuildSystemPrompt(assets.Count > 0);
        var sb = new StringBuilder();
        bool truncated = false;

        int maxTotalUserChars = Math.Max(2000, _options.MaxPromptChars - systemPrompt.Length);

        // 1. Compact Telemetry KPI & Model Summary
        var o = report.Overall;
        sb.AppendLine("# 1. テレメトリ分析サマリー");
        sb.AppendLine($"- 期間 (UTC): {report.FromUtc} .. {report.ToUtc}");
        sb.AppendLine(string.Create(inv, $"- セッション数: {o.TotalSessions} / chat ターン数: {o.TotalChatTurns} / ツール呼出: {o.TotalToolCalls} (エラー: {o.TotalToolErrors})"));
        sb.AppendLine(string.Create(inv, $"- 総トークン (chat のみ): input={o.TotalInputTokens:N0}, output={o.TotalOutputTokens:N0}, cache_read={o.TotalCacheReadInputTokens:N0}"));
        sb.AppendLine(string.Create(inv, $"- 加重キャッシュヒット率: {o.WeightedCacheHitRatePct:F2}%"));
        if (o.AvgChatLatencyMs > 0)
        {
            sb.AppendLine(string.Create(inv, $"- 平均チャット応答時間: {o.AvgChatLatencyMs:F0} ms"));
        }
        sb.AppendLine(string.Create(inv, $"- 抽出対象: 全 {report.Selection.AnalyzedSessions} セッション中 ルール該当 {report.Selection.FlaggedSessions} 件 → 上位 {report.Selection.SelectedSessions} 件 (上位 {report.Selection.ConfiguredTopPercent:F1}%)"));
        sb.AppendLine();

        sb.AppendLine("## モデル別集計");
        if (report.Models.Count == 0)
        {
            sb.AppendLine("- (データなし)");
        }
        else
        {
            bool hasLatency = report.Models.Any(m => m.AvgLatencyMs > 0 || m.P95LatencyMs > 0);
            if (hasLatency)
            {
                sb.AppendLine("| model | tier | turns | sessions | input_tok | output_tok | cache_read_tok | weighted_cache_% | avg_ms | p95_ms |");
                sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            }
            else
            {
                sb.AppendLine("| model | tier | turns | sessions | input_tok | output_tok | cache_read_tok | weighted_cache_% |");
                sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |");
            }

            foreach (var m in report.Models)
            {
                if (hasLatency)
                {
                    sb.AppendLine(string.Create(inv,
                        $"| {TextSafety.EscapeMarkdownTableCell(m.Model)} | {TextSafety.EscapeMarkdownTableCell(m.Tier)} | {m.ChatTurns} | {m.SessionCount} | {m.InputTokens} | {m.OutputTokens} | {m.CacheReadInputTokens} | {m.WeightedCacheHitRatePct:F2}% | {m.AvgLatencyMs:F0} | {m.P95LatencyMs} |"));
                }
                else
                {
                    sb.AppendLine(string.Create(inv,
                        $"| {TextSafety.EscapeMarkdownTableCell(m.Model)} | {TextSafety.EscapeMarkdownTableCell(m.Tier)} | {m.ChatTurns} | {m.SessionCount} | {m.InputTokens} | {m.OutputTokens} | {m.CacheReadInputTokens} | {m.WeightedCacheHitRatePct:F2}% |"));
                }
            }
        }
        sb.AppendLine();

        if (report.Clients is { Count: > 1 })
        {
            sb.AppendLine("## クライアント別利用状況");
            sb.AppendLine("| client | sessions | turns | tool_errors | input_tok | weighted_cache_% |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: |");
            foreach (var c in report.Clients)
            {
                sb.AppendLine(string.Create(inv,
                    $"| {TextSafety.EscapeMarkdownTableCell(c.SourceClient)} | {c.SessionCount} | {c.ChatTurns} | {c.ToolErrors} | {c.InputTokens} | {c.WeightedCacheHitRatePct:F2}% |"));
            }
            sb.AppendLine();
        }

        sb.AppendLine("## エラー発生ツール上位");
        if (report.TopFailedTools.Count == 0)
        {
            sb.AppendLine("- (エラーツールなし)");
        }
        else
        {
            foreach (var t in report.TopFailedTools.Take(10))
            {
                sb.AppendLine(string.Create(inv, $"- `{t.ToolName}`: errors={t.ErrorCount}/{t.TotalCalls} ({t.ErrorRatePct:F1}%)"));
            }
        }
        sb.AppendLine();

        // 2. Existing Repository Instructions & Skills (budgeted against both MaxInstructionsTotalChars and MaxPromptChars)
        sb.AppendLine("# 2. 現行の copilot-instructions.md / SKILL.md 資産");
        int includedAssets = 0;
        if (assets.Count == 0)
        {
            sb.AppendLine("現行リポジトリには `.github/copilot-instructions.md` および `SKILL.md` はまだ存在しません。");
            sb.AppendLine("改善差分ではなく、このテレメトリ傾向を踏まえた **初回導入用の具体テンプレート** を提案してください。");
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine($"検出ファイル数: {assets.Count}");
            foreach (var a in assets)
            {
                sb.AppendLine(string.Create(inv, $"- `{a.RelativePath}` ({a.Kind}, {a.FullLengthChars:N0} chars)"));
            }
            sb.AppendLine();

            int remainingAfterSummary = Math.Max(0, maxTotalUserChars - sb.Length);
            // Reserve space for Section 3 (inefficient sessions) so assets never starve session evidence
            int promptAwareAssetCap = report.InefficientSessions.Count > 0
                ? Math.Max(500, (int)(remainingAfterSummary * 0.55))
                : Math.Max(500, remainingAfterSummary - 300);
            int configuredAssetBudget = Math.Max(500, _options.MaxInstructionsTotalChars);
            int effectiveAssetBudget = Math.Min(configuredAssetBudget, promptAwareAssetCap);
            int maxPerFile = Math.Max(200, _options.MaxInstructionCharsPerFile);
            int usedAssetChars = 0;

            foreach (var asset in assets)
            {
                int remaining = effectiveAssetBudget - usedAssetChars;
                if (remaining < 200)
                {
                    truncated = true;
                    sb.AppendLine($"_...以降 {assets.Count - includedAssets} 件の資産ファイルは文字数予算上限のため抜粋を省略しました。_");
                    sb.AppendLine();
                    break;
                }

                var headerLine = $"## FILE: `{asset.RelativePath}` ({asset.Kind})";
                int maxForFile = Math.Min(maxPerFile, Math.Max(120, remaining - headerLine.Length - 24));
                var safeContent = _options.RedactPromptSecrets
                    ? SecretRedactor.RedactNonNull(asset.Content)
                    : asset.Content;
                var excerpt = BuildMarkdownBudgetExcerpt(safeContent, maxForFile, out var fileWasTruncated);
                if (fileWasTruncated) truncated = true;

                var fence = TextSafety.ComputeMarkdownFence(excerpt, minBackticks: 3);
                int beforeLen = sb.Length;
                sb.AppendLine(headerLine);
                sb.Append(fence).AppendLine("markdown");
                sb.AppendLine(excerpt);
                sb.AppendLine(fence);
                sb.AppendLine();

                usedAssetChars += sb.Length - beforeLen;
                includedAssets++;
            }
        }

        // 3. Extracted Inefficient Sessions (fit strictly inside remaining MaxPromptChars budget)
        sb.AppendLine("# 3. 抽出された非効率セッション詳細");
        int includedSessions = 0;
        const int omissionNoticeReserve = 96;

        var candidateSessions = report.InefficientSessions.Take(Math.Max(1, _options.MaxSessionsInPrompt)).ToList();
        if (candidateSessions.Count == 0)
        {
            sb.AppendLine("- 閾値を超過した非効率セッションはありませんでした。モデル使い分け・キャッシュ率の観点から予防的改善案を提案してください。");
        }
        else
        {
            for (int i = 0; i < candidateSessions.Count; i++)
            {
                var s = candidateSessions[i];
                bool hasMoreAfterThis = i + 1 < candidateSessions.Count;
                int limitForBlock = hasMoreAfterThis ? maxTotalUserChars - omissionNoticeReserve : maxTotalUserChars;

                var block = FormatSessionBlock(s);
                if (sb.Length + block.Length > limitForBlock)
                {
                    // Try a compact version without turn text excerpts before giving up
                    var compactBlock = FormatSessionBlock(s, includeTurnText: false);
                    if (sb.Length + compactBlock.Length <= limitForBlock)
                    {
                        sb.Append(compactBlock);
                        includedSessions++;
                        truncated = true;
                        continue;
                    }

                    truncated = true;
                    sb.AppendLine($"_...残り {candidateSessions.Count - includedSessions} セッションはトークン節約のため省略しました。_");
                    break;
                }

                sb.Append(block);
                includedSessions++;
            }
        }

        var userPrompt = _options.RedactPromptSecrets
            ? SecretRedactor.RedactNonNull(sb.ToString())
            : sb.ToString();
        var totalChars = systemPrompt.Length + userPrompt.Length;
        // Rough conservative token estimate for mixed Japanese + English (~2.5 chars/token)
        var estTokens = (int)Math.Ceiling(totalChars / 2.5);

        return new BuiltAdvicePrompt(
            SystemPrompt: systemPrompt,
            UserPrompt: userPrompt,
            TotalChars: totalChars,
            EstimatedTokens: estTokens,
            IncludedSessionsCount: includedSessions,
            IncludedAssetsCount: includedAssets,
            WasTruncated: truncated);
    }

    private static string BuildSystemPrompt(bool hasExistingAssets)
    {
        var diffInstruction = hasExistingAssets
            ? "既存ファイル（`.github/copilot-instructions.md` や `SKILL.md` 等）に対して、具体的な **追記・削除・分割の差分提案**（`diff` コードブロックまたは Before/After 形式）を提示してください。肥大化・重複ルールがあれば削減や分割も提案してください。"
            : "現行リポジトリには `copilot-instructions.md` / `SKILL.md` が未整備のため、分析データから判明した課題を防ぐための **初回作成用 `.github/copilot-instructions.md` テンプレート** と主要 Skill 案を具体的に提示してください。";

        return $"""
            あなたはソフトウェア開発チームの GitHub Copilot 活用を最適化するプリンシパル・デベロッパー生産性エンジニアです。
            提供される「GitHub Copilot 利用テレメトリのルールベース抽出結果」と「現行の指示書・Skill 資産」のみを根拠に、具体的かつ実務で即適用できる改善提案レポートを **日本語の Markdown** で作成してください。

            ## 厳守事項
            - 入力に含まれない数値・ファイルパス・ツール名を捏造しないこと。根拠となるセッション ID やツール名・数値を明記すること。
            - 抽象的な精神論は避け、チームがそのまま PR に取り込める具体的な記述・差分・ルール案に落とし込むこと。
            - 機密情報やトークン（`[REDACTED]` 等）を推測・復元しようとしないこと。

            ## 必須出力セクション構成
            1. `## 1. エグゼクティブサマリー`
               - 最も優先度が高いボトルネック Top 3（根拠メトリクス・セッション ID 付き）と期待改善効果。
            2. `## 2. copilot-instructions.md / SKILL.md 改善提案`
               - {diffInstruction}
            3. `## 3. 新規 Skill / Prompt File 候補`
               - ツール失敗連鎖・手戻りターンが多い作業パターンから、再利用価値の高い新規 `SKILL.md` または `.github/prompts/*.prompt.md` の候補（ファイル名案・起動条件・骨子）を 1〜3 件提案。
            4. `## 4. モデル使い分け・キャッシュ効率化ガイドライン見直し`
               - モデル別の実測値（高単価モデルの軽量タスク過剰使用、加重キャッシュヒット率の低いモデル／利用パターン）に基づき、タスク種別ごとの推奨モデル表とキャッシュ効率を高めるプロンプト運用ルールを提示。
            5. `## 5. 優先アクションチェックリスト`
               - 今週実施する P0 / P1 タスクを箇条書きチェックリスト形式で整理。
            """;
    }

    private static string FormatSessionBlock(InefficientSessionReport s, bool includeTurnText = true)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"## Session `{s.SessionId}` (score={s.InefficiencyScore}, client={s.SourceClient}, model={s.PrimaryModel}[{s.PrimaryModelTier}])");
        var durSuffix = s.TotalDurationMs > 0
            ? string.Create(inv, $", duration={s.TotalDurationMs:N0}ms")
            : string.Empty;
        sb.AppendLine(string.Create(inv,
            $"- metrics: chat_turns={s.ChatTurns}, tools={s.ToolCallCount} (errors={s.ToolErrorCount}, max_same_tool={s.MaxConsecutiveSameToolCalls} '{s.MostRepeatedToolName ?? "-"}', max_err_streak={s.MaxConsecutiveToolErrors}), input={s.TotalInputTokens:N0}, output={s.TotalOutputTokens:N0}, cache_hit={s.WeightedCacheHitRatePct:F1}%{durSuffix}"));
        sb.AppendLine("- triggered_rules:");
        foreach (var r in s.TriggeredRules)
        {
            sb.AppendLine($"  - [{r.RuleId}] (+{r.Score}) {r.Category}: {r.Reason}");
        }

        if (s.FailedTools.Count > 0)
        {
            sb.AppendLine("- failed_tools:");
            foreach (var ft in s.FailedTools.Take(5))
            {
                sb.AppendLine($"  - `{ft.ToolName}` err={ft.ErrorType ?? "ERROR"} args={ft.ArgumentsExcerpt ?? "-"} result={ft.ResultExcerpt ?? "-"}");
            }
        }

        if (includeTurnText && s.TurnExcerpts.Count > 0)
        {
            sb.AppendLine("- representative_turns:");
            foreach (var t in s.TurnExcerpts.Take(4))
            {
                sb.AppendLine(string.Create(inv, $"  - Turn#{t.TurnIndex} ({t.Model}, in={t.InputTokens:N0}, out={t.OutputTokens:N0}, cache={t.CacheReadInputTokens:N0})"));
                if (!string.IsNullOrWhiteSpace(t.InputExcerpt))
                    sb.AppendLine($"    - user/in: {t.InputExcerpt}");
                if (!string.IsNullOrWhiteSpace(t.OutputExcerpt))
                    sb.AppendLine($"    - assistant/out: {t.OutputExcerpt}");
            }
        }

        sb.AppendLine();
        return sb.ToString();
    }

    private static string BuildMarkdownBudgetExcerpt(string content, int maxChars, out bool wasTruncated)
    {
        if (content.Length <= maxChars)
        {
            wasTruncated = false;
            return content;
        }

        wasTruncated = true;
        var notice = string.Create(CultureInfo.InvariantCulture,
            $"... [TRUNCATED: 元のサイズ {content.Length:N0} 文字 -> 予算上限により抜粋] ...");

        if (maxChars <= notice.Length + 20)
        {
            return TextSafety.TruncateWithinBudget(content, maxChars, "...");
        }

        // Preserve head + Markdown headings outline from the remaining portion strictly within maxChars
        int availableForHeadAndOutline = maxChars - notice.Length - 6;
        int headChars = Math.Max(80, Math.Min(availableForHeadAndOutline, (int)(availableForHeadAndOutline * 0.78)));
        var head = TextSafety.SafeSlice(content, headChars);
        var remainder = content[head.Length..];

        var outline = remainder
            .Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.TrimStart().StartsWith('#'))
            .Take(25)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine(head);
        sb.AppendLine();
        sb.AppendLine(notice);
        if (outline.Count > 0)
        {
            const string outlineHeader = "<!-- 省略部分の Markdown 見出し一覧 -->";
            if (sb.Length + outlineHeader.Length + outline[0].Length + 6 <= maxChars)
            {
                sb.AppendLine(outlineHeader);
                foreach (var h in outline)
                {
                    if (sb.Length + h.Length + 2 > maxChars) break;
                    sb.AppendLine(h);
                }
            }
        }

        return sb.ToString().TrimEnd();
    }
}
