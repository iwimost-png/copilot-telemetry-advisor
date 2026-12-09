using CopilotTelemetryAdvisor.Core.Models;

namespace CopilotTelemetryAdvisor.Core.Analysis;

/// <summary>
/// Deterministic period-over-period comparator between a current <see cref="AnalysisReport"/>
/// and a baseline <see cref="AnalysisReport"/>. Highlights KPI deltas, persistent/worsened
/// recurring tool errors ("何度言っても直らないエラー"), resolved issues, and Skill adoption shifts.
/// </summary>
public static class BaselineComparator
{
    public static BaselineComparison Compare(
        AnalysisReport current,
        AnalysisReport baseline,
        string? baselineSource = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(baseline);

        var curO = current.Overall;
        var baseO = baseline.Overall;

        double curAvgTurns = curO.TotalSessions > 0 ? Round1((double)curO.TotalChatTurns / curO.TotalSessions) : 0.0;
        double baseAvgTurns = baseO.TotalSessions > 0 ? Round1((double)baseO.TotalChatTurns / baseO.TotalSessions) : 0.0;

        double curAvgInput = curO.TotalSessions > 0 ? Round1((double)curO.TotalInputTokens / curO.TotalSessions) : 0.0;
        double baseAvgInput = baseO.TotalSessions > 0 ? Round1((double)baseO.TotalInputTokens / baseO.TotalSessions) : 0.0;

        double curToolErrRate = ComputeRatePct(curO.TotalToolErrors, curO.TotalToolCalls);
        double baseToolErrRate = ComputeRatePct(baseO.TotalToolErrors, baseO.TotalToolCalls);

        double curFlaggedRatio = current.CrossSession?.FlaggedSessionRatioPct
            ?? ComputeRatePct(current.Selection.FlaggedSessions, current.Selection.AnalyzedSessions);
        double baseFlaggedRatio = baseline.CrossSession?.FlaggedSessionRatioPct
            ?? ComputeRatePct(baseline.Selection.FlaggedSessions, baseline.Selection.AnalyzedSessions);

        var overallDelta = new OverallDeltaMetrics
        {
            BaselineSessions = baseO.TotalSessions,
            CurrentSessions = curO.TotalSessions,
            SessionsDelta = curO.TotalSessions - baseO.TotalSessions,
            SessionsDeltaPct = ComputeDeltaPct(curO.TotalSessions, baseO.TotalSessions),
            BaselineChatTurns = baseO.TotalChatTurns,
            CurrentChatTurns = curO.TotalChatTurns,
            ChatTurnsDelta = curO.TotalChatTurns - baseO.TotalChatTurns,
            BaselineAvgTurnsPerSession = baseAvgTurns,
            CurrentAvgTurnsPerSession = curAvgTurns,
            AvgTurnsPerSessionDelta = Round1(curAvgTurns - baseAvgTurns),
            BaselineInputTokens = baseO.TotalInputTokens,
            CurrentInputTokens = curO.TotalInputTokens,
            InputTokensDelta = curO.TotalInputTokens - baseO.TotalInputTokens,
            InputTokensDeltaPct = ComputeDeltaPct(curO.TotalInputTokens, baseO.TotalInputTokens),
            BaselineAvgInputTokensPerSession = baseAvgInput,
            CurrentAvgInputTokensPerSession = curAvgInput,
            AvgInputTokensPerSessionDeltaPct = ComputeDeltaPct(curAvgInput, baseAvgInput),
            BaselineWeightedCacheHitRatePct = baseO.WeightedCacheHitRatePct,
            CurrentWeightedCacheHitRatePct = curO.WeightedCacheHitRatePct,
            WeightedCacheHitRateDeltaPt = Round2(curO.WeightedCacheHitRatePct - baseO.WeightedCacheHitRatePct),
            BaselineToolCalls = baseO.TotalToolCalls,
            CurrentToolCalls = curO.TotalToolCalls,
            BaselineToolErrors = baseO.TotalToolErrors,
            CurrentToolErrors = curO.TotalToolErrors,
            BaselineToolErrorRatePct = baseToolErrRate,
            CurrentToolErrorRatePct = curToolErrRate,
            ToolErrorRateDeltaPt = Round2(curToolErrRate - baseToolErrRate),
            BaselineAvgChatLatencyMs = baseO.AvgChatLatencyMs,
            CurrentAvgChatLatencyMs = curO.AvgChatLatencyMs,
            AvgChatLatencyDeltaMs = Round1(curO.AvgChatLatencyMs - baseO.AvgChatLatencyMs),
            BaselineFlaggedSessionRatioPct = baseFlaggedRatio,
            CurrentFlaggedSessionRatioPct = curFlaggedRatio,
            FlaggedSessionRatioDeltaPt = Round2(curFlaggedRatio - baseFlaggedRatio)
        };

        var anomalyDeltas = BuildAnomalyPatternDeltas(current, baseline);
        var modelDeltas = BuildModelDeltas(current, baseline);
        var toolFailureDeltas = BuildToolFailureDeltas(current, baseline);
        var recurringErrorDeltas = BuildRecurringErrorDeltas(current, baseline);
        var assetSignalDeltas = BuildAssetSignalDeltas(current, baseline);

        return new BaselineComparison
        {
            BaselineFromUtc = baseline.FromUtc,
            BaselineToUtc = baseline.ToUtc,
            BaselineSource = string.IsNullOrWhiteSpace(baselineSource) ? "baseline.json" : baselineSource,
            Overall = overallDelta,
            AnomalyPatterns = anomalyDeltas,
            Models = modelDeltas,
            ToolFailures = toolFailureDeltas,
            RecurringToolErrors = recurringErrorDeltas,
            AssetSignals = assetSignalDeltas
        };
    }

