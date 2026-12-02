using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;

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
        var systemPrompt = BuildSystemPrompt(assets.Count > 0);
        var sb = new StringBuilder();
        bool truncated = false;

        // 1. Compact Telemetry KPI & Model Summary
        var o = report.Overall;
        sb.AppendLine("# 1. テレメトリ分析サマリー");
        sb.AppendLine($"- 期間 (UTC): {report.FromUtc} .. {report.ToUtc}");
        sb.AppendLine($"- セッション数: {o.TotalSessions} / chat ターン数: {o.TotalChatTurns} / ツール呼出: {o.TotalToolCalls} (エラー: {o.TotalToolErrors})");
        sb.AppendLine($"- 総トークン (chat のみ): input={o.TotalInputTokens:N0}, output={o.TotalOutputTokens:N0}, cache_read={o.TotalCacheReadInputTokens:N0}");
        sb.AppendLine($"- 加重キャッシュヒット率: {o.WeightedCacheHitRatePct.ToString("F2", CultureInfo.InvariantCulture)}%");
        sb.AppendLine($"- 抽出対象: 全 {report.Selection.AnalyzedSessions} セッション中 ルール該当 {report.Selection.FlaggedSessions} 件 → 上位 {report.Selection.SelectedSessions} 件 (上位 {report.Selection.ConfiguredTopPercent:F1}%)");
        sb.AppendLine();

        sb.AppendLine("## モデル別集計");
        if (report.Models.Count == 0)
        {
            sb.AppendLine("- (データなし)");
        }
        else
        {
            sb.AppendLine("| model | tier | turns | sessions | input_tok | output_tok | cache_read_tok | weighted_cache_% |");
            sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var m in report.Models)
            {
                sb.AppendLine($"| {m.Model} | {m.Tier} | {m.ChatTurns} | {m.SessionCount} | {m.InputTokens} | {m.OutputTokens} | {m.CacheReadInputTokens} | {m.WeightedCacheHitRatePct.ToString("F2", CultureInfo.InvariantCulture)}% |");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## エラー発生ツール上位");
        if (report.TopFailedTools.Count == 0)
        {
            sb.AppendLine("- (エラーツールなし)");
        }
        else
        {
            foreach (var t in report.TopFailedTools.Take(10))
            {
                sb.AppendLine($"- `{t.ToolName}`: errors={t.ErrorCount}/{t.TotalCalls} ({t.ErrorRatePct.ToString("F1", CultureInfo.InvariantCulture)}%)");
            }
        }
        sb.AppendLine();

        // 2. Existing Repository Instructions & Skills (budgeted)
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
                sb.AppendLine($"- `{a.RelativePath}` ({a.Kind}, {a.FullLengthChars:N0} chars)");
            }
            sb.AppendLine();

            int assetBudget = Math.Max(1000, _options.MaxInstructionsTotalChars);
            int usedAssetChars = 0;

            foreach (var asset in assets)
            {
                int remaining = assetBudget - usedAssetChars;
                if (remaining < 200)
                {
                    truncated = true;
                    sb.AppendLine($"_...以降 {assets.Count - includedAssets} 件の資産ファイルは文字数予算上限のため抜粋を省略しました。_");
                    break;
                }

                int maxForFile = Math.Min(_options.MaxInstructionCharsPerFile, remaining);
                var excerpt = BuildMarkdownBudgetExcerpt(asset.Content, maxForFile, out var fileWasTruncated);
                if (fileWasTruncated) truncated = true;

                sb.AppendLine($"## FILE: `{asset.RelativePath}` ({asset.Kind})");
                sb.AppendLine("```markdown");
                sb.AppendLine(excerpt);
                sb.AppendLine("```");
                sb.AppendLine();

                usedAssetChars += excerpt.Length;
                includedAssets++;
            }
        }

        // 3. Extracted Inefficient Sessions (fit strictly inside remaining MaxPromptChars budget)
        sb.AppendLine("# 3. 抽出された非効率セッション詳細");
        int maxTotalUserChars = Math.Max(4000, _options.MaxPromptChars - systemPrompt.Length);
        int includedSessions = 0;

        var candidateSessions = report.InefficientSessions.Take(Math.Max(1, _options.MaxSessionsInPrompt)).ToList();
        if (candidateSessions.Count == 0)
        {
            sb.AppendLine("- 閾値を超過した非効率セッションはありませんでした。モデル使い分け・キャッシュ率の観点から予防的改善案を提案してください。");
        }
        else
        {
            foreach (var s in candidateSessions)
            {
                var block = FormatSessionBlock(s);
                if (sb.Length + block.Length > maxTotalUserChars)
                {
                    // Try a compact version without turn text excerpts before giving up
                    var compactBlock = FormatSessionBlock(s, includeTurnText: false);
                    if (sb.Length + compactBlock.Length <= maxTotalUserChars)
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

        var userPrompt = sb.ToString();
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
        var sb = new StringBuilder();
        sb.AppendLine($"## Session `{s.SessionId}` (score={s.InefficiencyScore}, client={s.SourceClient}, model={s.PrimaryModel}[{s.PrimaryModelTier}])");
        sb.AppendLine($"- metrics: chat_turns={s.ChatTurns}, tools={s.ToolCallCount} (errors={s.ToolErrorCount}, max_same_tool={s.MaxConsecutiveSameToolCalls} '{s.MostRepeatedToolName ?? "-"}', max_err_streak={s.MaxConsecutiveToolErrors}), input={s.TotalInputTokens:N0}, output={s.TotalOutputTokens:N0}, cache_hit={s.WeightedCacheHitRatePct.ToString("F1", CultureInfo.InvariantCulture)}%");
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
                sb.AppendLine($"  - Turn#{t.TurnIndex} ({t.Model}, in={t.InputTokens:N0}, out={t.OutputTokens:N0}, cache={t.CacheReadInputTokens:N0})");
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
        // Preserve head + Markdown headings outline from the remaining portion
        int headChars = Math.Max(200, (int)(maxChars * 0.75));
        var head = content[..Math.Min(headChars, content.Length)];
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
        sb.AppendLine($"... [TRUNCATED: 元のサイズ {content.Length:N0} 文字 -> 予算上限により抜粋] ...");
        if (outline.Count > 0)
        {
            sb.AppendLine("<!-- 省略部分の Markdown 見出し一覧 -->");
            foreach (var h in outline)
            {
                if (sb.Length + h.Length + 4 > maxChars) break;
                sb.AppendLine(h);
            }
        }

        return sb.ToString();
    }
}
