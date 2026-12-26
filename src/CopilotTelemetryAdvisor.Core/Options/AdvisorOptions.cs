namespace CopilotTelemetryAdvisor.Core.Options;

public sealed class AdvisorOptions
{
    public StorageOptions Storage { get; set; } = new();
    public IngestOptions Ingest { get; set; } = new();
    public AnalysisOptions Analysis { get; set; } = new();
    public AdviceOptions Advice { get; set; } = new();
}

public sealed class StorageOptions
{
    public string RawDir { get; set; } = "./data/raw";
    public string DbPath { get; set; } = "./data/telemetry.db";
    public string OutputDir { get; set; } = "./output";
    public int RetentionDays { get; set; } = 90;
}

public sealed class IngestOptions
{
    public int MaxToolExcerptLength { get; set; } = 2000;
    public int MaxMessageLength { get; set; } = 32000;
    public int BatchCommitSize { get; set; } = 500;
    public bool EnableDefenseInDepthRedaction { get; set; } = true;
}

public sealed class AnalysisOptions
{
    public double TopPercent { get; set; } = 10.0;
    public int MinSelectedSessions { get; set; } = 1;
    public int MaxSelectedSessions { get; set; } = 20;
    public int MaxTurnExcerptsPerSession { get; set; } = 6;
    public int TurnExcerptMaxChars { get; set; } = 600;

    /// <summary>
    /// Optional allowlist of Git repositories / workspaces to include in analysis, reports, and Web UI.
    /// Empty list includes all repositories. Supports full URLs, SSH URLs, "host/owner/repo",
    /// "owner/repo", repository names, and wildcard patterns (e.g. "github.com/my-org/*").
    /// </summary>
    public List<string> AllowedRepositories { get; set; } = [];

    public AnalysisThresholds Thresholds { get; set; } = new();

    /// <summary>
    /// Substring / prefix rules mapping model names (case-insensitive) to tiers: "high", "standard", "light".
    /// More specific patterns should appear earlier or use longer substrings; matching prefers longest match.
    /// </summary>
    public Dictionary<string, string> ModelTiers { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-opus"] = "high",
        ["opus"] = "high",
        ["o1-pro"] = "high",
        ["o3-pro"] = "high",
        ["o3"] = "high",
        ["o1"] = "high",
        ["gpt-5-pro"] = "high",
        ["gemini-2.5-pro"] = "high",
        ["gemini-3-pro"] = "high",
        ["claude-sonnet"] = "standard",
        ["sonnet"] = "standard",
        ["gpt-5"] = "standard",
        ["gpt-4.1"] = "standard",
        ["gpt-4o"] = "standard",
        ["o4-mini"] = "light",
        ["o3-mini"] = "light",
        ["o1-mini"] = "light",
        ["gpt-4.1-mini"] = "light",
        ["gpt-4.1-nano"] = "light",
        ["gpt-4o-mini"] = "light",
        ["gpt-5-mini"] = "light",
        ["gpt-5-nano"] = "light",
        ["claude-haiku"] = "light",
        ["gemini-2.5-flash"] = "light",
        ["gemini-3-flash"] = "light",
        ["-flash"] = "light",
        ["-haiku"] = "light",
        ["-mini"] = "light",
        ["-nano"] = "light",
        ["flash"] = "light",
        ["haiku"] = "light",
        ["mini"] = "light",
        ["nano"] = "light"
    };
}

public sealed class AnalysisThresholds
{
    // Rule 1: High turn count (wandering / rework session)
    public int MaxChatTurns { get; set; } = 8;

    // Rule 2: Tool failure chain / repeated retries
    public int MinToolErrors { get; set; } = 2;
    public int MinConsecutiveSameToolRetries { get; set; } = 3;
    public int MinConsecutiveToolErrors { get; set; } = 2;

    // Rule 3: Context bloat / low cache hit rate
    public long HighSessionInputTokens { get; set; } = 150_000;
    public long HighSingleTurnInputTokens { get; set; } = 50_000;
    public long MinInputTokensForCacheCheck { get; set; } = 10_000;
    public double MinCacheHitRatePct { get; set; } = 40.0;

    // Rule 4: Overprovisioned model for lightweight task
    public int LightweightMaxChatTurns { get; set; } = 2;
    public int LightweightMaxToolCalls { get; set; } = 1;
    public long LightweightMaxOutputTokens { get; set; } = 600;
}

public sealed class AdviceOptions
{
    /// <summary>
    /// Supported values: "OpenAICompatible", "AzureOpenAI", "CopilotCli".
    /// </summary>
    public string Provider { get; set; } = "OpenAICompatible";

    public OpenAICompatibleOptions OpenAICompatible { get; set; } = new();
    public AzureOpenAIOptions AzureOpenAI { get; set; } = new();
    public CopilotCliProviderOptions CopilotCli { get; set; } = new();

    /// <summary>
    /// Advice generation pipeline mode: "SingleStage" (1 LLM call, default) or
    /// "TwoStage" (2 LLM calls: Stage 1 asset audit/consolidation -> Stage 2 telemetry issue remediation).
    /// </summary>
    public string Mode { get; set; } = "SingleStage";

    public float? Temperature { get; set; } = 0.2f;
    public int MaxOutputTokens { get; set; } = 4096;
    public int MaxPromptChars { get; set; } = 32_000;
    public int MaxInstructionCharsPerFile { get; set; } = 6_000;
    public int MaxInstructionsTotalChars { get; set; } = 14_000;
    public int MaxStage1SummaryChars { get; set; } = 8_000;
    public int MaxSessionsInPrompt { get; set; } = 10;
    public bool RedactPromptSecrets { get; set; } = true;
    public int MaxRetries { get; set; } = 3;
    public int RetryBaseDelayMs { get; set; } = 1_500;
    public int RequestTimeoutSeconds { get; set; } = 180;
    public AssetAuditOptions AssetAudit { get; set; } = new();

    /// <summary>
    /// Optional extra relative file or directory paths to scan for instruction/skill Markdown files.
    /// </summary>
    public List<string> AdditionalAssetPaths { get; set; } = [];

    /// <summary>
    /// Directory names excluded when searching recursively for SKILL.md files.
    /// </summary>
    public List<string> ExcludedDirectories { get; set; } =
    [
        ".git", "node_modules", "bin", "obj", "data", "tools", "output",
        ".vs", ".vscode", "packages", "dist", "build", "target", ".venv", "venv"
    ];
}

public sealed class AssetAuditOptions
{
    public int AlwaysLoadedFileWarningChars { get; set; } = 4_000;
    public int AlwaysLoadedFileWarningLines { get; set; } = 120;
    public int AlwaysLoadedTotalWarningChars { get; set; } = 8_000;
    public int SkillFileWarningChars { get; set; } = 6_000;
    public int SkillFileWarningLines { get; set; } = 180;
    public int MinDuplicateLineLength { get; set; } = 24;
    public double OverlapSimilarityThreshold { get; set; } = 0.25;
    public int MaxRulesPerFile { get; set; } = 80;
    public int MaxTotalRules { get; set; } = 250;
    public int MaxRulesInPrompt { get; set; } = 45;
    public int MaxBehaviorDigests { get; set; } = 8;
}

public sealed class OpenAICompatibleOptions
{
    public string Endpoint { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gpt-4.1-mini";
}

public sealed class AzureOpenAIOptions
{
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string Deployment { get; set; } = string.Empty;
}

public sealed class CopilotCliProviderOptions
{
    public string Executable { get; set; } = "copilot";
    public string Arguments { get; set; } = "-p";
    public int TimeoutSeconds { get; set; } = 180;
}