    private static IReadOnlyList<AnomalyPatternDelta> BuildAnomalyPatternDeltas(
        AnalysisReport current,
        AnalysisReport baseline)
    {
        var curMap = ExtractAnomalyPatternMap(current);
        var baseMap = ExtractAnomalyPatternMap(baseline);

        var results = new List<AnomalyPatternDelta>();
        foreach (var (ruleId, category) in SessionAnalyzer.CanonicalAnomalyPatterns)
        {
            curMap.TryGetValue(ruleId, out var cur);
            baseMap.TryGetValue(ruleId, out var bas);

            double deltaPt = Round2(cur.RatioPct - bas.RatioPct);
            string status;
            if (bas.SessionCount == 0 && cur.SessionCount == 0)
                status = "unchanged";
            else if (bas.SessionCount == 0 && cur.SessionCount > 0)
                status = "new";
            else if (bas.SessionCount > 0 && cur.SessionCount == 0)
                status = "resolved";
            else if (deltaPt <= -1.0 || (Math.Abs(deltaPt) < 1.0 && cur.SessionCount < bas.SessionCount))
                status = "improved";
            else if (deltaPt >= 1.0 || (Math.Abs(deltaPt) < 1.0 && cur.SessionCount > bas.SessionCount))
                status = "regressed";
            else
                status = "unchanged";

            results.Add(new AnomalyPatternDelta
            {
                RuleId = ruleId,
                Category = category,
                BaselineSessionCount = bas.SessionCount,
                CurrentSessionCount = cur.SessionCount,
                BaselineRatioPct = bas.RatioPct,
                CurrentRatioPct = cur.RatioPct,
                RatioDeltaPt = deltaPt,
                Status = status
            });
        }

        return results;
    }

    private static Dictionary<string, (int SessionCount, double RatioPct)> ExtractAnomalyPatternMap(AnalysisReport report)
    {
        var map = new Dictionary<string, (int SessionCount, double RatioPct)>(StringComparer.Ordinal);
        if (report.CrossSession?.AnomalyPatterns is { Count: > 0 } patterns)
        {
            foreach (var p in patterns)
            {
                map[p.RuleId] = (p.SessionCount, p.SessionRatioPct);
            }
            return map;
        }

        // Fallback for legacy analysis JSON without CrossSession: count from InefficientSessions
        int totalSessions = Math.Max(report.Selection.AnalyzedSessions, report.Overall.TotalSessions);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in report.InefficientSessions)
        {
            foreach (var r in s.TriggeredRules)
            {
                counts.TryGetValue(r.RuleId, out var c);
                counts[r.RuleId] = c + 1;
            }
        }
        foreach (var (ruleId, count) in counts)
        {
            map[ruleId] = (count, ComputeRatePct(count, totalSessions));
        }

