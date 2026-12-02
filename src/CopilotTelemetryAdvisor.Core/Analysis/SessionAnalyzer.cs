using System.Globalization;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Storage;

namespace CopilotTelemetryAdvisor.Core.Analysis;

public sealed class SessionAnalyzer
{
    private readonly TelemetryRepository _repository;
    private readonly AnalysisOptions _options;

    public SessionAnalyzer(TelemetryRepository repository, AnalysisOptions? options = null)
    {
        _repository = repository;
        _options = options ?? new AnalysisOptions();
    }

    public async Task<AnalysisReport> AnalyzePeriodAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        await _repository.InitializeAsync(cancellationToken);
        var sessions = await _repository.GetSessionsForAnalysisAsync(fromUtc, toUtc, cancellationToken);
        return AnalyzeSessions(sessions, fromUtc, toUtc);
    }

    /// <summary>
    /// Pure deterministic analysis over pre-loaded session data (sourced strictly from v_chat_spans + tool_calls).
    /// </summary>
    public AnalysisReport AnalyzeSessions(
        IReadOnlyList<SessionAnalysisData> sessions,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        int totalChatTurns = 0;
        int totalToolCalls = 0;
        int totalToolErrors = 0;
        long totalInput = 0;
        long totalOutput = 0;
        long totalCacheRead = 0;
        long totalCacheCreate = 0;

        var modelBuckets = new Dictionary<string, ModelAccumulator>(StringComparer.OrdinalIgnoreCase);
        var toolBuckets = new Dictionary<string, ToolAccumulator>(StringComparer.OrdinalIgnoreCase);
        var evaluatedSessions = new List<InefficientSessionReport>();

        foreach (var session in sessions)
        {
            // Aggregate chat-span metrics only (invoke_agent spans are excluded by v_chat_spans)
            foreach (var chat in session.ChatSpans)
            {
                totalChatTurns++;
                totalInput += chat.InputTokens;
                totalOutput += chat.OutputTokens;
                totalCacheRead += chat.CacheReadInputTokens;
                totalCacheCreate += chat.CacheCreationInputTokens;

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
            }

            foreach (var tc in session.ToolCalls)
            {
                totalToolCalls++;
                if (tc.IsError) totalToolErrors++;

                if (!toolBuckets.TryGetValue(tc.ToolName, out var tAcc))
                {
                    tAcc = new ToolAccumulator(tc.ToolName);
                    toolBuckets[tc.ToolName] = tAcc;
                }
                tAcc.TotalCalls++;
                if (tc.IsError) tAcc.ErrorCount++;
            }

            var scored = EvaluateSession(session);
            if (scored.InefficiencyScore > 0)
            {
                evaluatedSessions.Add(scored);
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
            WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(totalCacheRead, totalInput)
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
                AvgOutputTokensPerTurn = m.ChatTurns > 0 ? Math.Round((double)m.OutputTokens / m.ChatTurns, 1) : 0.0
            })
            .ToList();

        var topFailedTools = toolBuckets.Values
            .Where(t => t.ErrorCount > 0)
            .OrderByDescending(t => t.ErrorCount)
            .ThenByDescending(t => t.TotalCalls)
            .ThenBy(t => t.ToolName, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .Select(t => new ToolFailureSummary
            {
                ToolName = t.ToolName,
                TotalCalls = t.TotalCalls,
                ErrorCount = t.ErrorCount,
                ErrorRatePct = t.TotalCalls > 0
                    ? Math.Round((double)t.ErrorCount / t.TotalCalls * 100.0, 2, MidpointRounding.AwayFromZero)
                    : 0.0
            })
            .ToList();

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
            TopFailedTools = topFailedTools,
            Selection = new SelectionSummary
            {
                AnalyzedSessions = sessions.Count,
                FlaggedSessions = orderedFlagged.Count,
                SelectedSessions = selected.Count,
                ConfiguredTopPercent = _options.TopPercent
            },
            InefficientSessions = selected
        };
    }

    private InefficientSessionReport EvaluateSession(SessionAnalysisData session)
    {
        var thresholds = _options.Thresholds;
        var chatTurns = session.ChatSpans.Count;
        long sessInput = 0;
        long sessOutput = 0;
        long sessCacheRead = 0;
        long maxSingleTurnInput = 0;

        var modelCounts = new Dictionary<string, (int Count, long Input)>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in session.ChatSpans)
        {
            sessInput += c.InputTokens;
            sessOutput += c.OutputTokens;
            sessCacheRead += c.CacheReadInputTokens;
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
            MaxSingleTurnInputTokens = maxSingleTurnInput,
            WeightedCacheHitRatePct = weightedCachePct,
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
                    InputExcerpt = TruncateCompact(c.InputMessages, _options.TurnExcerptMaxChars),
                    OutputExcerpt = TruncateCompact(c.OutputMessages, _options.TurnExcerptMaxChars)
                };
            })
            .ToList();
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
    }

    private sealed class ToolAccumulator(string toolName)
    {
        public string ToolName { get; } = toolName;
        public int TotalCalls { get; set; }
        public int ErrorCount { get; set; }
    }
}
