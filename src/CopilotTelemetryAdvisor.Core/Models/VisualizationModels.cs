namespace CopilotTelemetryAdvisor.Core.Models;

public sealed record TelemetryQueryFilter
{
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public string? Model { get; init; }
    public string? Client { get; init; }
    public string? Repository { get; init; }
    public IReadOnlyList<string>? AllowedRepositories { get; init; }
}

public sealed record DailyTokenMetrics
{
    public required string DateUtc { get; init; }
    public int ChatTurns { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public IReadOnlyDictionary<string, long> ModelInputTokens { get; init; } = new Dictionary<string, long>();
}

public sealed record ToolUsageSummary
{
    public required string ToolName { get; init; }
    public required string Category { get; init; } // "MCP" | "Skill" | "Built-in"
    public int TotalCalls { get; init; }
    public int ErrorCount { get; init; }
    public double ErrorRatePct { get; init; }
    public double AvgDurationMs { get; init; }
}

public sealed record ToolCategorySummary
{
    public required string Category { get; init; }
    public int DistinctTools { get; init; }
    public int TotalCalls { get; init; }
    public int ErrorCount { get; init; }
    public double ErrorRatePct { get; init; }
}

public sealed record AnomalyPatternSummary
{
    public required string RuleId { get; init; }
    public required string Category { get; init; }
    public int SessionCount { get; init; }
    public double SessionRatioPct { get; init; }
}

/// <summary>
/// Privacy-safe aggregate DTO exclusively for team-shareable single-file HTML reports (Part A).
/// By design, this type contains NO chat messages, NO tool arguments/results, NO session/trace IDs,
/// and NO user-identifying fields.
/// </summary>
public sealed record TeamHtmlReportModel
{
    public required string GeneratedAtUtc { get; init; }
    public required string FromUtc { get; init; }
    public required string ToUtc { get; init; }
    public required OverallMetrics Overall { get; init; }
    public int ChatErrorCount { get; init; }
    public double ChatErrorRatePct { get; init; }
    public double ToolErrorRatePct { get; init; }
    public required IReadOnlyList<DailyTokenMetrics> Daily { get; init; }
    public required IReadOnlyList<ModelMetrics> Models { get; init; }
    public required IReadOnlyList<ClientMetrics> Clients { get; init; }
    public required IReadOnlyList<ToolUsageSummary> Tools { get; init; }
    public required IReadOnlyList<ToolCategorySummary> ToolCategories { get; init; }
    public int AnalyzedSessions { get; init; }
    public int FlaggedSessions { get; init; }
    public double FlaggedSessionRatioPct { get; init; }
    public required IReadOnlyList<AnomalyPatternSummary> AnomalyPatterns { get; init; }
    public string? AdviceMarkdown { get; init; }
    public string? AdviceSourceName { get; init; }
    public TeamHtmlRuleAttributionSummary? RuleAttribution { get; init; }
}

public sealed record WebMetadataResponse
{
    public required DatabaseStats Stats { get; init; }
    public required IReadOnlyList<string> AvailableModels { get; init; }
    public required IReadOnlyList<string> AvailableClients { get; init; }
    public required IReadOnlyList<string> AvailableRepositories { get; init; }
    public bool HasRuleAttributionRepo { get; init; }
    public string? RuleAttributionRepoLabel { get; init; }
}

public sealed record OverviewResponse
{
    public required string FromUtc { get; init; }
    public required string ToUtc { get; init; }
    public required OverallMetrics Overall { get; init; }
    public int ChatErrorCount { get; init; }
    public double ChatErrorRatePct { get; init; }
    public double ToolErrorRatePct { get; init; }
    public required IReadOnlyList<DailyTokenMetrics> Daily { get; init; }
    public required IReadOnlyList<ModelMetrics> Models { get; init; }
    public required IReadOnlyList<ClientMetrics> Clients { get; init; }
    public required IReadOnlyList<ToolUsageSummary> Tools { get; init; }
    public required IReadOnlyList<ToolCategorySummary> ToolCategories { get; init; }
    public int AnalyzedSessions { get; init; }
    public int FlaggedSessions { get; init; }
    public double FlaggedSessionRatioPct { get; init; }
    public required IReadOnlyList<AnomalyPatternSummary> AnomalyPatterns { get; init; }
}

public sealed record AnomalySessionItem
{
    public required string SessionId { get; init; }
    public string? PrimaryTraceId { get; init; }
    public required IReadOnlyList<string> TraceIds { get; init; }
    public required string SourceClient { get; init; }
    public string? Repository { get; init; }
    public required string StartedAtUtc { get; init; }
    public required string EndedAtUtc { get; init; }
    public required string PrimaryModel { get; init; }
    public required string PrimaryModelTier { get; init; }
    public int InefficiencyScore { get; init; }
    public int ChatTurns { get; init; }
    public int ToolCallCount { get; init; }
    public int ToolErrorCount { get; init; }
    public long TotalInputTokens { get; init; }
    public long TotalOutputTokens { get; init; }
    public long TotalCacheReadInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public long TotalDurationMs { get; init; }
    public required IReadOnlyList<TriggeredRule> TriggeredRules { get; init; }
}

public sealed record AnomaliesResponse
{
    public required string FromUtc { get; init; }
    public required string ToUtc { get; init; }
    public int AnalyzedSessions { get; init; }
    public int FlaggedSessions { get; init; }
    public required IReadOnlyList<AnomalyPatternSummary> AnomalyPatterns { get; init; }
    public required IReadOnlyList<AnomalySessionItem> Sessions { get; init; }
}

public sealed record TraceSummaryItem
{
    public required string TraceId { get; init; }
    public required string SessionId { get; init; }
    public required string SourceClient { get; init; }
    public string? Repository { get; init; }
    public required string RootSpanName { get; init; }
    public string? PrimaryModel { get; init; }
    public required string StartedAtUtc { get; init; }
    public long DurationMs { get; init; }
    public int SpanCount { get; init; }
    public int ChatTurns { get; init; }
    public int ToolCallCount { get; init; }
    public int ErrorCount { get; init; }
    public long TotalInputTokens { get; init; }
    public long TotalOutputTokens { get; init; }
    public long TotalCacheReadInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
}

public sealed record ToolPayloadDetail
{
    public required string ToolName { get; init; }
    public required string Category { get; init; }
    public string? ToolCallId { get; init; }
    public bool IsError { get; init; }
    public string? ErrorType { get; init; }
    public long DurationMs { get; init; }
    public string? ArgumentsExcerpt { get; init; }
    public string? ResultExcerpt { get; init; }
}

public sealed record TraceSpanNode
{
    public long RowId { get; init; }
    public required string SpanId { get; init; }
    public string? ParentSpanId { get; init; }
    public int Depth { get; init; }
    public required string SpanName { get; init; }
    public string? OperationName { get; init; }
    public string? ProviderName { get; init; }
    public string? EffectiveModel { get; init; }
    public required string StartTimeUtc { get; init; }
    public long OffsetMs { get; init; }
    public long DurationMs { get; init; }
    public required string StatusCode { get; init; }
    public string? StatusMessage { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? CacheReadInputTokens { get; init; }
    public long? CacheCreationInputTokens { get; init; }
    public double? WeightedCacheHitRatePct { get; init; }
    public string? FinishReasons { get; init; }
    public ToolPayloadDetail? ToolPayload { get; init; }
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }
}

public sealed record ParsedChatMessage
{
    public required string Role { get; init; } // "system" | "user" | "assistant" | "tool" | "unknown"
    public required string Content { get; init; }
    public bool CollapseByDefault { get; init; }
}

public sealed record ConversationTurnItem
{
    public required string SpanId { get; init; }
    public int TurnIndex { get; init; }
    public required string StartTimeUtc { get; init; }
    public required string Model { get; init; }
    public long DurationMs { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public required string StatusCode { get; init; }
    public required IReadOnlyList<ParsedChatMessage> InputMessages { get; init; }
    public required IReadOnlyList<ParsedChatMessage> OutputMessages { get; init; }
}

public sealed record TraceDetailResponse
{
    public required string TraceId { get; init; }
    public required string SessionId { get; init; }
    public required string SourceClient { get; init; }
    public string? Repository { get; init; }
    public required string StartedAtUtc { get; init; }
    public required string EndedAtUtc { get; init; }
    public long TotalDurationMs { get; init; }
    public int ChatTurns { get; init; }
    public int ToolCallCount { get; init; }
    public int ErrorCount { get; init; }
    public long TotalInputTokens { get; init; }
    public long TotalOutputTokens { get; init; }
    public long TotalCacheReadInputTokens { get; init; }
    public double WeightedCacheHitRatePct { get; init; }
    public required IReadOnlyList<TraceSpanNode> Spans { get; init; }
    public required IReadOnlyList<ConversationTurnItem> Conversations { get; init; }
}

public sealed record SearchApiResponse
{
    public required string Query { get; init; }
    public required string SearchMode { get; init; }
    public int Count { get; init; }
    public required IReadOnlyList<SearchHit> Hits { get; init; }
}

public sealed record MarkdownReportSummary
{
    public required string FileName { get; init; }
    public required string Kind { get; init; } // "advice" | "summary" | "markdown"
    public required string LastModifiedUtc { get; init; }
    public long SizeBytes { get; init; }
}

public sealed record MarkdownReportDetail
{
    public required string FileName { get; init; }
    public required string Kind { get; init; }
    public required string LastModifiedUtc { get; init; }
    public long SizeBytes { get; init; }
    public required string RenderedHtml { get; init; }
    public required string RawMarkdown { get; init; }
}
