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
        if (report.BaselineComparison is { } bcMeta)
        {
            sb.AppendLine($"- **ベースライン比較対象**: `{bcMeta.BaselineFromUtc}` 〜 `{bcMeta.BaselineToUtc}`（`{TextSafety.SanitizeInlineMarkdown(bcMeta.BaselineSource)}`）");
        }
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

        if (report.BaselineComparison is { } baseline)
        {
            RenderBaselineSection(sb, baseline, inv);
        }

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
            bool hasExtendedCols = report.TopFailedTools.Any(t => t.AffectedSessionCount > 0 || t.ConsecutiveRetrySessionCount > 0);
            if (hasExtendedCols)
            {
                sb.AppendLine("| ツール名 | カテゴリ | 呼び出し回数 | エラー回数 | エラー率 | 影響セッション | 連続失敗セッション |");
                sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: |");
                foreach (var t in report.TopFailedTools)
                {
                    var safeTool = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell(t.ToolName));
                    var safeCat = TextSafety.EscapeMarkdownTableCell(t.Category);
                    sb.AppendLine(string.Create(inv,
                        $"| {safeTool} | {safeCat} | {t.TotalCalls:N0} | {t.ErrorCount:N0} | {t.ErrorRatePct:F2}% | {t.AffectedSessionCount:N0} | {t.ConsecutiveRetrySessionCount:N0} |"));
                }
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
        }
        sb.AppendLine();

        if (report.CrossSession?.RecurringToolErrors is { Count: > 0 } recurringErrors)
        {
            sb.AppendLine("### 複数セッション横断の再発ツールエラー上位");
            sb.AppendLine();
            sb.AppendLine("| ツール名 | エラーシグネチャ | 発生回数 | 影響セッション (比率) | 連続失敗セッション |");
            sb.AppendLine("| :--- | :--- | ---: | ---: | ---: |");
            foreach (var r in recurringErrors.Take(12))
            {
                var safeTool = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell(r.ToolName));
                var safeSig = TextSafety.EscapeMarkdownTableCell(r.ErrorSignature);
                sb.AppendLine(string.Create(inv,
                    $"| {safeTool} | {safeSig} | {r.OccurrenceCount:N0} | {r.AffectedSessionCount:N0} ({r.AffectedSessionRatioPct:F1}%) | {r.ConsecutiveRetrySessionCount:N0} |"));
            }
            sb.AppendLine();
        }

        int nextSectionNum = 4;
        if (report.CrossSession is { } cs)
        {
            RenderCrossSessionSection(sb, cs, inv, nextSectionNum++);
        }

        if (report.RuleAttribution is { TotalRules: > 0 } ra)
        {
            RenderRuleAttributionSection(sb, ra, inv, nextSectionNum++);
        }

        sb.AppendLine(string.Create(inv, $"## {nextSectionNum}. 非効率セッション抽出結果（AI 改善提案対象）"));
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

    private static void RenderBaselineSection(StringBuilder sb, BaselineComparison bc, CultureInfo inv)
    {
        var d = bc.Overall;
        sb.AppendLine("### ベースライン比較（前回比）");
        sb.AppendLine();
        if (d.BaselineSessions == 0)
        {
            sb.AppendLine("> **注記**: ベースライン対象期間のセッション数が 0 件のため、差分値は参考値です。");
            sb.AppendLine();
        }
        sb.AppendLine("| 指標 | 前回 | 今回 | 差分 |");
        sb.AppendLine("| :--- | ---: | ---: | ---: |");
        sb.AppendLine(string.Create(inv, $"| セッション数 | {d.BaselineSessions:N0} | {d.CurrentSessions:N0} | {FormatSignedInt(d.SessionsDelta)}{FormatOptPct(d.SessionsDeltaPct)} |"));
        sb.AppendLine(string.Create(inv, $"| 平均ターン数 / セッション | {d.BaselineAvgTurnsPerSession:F1} | {d.CurrentAvgTurnsPerSession:F1} | {FormatSignedDouble(d.AvgTurnsPerSessionDelta, "F1")} |"));
        sb.AppendLine(string.Create(inv, $"| 総入力トークン | {d.BaselineInputTokens:N0} | {d.CurrentInputTokens:N0} | {FormatSignedLong(d.InputTokensDelta)}{FormatOptPct(d.InputTokensDeltaPct)} |"));
        sb.AppendLine(string.Create(inv, $"| 加重キャッシュヒット率 | {d.BaselineWeightedCacheHitRatePct:F2}% | {d.CurrentWeightedCacheHitRatePct:F2}% | {FormatSignedDouble(d.WeightedCacheHitRateDeltaPt, "F2")} pt |"));
        sb.AppendLine(string.Create(inv, $"| ツールエラー率 | {d.BaselineToolErrorRatePct:F2}% | {d.CurrentToolErrorRatePct:F2}% | {FormatSignedDouble(d.ToolErrorRateDeltaPt, "F2")} pt |"));
        sb.AppendLine(string.Create(inv, $"| 非効率セッション比率 | {d.BaselineFlaggedSessionRatioPct:F2}% | {d.CurrentFlaggedSessionRatioPct:F2}% | {FormatSignedDouble(d.FlaggedSessionRatioDeltaPt, "F2")} pt |"));
        sb.AppendLine();

        var persistent = bc.RecurringToolErrors
            .Where(e => e.Status is "worsened" or "persistent")
            .Take(8)
            .ToList();
        if (persistent.Count > 0)
        {
            sb.AppendLine("**前回から継続・悪化しているツールエラー（未解消）**:");
            foreach (var e in persistent)
            {
                var label = e.Status == "worsened" ? "悪化" : "継続";
                sb.AppendLine(string.Create(inv,
                    $"- `[{label}]` {TextSafety.FormatInlineCode(e.ToolName)} — {TextSafety.SanitizeInlineMarkdown(e.ErrorSignature)}（前回 {e.BaselineOccurrences}件/{e.BaselineAffectedSessions}セッション → 今回 {e.CurrentOccurrences}件/{e.CurrentAffectedSessions}セッション）"));
            }
            sb.AppendLine();
        }

        var resolved = bc.RecurringToolErrors
            .Where(e => e.Status == "resolved")
            .Take(5)
            .ToList();
        if (resolved.Count > 0)
        {
            sb.AppendLine("**前回から解消されたツールエラー**:");
            foreach (var e in resolved)
            {
                sb.AppendLine(string.Create(inv,
                    $"- `[解消]` {TextSafety.FormatInlineCode(e.ToolName)} — {TextSafety.SanitizeInlineMarkdown(e.ErrorSignature)}（前回 {e.BaselineOccurrences}件 → 0件）"));
            }
            sb.AppendLine();
        }
    }

    private static void RenderCrossSessionSection(StringBuilder sb, CrossSessionSummary cs, CultureInfo inv, int sectionNum)
    {
        sb.AppendLine(string.Create(inv, $"## {sectionNum}. 横断分析サマリー（全セッション対象）"));
        sb.AppendLine();
        sb.AppendLine(string.Create(inv,
            $"- **健全 vs 非効率セッション**: 健全 {cs.HealthySessions:N0} 件（平均 {cs.HealthyAvgTurns:F1} ターン / キャッシュ率 {cs.HealthyWeightedCacheHitRatePct:F1}%） vs 非効率 {cs.FlaggedSessions:N0} 件（比率 {cs.FlaggedSessionRatioPct:F1}% / 平均 {cs.FlaggedAvgTurns:F1} ターン / キャッシュ率 {cs.FlaggedWeightedCacheHitRatePct:F1}%）"));
        sb.AppendLine(string.Create(inv,
            $"- **セッション規模分布**: ターン数 中央値 {cs.MedianTurnsPerSession:F1} / P90 {cs.P90TurnsPerSession}、入力トークン 中央値 {cs.MedianInputTokensPerSession:N0} / P90 {cs.P90InputTokensPerSession:N0}"));
        if (cs.OverprovisionedHighTierSessions > 0 || cs.LowCacheSessions > 0)
        {
            sb.AppendLine(string.Create(inv,
                $"- **コスト効率リスク**: 高単価モデル軽量過剰利用 {cs.OverprovisionedHighTierSessions:N0} セッション（入力 {cs.OverprovisionedHighTierInputTokens:N0} tokens） / 低キャッシュ効率セッション {cs.LowCacheSessions:N0} 件（入力 {cs.LowCacheInputTokens:N0} tokens）"));
        }
        sb.AppendLine();

        if (cs.AnomalyPatterns.Count > 0)
        {
            sb.AppendLine("### ルール別該当分布（全セッション）");
            sb.AppendLine();
            sb.AppendLine("| ルール ID | カテゴリ | 該当セッション数 | 全体比率 | 該当セッション入力トークン | ツールエラー合計 |");
            sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: |");
            foreach (var p in cs.AnomalyPatterns)
            {
                sb.AppendLine(string.Create(inv,
                    $"| `{p.RuleId}` | {TextSafety.EscapeMarkdownTableCell(p.Category)} | {p.SessionCount:N0} | {p.SessionRatioPct:F1}% | {p.TotalInputTokensInSessions:N0} | {p.TotalToolErrorsInSessions:N0} |"));
            }
            sb.AppendLine();
        }

        if (cs.ToolCategories.Any(c => c.TotalCalls > 0))
        {
            sb.AppendLine("### ツールカテゴリ別集計（MCP / Skill / Built-in）");
            sb.AppendLine();
            sb.AppendLine("| カテゴリ | ツール種類数 | 総呼出回数 | エラー数 | エラー率 |");
            sb.AppendLine("| :--- | ---: | ---: | ---: | ---: |");
            foreach (var c in cs.ToolCategories)
            {
                sb.AppendLine(string.Create(inv,
                    $"| {TextSafety.EscapeMarkdownTableCell(c.Category)} | {c.DistinctTools:N0} | {c.TotalCalls:N0} | {c.ErrorCount:N0} | {c.ErrorRatePct:F2}% |"));
            }
            sb.AppendLine();
        }

        if (cs.ObservedAssetSignals.Count > 0)
        {
            sb.AppendLine("### 観測された Skill / Prompt / Agent / 指示書シグナル");
            sb.AppendLine();
            sb.AppendLine("| シグナル種別 | 識別子 | 観測回数 | セッション数 | エラー数 |");
            sb.AppendLine("| :--- | :--- | ---: | ---: | ---: |");
            foreach (var s in cs.ObservedAssetSignals.Take(20))
            {
                var safeId = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell(s.Identifier));
                sb.AppendLine(string.Create(inv,
                    $"| `{s.SignalKind}` | {safeId} | {s.InvocationCount:N0} | {s.SessionCount:N0} | {s.ErrorCount:N0} |"));
            }
            sb.AppendLine();
        }
    }

    private static void RenderRuleAttributionSection(StringBuilder sb, RuleAttributionReport ra, CultureInfo inv, int sectionNum)
    {
        sb.AppendLine(string.Create(inv, $"## {sectionNum}. 指示書・Skill の行別効き目サマリー（決定論的照合）"));
        sb.AppendLine();
        sb.AppendLine(string.Create(inv,
            $"- **集計概要**: 資産ファイル {ra.ScannedAssetFiles:N0} 件 / 抽出ルール {ra.TotalRules:N0} 行（対象 {ra.AnalyzedSessions:N0} セッション） — 効いた: **{ra.FollowedRules}** / 違反: **{ra.ViolatedRules}** / 混在: **{ra.MixedRules}** / 未観測: **{ra.UnobservedRules}** / 抽象方針(LLM意味判定対象): **{ra.SemanticOnlyRules}**"));
        sb.AppendLine();

        if (ra.Assets.Count > 0)
        {
            sb.AppendLine("| ファイル | 配信方式 | 総ルール | 効いた | 違反・混在 | 未観測 | 抽象(LLM) |");
            sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: |");
            foreach (var a in ra.Assets)
            {
                var safePath = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell(a.RelativePath));
                sb.AppendLine(string.Create(inv,
                    $"| {safePath} | `{a.DeliveryMode}` | {a.TotalRules:N0} | {a.FollowedCount:N0} | {a.ViolatedCount + a.MixedCount:N0} | {a.UnobservedCount:N0} | {a.SemanticOnlyCount:N0} |"));
            }
            sb.AppendLine();
        }

        var highlighted = ra.Rules
            .Where(r => r.Status is "violated" or "mixed" or "followed")
            .OrderBy(r => r.Status == "violated" ? 0 : r.Status == "mixed" ? 1 : 2)
            .ThenByDescending(r => r.ViolatedHits)
            .ThenByDescending(r => r.FollowedHits)
            .Take(15)
            .ToList();

        if (highlighted.Count > 0)
        {
            sb.AppendLine("### 効き目・違反が観測された主要ルール行");
            sb.AppendLine();
            sb.AppendLine("| ファイル:行 | 極性 | 機械判定 | 遵守/違反 (セッション) | ルール要約 |");
            sb.AppendLine("| :--- | :--- | :--- | ---: | :--- |");
            foreach (var r in highlighted)
            {
                var loc = TextSafety.FormatInlineCode(TextSafety.EscapeMarkdownTableCell($"{r.RelativePath}:L{r.LineNumber}"));
                var preview = TextSafety.EscapeMarkdownTableCell(TextSafety.Truncate(r.RawLine, 95) ?? r.RawLine);
                sb.AppendLine(string.Create(inv,
                    $"| {loc} | `{r.Polarity}` | `{r.Status}` | {r.FollowedHits} / {r.ViolatedHits} ({r.MatchedSessionCount}s) | {preview} |"));
            }
            sb.AppendLine();
        }
    }

    private static string FormatSignedInt(int v) => v > 0 ? $"+{v:N0}" : v.ToString("N0", CultureInfo.InvariantCulture);
    private static string FormatSignedLong(long v) => v > 0 ? $"+{v:N0}" : v.ToString("N0", CultureInfo.InvariantCulture);
    private static string FormatSignedDouble(double v, string fmt) =>
        (v > 0 ? "+" : string.Empty) + v.ToString(fmt, CultureInfo.InvariantCulture);
    private static string FormatOptPct(double? pct) =>
        pct.HasValue ? $" ({(pct.Value > 0 ? "+" : string.Empty)}{pct.Value.ToString("F1", CultureInfo.InvariantCulture)}%)" : string.Empty;
}
