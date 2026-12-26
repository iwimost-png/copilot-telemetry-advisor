using System.Globalization;
using System.Text.Json;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Storage;

namespace CopilotTelemetryAdvisor.Core.Analysis;

public sealed class SessionAnalyzer
{
    private readonly TelemetryRepository? _repository;
    private readonly AnalysisOptions _options;

    public SessionAnalyzer(TelemetryRepository repository, AnalysisOptions? options = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _options = options ?? new AnalysisOptions();
    }

    internal SessionAnalyzer(AnalysisOptions? options = null)
    {
        _repository = null;
        _options = options ?? new AnalysisOptions();
    }

    public Task<AnalysisReport> AnalyzePeriodAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default) =>
        AnalyzePeriodAsync(fromUtc, toUtc, assets: null, repositoryLabel: null, assetAuditOptions: null, cancellationToken);

    public async Task<AnalysisReport> AnalyzePeriodAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyList<Advice.CopilotAssetFile>? assets,
        string? repositoryLabel = null,
        AssetAuditOptions? assetAuditOptions = null,
        CancellationToken cancellationToken = default)
    {
        if (_repository is null)
            throw new InvalidOperationException("AnalyzePeriodAsync requires a TelemetryRepository instance.");

        await _repository.InitializeAsync(cancellationToken);
        var sessions = await _repository.GetSessionsForAnalysisAsync(fromUtc, toUtc, cancellationToken);
        if (ToolClassifier.HasConfiguredRepositoryAllowlist(_options.AllowedRepositories))
        {
            sessions = sessions
                .Where(s => ToolClassifier.MatchesAllowedRepositories(s.Repository, _options.AllowedRepositories))
                .ToList();
        }
        var report = AnalyzeSessions(sessions, fromUtc, toUtc);
        if (assets is { Count: > 0 })
        {
            var attribution = RuleAttributionAnalyzer.Analyze(assets, sessions, repositoryLabel, assetAuditOptions);
            report = report with { RuleAttribution = attribution };
        }
        return report;
    }

    public Task<AnalysisReport> AnalyzePeriodWithPreviousBaselineAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default) =>
        AnalyzePeriodWithPreviousBaselineAsync(fromUtc, toUtc, assets: null, repositoryLabel: null, assetAuditOptions: null, cancellationToken);

    public async Task<AnalysisReport> AnalyzePeriodWithPreviousBaselineAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyList<Advice.CopilotAssetFile>? assets,
        string? repositoryLabel = null,
        AssetAuditOptions? assetAuditOptions = null,
        CancellationToken cancellationToken = default)
    {
        var current = await AnalyzePeriodAsync(fromUtc, toUtc, assets, repositoryLabel, assetAuditOptions, cancellationToken);
        var duration = toUtc - fromUtc;
        var baselineFrom = fromUtc - duration;
        var baselineTo = fromUtc;
        var baseline = await AnalyzePeriodAsync(baselineFrom, baselineTo, cancellationToken);
        var comparison = BaselineComparator.Compare(current, baseline, "previous-period-db");
        return current with { BaselineComparison = comparison };
    }

    /// <summary>
    /// Pure deterministic analysis over pre-loaded session data (sourced strictly from v_chat_spans + tool_calls).
    /// </summary>
    public AnalysisReport AnalyzeSessions(
        IReadOnlyList<SessionAnalysisData> sessions,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        if (ToolClassifier.HasConfiguredRepositoryAllowlist(_options.AllowedRepositories))
        {
            sessions = sessions
                .Where(s => ToolClassifier.MatchesAllowedRepositories(s.Repository, _options.AllowedRepositories))
                .ToList();
        }

        int totalChatTurns = 0;
        int totalToolCalls = 0;
        int totalToolErrors = 0;
        long totalInput = 0;
        long totalOutput = 0;
        long totalCacheRead = 0;
        long totalCacheCreate = 0;
        long totalChatDurationMs = 0;
        long totalToolDurationMs = 0;

        var modelBuckets = new Dictionary<string, ModelAccumulator>(StringComparer.OrdinalIgnoreCase);
        var clientBuckets = new Dictionary<string, ClientAccumulator>(StringComparer.OrdinalIgnoreCase);
        var toolBuckets = new Dictionary<string, ToolAccumulator>(StringComparer.OrdinalIgnoreCase);
        var recurringErrorBuckets = new Dictionary<string, RecurringErrorAccumulator>(StringComparer.OrdinalIgnoreCase);
        var assetSignalBuckets = new Dictionary<string, AssetSignalAccumulator>(StringComparer.OrdinalIgnoreCase);
        var dailyBuckets = new Dictionary<string, DailyAccumulator>(StringComparer.Ordinal);
        var ruleBuckets = CanonicalAnomalyPatterns.ToDictionary(
            p => p.RuleId,
            p => new RuleAccumulator(p.RuleId, p.Category),
            StringComparer.Ordinal);

        var evaluatedSessions = new List<InefficientSessionReport>();
        var allSessionTurns = new List<long>(sessions.Count);
        var allSessionInputs = new List<long>(sessions.Count);

        int healthySessions = 0;
        int flaggedSessions = 0;
        long healthyTurnsSum = 0;
        long flaggedTurnsSum = 0;
        long healthyInputSum = 0;
        long healthyCacheReadSum = 0;
        long flaggedInputSum = 0;
        long flaggedCacheReadSum = 0;
        int overprovisionedHighTierSessions = 0;
        long overprovisionedHighTierInputTokens = 0;
        int lowCacheSessions = 0;
        long lowCacheInputTokens = 0;

        var thresholds = _options.Thresholds;

        DailyAccumulator GetOrCreateDaily(string timestampUtc)
        {
            var dateKey = ExtractDateKey(timestampUtc);
            if (!dailyBuckets.TryGetValue(dateKey, out var dAcc))
            {
                dAcc = new DailyAccumulator(dateKey);
                dailyBuckets[dateKey] = dAcc;
            }
            return dAcc;
        }

        void RecordAssetSignal(string identifier, string signalKind, string sessionId, bool isError, string timestampUtc)
        {
            var key = $"{signalKind}\0{identifier}";
            if (!assetSignalBuckets.TryGetValue(key, out var sAcc))
            {
                sAcc = new AssetSignalAccumulator(identifier, signalKind);
                assetSignalBuckets[key] = sAcc;
            }
            sAcc.InvocationCount++;
            sAcc.SessionIds.Add(sessionId);
            if (isError) sAcc.ErrorCount++;
            if (sAcc.LastSeenUtc is null || string.Compare(timestampUtc, sAcc.LastSeenUtc, StringComparison.Ordinal) > 0)
            {
                sAcc.LastSeenUtc = timestampUtc;
            }
        }

        foreach (var session in sessions)
        {
            if (!clientBuckets.TryGetValue(session.SourceClient, out var cAcc))
            {
                cAcc = new ClientAccumulator(session.SourceClient);
                clientBuckets[session.SourceClient] = cAcc;
            }
            cAcc.SessionCount++;

            var sessionDailyKeys = new HashSet<string>(StringComparer.Ordinal);

            // Aggregate chat-span metrics only (invoke_agent spans are excluded by v_chat_spans)
            foreach (var chat in session.ChatSpans)
            {
                totalChatTurns++;
                totalInput += chat.InputTokens;
                totalOutput += chat.OutputTokens;
                totalCacheRead += chat.CacheReadInputTokens;
                totalCacheCreate += chat.CacheCreationInputTokens;
                totalChatDurationMs += Math.Max(0, chat.DurationMs);

                cAcc.ChatTurns++;
                cAcc.InputTokens += chat.InputTokens;
                cAcc.OutputTokens += chat.OutputTokens;
                cAcc.CacheReadInputTokens += chat.CacheReadInputTokens;

                if (!modelBuckets.TryGetValue(chat.EffectiveModel, out var acc))
                {
                    acc = new ModelAccumulator(chat.EffectiveModel);
                    modelBuckets[chat.EffectiveModel] = acc;
                }

                acc.ChatTurns++;
                acc.SessionIds.Add(session.SessionId);
                acc.InputTokens += chat.InputTokens;
                acc.OutputTokens += chat.OutputTokens;
                acc.CacheReadInputTokens += chat.CacheReadInputTokens;
                acc.CacheCreationInputTokens += chat.CacheCreationInputTokens;
                acc.DurationsMs.Add(Math.Max(0, chat.DurationMs));

                var dAcc = GetOrCreateDaily(chat.StartTimeUtc);
                dAcc.SessionIds.Add(session.SessionId);
                sessionDailyKeys.Add(dAcc.DateUtc);
                dAcc.ChatTurns++;
                dAcc.InputTokens += chat.InputTokens;
                dAcc.OutputTokens += chat.OutputTokens;
                dAcc.CacheReadInputTokens += chat.CacheReadInputTokens;
            }

            // Track per-session tool error streaks & recurring error signatures
            string? prevToolName = null;
            int sameToolStreak = 0;
            bool sameToolStreakHadError = false;
            int toolErrStreak = 0;
            string? prevErrClusterKey = null;
            int sameClusterErrStreak = 0;

            foreach (var tc in session.ToolCalls)
            {
                var dur = Math.Max(0, tc.DurationMs);
                var category = ToolClassifier.ClassifyTool(tc.ToolName, tc.AttributesJson);

                totalToolCalls++;
                totalToolDurationMs += dur;
                cAcc.ToolCalls++;
                if (tc.IsError)
                {
                    totalToolErrors++;
                    cAcc.ToolErrors++;
                }

                if (!toolBuckets.TryGetValue(tc.ToolName, out var tAcc))
                {
                    tAcc = new ToolAccumulator(tc.ToolName, category);
                    toolBuckets[tc.ToolName] = tAcc;
                }
                else if (tAcc.Category == ToolClassifier.CategoryBuiltIn && category != ToolClassifier.CategoryBuiltIn)
                {
                    tAcc.Category = category;
                }

                tAcc.TotalCalls++;
                tAcc.TotalDurationMs += dur;

                var dAcc = GetOrCreateDaily(tc.StartTimeUtc);
                dAcc.SessionIds.Add(session.SessionId);
                sessionDailyKeys.Add(dAcc.DateUtc);
                dAcc.ToolCalls++;

                if (string.Equals(tc.ToolName, prevToolName, StringComparison.OrdinalIgnoreCase))
                {
                    sameToolStreak++;
                    if (tc.IsError) sameToolStreakHadError = true;
                }
                else
                {
                    prevToolName = tc.ToolName;
                    sameToolStreak = 1;
                    sameToolStreakHadError = tc.IsError;
                    toolErrStreak = 0;
                }

                if (sameToolStreakHadError && sameToolStreak >= thresholds.MinConsecutiveSameToolRetries)
                {
                    tAcc.ConsecutiveRetrySessionIds.Add(session.SessionId);
                }

                if (tc.IsError)
                {
                    tAcc.ErrorCount++;
                    tAcc.ErrorSessionIds.Add(session.SessionId);
                    dAcc.ToolErrors++;

                    toolErrStreak++;
                    if (toolErrStreak >= thresholds.MinConsecutiveToolErrors)
                    {
                        tAcc.ConsecutiveRetrySessionIds.Add(session.SessionId);
                    }

                    var signature = CrossSessionSignalExtractor.NormalizeToolErrorSignature(tc.ErrorType, tc.ResultExcerpt);
                    var clusterKey = $"{tc.ToolName}\0{signature}";
                    if (!recurringErrorBuckets.TryGetValue(clusterKey, out var rAcc))
                    {
                        rAcc = new RecurringErrorAccumulator(tc.ToolName, category, signature);
                        recurringErrorBuckets[clusterKey] = rAcc;
                    }
                    else if (rAcc.Category == ToolClassifier.CategoryBuiltIn && category != ToolClassifier.CategoryBuiltIn)
                    {
                        rAcc.Category = category;
                    }

                    rAcc.OccurrenceCount++;
                    rAcc.TotalDurationMs += dur;
                    if (rAcc.SessionIds.Add(session.SessionId) && rAcc.SampleSessionIds.Count < 5)
                    {
                        rAcc.SampleSessionIds.Add(session.SessionId);
                    }
                    rAcc.SampleErrorType ??= TruncateCompact(tc.ErrorType, 120);
                    rAcc.SampleArgumentsExcerpt ??= TruncateCompact(tc.ArgumentsExcerpt, 240);
                    rAcc.SampleResultExcerpt ??= TruncateCompact(tc.ResultExcerpt, 240);

                    if (string.Equals(clusterKey, prevErrClusterKey, StringComparison.OrdinalIgnoreCase))
                    {
                        sameClusterErrStreak++;
                    }
                    else
                    {
                        prevErrClusterKey = clusterKey;
                        sameClusterErrStreak = 1;
                    }

                    if (sameClusterErrStreak >= thresholds.MinConsecutiveToolErrors)
                    {
                        rAcc.ConsecutiveRetrySessionIds.Add(session.SessionId);
                    }
                }
                else
                {
                    toolErrStreak = 0;
                    prevErrClusterKey = null;
                    sameClusterErrStreak = 0;
                }

                // Extract Skill / Asset signals from tool call
                foreach (var (identifier, signalKind) in CrossSessionSignalExtractor.ExtractToolCallAssetSignals(tc))
                {
                    RecordAssetSignal(identifier, signalKind, session.SessionId, tc.IsError, tc.StartTimeUtc);
                }
            }

            // Extract Skill / Prompt / Agent / Instruction signals from non-system chat turns
            foreach (var (identifier, signalKind, tsUtc) in CrossSessionSignalExtractor.ExtractChatAssetSignals(
                         session.ChatSpans,
                         hasToolCallSpans: session.ToolCalls.Count > 0))
            {
                RecordAssetSignal(identifier, signalKind, session.SessionId, isError: false, tsUtc);
            }

            if (sessionDailyKeys.Count == 0 && !string.IsNullOrWhiteSpace(session.StartedAtUtc))
            {
                var dAcc = GetOrCreateDaily(session.StartedAtUtc);
                dAcc.SessionIds.Add(session.SessionId);
                sessionDailyKeys.Add(dAcc.DateUtc);
            }

            var scored = EvaluateSession(session);
            allSessionTurns.Add(scored.ChatTurns);
            allSessionInputs.Add(scored.TotalInputTokens);

            if (scored.TotalInputTokens >= thresholds.MinInputTokensForCacheCheck &&
                scored.WeightedCacheHitRatePct < thresholds.MinCacheHitRatePct)
            {
                lowCacheSessions++;
                lowCacheInputTokens += scored.TotalInputTokens;
            }

            if (scored.InefficiencyScore > 0)
            {
                flaggedSessions++;
                flaggedTurnsSum += scored.ChatTurns;
                flaggedInputSum += scored.TotalInputTokens;
                flaggedCacheReadSum += scored.TotalCacheReadInputTokens;
                evaluatedSessions.Add(scored);

                foreach (var dateKey in sessionDailyKeys)
                {
                    dailyBuckets[dateKey].FlaggedSessionIds.Add(session.SessionId);
                }

                foreach (var rule in scored.TriggeredRules)
                {
                    if (ruleBuckets.TryGetValue(rule.RuleId, out var rBucket))
                    {
                        rBucket.SessionCount++;
                        rBucket.TotalInputTokensInSessions += scored.TotalInputTokens;
                        rBucket.TotalToolErrorsInSessions += scored.ToolErrorCount;
                    }

                    if (rule.RuleId == "R4_OVERPROVISIONED_MODEL")
                    {
                        overprovisionedHighTierSessions++;
                        overprovisionedHighTierInputTokens += scored.TotalInputTokens;
                    }
                }
            }
            else
            {
                healthySessions++;
                healthyTurnsSum += scored.ChatTurns;
                healthyInputSum += scored.TotalInputTokens;
                healthyCacheReadSum += scored.TotalCacheReadInputTokens;
            }
        }

        var overall = new OverallMetrics
        {
            TotalSessions = sessions.Count,
            TotalChatTurns = totalChatTurns,
            TotalToolCalls = totalToolCalls,
            TotalToolErrors = totalToolErrors,
            TotalInputTokens = totalInput,
            TotalOutputTokens = totalOutput,
            TotalCacheReadInputTokens = totalCacheRead,
            TotalCacheCreationInputTokens = totalCacheCreate,
            WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(totalCacheRead, totalInput),
            TotalChatDurationMs = totalChatDurationMs,
            AvgChatLatencyMs = totalChatTurns > 0 ? Math.Round((double)totalChatDurationMs / totalChatTurns, 1) : 0.0,
            TotalToolDurationMs = totalToolDurationMs
        };

        var models = modelBuckets.Values
            .OrderByDescending(m => m.InputTokens)
            .ThenByDescending(m => m.ChatTurns)
            .ThenBy(m => m.Model, StringComparer.OrdinalIgnoreCase)
            .Select(m => new ModelMetrics
            {
                Model = m.Model,
                Tier = MetricsCalculator.ResolveModelTier(m.Model, _options.ModelTiers),
                ChatTurns = m.ChatTurns,
                SessionCount = m.SessionIds.Count,
                InputTokens = m.InputTokens,
                OutputTokens = m.OutputTokens,
                CacheReadInputTokens = m.CacheReadInputTokens,
                CacheCreationInputTokens = m.CacheCreationInputTokens,
                WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(m.CacheReadInputTokens, m.InputTokens),
                AvgInputTokensPerTurn = m.ChatTurns > 0 ? Math.Round((double)m.InputTokens / m.ChatTurns, 1) : 0.0,
                AvgOutputTokensPerTurn = m.ChatTurns > 0 ? Math.Round((double)m.OutputTokens / m.ChatTurns, 1) : 0.0,
                AvgLatencyMs = m.DurationsMs.Count > 0 ? Math.Round(m.DurationsMs.Average(), 1) : 0.0,
                P95LatencyMs = ComputePercentile(m.DurationsMs, 0.95)
            })
            .ToList();

        var clients = clientBuckets.Values
            .OrderByDescending(c => c.InputTokens)
            .ThenByDescending(c => c.SessionCount)
            .ThenBy(c => c.SourceClient, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ClientMetrics
            {
                SourceClient = c.SourceClient,
                SessionCount = c.SessionCount,
                ChatTurns = c.ChatTurns,
                ToolCalls = c.ToolCalls,
                ToolErrors = c.ToolErrors,
                InputTokens = c.InputTokens,
                OutputTokens = c.OutputTokens,
                CacheReadInputTokens = c.CacheReadInputTokens,
                WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(c.CacheReadInputTokens, c.InputTokens)
            })
            .ToList();

        var topFailedTools = toolBuckets.Values
            .Where(t => t.ErrorCount > 0)
            .OrderByDescending(t => t.ErrorCount)
            .ThenByDescending(t => t.ErrorSessionIds.Count)
            .ThenByDescending(t => t.TotalCalls)
            .ThenBy(t => t.ToolName, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .Select(t => new ToolFailureSummary
            {
                ToolName = t.ToolName,
                Category = t.Category,
                TotalCalls = t.TotalCalls,
                ErrorCount = t.ErrorCount,
                ErrorRatePct = ComputeRatePct(t.ErrorCount, t.TotalCalls),
                AffectedSessionCount = t.ErrorSessionIds.Count,
                ConsecutiveRetrySessionCount = t.ConsecutiveRetrySessionIds.Count,
                AvgDurationMs = t.TotalCalls > 0 ? Math.Round((double)t.TotalDurationMs / t.TotalCalls, 1) : 0.0
            })
            .ToList();

        var toolCategories = new[] { ToolClassifier.CategoryMcp, ToolClassifier.CategorySkill, ToolClassifier.CategoryBuiltIn }
            .Select(cat =>
            {
                var inCat = toolBuckets.Values.Where(t => t.Category == cat).ToList();
                var calls = inCat.Sum(t => t.TotalCalls);
                var errs = inCat.Sum(t => t.ErrorCount);
                return new ToolCategorySummary
                {
                    Category = cat,
                    DistinctTools = inCat.Count,
                    TotalCalls = calls,
                    ErrorCount = errs,
                    ErrorRatePct = ComputeRatePct(errs, calls)
                };
            })
            .ToList();

        var topUsedTools = toolBuckets.Values
            .OrderByDescending(t => t.TotalCalls)
            .ThenByDescending(t => t.ErrorCount)
            .ThenBy(t => t.ToolName, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .Select(t => new ToolUsageSummary
            {
                ToolName = t.ToolName,
                Category = t.Category,
                TotalCalls = t.TotalCalls,
                ErrorCount = t.ErrorCount,
                ErrorRatePct = ComputeRatePct(t.ErrorCount, t.TotalCalls),
                AvgDurationMs = t.TotalCalls > 0 ? Math.Round((double)t.TotalDurationMs / t.TotalCalls, 1) : 0.0
            })
            .ToList();

        var recurringToolErrors = recurringErrorBuckets.Values
            .OrderByDescending(r => r.SessionIds.Count)
            .ThenByDescending(r => r.OccurrenceCount)
            .ThenByDescending(r => r.ConsecutiveRetrySessionIds.Count)
            .ThenBy(r => r.ToolName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ErrorSignature, StringComparer.OrdinalIgnoreCase)
            .Take(25)
            .Select(r => new RecurringToolErrorCluster
            {
                ToolName = r.ToolName,
                Category = r.Category,
                ErrorSignature = r.ErrorSignature,
                OccurrenceCount = r.OccurrenceCount,
                AffectedSessionCount = r.SessionIds.Count,
                AffectedSessionRatioPct = ComputeRatePct(r.SessionIds.Count, sessions.Count),
                ConsecutiveRetrySessionCount = r.ConsecutiveRetrySessionIds.Count,
                TotalDurationMs = r.TotalDurationMs,
                SampleSessionIds = r.SampleSessionIds,
                SampleErrorType = r.SampleErrorType,
                SampleArgumentsExcerpt = r.SampleArgumentsExcerpt,
                SampleResultExcerpt = r.SampleResultExcerpt
            })
            .ToList();

        var observedAssetSignals = assetSignalBuckets.Values
            .OrderByDescending(s => s.SessionIds.Count)
            .ThenByDescending(s => s.InvocationCount)
            .ThenBy(s => s.SignalKind, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Identifier, StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .Select(s => new ObservedAssetSignal
            {
                Identifier = s.Identifier,
                SignalKind = s.SignalKind,
                InvocationCount = s.InvocationCount,
                SessionCount = s.SessionIds.Count,
                ErrorCount = s.ErrorCount,
                LastSeenUtc = s.LastSeenUtc
            })
            .ToList();

        var anomalyPatterns = CanonicalAnomalyPatterns
            .Select(p =>
            {
                var r = ruleBuckets[p.RuleId];
                return new RuleDistributionSummary
                {
                    RuleId = r.RuleId,
                    Category = r.Category,
                    SessionCount = r.SessionCount,
                    SessionRatioPct = ComputeRatePct(r.SessionCount, sessions.Count),
                    TotalInputTokensInSessions = r.TotalInputTokensInSessions,
                    TotalToolErrorsInSessions = r.TotalToolErrorsInSessions
                };
            })
            .ToList();

        var dailyTrend = dailyBuckets.Values
            .OrderBy(d => d.DateUtc, StringComparer.Ordinal)
            .Select(d => new DailyAnalysisPoint
            {
                DateUtc = d.DateUtc,
                SessionCount = d.SessionIds.Count,
                FlaggedSessionCount = d.FlaggedSessionIds.Count,
                ChatTurns = d.ChatTurns,
                ToolCalls = d.ToolCalls,
                ToolErrors = d.ToolErrors,
                InputTokens = d.InputTokens,
                OutputTokens = d.OutputTokens,
                CacheReadInputTokens = d.CacheReadInputTokens,
                WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(d.CacheReadInputTokens, d.InputTokens)
            })
            .ToList();

        var crossSession = new CrossSessionSummary
        {
            HealthySessions = healthySessions,
            FlaggedSessions = flaggedSessions,
            FlaggedSessionRatioPct = ComputeRatePct(flaggedSessions, sessions.Count),
            HealthyAvgTurns = healthySessions > 0 ? Math.Round((double)healthyTurnsSum / healthySessions, 1) : 0.0,
            FlaggedAvgTurns = flaggedSessions > 0 ? Math.Round((double)flaggedTurnsSum / flaggedSessions, 1) : 0.0,
            HealthyWeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(healthyCacheReadSum, healthyInputSum),
            FlaggedWeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(flaggedCacheReadSum, flaggedInputSum),
            MedianTurnsPerSession = ComputeMedian(allSessionTurns),
            P90TurnsPerSession = (int)ComputePercentile(allSessionTurns, 0.90),
            MedianInputTokensPerSession = (long)Math.Round(ComputeMedian(allSessionInputs)),
            P90InputTokensPerSession = ComputePercentile(allSessionInputs, 0.90),
            OverprovisionedHighTierSessions = overprovisionedHighTierSessions,
            OverprovisionedHighTierInputTokens = overprovisionedHighTierInputTokens,
            LowCacheSessions = lowCacheSessions,
            LowCacheInputTokens = lowCacheInputTokens,
            AnomalyPatterns = anomalyPatterns,
            ToolCategories = toolCategories,
            TopUsedTools = topUsedTools,
            RecurringToolErrors = recurringToolErrors,
            ObservedAssetSignals = observedAssetSignals,
            DailyTrend = dailyTrend
        };

        // Select top 5-10% (configured TopPercent) among flagged sessions, respecting Min/Max guards
        var orderedFlagged = evaluatedSessions
            .OrderByDescending(s => s.InefficiencyScore)
            .ThenByDescending(s => s.TotalInputTokens)
            .ThenByDescending(s => s.ToolErrorCount)
            .ThenByDescending(s => s.StartedAtUtc, StringComparer.Ordinal)
            .ThenBy(s => s.SessionId, StringComparer.Ordinal)
            .ToList();

        int targetCount = 0;
        if (orderedFlagged.Count > 0)
        {
            var clampedPct = Math.Clamp(_options.TopPercent, 0.01, 100.0);
            var minSelected = Math.Max(0, _options.MinSelectedSessions);
            var maxSelected = Math.Max(1, _options.MaxSelectedSessions);
            var pctCount = (int)Math.Ceiling(sessions.Count * clampedPct / 100.0);
            targetCount = Math.Max(minSelected, pctCount);
            targetCount = Math.Min(targetCount, maxSelected);
            targetCount = Math.Min(targetCount, orderedFlagged.Count);
        }

        var selected = orderedFlagged.Take(targetCount).ToList();

        return new AnalysisReport
        {
            GeneratedAtUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            FromUtc = TelemetryRepository.FormatUtc(fromUtc),
            ToUtc = TelemetryRepository.FormatUtc(toUtc),
            Overall = overall,
            Models = models,
            Clients = clients,
            TopFailedTools = topFailedTools,
            Selection = new SelectionSummary
            {
                AnalyzedSessions = sessions.Count,
                FlaggedSessions = orderedFlagged.Count,
                SelectedSessions = selected.Count,
                ConfiguredTopPercent = _options.TopPercent
            },
            InefficientSessions = selected,
            CrossSession = crossSession
        };
    }

    internal static readonly (string RuleId, string Category)[] CanonicalAnomalyPatterns =
    [
        ("R1_HIGH_TURN_COUNT", "迷走・手戻りセッション"),
        ("R2_TOOL_FAILURE_CHAIN", "ツール失敗連鎖"),
        ("R3_CONTEXT_BLOAT_OR_LOW_CACHE", "コンテキスト肥大・キャッシュ効率低下"),
        ("R4_OVERPROVISIONED_MODEL", "モデル過剰選択")
    ];

    internal InefficientSessionReport EvaluateSession(SessionAnalysisData session)
    {
        var thresholds = _options.Thresholds;
        var chatTurns = session.ChatSpans.Count;
        long sessInput = 0;
        long sessOutput = 0;
        long sessCacheRead = 0;
        long sessCacheCreate = 0;
        long sessDurationMs = 0;
        long maxSingleTurnInput = 0;

        var modelCounts = new Dictionary<string, (int Count, long Input)>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in session.ChatSpans)
        {
            sessInput += c.InputTokens;
            sessOutput += c.OutputTokens;
            sessCacheRead += c.CacheReadInputTokens;
            sessCacheCreate += c.CacheCreationInputTokens;
            sessDurationMs += Math.Max(0, c.DurationMs);
            if (c.InputTokens > maxSingleTurnInput) maxSingleTurnInput = c.InputTokens;

            modelCounts.TryGetValue(c.EffectiveModel, out var mc);
            modelCounts[c.EffectiveModel] = (mc.Count + 1, mc.Input + c.InputTokens);
        }

        var primaryModel = modelCounts.Count > 0
            ? modelCounts
                .OrderByDescending(kv => kv.Value.Count)
                .ThenByDescending(kv => kv.Value.Input)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .First().Key
            : "unknown";
        var primaryModelTier = MetricsCalculator.ResolveModelTier(primaryModel, _options.ModelTiers);
        var weightedCachePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(sessCacheRead, sessInput);

        // Scan tool call streaks (ordered chronologically)
        int toolCallCount = session.ToolCalls.Count;
        int toolErrorCount = 0;
        int maxConsecutiveSameTool = 0;
        string? mostRepeatedTool = null;
        int maxConsecutiveErrors = 0;

        string? prevTool = null;
        int currentSameToolStreak = 0;
        int currentErrorStreak = 0;

        foreach (var tc in session.ToolCalls)
        {
            if (string.Equals(tc.ToolName, prevTool, StringComparison.OrdinalIgnoreCase))
            {
                currentSameToolStreak++;
            }
            else
            {
                prevTool = tc.ToolName;
                currentSameToolStreak = 1;
            }

            if (currentSameToolStreak > maxConsecutiveSameTool)
            {
                maxConsecutiveSameTool = currentSameToolStreak;
                mostRepeatedTool = tc.ToolName;
            }

            if (tc.IsError)
            {
                toolErrorCount++;
                currentErrorStreak++;
                if (currentErrorStreak > maxConsecutiveErrors)
                    maxConsecutiveErrors = currentErrorStreak;
            }
            else
            {
                currentErrorStreak = 0;
            }
        }

        var triggered = new List<TriggeredRule>();

        // Rule 1: Wandering / rework session (chat turn count reaches or exceeds threshold)
        if (chatTurns >= thresholds.MaxChatTurns)
        {
            int excess = chatTurns - thresholds.MaxChatTurns;
            int score = Math.Min(45, 25 + excess * 3);
            var thresholdDesc = excess > 0
                ? $"閾値 {thresholds.MaxChatTurns} 回超過"
                : $"閾値 {thresholds.MaxChatTurns} 回に到達";
            triggered.Add(new TriggeredRule
            {
                RuleId = "R1_HIGH_TURN_COUNT",
                Category = "迷走・手戻りセッション",
                Score = score,
                Reason = $"1セッション内の chat ターン数が {chatTurns} 回（{thresholdDesc}）"
            });
        }

        // Rule 2: Tool failure chain or consecutive same-tool retries
        bool toolErrorsHigh = toolErrorCount >= thresholds.MinToolErrors;
        bool consecutiveErrorsHigh = maxConsecutiveErrors >= thresholds.MinConsecutiveToolErrors;
        bool consecutiveSameToolHigh = maxConsecutiveSameTool >= thresholds.MinConsecutiveSameToolRetries;

        if (toolErrorsHigh || consecutiveErrorsHigh || consecutiveSameToolHigh)
        {
            int score = 0;
            var reasons = new List<string>();
            if (toolErrorsHigh)
            {
                score += Math.Min(25, 15 + (toolErrorCount - thresholds.MinToolErrors) * 4);
                reasons.Add($"ツールエラー {toolErrorCount} 回（閾値 {thresholds.MinToolErrors} 回）");
            }
            if (consecutiveErrorsHigh)
            {
                score += Math.Min(15, 10 + (maxConsecutiveErrors - thresholds.MinConsecutiveToolErrors) * 3);
                reasons.Add($"連続エラー最大 {maxConsecutiveErrors} 回");
            }
            if (consecutiveSameToolHigh)
            {
                score += Math.Min(15, 10 + (maxConsecutiveSameTool - thresholds.MinConsecutiveSameToolRetries) * 3);
                reasons.Add($"同一ツール '{mostRepeatedTool}' を {maxConsecutiveSameTool} 回連続実行");
            }

            triggered.Add(new TriggeredRule
            {
                RuleId = "R2_TOOL_FAILURE_CHAIN",
                Category = "ツール失敗連鎖",
                Score = Math.Min(45, score),
                Reason = string.Join(" / ", reasons)
            });
        }

        // Rule 3: Context bloat or low weighted cache hit rate (chat spans only)
        bool highSessionInput = sessInput >= thresholds.HighSessionInputTokens;
        bool highSingleTurnInput = maxSingleTurnInput >= thresholds.HighSingleTurnInputTokens;
        bool lowCacheEfficiency = sessInput >= thresholds.MinInputTokensForCacheCheck
                                  && weightedCachePct < thresholds.MinCacheHitRatePct;

        if (highSessionInput || highSingleTurnInput || lowCacheEfficiency)
        {
            int score = 0;
            var reasons = new List<string>();
            if (highSessionInput)
            {
                score += 20;
                reasons.Add(string.Create(CultureInfo.InvariantCulture,
                    $"セッション総入力トークン {sessInput:N0}（閾値 {thresholds.HighSessionInputTokens:N0}）"));
            }
            if (highSingleTurnInput)
            {
                score += 15;
                reasons.Add(string.Create(CultureInfo.InvariantCulture,
                    $"単一ターン最大入力 {maxSingleTurnInput:N0}（閾値 {thresholds.HighSingleTurnInputTokens:N0}）"));
            }
            if (lowCacheEfficiency)
            {
                score += weightedCachePct < thresholds.MinCacheHitRatePct / 2.0 ? 20 : 12;
                reasons.Add(string.Create(CultureInfo.InvariantCulture,
                    $"加重キャッシュヒット率 {weightedCachePct:F1}%（閾値 {thresholds.MinCacheHitRatePct:F1}% 未満）"));
            }

            triggered.Add(new TriggeredRule
            {
                RuleId = "R3_CONTEXT_BLOAT_OR_LOW_CACHE",
                Category = "コンテキスト肥大・キャッシュ効率低下",
                Score = Math.Min(40, score),
                Reason = string.Join(" / ", reasons)
            });
        }

        // Rule 4: Overprovisioned model (high-tier model used for short, lightweight task)
        bool isHighTierModel = string.Equals(primaryModelTier, "high", StringComparison.OrdinalIgnoreCase);
        bool isLightweightTask = chatTurns > 0
                                 && chatTurns <= thresholds.LightweightMaxChatTurns
                                 && toolCallCount <= thresholds.LightweightMaxToolCalls
                                 && sessOutput > 0
                                 && sessOutput <= thresholds.LightweightMaxOutputTokens;

        if (isHighTierModel && isLightweightTask)
        {
            int score = toolCallCount == 0 && sessOutput <= thresholds.LightweightMaxOutputTokens / 2 ? 35 : 28;
            triggered.Add(new TriggeredRule
            {
                RuleId = "R4_OVERPROVISIONED_MODEL",
                Category = "モデル過剰選択",
                Score = score,
                Reason = string.Create(CultureInfo.InvariantCulture,
                    $"高単価モデル '{primaryModel}' を軽量タスクで使用（chat={chatTurns}ターン, tool={toolCallCount}回, 出力={sessOutput:N0} tokens）")
            });
        }

        int totalScore = triggered.Sum(r => r.Score);

        var failedTools = session.ToolCalls
            .Where(tc => tc.IsError)
            .Take(10)
            .Select(tc => new FailedToolCallDetail
            {
                ToolName = tc.ToolName,
                StartTimeUtc = tc.StartTimeUtc,
                ErrorType = tc.ErrorType,
                ArgumentsExcerpt = TruncateCompact(tc.ArgumentsExcerpt, 300),
                ResultExcerpt = TruncateCompact(tc.ResultExcerpt, 300)
            })
            .ToList();

        var excerpts = SelectRepresentativeTurns(session.ChatSpans);

        return new InefficientSessionReport
        {
            SessionId = session.SessionId,
            SourceClient = session.SourceClient,
            StartedAtUtc = session.StartedAtUtc,
            EndedAtUtc = session.EndedAtUtc,
            PrimaryModel = primaryModel,
            PrimaryModelTier = primaryModelTier,
            InefficiencyScore = totalScore,
            ChatTurns = chatTurns,
            ToolCallCount = toolCallCount,
            ToolErrorCount = toolErrorCount,
            MaxConsecutiveSameToolCalls = maxConsecutiveSameTool,
            MostRepeatedToolName = mostRepeatedTool,
            MaxConsecutiveToolErrors = maxConsecutiveErrors,
            TotalInputTokens = sessInput,
            TotalOutputTokens = sessOutput,
            TotalCacheReadInputTokens = sessCacheRead,
            TotalCacheCreationInputTokens = sessCacheCreate,
            MaxSingleTurnInputTokens = maxSingleTurnInput,
            WeightedCacheHitRatePct = weightedCachePct,
            TotalDurationMs = sessDurationMs,
            TriggeredRules = triggered,
            FailedTools = failedTools,
            TurnExcerpts = excerpts
        };
    }

    private IReadOnlyList<SessionTurnExcerpt> SelectRepresentativeTurns(IReadOnlyList<ChatSpanRecord> chatSpans)
    {
        if (chatSpans.Count == 0) return [];

        int cap = Math.Max(1, _options.MaxTurnExcerptsPerSession);
        var chosenIndices = new SortedSet<int>();

        if (chatSpans.Count <= cap)
        {
            for (int i = 0; i < chatSpans.Count; i++) chosenIndices.Add(i);
        }
        else
        {
            // Priority order respecting cap: first turn, last turn, peak input token turn, lowest cache hit turn
            chosenIndices.Add(0);

            if (chosenIndices.Count < cap)
                chosenIndices.Add(chatSpans.Count - 1);

            if (chosenIndices.Count < cap)
            {
                int peakInputIdx = 0;
                for (int i = 1; i < chatSpans.Count; i++)
                {
                    if (chatSpans[i].InputTokens > chatSpans[peakInputIdx].InputTokens)
                        peakInputIdx = i;
                }
                chosenIndices.Add(peakInputIdx);
            }

            if (chosenIndices.Count < cap)
            {
                // Prefer turns after turn 0 (when prompt caching should already be warmed up) to spotlight cache drops
                int lowestCacheIdx = FindLowestCacheHitTurnIndex(chatSpans, startIndex: 1);
                if (lowestCacheIdx < 0)
                    lowestCacheIdx = FindLowestCacheHitTurnIndex(chatSpans, startIndex: 0);
                if (lowestCacheIdx >= 0)
                    chosenIndices.Add(lowestCacheIdx);
            }

            // Fill remaining slots evenly across the middle of the session
            double step = (double)(chatSpans.Count - 1) / Math.Max(1, cap - 1);
            for (int k = 1; chosenIndices.Count < cap && k < cap; k++)
            {
                int idx = Math.Clamp((int)Math.Round(k * step), 0, chatSpans.Count - 1);
                chosenIndices.Add(idx);
            }
        }

        return chosenIndices
            .Select(i =>
            {
                var c = chatSpans[i];
                return new SessionTurnExcerpt
                {
                    TurnIndex = i + 1,
                    StartTimeUtc = c.StartTimeUtc,
                    Model = c.EffectiveModel,
                    InputTokens = c.InputTokens,
                    OutputTokens = c.OutputTokens,
                    CacheReadInputTokens = c.CacheReadInputTokens,
                    InputExcerpt = ExtractReadableTurnExcerpt(c.InputMessages, _options.TurnExcerptMaxChars, isInput: true),
                    OutputExcerpt = ExtractReadableTurnExcerpt(c.OutputMessages, _options.TurnExcerptMaxChars, isInput: false)
                };
            })
            .ToList();
    }

    /// <summary>
    /// Extracts readable user/assistant text from OTel GenAI JSON message arrays so boilerplate system prompts
    /// do not crowd out the actual user intent in turn excerpts. Falls back to raw text for non-JSON payloads.
    /// </summary>
    internal static string? ExtractReadableTurnExcerpt(string? raw, int maxChars, bool isInput)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var extracted = ExtractTextFromGenAiMessages(doc.RootElement, isInput);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    return TruncateCompact(extracted, maxChars);
                }
            }
            catch (JsonException)
            {
                // Not valid JSON (e.g. truncated or plain text starting with '['); fall back cleanly
            }
        }

        return TruncateCompact(raw, maxChars);
    }

    private static string? ExtractTextFromGenAiMessages(JsonElement root, bool isInput)
    {
        var messages = new List<(string Role, string Text)>();

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                CollectMessage(item, messages);
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            CollectMessage(root, messages);
        }

        if (messages.Count == 0)
            return null;

        if (isInput)
        {
            // Prefer the most recent user message (skipping huge boilerplate system prompts)
            for (int i = messages.Count - 1; i >= 0; i--)
            {
                if (messages[i].Role.Equals("user", StringComparison.OrdinalIgnoreCase))
                    return messages[i].Text;
            }

            // Otherwise prefer the last non-system message
            for (int i = messages.Count - 1; i >= 0; i--)
            {
                if (!messages[i].Role.Equals("system", StringComparison.OrdinalIgnoreCase))
                    return messages[i].Text;
            }

            return messages[0].Text;
        }
        else
        {
            var assistantTexts = messages
                .Where(m => m.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(m.Role))
                .Select(m => m.Text)
                .ToList();

            if (assistantTexts.Count > 0)
                return string.Join(" ", assistantTexts);

            return messages[^1].Text;
        }
    }

    private static void CollectMessage(JsonElement item, List<(string Role, string Text)> target)
    {
        if (item.ValueKind != JsonValueKind.Object) return;

        // Support choice wrapper objects: {"message": {"role":"assistant", "content":"..."}}
        if (item.TryGetProperty("message", out var nestedMsg) && nestedMsg.ValueKind == JsonValueKind.Object)
        {
            CollectMessage(nestedMsg, target);
            return;
        }

        string role = item.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String
            ? roleEl.GetString() ?? string.Empty
            : string.Empty;

        var parts = new List<string>();

        if (item.TryGetProperty("content", out var contentEl))
        {
            CollectContentElement(contentEl, parts);
        }

        if (item.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in partsEl.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object) continue;
                var partType = part.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String
                    ? pt.GetString()
                    : null;

                if (string.Equals(partType, "tool_call", StringComparison.OrdinalIgnoreCase))
                {
                    var toolName = part.TryGetProperty("name", out var tn) && tn.ValueKind == JsonValueKind.String
                        ? tn.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(toolName))
                        parts.Add($"[tool_call: {toolName}]");
                    continue;
                }

                if (part.TryGetProperty("content", out var pc))
                    CollectContentElement(pc, parts);
                else if (part.TryGetProperty("text", out var ptext))
                    CollectContentElement(ptext, parts);
            }
        }

        if (item.TryGetProperty("tool_calls", out var toolCallsEl) && toolCallsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in toolCallsEl.EnumerateArray())
            {
                if (tc.ValueKind != JsonValueKind.Object) continue;
                string? name = null;
                if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object &&
                    fn.TryGetProperty("name", out var fnName) && fnName.ValueKind == JsonValueKind.String)
                {
                    name = fnName.GetString();
                }
                else if (tc.TryGetProperty("name", out var tcName) && tcName.ValueKind == JsonValueKind.String)
                {
                    name = tcName.GetString();
                }

                if (!string.IsNullOrWhiteSpace(name))
                    parts.Add($"[tool_call: {name}]");
            }
        }

        var combined = string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
        if (!string.IsNullOrWhiteSpace(combined))
        {
            target.Add((role, combined));
        }
    }

    private static void CollectContentElement(JsonElement el, List<string> target)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s)) target.Add(s);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in el.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.String)
                {
                    var s = child.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) target.Add(s);
                }
                else if (child.ValueKind == JsonValueKind.Object)
                {
                    if (child.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    {
                        var s = t.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) target.Add(s);
                    }
                    else if (child.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    {
                        var s = c.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) target.Add(s);
                    }
                }
            }
        }
    }

    private static int FindLowestCacheHitTurnIndex(IReadOnlyList<ChatSpanRecord> chatSpans, int startIndex)
    {
        int bestIdx = -1;
        double lowestRate = double.MaxValue;
        long bestInputTokens = -1;

        for (int i = startIndex; i < chatSpans.Count; i++)
        {
            var span = chatSpans[i];
            if (span.InputTokens <= 0) continue;

            double rate = (double)span.CacheReadInputTokens / span.InputTokens;
            if (bestIdx < 0 || rate < lowestRate || (Math.Abs(rate - lowestRate) < 1e-9 && span.InputTokens > bestInputTokens))
            {
                bestIdx = i;
                lowestRate = rate;
                bestInputTokens = span.InputTokens;
            }
        }

        return bestIdx;
    }

    private static long ComputePercentile(List<long> values, double percentile)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        int idx = Math.Clamp((int)Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static double ComputeMedian(List<long> values)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        if (sorted.Count % 2 == 1)
            return sorted[mid];
        return Math.Round((sorted[mid - 1] + sorted[mid]) / 2.0, 1, MidpointRounding.AwayFromZero);
    }

    private static double ComputeRatePct(int numerator, int denominator)
    {
        if (denominator <= 0 || numerator <= 0) return 0.0;
        return Math.Round((double)numerator / denominator * 100.0, 2, MidpointRounding.AwayFromZero);
    }

    private static string ExtractDateKey(string utcTimestamp) =>
        utcTimestamp.Length >= 10 ? utcTimestamp[..10] : "unknown";

    private static string? TruncateCompact(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return TextSafety.Truncate(singleLine, maxChars, "...");
    }

    private sealed class ModelAccumulator(string model)
    {
        public string Model { get; } = model;
        public int ChatTurns { get; set; }
        public HashSet<string> SessionIds { get; } = new(StringComparer.Ordinal);
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadInputTokens { get; set; }
        public long CacheCreationInputTokens { get; set; }
        public List<long> DurationsMs { get; } = [];
    }

    private sealed class ClientAccumulator(string sourceClient)
    {
        public string SourceClient { get; } = sourceClient;
        public int SessionCount { get; set; }
        public int ChatTurns { get; set; }
        public int ToolCalls { get; set; }
        public int ToolErrors { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadInputTokens { get; set; }
    }

    private sealed class ToolAccumulator(string toolName, string category)
    {
        public string ToolName { get; } = toolName;
        public string Category { get; set; } = category;
        public int TotalCalls { get; set; }
        public int ErrorCount { get; set; }
        public long TotalDurationMs { get; set; }
        public HashSet<string> ErrorSessionIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ConsecutiveRetrySessionIds { get; } = new(StringComparer.Ordinal);
    }

    private sealed class RecurringErrorAccumulator(string toolName, string category, string errorSignature)
    {
        public string ToolName { get; } = toolName;
        public string Category { get; set; } = category;
        public string ErrorSignature { get; } = errorSignature;
        public int OccurrenceCount { get; set; }
        public long TotalDurationMs { get; set; }
        public HashSet<string> SessionIds { get; } = new(StringComparer.Ordinal);
        public List<string> SampleSessionIds { get; } = [];
        public HashSet<string> ConsecutiveRetrySessionIds { get; } = new(StringComparer.Ordinal);
        public string? SampleErrorType { get; set; }
        public string? SampleArgumentsExcerpt { get; set; }
        public string? SampleResultExcerpt { get; set; }
    }

    private sealed class AssetSignalAccumulator(string identifier, string signalKind)
    {
        public string Identifier { get; } = identifier;
        public string SignalKind { get; } = signalKind;
        public int InvocationCount { get; set; }
        public HashSet<string> SessionIds { get; } = new(StringComparer.Ordinal);
        public int ErrorCount { get; set; }
        public string? LastSeenUtc { get; set; }
    }

    private sealed class DailyAccumulator(string dateUtc)
    {
        public string DateUtc { get; } = dateUtc;
        public HashSet<string> SessionIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FlaggedSessionIds { get; } = new(StringComparer.Ordinal);
        public int ChatTurns { get; set; }
        public int ToolCalls { get; set; }
        public int ToolErrors { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadInputTokens { get; set; }
    }

    private sealed class RuleAccumulator(string ruleId, string category)
    {
        public string RuleId { get; } = ruleId;
        public string Category { get; } = category;
        public int SessionCount { get; set; }
        public long TotalInputTokensInSessions { get; set; }
        public int TotalToolErrorsInSessions { get; set; }
    }
}