        return map;
    }

    private static IReadOnlyList<ModelDeltaMetrics> BuildModelDeltas(AnalysisReport current, AnalysisReport baseline)
    {
        var curMap = current.Models.ToDictionary(m => m.Model, StringComparer.OrdinalIgnoreCase);
        var baseMap = baseline.Models.ToDictionary(m => m.Model, StringComparer.OrdinalIgnoreCase);

        var allModels = curMap.Keys.Union(baseMap.Keys, StringComparer.OrdinalIgnoreCase);
        return allModels
            .Select(model =>
            {
                curMap.TryGetValue(model, out var c);
                baseMap.TryGetValue(model, out var b);
                long cIn = c?.InputTokens ?? 0;
                long bIn = b?.InputTokens ?? 0;
                double cCache = c?.WeightedCacheHitRatePct ?? 0.0;
                double bCache = b?.WeightedCacheHitRatePct ?? 0.0;
                return new ModelDeltaMetrics
                {
                    Model = c?.Model ?? b!.Model,
                    Tier = c?.Tier ?? b!.Tier,
                    BaselineChatTurns = b?.ChatTurns ?? 0,
                    CurrentChatTurns = c?.ChatTurns ?? 0,
                    BaselineInputTokens = bIn,
                    CurrentInputTokens = cIn,
                    InputTokensDeltaPct = ComputeDeltaPct(cIn, bIn),
                    BaselineWeightedCacheHitRatePct = bCache,
                    CurrentWeightedCacheHitRatePct = cCache,
                    WeightedCacheHitRateDeltaPt = Round2(cCache - bCache)
                };
            })
            .OrderByDescending(m => Math.Max(m.CurrentInputTokens, m.BaselineInputTokens))
            .ThenBy(m => m.Model, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();
    }

    private static IReadOnlyList<ToolFailureDelta> BuildToolFailureDeltas(AnalysisReport current, AnalysisReport baseline)
    {
        var curMap = current.TopFailedTools.ToDictionary(t => t.ToolName, StringComparer.OrdinalIgnoreCase);
        var baseMap = baseline.TopFailedTools.ToDictionary(t => t.ToolName, StringComparer.OrdinalIgnoreCase);
        var allTools = curMap.Keys.Union(baseMap.Keys, StringComparer.OrdinalIgnoreCase);

        return allTools
            .Select(name =>
            {
                curMap.TryGetValue(name, out var c);
                baseMap.TryGetValue(name, out var b);
                int bErr = b?.ErrorCount ?? 0;
                int cErr = c?.ErrorCount ?? 0;
                double bRate = b?.ErrorRatePct ?? 0.0;
                double cRate = c?.ErrorRatePct ?? 0.0;
                double rateDelta = Round2(cRate - bRate);

                string status = ClassifyErrorStatus(bErr, cErr, bRate, cRate);
                return new ToolFailureDelta
                {
                    ToolName = c?.ToolName ?? b!.ToolName,
                    Category = c?.Category ?? b?.Category ?? ToolClassifier.ClassifyTool(name),
                    BaselineErrors = bErr,
                    CurrentErrors = cErr,
                    BaselineErrorRatePct = bRate,
                    CurrentErrorRatePct = cRate,
                    ErrorRateDeltaPt = rateDelta,
                    Status = status
                };
            })
            .OrderBy(t => StatusSortOrder(t.Status))
            .ThenByDescending(t => t.CurrentErrors)
            .ThenByDescending(t => t.BaselineErrors)
            .ThenBy(t => t.ToolName, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .ToList();
    }

    private static IReadOnlyList<RecurringErrorDelta> BuildRecurringErrorDeltas(
        AnalysisReport current,
        AnalysisReport baseline)
    {
        var curClusters = ExtractRecurringClusters(current);
        var baseClusters = ExtractRecurringClusters(baseline);
        var allKeys = curClusters.Keys.Union(baseClusters.Keys, StringComparer.OrdinalIgnoreCase);

        return allKeys
            .Select(key =>
            {
                curClusters.TryGetValue(key, out var c);
                baseClusters.TryGetValue(key, out var b);

                int bOcc = b?.OccurrenceCount ?? 0;
                int cOcc = c?.OccurrenceCount ?? 0;
                int bSess = b?.AffectedSessionCount ?? 0;
                int cSess = c?.AffectedSessionCount ?? 0;

                string status;
                if (bOcc == 0 && cOcc > 0)
                    status = "new";
                else if (bOcc > 0 && cOcc == 0)
                    status = "resolved";
                else if (cOcc > bOcc || cSess > bSess)
                    status = "worsened";
                else if (cOcc <= bOcc * 0.6 && cSess <= bSess)
                    status = "improved";
                else
                    status = "persistent";

                return new RecurringErrorDelta
                {
                    ToolName = c?.ToolName ?? b!.ToolName,
                    Category = c?.Category ?? b!.Category,
                    ErrorSignature = c?.ErrorSignature ?? b!.ErrorSignature,
                    BaselineOccurrences = bOcc,
                    CurrentOccurrences = cOcc,
                    BaselineAffectedSessions = bSess,
                    CurrentAffectedSessions = cSess,
                    Status = status
                };
            })
            .OrderBy(r => StatusSortOrder(r.Status))
            .ThenByDescending(r => r.CurrentAffectedSessions)
            .ThenByDescending(r => r.CurrentOccurrences)
            .ThenByDescending(r => r.BaselineOccurrences)
            .ThenBy(r => r.ToolName, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();
    }

    private static Dictionary<string, RecurringToolErrorCluster> ExtractRecurringClusters(AnalysisReport report)
    {
        var map = new Dictionary<string, RecurringToolErrorCluster>(StringComparer.OrdinalIgnoreCase);
        if (report.CrossSession?.RecurringToolErrors is { Count: > 0 } clusters)
        {
            foreach (var c in clusters)
            {
                var key = $"{c.ToolName}\0{c.ErrorSignature}";
                map.TryAdd(key, c);
            }
            return map;
        }

        // Graceful fallback for legacy JSON without CrossSession: cluster from InefficientSessions.FailedTools
        var accum = new Dictionary<string, (string ToolName, string Signature, int Count, HashSet<string> Sessions)>(StringComparer.OrdinalIgnoreCase);
        foreach (var sess in report.InefficientSessions)
        {
            foreach (var ft in sess.FailedTools)
            {
                var sig = CrossSessionSignalExtractor.NormalizeToolErrorSignature(ft.ErrorType, ft.ResultExcerpt);
                var key = $"{ft.ToolName}\0{sig}";
                if (!accum.TryGetValue(key, out var item))
                {
                    item = (ft.ToolName, sig, 0, new HashSet<string>(StringComparer.Ordinal));
                }
                item.Count++;
                item.Sessions.Add(sess.SessionId);
                accum[key] = item;
            }
        }

        foreach (var (key, item) in accum)
        {
            map[key] = new RecurringToolErrorCluster
            {
                ToolName = item.ToolName,
                Category = ToolClassifier.ClassifyTool(item.ToolName),
                ErrorSignature = item.Signature,
                OccurrenceCount = item.Count,
                AffectedSessionCount = item.Sessions.Count,
                AffectedSessionRatioPct = ComputeRatePct(item.Sessions.Count, report.Overall.TotalSessions)
            };
        }

        return map;
    }

    private static IReadOnlyList<AssetSignalDelta> BuildAssetSignalDeltas(
        AnalysisReport current,
        AnalysisReport baseline)
    {
        var curSignals = current.CrossSession?.ObservedAssetSignals ?? [];
        var baseSignals = baseline.CrossSession?.ObservedAssetSignals ?? [];
        if (curSignals.Count == 0 && baseSignals.Count == 0)
            return [];

        var curMap = curSignals.ToDictionary(s => $"{s.SignalKind}\0{s.Identifier}", StringComparer.OrdinalIgnoreCase);
        var baseMap = baseSignals.ToDictionary(s => $"{s.SignalKind}\0{s.Identifier}", StringComparer.OrdinalIgnoreCase);
        var allKeys = curMap.Keys.Union(baseMap.Keys, StringComparer.OrdinalIgnoreCase);

        return allKeys
            .Select(key =>
            {
                curMap.TryGetValue(key, out var c);
                baseMap.TryGetValue(key, out var b);
                int bInv = b?.InvocationCount ?? 0;
                int cInv = c?.InvocationCount ?? 0;

                string status;
                if (bInv == 0 && cInv > 0) status = "new";
                else if (bInv > 0 && cInv == 0) status = "dropped";
                else if (cInv > bInv) status = "increased";
                else if (cInv < bInv) status = "decreased";
                else status = "unchanged";

                return new AssetSignalDelta
                {
                    Identifier = c?.Identifier ?? b!.Identifier,
                    SignalKind = c?.SignalKind ?? b!.SignalKind,
                    BaselineInvocations = bInv,
                    CurrentInvocations = cInv,
                    BaselineSessions = b?.SessionCount ?? 0,
                    CurrentSessions = c?.SessionCount ?? 0,
                    Status = status
                };
            })
            .OrderByDescending(s => Math.Max(s.CurrentInvocations, s.BaselineInvocations))
            .ThenBy(s => s.Identifier, StringComparer.OrdinalIgnoreCase)
            .Take(25)
            .ToList();
    }

    private static string ClassifyErrorStatus(int baselineErrors, int currentErrors, double baselineRate, double currentRate)
    {
        if (baselineErrors == 0 && currentErrors > 0)
            return "new";
        if (baselineErrors > 0 && currentErrors == 0)
            return "resolved";
        if (currentErrors > baselineErrors || currentRate - baselineRate >= 5.0)
            return "worsened";
        if (currentErrors <= baselineErrors * 0.6 || baselineRate - currentRate >= 10.0)
            return "improved";
        return "persistent";
    }

    private static int StatusSortOrder(string status) => status switch
    {
        "worsened" => 0,
        "persistent" => 1,
        "new" => 2,
        "improved" => 3,
        "resolved" => 4,
        _ => 5
    };

    private static double? ComputeDeltaPct(double current, double baseline)
    {
        if (baseline <= 0)
            return null;
        return Round1((current - baseline) / baseline * 100.0);
    }

    private static double ComputeRatePct(int numerator, int denominator)
    {
        if (denominator <= 0 || numerator <= 0)
            return 0.0;
        return Round2((double)numerator / denominator * 100.0);
    }

    private static double Round1(double v) => Math.Round(v, 1, MidpointRounding.AwayFromZero);
    private static double Round2(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}
