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
