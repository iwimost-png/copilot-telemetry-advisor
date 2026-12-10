namespace CopilotTelemetryAdvisor.Core.Models;

/// <summary>
/// A concrete machine-checkable anchor extracted from an instruction or Skill rule line
/// (such as a CLI command, required flag, tool name, file path, or API/code token).
/// </summary>
public sealed record RuleAnchor
{
    /// <summary>
    /// "command" | "tool" | "path" | "code_token"
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>
    /// Normalized match value (e.g., "dotnet test", "appsettings.json", "Mode=ReadOnly").
    /// </summary>
    public required string Value { get; init; }

    /// <summary>
    /// Optional required flags/arguments associated with a command anchor (e.g., "--no-build").
    /// </summary>
    public IReadOnlyList<string> RequiredFlags { get; init; } = [];
}

/// <summary>
/// Concrete telemetry evidence linking a rule line to an observed tool call or assistant response.
/// Excluded from privacy-safe team HTML reports.
/// </summary>
public sealed record RuleEvidenceItem
{
    public required string SessionId { get; init; }
    public string? TraceId { get; init; }
    public required string StartTimeUtc { get; init; }

    /// <summary>
    /// "followed" | "violated"
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>
    /// "tool_call" | "tool_error" | "assistant_message"
    /// </summary>
    public required string Source { get; init; }

    public required string MatchedAnchor { get; init; }
    public required string Excerpt { get; init; }
}

/// <summary>
/// Deterministic line-level attribution result for a single rule line in a Copilot instruction/Skill file.
/// </summary>
public sealed record RuleLineAttribution
{
    public required string RuleId { get; init; }
    public required string RelativePath { get; init; }
    public required string AssetKind { get; init; }
    public int LineNumber { get; init; }
    public string? SectionHeading { get; init; }
    public required string RawLine { get; init; }

    /// <summary>
    /// "mandatory" | "prohibited" | "guidance"
    /// </summary>
    public required string Polarity { get; init; }

    public IReadOnlyList<RuleAnchor> Anchors { get; init; } = [];
    public bool IsSemanticOnly { get; init; }

    /// <summary>
    /// "followed" | "violated" | "mixed" | "unobserved" | "semantic_only"
    /// </summary>
    public required string Status { get; init; }

    public int FollowedHits { get; init; }
    public int ViolatedHits { get; init; }
    public int MatchedSessionCount { get; init; }
    public double EvidenceConfidence { get; init; }
    public string? DiagnosticNote { get; init; }
    public IReadOnlyList<RuleEvidenceItem> EvidenceSamples { get; init; } = [];
}

public sealed record AssetRuleAttributionSummary
{
    public required string RelativePath { get; init; }
    public required string AssetKind { get; init; }
    public required string DeliveryMode { get; init; }
    public int TotalRules { get; init; }
    public int FollowedCount { get; init; }
    public int ViolatedCount { get; init; }
    public int MixedCount { get; init; }
    public int UnobservedCount { get; init; }
    public int SemanticOnlyCount { get; init; }
}

/// <summary>
/// Compact behavioral digest of a representative session (healthy or flagged)
/// supplied to Phase 3 LLM semantic attribution so abstract/judgment rules can be evaluated.
/// </summary>
public sealed record SessionBehaviorDigest
{
    public required string SessionId { get; init; }
    public string? TraceId { get; init; }
    public required string PrimaryModel { get; init; }
    public int ChatTurns { get; init; }
    public int ToolCalls { get; init; }
    public int ToolErrors { get; init; }
    public IReadOnlyList<string> ToolSequence { get; init; } = [];
    public string? UserGoalExcerpt { get; init; }
    public string? AssistantBehaviorExcerpt { get; init; }
}

public sealed record RuleAttributionReport
{
    public string? RepositoryLabel { get; init; }

    /// <summary>
    /// "full_sessions" | "report_fallback"
    /// </summary>
    public string CoverageMode { get; init; } = "full_sessions";

    public int AnalyzedSessions { get; init; }
    public int ScannedAssetFiles { get; init; }
    public int TotalRules { get; init; }
    public int FollowedRules { get; init; }
    public int ViolatedRules { get; init; }
    public int MixedRules { get; init; }
    public int UnobservedRules { get; init; }
    public int SemanticOnlyRules { get; init; }
    public IReadOnlyList<AssetRuleAttributionSummary> Assets { get; init; } = [];
    public IReadOnlyList<RuleLineAttribution> Rules { get; init; } = [];
    public IReadOnlyList<SessionBehaviorDigest> SessionDigests { get; init; } = [];
}

/// <summary>
/// Privacy-safe aggregate rule attribution summary for team-shareable offline HTML reports.
/// Strictly omits session IDs, trace IDs, and chat/tool payload excerpts.
/// </summary>
public sealed record TeamHtmlRuleAttributionSummary
{
    public int AnalyzedSessions { get; init; }
    public int ScannedAssetFiles { get; init; }
    public int TotalRules { get; init; }
    public int FollowedRules { get; init; }
    public int ViolatedRules { get; init; }
    public int MixedRules { get; init; }
    public int UnobservedRules { get; init; }
    public int SemanticOnlyRules { get; init; }
    public IReadOnlyList<AssetRuleAttributionSummary> Assets { get; init; } = [];
    public IReadOnlyList<TeamHtmlRuleAttributionItem> HighlightedRules { get; init; } = [];
}

public sealed record TeamHtmlRuleAttributionItem
{
    public required string RelativePath { get; init; }
    public int LineNumber { get; init; }
    public string? SectionHeading { get; init; }
    public required string RulePreview { get; init; }
    public required string Polarity { get; init; }
    public required string Status { get; init; }
    public int FollowedHits { get; init; }
    public int ViolatedHits { get; init; }
    public int MatchedSessionCount { get; init; }
}

/// <summary>
/// Response payload for GET /api/rule-attribution in the local Read-Only Web UI.
/// </summary>
public sealed record RuleAttributionApiResponse
{
    /// <summary>
    /// "live-repo" | "cached-analysis-json" | "unavailable"
    /// </summary>
    public required string Source { get; init; }

    public string? SourceDetail { get; init; }
    public string? FromUtc { get; init; }
    public string? ToUtc { get; init; }
    public string? LatestAdviceFileName { get; init; }
    public int AnalyzedSessions { get; init; }
    public int ScannedAssetFiles { get; init; }
    public int TotalRules { get; init; }
    public int FollowedRules { get; init; }
    public int ViolatedRules { get; init; }
    public int MixedRules { get; init; }
    public int UnobservedRules { get; init; }
    public int SemanticOnlyRules { get; init; }
    public IReadOnlyList<AssetRuleAttributionSummary> Assets { get; init; } = [];
    public IReadOnlyList<RuleLineAttribution> Rules { get; init; } = [];
}
