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
    bool WasTruncated,
    string StageName = "SingleStage");

public sealed class AdvicePromptBuilder
{
    private readonly AdviceOptions _options;

    public AdvicePromptBuilder(AdviceOptions? options = null)
    {
        _options = options ?? new AdviceOptions();
    }

    public BuiltAdvicePrompt Build(AnalysisReport report, IReadOnlyList<CopilotAssetFile> assets) =>
        BuildSingleStage(report, assets, assetDiagnostics: null, baselineComparison: report.BaselineComparison, ruleAttribution: report.RuleAttribution);

    public BuiltAdvicePrompt BuildSingleStage(
        AnalysisReport report,
        IReadOnlyList<CopilotAssetFile> assets,
        AssetDiagnosticsReport? assetDiagnostics = null,
        BaselineComparison? baselineComparison = null,
        RuleAttributionReport? ruleAttribution = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(assets);

        var inv = CultureInfo.InvariantCulture;
        var diag = assetDiagnostics ?? CopilotAssetAnalyzer.Analyze(assets, report, _options.AssetAudit);
        var baseline = baselineComparison ?? report.BaselineComparison;
        var attribution = ruleAttribution ?? report.RuleAttribution;

        var systemPrompt = BuildSingleStageSystemPrompt(assets.Count > 0, baseline is not null, diag, attribution);
        int maxTotalUserChars = ComputeMaxUserChars(systemPrompt.Length);
        var sb = new StringBuilder();
        bool truncated = false;

        // Reserve guaranteed space for Section 2 (assets) and Section 3 (inefficient sessions)
        int sessionReserve = report.InefficientSessions.Count > 0
            ? Math.Min(Math.Max(900, (int)(maxTotalUserChars * 0.28)), Math.Max(600, maxTotalUserChars / 2))
            : 250;
        int summaryMaxLen = Math.Max(1200, (int)(maxTotalUserChars * 0.42));

        // 1. Telemetry Summary + Cross-Session + Baseline
        AppendCoreTelemetrySummary(sb, report, inv);
        if (report.CrossSession is { } cs)
        {
            AppendCrossSessionSummary(sb, cs, inv, compact: sb.Length > summaryMaxLen * 0.65, maxRecurring: 8, includeSamples: sb.Length < summaryMaxLen * 0.55);
        }
        if (baseline is not null)
        {
            AppendBaselineComparisonSummary(sb, baseline, inv, compact: sb.Length > summaryMaxLen);
        }

        // 2. Existing Repository Assets + Deterministic Diagnostics + Rule-Line Attribution Matrix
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
            int availableSection2 = Math.Max(0, maxTotalUserChars - sb.Length - sessionReserve);
            AppendAssetInventoryAndDiagnostics(sb, assets, diag, inv, maxCharsBudget: Math.Max(400, availableSection2 / 4));

            if (attribution is { TotalRules: > 0 })
            {
                int remainingBeforeExcerpts = Math.Max(0, maxTotalUserChars - sb.Length - sessionReserve);
                int ruleBudget = Math.Min(5_500, remainingBeforeExcerpts / 3);
                if (ruleBudget >= 380)
                {
                    AppendRuleAttributionMatrix(sb, attribution, inv, maxCharsBudget: ruleBudget, includeDigests: ruleBudget >= 1_400, maxRules: _options.AssetAudit.MaxRulesInPrompt);
                }
            }

            int remainingForAssetBodies = Math.Max(0, maxTotalUserChars - sb.Length - sessionReserve);
            int configuredAssetBudget = Math.Max(500, _options.MaxInstructionsTotalChars);
            int effectiveAssetBudget = Math.Min(configuredAssetBudget, Math.Max(0, remainingForAssetBodies));
            int maxPerFile = Math.Max(200, _options.MaxInstructionCharsPerFile);

            includedAssets = AppendAssetFileExcerpts(sb, assets, effectiveAssetBudget, maxPerFile, ref truncated);
        }

        // 3. Extracted Inefficient Sessions
        int includedSessions = AppendInefficientSessionsSection(sb, report, maxTotalUserChars, ref truncated);

