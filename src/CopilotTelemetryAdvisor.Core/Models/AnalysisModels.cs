namespace CopilotTelemetryAdvisor.Core.Models;

public sealed record IngestSummary
{
    public int FilesScanned { get; init; }
    public int FilesWithNewData { get; init; }
    public int LinesProcessed { get; init; }
    public int SpansParsed { get; init; }
    public int SpansInserted { get; init; }
    public int SpansSkippedDuplicate { get; init; }
    public int MalformedLines { get; init; }
    public int SessionsUpdated { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record PurgeResult
{
    public required string CutoffUtc { get; init; }
    public bool DryRun { get; init; }
    public int SessionsAffected { get; init; }
    public int SpansAffected { get; init; }
    public int ToolCallsAffected { get; init; }
    public bool VacuumExecuted { get; init; }
}

public sealed record SearchHit
{
    public long SpanRowId { get; init; }
    public required string SessionId { get; init; }
    public required string TraceId { get; init; }
    public required string SpanId { get; init; }
    public string? OperationName { get; init; }
    public string? Model { get; init; }
    public required string StartTimeUtc { get; init; }
    public required string MatchedExcerpt { get; init; }
    public required string SearchMode { get; init; }
}

public sealed record SearchFilter
{
    public string? SessionId { get; init; }
    public string? OperationName { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
}

public sealed record DatabaseStats
{
    public required string DbPath { get; init; }
    public long DbSizeBytes { get; init; }
    public long WalSizeBytes { get; init; }
    public required string JournalMode { get; init; }
    public int TrackedIngestFiles { get; init; }
    public int TotalSessions { get; init; }
    public int TotalSpans { get; init; }
    public int TotalChatSpans { get; init; }
    public int TotalToolCalls { get; init; }
    public int TotalToolErrors { get; init; }
    public string? EarliestSpanUtc { get; init; }
    public string? LatestSpanUtc { get; init; }
    public long TotalChatInputTokens { get; init; }
    public long TotalChatOutputTokens { get; init; }
    public long TotalChatCacheReadTokens { get; init; }
    public long TotalChatCacheCreationTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public IReadOnlyList<ClientCountStat> Clients { get; init; } = [];
    public IReadOnlyList<ModelCountStat> TopModels { get; init; } = [];
}

public sealed record ClientCountStat(string SourceClient, int SessionCount);

public sealed record ModelCountStat(
    string Model,
    int ChatTurns,
    long InputTokens,
    long CacheReadInputTokens,
    double WeightedCacheHitRatePct);

public sealed record AnalysisReport
{
    public required string GeneratedAtUtc { get; init; }
    public required string FromUtc { get; init; }
    public required string ToUtc { get; init; }
    public required OverallMetrics Overall { get; init; }
    public required IReadOnlyList<ModelMetrics> Models { get; init; }
    public IReadOnlyList<ClientMetrics> Clients { get; init; } = [];
    public required IReadOnlyList<ToolFailureSummary> TopFailedTools { get; init; }
    public required SelectionSummary Selection { get; init; }
    public required IReadOnlyList<InefficientSessionReport> InefficientSessions { get; init; }
    public CrossSessionSummary? CrossSession { get; init; }
    public BaselineComparison? BaselineComparison { get; init; }
    public RuleAttributionReport? RuleAttribution { get; init; }
}

public sealed record OverallMetrics
{
    public int TotalSessions { get; init; }
    public int TotalChatTurns { get; init; }
    public int TotalToolCalls { get; init; }
    public int TotalToolErrors { get; init; }
    public long TotalInputTokens { get; init; }
    public long TotalOutputTokens { get; init; }
    public long TotalCacheReadInputTokens { get; init; }
    public long TotalCacheCreationInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public long TotalChatDurationMs { get; init; }
    public double AvgChatLatencyMs { get; init; }
    public long TotalToolDurationMs { get; init; }
}

public sealed record ClientMetrics
{
    public required string SourceClient { get; init; }
    public int SessionCount { get; init; }
    public int ChatTurns { get; init; }
    public int ToolCalls { get; init; }
    public int ToolErrors { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
}

public sealed record ModelMetrics
{
    public required string Model { get; init; }
    public required string Tier { get; init; }
    public int ChatTurns { get; init; }
    public int SessionCount { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadInputTokens { get; init; }
    public long CacheCreationInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public double AvgInputTokensPerTurn { get; init; }
    public double AvgOutputTokensPerTurn { get; init; }
    public double AvgLatencyMs { get; init; }
    public long P95LatencyMs { get; init; }
}

public sealed record ToolFailureSummary
{
    public required string ToolName { get; init; }
    public int TotalCalls { get; init; }
    public int ErrorCount { get; init; }
    public double ErrorRatePct { get; init; }
    public string Category { get; init; } = "Built-in";
    public int AffectedSessionCount { get; init; }
    public int ConsecutiveRetrySessionCount { get; init; }
    public double AvgDurationMs { get; init; }
}

public sealed record SelectionSummary
{
    public int AnalyzedSessions { get; init; }
    public int FlaggedSessions { get; init; }
    public int SelectedSessions { get; init; }
    public double ConfiguredTopPercent { get; init; }
}

public sealed record InefficientSessionReport
{
    public required string SessionId { get; init; }
    public required string SourceClient { get; init; }
    public required string StartedAtUtc { get; init; }
    public required string EndedAtUtc { get; init; }
    public required string PrimaryModel { get; init; }
    public required string PrimaryModelTier { get; init; }
    public int InefficiencyScore { get; init; }
    public int ChatTurns { get; init; }
    public int ToolCallCount { get; init; }
    public int ToolErrorCount { get; init; }
    public int MaxConsecutiveSameToolCalls { get; init; }
    public string? MostRepeatedToolName { get; init; }
    public int MaxConsecutiveToolErrors { get; init; }
    public long TotalInputTokens { get; init; }
    public long TotalOutputTokens { get; init; }
    public long TotalCacheReadInputTokens { get; init; }
    public long TotalCacheCreationInputTokens { get; init; }
    public long MaxSingleTurnInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public long TotalDurationMs { get; init; }
    public required IReadOnlyList<TriggeredRule> TriggeredRules { get; init; }
    public required IReadOnlyList<FailedToolCallDetail> FailedTools { get; init; }
    public required IReadOnlyList<SessionTurnExcerpt> TurnExcerpts { get; init; }
}

public sealed record TriggeredRule
{
    public required string RuleId { get; init; }
    public required string Category { get; init; }
    public int Score { get; init; }
    public required string Reason { get; init; }
}

public sealed record FailedToolCallDetail
{
    public required string ToolName { get; init; }
    public required string StartTimeUtc { get; init; }
    public string? ErrorType { get; init; }
    public string? ArgumentsExcerpt { get; init; }
    public string? ResultExcerpt { get; init; }
}

public sealed record SessionTurnExcerpt
{
    public int TurnIndex { get; init; }
    public required string StartTimeUtc { get; init; }
    public required string Model { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadInputTokens { get; init; }
    public string? InputExcerpt { get; init; }
    public string? OutputExcerpt { get; init; }
}

public sealed record CrossSessionSummary
{
    public int HealthySessions { get; init; }
    public int FlaggedSessions { get; init; }
    public double FlaggedSessionRatioPct { get; init; }
    public double HealthyAvgTurns { get; init; }
    public double FlaggedAvgTurns { get; init; }
    public double HealthyWeightedCacheHitRatePct { get; init; }
    public double FlaggedWeightedCacheHitRatePct { get; init; }
    public double MedianTurnsPerSession { get; init; }
    public int P90TurnsPerSession { get; init; }
    public long MedianInputTokensPerSession { get; init; }
    public long P90InputTokensPerSession { get; init; }
    public int OverprovisionedHighTierSessions { get; init; }
    public long OverprovisionedHighTierInputTokens { get; init; }
    public int LowCacheSessions { get; init; }
    public long LowCacheInputTokens { get; init; }
    public IReadOnlyList<RuleDistributionSummary> AnomalyPatterns { get; init; } = [];
    public IReadOnlyList<ToolCategorySummary> ToolCategories { get; init; } = [];
    public IReadOnlyList<ToolUsageSummary> TopUsedTools { get; init; } = [];
    public IReadOnlyList<RecurringToolErrorCluster> RecurringToolErrors { get; init; } = [];
    public IReadOnlyList<ObservedAssetSignal> ObservedAssetSignals { get; init; } = [];
    public IReadOnlyList<DailyAnalysisPoint> DailyTrend { get; init; } = [];
}

public sealed record RuleDistributionSummary
{
    public required string RuleId { get; init; }
    public required string Category { get; init; }
    public int SessionCount { get; init; }
    public double SessionRatioPct { get; init; }
    public long TotalInputTokensInSessions { get; init; }
    public int TotalToolErrorsInSessions { get; init; }
}

public sealed record RecurringToolErrorCluster
{
    public required string ToolName { get; init; }
    public required string Category { get; init; }
    public required string ErrorSignature { get; init; }
    public int OccurrenceCount { get; init; }
    public int AffectedSessionCount { get; init; }
    public double AffectedSessionRatioPct { get; init; }
    public int ConsecutiveRetrySessionCount { get; init; }
    public long TotalDurationMs { get; init; }
    public IReadOnlyList<string> SampleSessionIds { get; init; } = [];
    public string? SampleErrorType { get; init; }
    public string? SampleArgumentsExcerpt { get; init; }
    public string? SampleResultExcerpt { get; init; }
}

public sealed record ObservedAssetSignal
{
    public required string Identifier { get; init; }
    public required string SignalKind { get; init; } // "skill_tool" | "file_read" | "slash_command" | "agent_mention" | "path_mention"
    public int InvocationCount { get; init; }
    public int SessionCount { get; init; }
    public int ErrorCount { get; init; }
    public string? LastSeenUtc { get; init; }
}

public sealed record DailyAnalysisPoint
{
    public required string DateUtc { get; init; }
    public int SessionCount { get; init; }
    public int FlaggedSessionCount { get; init; }
    public int ChatTurns { get; init; }
    public int ToolCalls { get; init; }
    public int ToolErrors { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
}

public sealed record BaselineComparison
{
    public required string BaselineFromUtc { get; init; }
    public required string BaselineToUtc { get; init; }
    public required string BaselineSource { get; init; }
    public required OverallDeltaMetrics Overall { get; init; }
    public IReadOnlyList<AnomalyPatternDelta> AnomalyPatterns { get; init; } = [];
    public IReadOnlyList<ModelDeltaMetrics> Models { get; init; } = [];
    public IReadOnlyList<ToolFailureDelta> ToolFailures { get; init; } = [];
    public IReadOnlyList<RecurringErrorDelta> RecurringToolErrors { get; init; } = [];
    public IReadOnlyList<AssetSignalDelta> AssetSignals { get; init; } = [];
}

public sealed record OverallDeltaMetrics
{
    public int BaselineSessions { get; init; }
    public int CurrentSessions { get; init; }
    public int SessionsDelta { get; init; }
    public double? SessionsDeltaPct { get; init; }
    public int BaselineChatTurns { get; init; }
    public int CurrentChatTurns { get; init; }
    public int ChatTurnsDelta { get; init; }
    public double BaselineAvgTurnsPerSession { get; init; }
    public double CurrentAvgTurnsPerSession { get; init; }
    public double AvgTurnsPerSessionDelta { get; init; }
    public long BaselineInputTokens { get; init; }
    public long CurrentInputTokens { get; init; }
    public long InputTokensDelta { get; init; }
    public double? InputTokensDeltaPct { get; init; }
    public double BaselineAvgInputTokensPerSession { get; init; }
    public double CurrentAvgInputTokensPerSession { get; init; }
    public double? AvgInputTokensPerSessionDeltaPct { get; init; }
    public double BaselineWeightedCacheHitRatePct { get; init; }
    public double CurrentWeightedCacheHitRatePct { get; init; }
    public double WeightedCacheHitRateDeltaPt { get; init; }
    public int BaselineToolCalls { get; init; }
    public int CurrentToolCalls { get; init; }
    public int BaselineToolErrors { get; init; }
    public int CurrentToolErrors { get; init; }
    public double BaselineToolErrorRatePct { get; init; }
    public double CurrentToolErrorRatePct { get; init; }
    public double ToolErrorRateDeltaPt { get; init; }
    public double BaselineAvgChatLatencyMs { get; init; }
    public double CurrentAvgChatLatencyMs { get; init; }
    public double AvgChatLatencyDeltaMs { get; init; }
    public double BaselineFlaggedSessionRatioPct { get; init; }
    public double CurrentFlaggedSessionRatioPct { get; init; }
    public double FlaggedSessionRatioDeltaPt { get; init; }
}

public sealed record AnomalyPatternDelta
{
    public required string RuleId { get; init; }
    public required string Category { get; init; }
    public int BaselineSessionCount { get; init; }
    public int CurrentSessionCount { get; init; }
    public double BaselineRatioPct { get; init; }
    public double CurrentRatioPct { get; init; }
    public double RatioDeltaPt { get; init; }
    public required string Status { get; init; } // "improved" | "regressed" | "unchanged" | "new" | "resolved"
}

public sealed record ModelDeltaMetrics
{
    public required string Model { get; init; }
    public required string Tier { get; init; }
    public int BaselineChatTurns { get; init; }
    public int CurrentChatTurns { get; init; }
    public long BaselineInputTokens { get; init; }
    public long CurrentInputTokens { get; init; }
    public double? InputTokensDeltaPct { get; init; }
    public double BaselineWeightedCacheHitRatePct { get; init; }
    public double CurrentWeightedCacheHitRatePct { get; init; }
    public double WeightedCacheHitRateDeltaPt { get; init; }
}

public sealed record ToolFailureDelta
{
    public required string ToolName { get; init; }
    public required string Category { get; init; }
    public int BaselineErrors { get; init; }
    public int CurrentErrors { get; init; }
    public double BaselineErrorRatePct { get; init; }
    public double CurrentErrorRatePct { get; init; }
    public double ErrorRateDeltaPt { get; init; }
    public required string Status { get; init; } // "worsened" | "persistent" | "improved" | "new" | "resolved"
}

public sealed record RecurringErrorDelta
{
    public required string ToolName { get; init; }
    public required string Category { get; init; }
    public required string ErrorSignature { get; init; }
    public int BaselineOccurrences { get; init; }
    public int CurrentOccurrences { get; init; }
    public int BaselineAffectedSessions { get; init; }
    public int CurrentAffectedSessions { get; init; }
    public required string Status { get; init; } // "worsened" | "persistent" | "improved" | "new" | "resolved"
}

public sealed record AssetSignalDelta
{
    public required string Identifier { get; init; }
    public required string SignalKind { get; init; }
    public int BaselineInvocations { get; init; }
    public int CurrentInvocations { get; init; }
    public int BaselineSessions { get; init; }
    public int CurrentSessions { get; init; }
    public required string Status { get; init; } // "increased" | "decreased" | "unchanged" | "new" | "dropped"
}
