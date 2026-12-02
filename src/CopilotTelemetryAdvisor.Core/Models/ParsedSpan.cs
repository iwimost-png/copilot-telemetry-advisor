namespace CopilotTelemetryAdvisor.Core.Models;

public sealed record ParsedSpan
{
    public required string TraceId { get; init; }
    public required string SpanId { get; init; }
    public string? ParentSpanId { get; init; }
    public required string SessionId { get; init; }
    public required string SourceClient { get; init; }
    public required string SpanName { get; init; }
    public string? OperationName { get; init; }
    public string? ProviderName { get; init; }
    public string? RequestModel { get; init; }
    public string? ResponseModel { get; init; }
    public long StartTimeUnixNano { get; init; }
    public long EndTimeUnixNano { get; init; }
    public required string StartTimeUtc { get; init; }
    public required string EndTimeUtc { get; init; }
    public long DurationMs { get; init; }
    public required string StatusCode { get; init; }
    public string? StatusMessage { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? CacheReadInputTokens { get; init; }
    public long? CacheCreationInputTokens { get; init; }
    public string? FinishReasons { get; init; }
    public string? InputMessages { get; init; }
    public string? OutputMessages { get; init; }
    public string? AttributesJson { get; init; }
    public ParsedToolCall? ToolCall { get; init; }
}

public sealed record ParsedToolCall
{
    public required string ToolName { get; init; }
    public string? ToolCallId { get; init; }
    public bool IsError { get; init; }
    public string? ErrorType { get; init; }
    public string? ArgumentsExcerpt { get; init; }
    public string? ResultExcerpt { get; init; }
}