        return FinalizePrompt(systemPrompt, sb, maxTotalUserChars, includedSessions, includedAssets, ref truncated, "SingleStage");
    }

    public BuiltAdvicePrompt BuildStage1AssetAudit(
        AnalysisReport report,
        IReadOnlyList<CopilotAssetFile> assets,
        AssetDiagnosticsReport? assetDiagnostics = null,
        BaselineComparison? baselineComparison = null,
        RuleAttributionReport? ruleAttribution = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(assets);

        var inv = CultureInfo.InvariantCulture;
        var diag = assetDiagnostics ?? CopilotAssetAnalyzer.Analyze(assets, report, _options.AssetAudit);
        var baseline = baselineComparison ?? report.BaselineComparison;
        var attribution = ruleAttribution ?? report.RuleAttribution;

        var systemPrompt = BuildStage1SystemPrompt(assets.Count > 0, baseline is not null, attribution is { TotalRules: > 0 });
        int maxTotalUserChars = ComputeMaxUserChars(systemPrompt.Length);
        var sb = new StringBuilder();
        bool truncated = false;

        // 1. Compact Telemetry Context (just enough to judge whether existing assets are working or dead)
        AppendCompactTelemetryForStage1(sb, report, baseline, inv);

        // 2. Full Asset Diagnostics + Rule-Line Attribution + Generous Asset File Excerpts (primary focus of Stage 1)
        sb.AppendLine("# 2. 現行の copilot-instructions.md / SKILL.md 資産 ＆ 静的診断（Stage 1 棚卸し対象）");
        int includedAssets = 0;
        if (assets.Count == 0)
        {
            sb.AppendLine("現行リポジトリには `.github/copilot-instructions.md` および `SKILL.md` はまだ存在しません。");
            sb.AppendLine("初回導入用の責務分離アーキテクチャ設計（`copilot-instructions.md` / `*.instructions.md` / `SKILL.md` / `*.prompt.md` の役割分担と上限基準）を提示してください。");
            sb.AppendLine();
        }
        else
        {
            int diagBudget = Math.Max(800, (maxTotalUserChars - sb.Length) / 5);
            AppendAssetInventoryAndDiagnostics(sb, assets, diag, inv, maxCharsBudget: diagBudget, detailed: true);

            if (attribution is { TotalRules: > 0 })
            {
                int ruleBudget = Math.Min(7_500, Math.Max(0, (maxTotalUserChars - sb.Length) / 3));
                if (ruleBudget >= 400)
                {
                    AppendRuleAttributionMatrix(sb, attribution, inv, maxCharsBudget: ruleBudget, includeDigests: true, maxRules: _options.AssetAudit.MaxRulesInPrompt);
                }
            }

            // Stage 1 devotes almost all remaining prompt budget to reading existing assets deeply
            int remainingForAssets = Math.Max(0, maxTotalUserChars - sb.Length - 120);
            int stage1MaxPerFile = Math.Max(_options.MaxInstructionCharsPerFile, 8_000);
            includedAssets = AppendAssetFileExcerpts(sb, assets, remainingForAssets, stage1MaxPerFile, ref truncated);
        }

        return FinalizePrompt(systemPrompt, sb, maxTotalUserChars, includedSessions: 0, includedAssets, ref truncated, "Stage1_AssetAudit");
    }

    public BuiltAdvicePrompt BuildStage2IssueRemediation(
        AnalysisReport report,
        IReadOnlyList<CopilotAssetFile> assets,
        string stage1AssetAuditMarkdown,
        AssetDiagnosticsReport? assetDiagnostics = null,
        BaselineComparison? baselineComparison = null,
        RuleAttributionReport? ruleAttribution = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(assets);

        var inv = CultureInfo.InvariantCulture;
        var diag = assetDiagnostics ?? CopilotAssetAnalyzer.Analyze(assets, report, _options.AssetAudit);
        var baseline = baselineComparison ?? report.BaselineComparison;
        var attribution = ruleAttribution ?? report.RuleAttribution;

        var systemPrompt = BuildStage2SystemPrompt(assets.Count > 0, baseline is not null, attribution is { TotalRules: > 0 });
        int maxTotalUserChars = ComputeMaxUserChars(systemPrompt.Length);
        var sb = new StringBuilder();
        bool truncated = false;

        // 1. Full Telemetry + Cross-Session + Baseline (primary focus of Stage 2)
        AppendCoreTelemetrySummary(sb, report, inv);
        if (report.CrossSession is { } cs)
        {
            AppendCrossSessionSummary(sb, cs, inv, compact: false, maxRecurring: 12, includeSamples: true);
        }
        if (baseline is not null)
        {
            AppendBaselineComparisonSummary(sb, baseline, inv, compact: false);
        }

        // 2. Stage 1 Asset Audit Output + Compact Asset Map (no raw file bodies to preserve session budget!)
        sb.AppendLine("# 2. Stage 1（既存資産整理）の結果サマリー ＆ 資産一覧");
        if (assets.Count == 0)
        {
            sb.AppendLine("- 既存指示書 / Skill ファイル: 0 件（初回導入モード）");
        }
        else
        {
            sb.AppendLine(string.Create(inv,
                $"- 既存資産: {diag.TotalAssetCount} 件（常時注入 {diag.AlwaysLoadedAssetCount} 件 / {diag.AlwaysLoadedTotalChars:N0} 文字, 肥大警告 {diag.BloatFindings.Count} 件, 重複候補 {diag.OverlapFindings.Count} 件, 死蔵候補 {diag.DormantAssets.Count} 件）"));
            if (attribution is { TotalRules: > 0 })
            {
                sb.AppendLine(string.Create(inv,
                    $"- 行別効き目（決定論集計）: 全 {attribution.TotalRules} ルール（効いた={attribution.FollowedRules}, 違反={attribution.ViolatedRules}, 混在={attribution.MixedRules}, 未観測={attribution.UnobservedRules}, 抽象方針={attribution.SemanticOnlyRules}）"));
                var brokenRules = attribution.Rules.Where(r => r.Status is "violated" or "mixed").Take(8).ToList();
                foreach (var br in brokenRules)
                {
                    sb.AppendLine(string.Create(inv,
                        $"  - [{br.RuleId}][{br.Status.ToUpperInvariant()}] `{br.RelativePath}:L{br.LineNumber}` (ok={br.FollowedHits}/ng={br.ViolatedHits}): {TextSafety.Truncate(br.RawLine, 100)}"));
                }
            }
            foreach (var a in diag.Assets.Take(25))
            {
                var warnSuffix = a.Warnings.Count > 0 ? $" [{string.Join(", ", a.Warnings)}]" : string.Empty;
                sb.AppendLine(string.Create(inv, $"- `{a.RelativePath}` ({a.Kind}, status={a.UsageStatus}, obs={a.ObservedInvocations}){warnSuffix}"));
            }
        }
        sb.AppendLine();

        int sessionReserve = report.InefficientSessions.Count > 0
            ? Math.Max(1500, (int)((maxTotalUserChars - sb.Length) * 0.55))
            : 300;
        int stage1Budget = Math.Min(
            Math.Max(800, _options.MaxStage1SummaryChars),
            Math.Max(600, maxTotalUserChars - sb.Length - sessionReserve));

        var safeStage1 = _options.RedactPromptSecrets
            ? SecretRedactor.RedactNonNull(stage1AssetAuditMarkdown ?? string.Empty)
            : (stage1AssetAuditMarkdown ?? string.Empty);
        var stage1Excerpt = BuildMarkdownBudgetExcerpt(safeStage1.Trim(), stage1Budget, out var stage1WasTruncated);
        if (stage1WasTruncated) truncated = true;

        var stage1Fence = TextSafety.ComputeMarkdownFence(stage1Excerpt, minBackticks: 3);
        sb.AppendLine("## Stage 1 出力（資産整理・責務配置方針）");
        sb.Append(stage1Fence).AppendLine("markdown");
        sb.AppendLine(stage1Excerpt);
        sb.AppendLine(stage1Fence);
        sb.AppendLine();

        // 3. Extracted Inefficient Sessions (generous budget)
        int includedSessions = AppendInefficientSessionsSection(sb, report, maxTotalUserChars, ref truncated);

        return FinalizePrompt(systemPrompt, sb, maxTotalUserChars, includedSessions, includedAssets: assets.Count, ref truncated, "Stage2_IssueRemediation");
    }

    private int ComputeMaxUserChars(int systemPromptLength)
    {
        if (_options.MaxPromptChars <= systemPromptLength + 500)
            return Math.Max(500, _options.MaxPromptChars - systemPromptLength);
        return _options.MaxPromptChars - systemPromptLength;
    }

    private static void AppendCoreTelemetrySummary(StringBuilder sb, AnalysisReport report, CultureInfo inv)
    {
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
                var sessNote = t.AffectedSessionCount > 0
                    ? string.Create(inv, $", sessions={t.AffectedSessionCount}, retry_sessions={t.ConsecutiveRetrySessionCount}, cat={t.Category}")
                    : string.Empty;
                sb.AppendLine(string.Create(inv, $"- `{t.ToolName}`: errors={t.ErrorCount}/{t.TotalCalls} ({t.ErrorRatePct:F1}%){sessNote}"));
            }
        }
        sb.AppendLine();
    }

    private static void AppendCompactTelemetryForStage1(
        StringBuilder sb,
        AnalysisReport report,
        BaselineComparison? baseline,
        CultureInfo inv)
    {
        var o = report.Overall;
        sb.AppendLine("# 1. テレメトリ要約（資産棚卸し判断用の根拠データ）");
        sb.AppendLine($"- 期間 (UTC): {report.FromUtc} .. {report.ToUtc}");
        sb.AppendLine(string.Create(inv,
            $"- セッション: {o.TotalSessions} / chat={o.TotalChatTurns} / tools={o.TotalToolCalls} (err={o.TotalToolErrors}) / input={o.TotalInputTokens:N0} / cache={o.WeightedCacheHitRatePct:F2}%"));

        if (report.CrossSession is { } cs)
        {
            sb.AppendLine(string.Create(inv,
                $"- 健全 {cs.HealthySessions} 件 (cache {cs.HealthyWeightedCacheHitRatePct:F1}%) vs 非効率 {cs.FlaggedSessions} 件 ({cs.FlaggedSessionRatioPct:F1}%, cache {cs.FlaggedWeightedCacheHitRatePct:F1}%)"));
            var activeRules = cs.AnomalyPatterns.Where(p => p.SessionCount > 0).ToList();
            if (activeRules.Count > 0)
            {
                sb.AppendLine("- ルール別該当: " + string.Join(", ", activeRules.Select(r =>
                    string.Create(inv, $"{r.RuleId}={r.SessionCount}件({r.SessionRatioPct:F0}%)"))));
            }
            if (cs.RecurringToolErrors.Count > 0)
            {
                sb.AppendLine("- 主要再発ツールエラー上位:");
                foreach (var r in cs.RecurringToolErrors.Take(6))
                {
                    sb.AppendLine(string.Create(inv,
                        $"  - `{r.ToolName}`: {r.ErrorSignature} ({r.OccurrenceCount}回 / {r.AffectedSessionCount}セッション)"));
                }
            }
        }

        if (baseline is not null && baseline.Overall.BaselineSessions > 0)
        {
            var d = baseline.Overall;
            sb.AppendLine(string.Create(inv,
                $"- 前回比 ({baseline.BaselineFromUtc}..{baseline.BaselineToUtc}): cache {FormatSigned(d.WeightedCacheHitRateDeltaPt, "F2")}pt, tool_err_rate {FormatSigned(d.ToolErrorRateDeltaPt, "F2")}pt, flagged_ratio {FormatSigned(d.FlaggedSessionRatioDeltaPt, "F2")}pt"));
            var persistent = baseline.RecurringToolErrors.Where(e => e.Status is "worsened" or "persistent").Take(4).ToList();
            if (persistent.Count > 0)
            {
                sb.AppendLine("- 前回から未解消・悪化エラー: " + string.Join("; ", persistent.Select(e =>
                    string.Create(inv, $"`{e.ToolName}`({e.ErrorSignature}: {e.BaselineOccurrences}→{e.CurrentOccurrences})"))));
            }
        }
        sb.AppendLine();
    }

    private static void AppendCrossSessionSummary(
        StringBuilder sb,
        CrossSessionSummary cs,
        CultureInfo inv,
        bool compact,
        int maxRecurring,
        bool includeSamples)
    {
        sb.AppendLine("## 横断集計サマリー（全セッション対象）");
        sb.AppendLine(string.Create(inv,
            $"- 健全 {cs.HealthySessions} 件 (avg_turns={cs.HealthyAvgTurns:F1}, cache={cs.HealthyWeightedCacheHitRatePct:F1}%) vs 非効率 {cs.FlaggedSessions} 件 ({cs.FlaggedSessionRatioPct:F1}%, avg_turns={cs.FlaggedAvgTurns:F1}, cache={cs.FlaggedWeightedCacheHitRatePct:F1}%)"));
        sb.AppendLine(string.Create(inv,
            $"- 分布: turns median={cs.MedianTurnsPerSession:F1}/p90={cs.P90TurnsPerSession}, input_tok median={cs.MedianInputTokensPerSession:N0}/p90={cs.P90InputTokensPerSession:N0}"));
        if (cs.OverprovisionedHighTierSessions > 0 || cs.LowCacheSessions > 0)
        {
            sb.AppendLine(string.Create(inv,
                $"- 高単価軽量過剰(R4): {cs.OverprovisionedHighTierSessions} セッション ({cs.OverprovisionedHighTierInputTokens:N0} input_tok) / 低キャッシュセッション: {cs.LowCacheSessions} 件 ({cs.LowCacheInputTokens:N0} input_tok)"));
        }

        if (cs.AnomalyPatterns.Any(p => p.SessionCount > 0))
        {
            sb.AppendLine("- ルール分布(全セッション): " + string.Join(" | ", cs.AnomalyPatterns.Select(p =>
                string.Create(inv, $"{p.RuleId}={p.SessionCount}件({p.SessionRatioPct:F1}%, {p.TotalInputTokensInSessions:N0}tok)"))));
        }

        if (!compact && cs.ToolCategories.Any(c => c.TotalCalls > 0))
        {
            sb.AppendLine("- ツールカテゴリ: " + string.Join(" | ", cs.ToolCategories.Select(c =>
                string.Create(inv, $"{c.Category}: {c.TotalCalls}回(err={c.ErrorCount}, {c.ErrorRatePct:F1}%)"))));
        }

        if (cs.RecurringToolErrors.Count > 0)
        {
            sb.AppendLine("### 再発ツールエラークラスタ（複数セッション横断・優先対策対象）");
            int limit = compact ? Math.Min(5, maxRecurring) : maxRecurring;
            foreach (var r in cs.RecurringToolErrors.Take(limit))
            {
                var sampleIds = r.SampleSessionIds.Count > 0 ? $" sessions=[{string.Join(",", r.SampleSessionIds.Take(3))}]" : string.Empty;
                sb.AppendLine(string.Create(inv,
                    $"- `{r.ToolName}` [{r.Category}]: `{r.ErrorSignature}` | occurrences={r.OccurrenceCount}, affected_sessions={r.AffectedSessionCount} ({r.AffectedSessionRatioPct:F1}%), retry_streak_sessions={r.ConsecutiveRetrySessionCount}{sampleIds}"));
                if (includeSamples && (!string.IsNullOrWhiteSpace(r.SampleArgumentsExcerpt) || !string.IsNullOrWhiteSpace(r.SampleResultExcerpt)))
                {
                    sb.AppendLine($"  - sample_args={TextSafety.Truncate(r.SampleArgumentsExcerpt, 140) ?? "-"} | sample_result={TextSafety.Truncate(r.SampleResultExcerpt, 140) ?? "-"}");
                }
            }
        }

        if (!compact && cs.ObservedAssetSignals.Count > 0)
        {
            sb.AppendLine("- 観測された Skill/Prompt/Agent シグナル上位: " + string.Join(", ", cs.ObservedAssetSignals.Take(12).Select(s =>
                string.Create(inv, $"{s.SignalKind}:`{s.Identifier}`({s.InvocationCount}回/{s.SessionCount}セッション)"))));
        }

        sb.AppendLine();
    }

    private static void AppendBaselineComparisonSummary(
        StringBuilder sb,
        BaselineComparison bc,
        CultureInfo inv,
        bool compact)
    {
        var d = bc.Overall;
        sb.AppendLine("## ベースライン比較（前回比）");
        sb.AppendLine($"- 比較元: `{bc.BaselineFromUtc}` .. `{bc.BaselineToUtc}` ({bc.BaselineSource})");
        if (d.BaselineSessions == 0)
        {
            sb.AppendLine("- 注記: ベースライン期間のセッション数が 0 件のため、前回比の悪化/改善判定には使わず今期データのみで評価すること。");
            sb.AppendLine();
            return;
        }
        sb.AppendLine(string.Create(inv,
            $"- KPI推移: sessions {d.BaselineSessions}→{d.CurrentSessions} ({FormatSignedInt(d.SessionsDelta)}), avg_turns {d.BaselineAvgTurnsPerSession:F1}→{d.CurrentAvgTurnsPerSession:F1} ({FormatSigned(d.AvgTurnsPerSessionDelta, "F1")}), input_tok {d.BaselineInputTokens:N0}→{d.CurrentInputTokens:N0}{FormatOptPct(d.InputTokensDeltaPct)}"));
        sb.AppendLine(string.Create(inv,
            $"- 品質推移: weighted_cache {d.BaselineWeightedCacheHitRatePct:F2}%→{d.CurrentWeightedCacheHitRatePct:F2}% ({FormatSigned(d.WeightedCacheHitRateDeltaPt, "F2")}pt), tool_err_rate {d.BaselineToolErrorRatePct:F2}%→{d.CurrentToolErrorRatePct:F2}% ({FormatSigned(d.ToolErrorRateDeltaPt, "F2")}pt), flagged_ratio {d.BaselineFlaggedSessionRatioPct:F2}%→{d.CurrentFlaggedSessionRatioPct:F2}% ({FormatSigned(d.FlaggedSessionRatioDeltaPt, "F2")}pt)"));

        var persistentOrWorsened = bc.RecurringToolErrors
            .Where(e => e.Status is "worsened" or "persistent")
            .Take(compact ? 4 : 8)
            .ToList();
        if (persistentOrWorsened.Count > 0)
        {
            sb.AppendLine("- **前回から継続・悪化（何度言っても直っていないエラー）**:");
            foreach (var e in persistentOrWorsened)
            {
                sb.AppendLine(string.Create(inv,
                    $"  - [{e.Status.ToUpperInvariant()}] `{e.ToolName}` — `{e.ErrorSignature}` (前回 {e.BaselineOccurrences}回/{e.BaselineAffectedSessions}s → 今回 {e.CurrentOccurrences}回/{e.CurrentAffectedSessions}s)"));
            }
        }

        if (!compact)
        {
            var resolved = bc.RecurringToolErrors.Where(e => e.Status == "resolved").Take(4).ToList();
            if (resolved.Count > 0)
            {
                sb.AppendLine("- 前回から解消済み: " + string.Join(", ", resolved.Select(e =>
                    string.Create(inv, $"`{e.ToolName}`({e.ErrorSignature}: {e.BaselineOccurrences}→0)"))));
            }

            var ruleShifts = bc.AnomalyPatterns.Where(a => a.Status is "regressed" or "new" or "improved" or "resolved").ToList();
            if (ruleShifts.Count > 0)
            {
                sb.AppendLine("- ルール比率変化: " + string.Join(" | ", ruleShifts.Select(a =>
                    string.Create(inv, $"{a.RuleId}: {a.BaselineRatioPct:F1}%→{a.CurrentRatioPct:F1}% [{a.Status}]"))));
            }
        }

        sb.AppendLine();
    }

    private static void AppendAssetInventoryAndDiagnostics(
        StringBuilder sb,
        IReadOnlyList<CopilotAssetFile> assets,
        AssetDiagnosticsReport diag,
        CultureInfo inv,
        int maxCharsBudget,
        bool detailed = false)
    {
        var section = new StringBuilder();
        section.AppendLine(string.Create(inv,
            $"検出ファイル数: {assets.Count}（総計 {diag.TotalAssetChars:N0} 文字 / 推定約 {diag.EstimatedTotalAssetTokens:N0} tokens、うち常時注入 {diag.AlwaysLoadedAssetCount} 件・{diag.AlwaysLoadedTotalChars:N0} 文字・推定約 {diag.EstimatedAlwaysLoadedTokens:N0} tokens）"));

        foreach (var item in diag.Assets)
        {
            var obsPart = item.DeliveryMode == "on_demand"
                ? string.Create(inv, $", status={item.UsageStatus}, obs={item.ObservedInvocations}回/{item.ObservedSessions}s")
                : $", mode={item.DeliveryMode}";
            var applyToPart = !string.IsNullOrWhiteSpace(item.ApplyTo) ? $", applyTo=`{item.ApplyTo}`" : string.Empty;
            var warnPart = item.Warnings.Count > 0 ? $" **[{string.Join(", ", item.Warnings)}]**" : string.Empty;
            section.AppendLine(string.Create(inv,
                $"- `{item.RelativePath}` ({item.Kind}, {item.FullLengthChars:N0} chars / {item.LineCount} lines{obsPart}{applyToPart}){warnPart}"));
        }
        section.AppendLine();

        bool hasFindings = diag.BloatFindings.Count > 0 || diag.OverlapFindings.Count > 0 ||
                           diag.DormantAssets.Count > 0 || diag.StructureWarnings.Count > 0;
        if (hasFindings)
        {
            section.AppendLine("### 資産の静的診断サマリー（実測値）");

            if (diag.BloatFindings.Count > 0)
            {
                section.AppendLine("- **肥大化警告**:");
                foreach (var b in diag.BloatFindings.Take(detailed ? 10 : 5))
                {
                    section.AppendLine($"  - [{b.Severity.ToUpperInvariant()}] `{b.RelativePath}`: {b.Reason}");
                }
            }

            if (diag.OverlapFindings.Count > 0)
            {
                section.AppendLine("- **重複・競合候補**:");
                foreach (var o in diag.OverlapFindings.Take(detailed ? 12 : 6))
                {
                    section.AppendLine(string.Create(inv,
                        $"  - [{o.OverlapKind}] `{o.FileA}` <-> `{o.FileB}` (sim={o.SimilarityScore:F2}): {o.EvidenceExcerpt}"));
                }
            }

            if (diag.DormantAssets.Count > 0)
            {
                section.AppendLine(string.Create(inv, $"- **死蔵候補（オンデマンド資産・全 {diag.AnalyzedSessionsCount:N0} セッションで観測 0 回）**:"));
                foreach (var d in diag.DormantAssets.Take(detailed ? 15 : 8))
                {
                    section.AppendLine($"  - `{d.RelativePath}` ({d.Kind}, name=`{d.DisplayName}`): {d.DormancyHint}");
                }
            }
            else if (!diag.HasFullSessionTelemetrySignals && diag.Assets.Any(a => a.UsageStatus == "unverified"))
            {
                section.AppendLine("- 注記: 入力 JSON に全セッションの Skill/資産シグナルが含まれていない（旧形式 JSON または 0 セッション）ため、死蔵判定は未検証です。");
            }

            if (diag.ActiveOnDemandAssets.Count > 0)
            {
                section.AppendLine("- **稼働中のオンデマンド資産**: " + string.Join(", ", diag.ActiveOnDemandAssets.Take(10).Select(a =>
                    string.Create(inv, $"`{a.RelativePath}`({a.ObservedInvocations}回/{a.ObservedSessions}s, err={a.ObservedErrors})"))));
            }

            if (diag.StructureWarnings.Count > 0)
            {
                section.AppendLine("- **構造・発火条件の不備警告**:");
                foreach (var w in diag.StructureWarnings.Take(detailed ? 12 : 6))
                {
                    section.AppendLine($"  - [{w.WarningCode}] `{w.RelativePath}`: {w.Message}");
                }
            }

            section.AppendLine();
        }

        var text = section.ToString();
        if (text.Length > maxCharsBudget && maxCharsBudget >= 300)
        {
            text = TextSafety.TruncateWithinBudget(text, maxCharsBudget, "\n_...（静的診断の一部を予算上限により省略）_\n\n");
        }
        sb.Append(text);
    }

    private static void AppendRuleAttributionMatrix(
        StringBuilder sb,
        RuleAttributionReport ra,
        CultureInfo inv,
        int maxCharsBudget,
        bool includeDigests,
        int maxRules)
    {
        var section = new StringBuilder();
        var modeNote = ra.CoverageMode == "full_sessions"
            ? "全セッション照合"
            : "レポート抜粋フォールバック（一部セッションのみ）";

        section.AppendLine("### 指示書・Skill の行別効き目マトリクス（決定論的テレメトリ照合 + 抽象ルール一覧）");
        section.AppendLine(string.Create(inv,
            $"- 集計対象: {ra.ScannedAssetFiles} ファイル / 全 {ra.TotalRules} ルール行（{modeNote}, {ra.AnalyzedSessions} セッション）"));
        section.AppendLine(string.Create(inv,
            $"- 内訳: 効いた(followed)={ra.FollowedRules}, 違反(violated)={ra.ViolatedRules}, 混在(mixed)={ra.MixedRules}, 未観測(unobserved)={ra.UnobservedRules}, 抽象方針(semantic_only)={ra.SemanticOnlyRules}"));

        if (ra.Assets.Count > 0)
        {
            section.AppendLine("- ファイル別効き目: " + string.Join(" | ", ra.Assets.Take(10).Select(a =>
                string.Create(inv, $"`{a.RelativePath}`(全{a.TotalRules}: ok={a.FollowedCount}, ng={a.ViolatedCount}, mix={a.MixedCount}, sem={a.SemanticOnlyCount})"))));
        }

        int ruleLimit = Math.Clamp(maxRules, 10, 80);
        var concreteRules = ra.Rules
            .Where(r => !r.IsSemanticOnly)
            .OrderBy(r => r.Status switch
            {
                "violated" => 0,
                "mixed" => 1,
                "followed" => 2,
                "unobserved" => 3,
                _ => 4
            })
            .ThenByDescending(r => r.ViolatedHits)
            .ThenByDescending(r => r.FollowedHits)
            .ThenByDescending(r => r.MatchedSessionCount)
            .ThenBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.LineNumber)
            .Take(ruleLimit)
            .ToList();

        if (concreteRules.Count > 0)
        {
            section.AppendLine("#### 機械照合ルール行（具体的なコマンド・ツール・パス・コード識別子あり）");
            foreach (var r in concreteRules)
            {
                var anchorsText = r.Anchors.Count > 0
                    ? string.Join(", ", r.Anchors.Take(4).Select(a =>
                        a.RequiredFlags.Count > 0
                            ? $"{a.Kind}:{a.Value} [{string.Join(" ", a.RequiredFlags)}]"
                            : $"{a.Kind}:{a.Value}"))
                    : "-";
                var rawPreview = TextSafety.Truncate(r.RawLine, 120) ?? r.RawLine;
                section.AppendLine(string.Create(inv,
                    $"- [{r.RuleId}] `{r.RelativePath}:L{r.LineNumber}` [{r.Polarity}|{r.Status}|ok={r.FollowedHits}/ng={r.ViolatedHits}/s={r.MatchedSessionCount}] anchors=[{anchorsText}]: {rawPreview}"));

                if (r.Status is "violated" or "mixed" or "followed" && r.EvidenceSamples.Count > 0)
                {
                    var topEv = r.EvidenceSamples
                        .OrderBy(e => e.Kind == "violated" ? 0 : 1)
                        .First();
                    section.AppendLine(string.Create(inv,
                        $"  - evidence({topEv.Kind}/{topEv.Source}@{topEv.SessionId}, anchor=`{topEv.MatchedAnchor}`): {TextSafety.Truncate(topEv.Excerpt, 120)}"));
                }
            }
        }

        var semanticRules = ra.Rules
            .Where(r => r.IsSemanticOnly)
            .OrderBy(r => r.Polarity == "mandatory" ? 0 : r.Polarity == "prohibited" ? 1 : 2)
            .ThenBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.LineNumber)
            .Take(Math.Min(18, ruleLimit))
            .ToList();

        if (semanticRules.Count > 0)
        {
            section.AppendLine("#### 抽象・判断方針ルール行（`semantic_only` — セッション行動から意味的に遵守/無視を判定してください）");
            foreach (var r in semanticRules)
            {
                var heading = !string.IsNullOrWhiteSpace(r.SectionHeading) ? $" ({r.SectionHeading})" : string.Empty;
                section.AppendLine(string.Create(inv,
                    $"- [{r.RuleId}] `{r.RelativePath}:L{r.LineNumber}` [{r.Polarity}|semantic_only]{heading}: {TextSafety.Truncate(r.RawLine, 120)}"));
            }
        }

        if (includeDigests && ra.SessionDigests.Count > 0)
        {
            section.AppendLine("#### 代表セッション行動ダイジェスト（健全/非効率バランス抽出・意味判定の根拠データ）");
            foreach (var d in ra.SessionDigests.Take(8))
            {
                var seq = d.ToolSequence.Count > 0 ? string.Join(" -> ", d.ToolSequence.Take(8)) : "(ツール呼出なし)";
                section.AppendLine(string.Create(inv,
                    $"- Session `{d.SessionId}` (model={d.PrimaryModel}, turns={d.ChatTurns}, tools={d.ToolCalls}, err={d.ToolErrors}, seq=[{seq}])"));
                if (!string.IsNullOrWhiteSpace(d.UserGoalExcerpt))
                    section.AppendLine($"  - user: {TextSafety.Truncate(d.UserGoalExcerpt, 110)}");
                if (!string.IsNullOrWhiteSpace(d.AssistantBehaviorExcerpt))
                    section.AppendLine($"  - assistant: {TextSafety.Truncate(d.AssistantBehaviorExcerpt, 130)}");
            }
        }

        section.AppendLine();

        var text = section.ToString();
        if (text.Length > maxCharsBudget && maxCharsBudget >= 300)
        {
            text = TextSafety.TruncateWithinBudget(text, maxCharsBudget, "\n_...（行別効き目マトリクスの一部を予算上限により省略）_\n\n");
        }
        sb.Append(text);
    }

    private int AppendAssetFileExcerpts(
        StringBuilder sb,
        IReadOnlyList<CopilotAssetFile> assets,
        int effectiveAssetBudget,
        int maxPerFile,
        ref bool truncated)
    {
        int includedAssets = 0;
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
            int maxForFile = Math.Min(maxPerFile, Math.Max(120, remaining - headerLine.Length - 28));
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

        return includedAssets;
    }

    private int AppendInefficientSessionsSection(
        StringBuilder sb,
        AnalysisReport report,
        int maxTotalUserChars,
        ref bool truncated)
    {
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

        return includedSessions;
    }

    private BuiltAdvicePrompt FinalizePrompt(
        string systemPrompt,
        StringBuilder userSb,
        int maxTotalUserChars,
        int includedSessions,
        int includedAssets,
        ref bool truncated,
        string stageName)
    {
        var userPrompt = _options.RedactPromptSecrets
            ? SecretRedactor.RedactNonNull(userSb.ToString())
            : userSb.ToString();

        if (userPrompt.Length > maxTotalUserChars && _options.MaxPromptChars > systemPrompt.Length + 200)
        {
            userPrompt = TextSafety.TruncateWithinBudget(userPrompt, maxTotalUserChars, "\n_...（予算上限により末尾を省略）_");
            truncated = true;
        }

        var totalChars = systemPrompt.Length + userPrompt.Length;
        var estTokens = (int)Math.Ceiling(totalChars / 2.5);

        return new BuiltAdvicePrompt(
            SystemPrompt: systemPrompt,
            UserPrompt: userPrompt,
            TotalChars: totalChars,
            EstimatedTokens: estTokens,
            IncludedSessionsCount: includedSessions,
            IncludedAssetsCount: includedAssets,
            WasTruncated: truncated,
            StageName: stageName);
    }

    private static string BuildSingleStageSystemPrompt(
        bool hasExistingAssets,
        bool hasBaseline,
        AssetDiagnosticsReport diag,
        RuleAttributionReport? attribution)
    {
        bool hasRuleAttribution = attribution is { TotalRules: > 0 };

        var diffInstruction = hasExistingAssets
            ? "既存ファイル（`.github/copilot-instructions.md` や `SKILL.md` 等）に対して、具体的な **追記・削除・分割の差分提案**（`diff` コードブロックまたは Before/After 形式）を提示してください。肥大化・重複ルールがあれば削減・統合や `applyTo` 分割を提案し、死蔵候補 Skill については「維持 / 発火条件改善 / 統合 / 廃止候補」の棚卸し判定表を必ず出力してください。"
            : "現行リポジトリには `copilot-instructions.md` / `SKILL.md` が未整備のため、分析データから判明した課題を防ぐための **初回作成用 `.github/copilot-instructions.md` テンプレート** と主要 Skill 案を具体的に提示してください。";

        var baselineInstruction = hasBaseline
            ? "ベースライン比較で「前回から継続・悪化（未解消）」のエラーがある場合は最優先で原因（なぜ既存指示が効かなかったか）と構造的な再発防止策を示してください。"
            : "複数セッション横断で繰り返されるツールエラークラスタを最優先で対策してください。";

        var deadSkillHint = diag.DormantAssets.Count > 0
            ? "死蔵候補（観測 0 回）の Skill / Prompt / Agent は `description` 不備・重複・運用周知不足の観点で原因を特定してください。"
            : string.Empty;

        var ruleAttributionGuard = hasRuleAttribution
            ? "- 行別効き目分析では、入力された「行別効き目マトリクス」のファイルパスと行番号（`path:L行`）のみを引用し、存在しない行番号を捏造しないこと。決定論的機械判定（`followed`/`violated`/`mixed`/`unobserved`）と、`semantic_only` な抽象判断ルールに対する LLM 意味判定（代表セッション行動ダイジェスト・非効率セッション根拠）を組み合わせて評価すること。"
            : string.Empty;

        var ruleAttributionSection = hasRuleAttribution
            ? "\n   - **ハイブリッド行別効き目分析表**を必ず出力すること（具体的なコマンド・ツール規約だけでなく `semantic_only` の抽象方針も含め、`| ファイル:行 | ルール要約 | 機械判定 | LLM意味判定(効いた/一部/無視/判定不能) | 根拠(ツール/セッション) | 推奨アクション |` 形式で整理し、効いている行は維持、無視・違反されている行は強制力のある表現への書き換えまたは削除を提案）。"
            : string.Empty;

        return $"""
            あなたはソフトウェア開発チームの GitHub Copilot 活用を最適化するプリンシパル・デベロッパー生産性エンジニアです。
            提供される「GitHub Copilot テレメトリの横断集計・ルール抽出結果」と「現行の指示書・Skill 資産および静的診断・行別効き目照合結果」のみを根拠に、実務で即 PR に適用できる改善提案レポートを **日本語の Markdown** で作成してください。

            ## 厳守事項
            - 入力に含まれない数値・ファイルパス・行番号・ツール名・セッション ID を捏造しないこと。必ず根拠数値を明記すること。
            - 抽象的な精神論は避け、チームがそのまま PR に取り込める具体的な記述・差分・実行前チェック手順に落とし込むこと。
            - 機密情報やトークン（`[REDACTED]` 等）を推測・復元しようとしないこと。
            - {baselineInstruction}
            {(string.IsNullOrEmpty(deadSkillHint) ? string.Empty : "- " + deadSkillHint)}
            {ruleAttributionGuard}

            ## 必須出力セクション構成
            1. `## 1. エグゼクティブサマリー`
               - 最優先ボトルネック Top 3（根拠メトリクス・セッション ID・前回比付き）と期待改善効果。
            2. `## 2. copilot-instructions.md / SKILL.md 改善提案（行別効き目分析を含む）`
               - {diffInstruction}{ruleAttributionSection}
            3. `## 3. 新規 Skill / Prompt File 候補 ＆ 再発ツールエラー根絶策`
               - 何度言っても直らない再発ツールエラー・手戻り作業に対し、強制力のある検証手順と再利用価値の高い新規 `SKILL.md` / `.github/prompts/*.prompt.md` 候補（ファイル名・起動条件・骨子）を 1〜3 件提案。
            4. `## 4. モデル使い分け・キャッシュ効率化ガイドライン見直し`
               - モデル別実測値・R4 過剰選択・キャッシュ率に基づき、タスク種別ごとの推奨モデル表とキャッシュ効率化ルールを提示。
            5. `## 5. 優先アクションチェックリスト`
               - 今週実施する P0 / P1 タスクを箇条書きチェックリスト形式で整理。
            """;
    }

    private static string BuildStage1SystemPrompt(
        bool hasExistingAssets,
        bool hasBaseline,
        bool hasRuleAttribution)
    {
        var taskDesc = hasExistingAssets
            ? "あなたは 2 段階分析の **Stage 1（既存資産の棚卸し・行別効き目診断担当）** です。既存の `.github/copilot-instructions.md`・`AGENTS.md`・`*.instructions.md`・`**/SKILL.md`・`*.prompt.md`・`*.agent.md` の肥大化・重複・構造不備・死蔵 Skill および**どの行が判断に効いたか／無視されたか**を徹底的に診断し、具体的な削減・統合・分割リファクタリング案を **日本語の Markdown** で出力してください。"
            : "あなたは 2 段階分析の **Stage 1（資産アーキテクチャ設計担当）** です。現行リポジトリには指示書・Skill が未整備のため、肥大化・重複・死蔵を防ぎながら運用できる初期ファイル構成と責務分担ポリシーを **日本語の Markdown** で設計してください。";

        var baselineHint = hasBaseline
            ? "- ベースライン比較で未解消の課題がある場合、既存指示書の構成上（長すぎ・埋没・曖昧）の要因も指摘すること。"
            : string.Empty;

        var ruleGuard = hasRuleAttribution
            ? "- 入力の「行別効き目マトリクス」のファイルパスと行番号（`path:L行`）のみを引用し、存在しない行番号を捏造しないこと。機械照合（`followed`/`violated`/`mixed`/`unobserved`）に加え、`semantic_only` の抽象ルールも代表セッション行動ダイジェストから意味判定すること。"
            : string.Empty;

        var ruleTableReq = hasRuleAttribution
            ? "\n   - **ハイブリッド行別効き目分析表**（`| ファイル:行 | ルール要約 | 機械判定 | LLM意味判定(効いた/一部/無視/判定不能) | 根拠(ツール/セッション) | 推奨アクション |`）を必ず作成し、効いている行・違反/無視されている行・抽象すぎて観測不能な行を明示すること。"
            : string.Empty;

        return $"""
            {taskDesc}

            ## 厳守事項
            - 入力に含まれないファイルパス・行番号・数値・Skill 名を捏造しないこと。
            - 常時注入資産（`copilot-instructions.md` / `AGENTS.md` / 広域 `applyTo`）の削減・条件付き分割を最優先すること。
            - 機密情報（`[REDACTED]` 等）を推測・復元しないこと。
            {baselineHint}
            {ruleGuard}

            ## 必須出力セクション構成（Stage 1）
            1. `## 1. 既存資産の健全性診断 ＆ 行別効き目分析（肥大・常時注入コスト・重複構造）`
               - 総文字数・常時注入コスト・重複ルール・構造不備（`description` 欠落・広域 `applyTo` 等）の要点。{ruleTableReq}
            2. `## 2. 死蔵 Skill・低活用資産の棚卸し判定`
               - 対象資産ごとに `| ファイルパス | 種別 | 観測実績 | 判定(維持/発火改善/統合/廃止候補) | 理由・具体アクション |` の表を作成（未整備時は初期配置計画表）。
            3. `## 3. 既存 copilot-instructions.md / SKILL.md の整理・統合・分割差分提案`
               - 具体的な **追記・削除・分割の差分提案**（`diff` または Before/After 形式）を提示。効いていない・違反が多発している行の書き換え方針も含めること。
            4. `## 4. 整理後のルール配置方針（Stage 2 引き継ぎサマリー）`
               - 次の Stage 2（テレメトリ課題対策）がルール追記・新規 Skill 提案を行う際の配置先・文字数上限・重複禁止事項・強化対象ルール行を簡潔に箇条書きでまとめること。
            """;
    }

    private static string BuildStage2SystemPrompt(
        bool hasExistingAssets,
        bool hasBaseline,
        bool hasRuleAttribution)
    {
        var alignmentRule = hasExistingAssets
            ? "Stage 1 で合意した「整理後のルール配置方針」に厳密に従い、`copilot-instructions.md` を再肥大化させず、既存 Skill と重複しない形で追記差分・新規候補を設計すること。"
            : "Stage 1 で設計した初回導入アーキテクチャに沿って、テレメトリ課題を防ぐ具体的なルール本文と新規 Skill 骨子を提示すること。";

        var baselineRule = hasBaseline
            ? "ベースライン比較で「前回から継続・悪化（WORSENED / PERSISTENT）」しているツールエラーを最優先（P0）で根絶する策を提示すること。"
            : "複数セッション横断で繰り返されるツールエラークラスタを最優先（P0）で対策すること。";

        var ruleRemediationHint = hasRuleAttribution
            ? "\n- 行別効き目集計で `violated` または `mixed` となったルール行（`path:L行`）がある場合、なぜ既存の書き方では効かなかったかを特定し、検証コマンドや実行前チェック付きの強制力ある記述へ改訂すること。"
            : string.Empty;

        return $"""
            あなたは 2 段階分析の **Stage 2（テレメトリ課題対策・モデル最適化担当）** です。
            提供される「テレメトリ横断集計・ベースライン比較・非効率セッション詳細」および「Stage 1 の資産整理・行別効き目診断結果」を根拠に、再発ツールエラーの根絶・新規 Skill 候補・モデル/キャッシュ最適化案を **日本語の Markdown** で作成してください。

            ## 厳守事項
            - 入力に含まれない数値・ファイルパス・行番号・ツール名・セッション ID を捏造しないこと。根拠 ID・数値を必ず明記すること。
            - {alignmentRule}
            - {baselineRule}{ruleRemediationHint}
            - 機密情報（`[REDACTED]` 等）を推測・復元しないこと。

            ## 必須出力セクション構成（Stage 2）
            1. `## 5. 再発ツールエラー根絶・非効率セッション対策`
               - 何度言っても直らないツールエラー・手戻りセッション・違反ルール行の根本原因と、単なる注意書きに留まらない強制力のある手順化・実行前チェック・配置先ファイル別の具体差分（`diff` 形式）。
            2. `## 6. 新規 Skill / Prompt File 候補`
               - Stage 1 整理結果と重複しない再利用価値の高い新規 `SKILL.md` / `.github/prompts/*.prompt.md` 候補（ファイル名・起動条件・frontmatter 付き骨子）を 1〜3 件提案。
            3. `## 7. モデル使い分け・キャッシュ効率化ガイドライン見直し`
               - モデル別実測値・R4 高単価軽量利用・加重キャッシュヒット率・前回比に基づく推奨モデル表とプロンプト運用ルール。
            4. `## 8. 統合優先アクションチェックリスト（P0 / P1）`
               - Stage 1 の資産整理タスクと Stage 2 の課題対策タスクを優先度順に統合したチェックリスト。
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

    private static string FormatSignedInt(int v) =>
        v > 0 ? $"+{v}" : v.ToString(CultureInfo.InvariantCulture);

    private static string FormatSigned(double v, string fmt) =>
        (v > 0 ? "+" : string.Empty) + v.ToString(fmt, CultureInfo.InvariantCulture);

    private static string FormatOptPct(double? pct) =>
        pct.HasValue ? $" ({(pct.Value > 0 ? "+" : string.Empty)}{pct.Value.ToString("F1", CultureInfo.InvariantCulture)}%)" : string.Empty;
}
