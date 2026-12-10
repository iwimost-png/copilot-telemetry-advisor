using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CopilotTelemetryAdvisor.Core.Advice;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Security;
using CopilotTelemetryAdvisor.Core.Storage;

namespace CopilotTelemetryAdvisor.Core.Analysis;

/// <summary>
/// Hybrid Rule-Line Attribution Analyzer (Deterministic Stage):
/// 1. Parses Copilot customization files (.github/copilot-instructions.md, AGENTS.md,
///    *.instructions.md, SKILL.md, *.prompt.md, *.agent.md) into exact 1-based line-numbered rules.
/// 2. Extracts clause-aware polarity (mandatory / prohibited / guidance) and concrete anchors
///    (CLI commands + required flags, tool names, file paths, API/code tokens).
/// 3. Matches rules against non-system telemetry (tool calls + assistant outputs) to classify each
///    line as followed / violated / mixed / unobserved / semantic_only, collecting trace-linked evidence.
/// 4. Produces compact SessionBehaviorDigests for Phase 3 LLM semantic attribution of abstract rules.
/// </summary>
public static partial class RuleAttributionAnalyzer
{
    private const int MaxEvidencePerRule = 5;

    private static readonly HashSet<string> ShellFenceLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "sh", "bash", "zsh", "shell", "console", "pwsh", "powershell", "ps1", "cmd", "bat", "dos"
    };

    private static readonly HashSet<string> KnownCommandBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "dotnet", "npm", "pnpm", "yarn", "npx", "node", "git", "gh",
        "pytest", "python", "python3", "pip", "pip3", "uv", "poetry",
        "cargo", "go", "mvn", "gradle", "gradlew", "make", "cmake",
        "docker", "docker-compose", "podman", "kubectl", "helm", "terraform",
        "az", "aws", "gcloud", "pwsh", "powershell", "curl", "curl.exe",
        "rm", "del", "rmdir", "eslint", "prettier", "tsc", "vitest", "jest",
        "msbuild", "nuget", "winget", "choco", "sudo", "apt", "apt-get", "otelcol-contrib"
    };

    private static readonly HashSet<string> KnownSubcommandParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "dotnet", "npm", "pnpm", "yarn", "git", "gh", "cargo", "go", "docker",
        "kubectl", "helm", "terraform", "az", "aws", "gcloud", "pip", "pip3", "uv", "poetry"
    };

    private static readonly HashSet<string> KnownBuiltInToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "run_in_terminal", "read_file", "view_file", "get_file", "replace_string_in_file",
        "replace_file_content", "multi_replace_file_content", "write_to_file", "create_file",
        "edit_file", "grep_search", "file_search", "find_by_name", "list_dir",
        "semantic_search", "get_errors", "run_tests", "fetch_webpage", "open_file"
    };

    private static readonly HashSet<string> KnownFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".cs", ".csproj", ".sln", ".slnx", ".json", ".jsonc", ".yaml", ".yml",
        ".ps1", ".psm1", ".bat", ".cmd", ".sh", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".py", ".go", ".rs", ".java", ".kt", ".sql", ".html", ".htm", ".css", ".scss",
        ".xml", ".toml", ".ini", ".env", ".props", ".targets", ".config", ".txt", ".csv",
        ".crt", ".pem", ".key", ".pfx", ".jsonl"
    };

    private static readonly HashSet<string> GenericFileBasenames = new(StringComparer.OrdinalIgnoreCase)
    {
        "readme.md", "index.html", "index.ts", "index.js", "index.tsx", "index.jsx",
        "program.cs", "main.cs", "main.py", "main.go", "main.ts", "app.js", "app.css",
        "config.yaml", "config.yml", "config.json", "settings.json", "test.cs", "tests.cs"
    };

    private static readonly HashSet<string> GenericCodeTokenStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "null", "none", "auto", "default", "string", "number", "bool",
        "boolean", "int", "long", "double", "float", "void", "var", "const", "let",
        "json", "yaml", "yml", "xml", "html", "css", "http", "https", "utf8", "utf-8",
        "main", "master", "test", "tests", "code", "file", "files", "path", "dir",
        "text", "list", "item", "data", "name", "type", "value", "kind", "mode",
        "user", "system", "assistant", "tool", "chat", "span", "trace", "session",
        "error", "errors", "warn", "warning", "info", "debug", "release", "build",
        "diff", "markdown", "bash", "powershell", "pwsh", "windows", "linux", "macos",
        "skill", "skills", "prompt", "agent", "instructions", "copilot", "github",
        "p0", "p1", "p2", "ok", "ng", "todo", "fixme", "note", "example", "sample"
    };

    private static readonly HashSet<string> BroadApplyToGlobs = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "**", "**/*", "**/*.*", "./**", "./**/*"
    };

    private static readonly string[] ProhibitedMarkers =
    [
        "禁止", "厳禁", "使用禁止", "利用禁止", "してはいけない", "してはいけません",
        "しないでください", "しないで", "しないこと", "使わないこと", "使わないで", "使わない", "を使わず", "使わずに",
        "使用しないこと", "使用しないで", "使用しない", "使用せず", "利用しない", "利用せず", "ではなく",
        "避けること", "避けてください", "避ける", "決して", "絶対に使わない", "絶対にしない",
        "書かないこと", "書かないで", "含めないこと", "含めないで",
        "残さないこと", "出力しないこと", "コミットしない", "公開しない", "不可",
        "must not", "mustn't", "do not", "don't", "never ", "never`", "forbid", "forbidden",
        "prohibit", "prohibited", "disallow", "disallowed", "should not", "shouldn't", "avoid ",
        "instead of ", "rather than "
    ];

    private static readonly string[] MandatoryMarkers =
    [
        "必ず", "必須", "厳守", "徹底", "実行すること", "実行してください", "実行する",
        "確認すること", "確認してください", "確認する", "検証すること", "検証する",
        "使うこと", "使ってください", "使用すること", "使用してください", "利用すること",
        "優先すること", "優先して", "のみ使用", "のみ使う", "常に", "すること。", "すること",
        "always ", "must ", "required", "ensure ", "make sure", "be sure to", "prefer ",
        "verify ", "enforce ", "strictly "
    ];

    private static readonly string[] NegationContextWords =
    [
        "禁止", "使わない", "使わず", "使用しない", "使用せず", "避け", "不要", "ではなく",
        "do not", "don't", "never", "avoid", "instead of", "rather than", "not use", "without"
    ];

    public static RuleAttributionReport Analyze(
        IReadOnlyList<CopilotAssetFile> assets,
        IReadOnlyList<SessionAnalysisData> sessions,
        string? repositoryLabel = null,
        AssetAuditOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(sessions);

        var opts = options ?? new AssetAuditOptions();
        int maxPerFile = Math.Clamp(opts.MaxRulesPerFile, 5, 300);
        int maxTotal = Math.Clamp(opts.MaxTotalRules, 10, 1000);
        int maxDigests = Math.Clamp(opts.MaxBehaviorDigests, 0, 20);

        // Collect all observed tool names so custom MCP/Skill tools mentioned in instructions are recognized accurately
        var observedToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sessions)
        {
            foreach (var tc in s.ToolCalls)
            {
                if (!string.IsNullOrWhiteSpace(tc.ToolName))
                    observedToolNames.Add(tc.ToolName.Trim());
            }
        }

        var extractedRules = ExtractAllRules(assets, observedToolNames, maxPerFile, maxTotal, out var assetDeliveryModes);
        var evaluatedRules = EvaluateRulesAgainstSessions(extractedRules, sessions);
        var digests = BuildSessionBehaviorDigests(sessions, maxDigests);

        return ComposeReport(
            repositoryLabel: repositoryLabel,
            coverageMode: "full_sessions",
            analyzedSessions: sessions.Count,
            assets: assets,
            assetDeliveryModes: assetDeliveryModes,
            evaluatedRules: evaluatedRules,
            digests: digests);
    }

    /// <summary>
    /// Fallback deterministic attribution when only a serialized AnalysisReport JSON is available
    /// (e.g., standalone `advise --input analysis.json --repo ...` without SQLite DB access).
    /// Synthesizes lightweight SessionAnalysisData from InefficientSessions + CrossSession signals.
    /// </summary>
    public static RuleAttributionReport AnalyzeFromReportFallback(
        IReadOnlyList<CopilotAssetFile> assets,
        AnalysisReport report,
        string? repositoryLabel = null,
        AssetAuditOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(report);

        var opts = options ?? new AssetAuditOptions();
        int maxPerFile = Math.Clamp(opts.MaxRulesPerFile, 5, 300);
        int maxTotal = Math.Clamp(opts.MaxTotalRules, 10, 1000);

        var observedToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in report.TopFailedTools)
        {
            if (!string.IsNullOrWhiteSpace(t.ToolName))
                observedToolNames.Add(t.ToolName.Trim());
        }
        if (report.CrossSession is { } cs)
        {
            foreach (var t in cs.TopUsedTools)
            {
                if (!string.IsNullOrWhiteSpace(t.ToolName))
                    observedToolNames.Add(t.ToolName.Trim());
            }
        }

        // Synthesize partial sessions from InefficientSessions
        var syntheticSessions = new List<SessionAnalysisData>(report.InefficientSessions.Count);
        long rowId = 1;
        foreach (var s in report.InefficientSessions)
        {
            var chats = s.TurnExcerpts.Select(t => new ChatSpanRecord(
                RowId: rowId++,
                TraceId: string.Empty,
                SpanId: $"turn-{t.TurnIndex}",
                EffectiveModel: t.Model,
                StartTimeUnixNano: 0,
                StartTimeUtc: t.StartTimeUtc,
                DurationMs: 0,
                InputTokens: t.InputTokens,
                OutputTokens: t.OutputTokens,
                CacheReadInputTokens: t.CacheReadInputTokens,
                CacheCreationInputTokens: 0,
                InputMessages: string.IsNullOrWhiteSpace(t.InputExcerpt) ? null : t.InputExcerpt,
                OutputMessages: string.IsNullOrWhiteSpace(t.OutputExcerpt) ? null : t.OutputExcerpt)).ToList();

            var tools = s.FailedTools.Select(ft => new ToolCallRecord(
                RowId: rowId++,
                SessionId: s.SessionId,
                ToolName: ft.ToolName,
                ToolCallId: null,
                IsError: true,
                ErrorType: ft.ErrorType,
                DurationMs: 0,
                ArgumentsExcerpt: ft.ArgumentsExcerpt,
                ResultExcerpt: ft.ResultExcerpt,
                StartTimeUnixNano: 0,
                StartTimeUtc: ft.StartTimeUtc)).ToList();

            syntheticSessions.Add(new SessionAnalysisData(
                SessionId: s.SessionId,
                SourceClient: s.SourceClient,
                StartedAtUtc: s.StartedAtUtc,
                EndedAtUtc: s.EndedAtUtc,
                ChatSpans: chats,
                ToolCalls: tools));
        }

        var extractedRules = ExtractAllRules(assets, observedToolNames, maxPerFile, maxTotal, out var assetDeliveryModes);
        var evaluatedRules = EvaluateRulesAgainstSessions(extractedRules, syntheticSessions);

        // Also enrich tool/skill path hits from CrossSession.TopUsedTools & ObservedAssetSignals
        if (report.CrossSession is { } cross)
        {
            evaluatedRules = EnrichWithCrossSessionSignals(evaluatedRules, cross);
        }

        var digests = report.InefficientSessions
            .Take(Math.Clamp(opts.MaxBehaviorDigests, 0, 12))
            .Select(s => new SessionBehaviorDigest
            {
                SessionId = s.SessionId,
                TraceId = null,
                PrimaryModel = s.PrimaryModel,
                ChatTurns = s.ChatTurns,
                ToolCalls = s.ToolCallCount,
                ToolErrors = s.ToolErrorCount,
                ToolSequence = s.FailedTools.Select(ft => $"{ft.ToolName}(err)").Distinct().Take(6).ToList(),
                UserGoalExcerpt = TextSafety.Truncate(SecretRedactor.Redact(s.TurnExcerpts.FirstOrDefault()?.InputExcerpt), 140),
                AssistantBehaviorExcerpt = TextSafety.Truncate(SecretRedactor.Redact(s.TurnExcerpts.FirstOrDefault()?.OutputExcerpt), 160)
            })
            .ToList();

        return ComposeReport(
            repositoryLabel: repositoryLabel,
            coverageMode: "report_fallback",
            analyzedSessions: Math.Max(report.Overall.TotalSessions, syntheticSessions.Count),
            assets: assets,
            assetDeliveryModes: assetDeliveryModes,
            evaluatedRules: evaluatedRules,
            digests: digests);
    }

    /// <summary>
    /// Converts a RuleAttributionReport into a strictly privacy-safe aggregate DTO
    /// for offline team HTML reports (NO session IDs, NO trace IDs, NO chat/tool payload excerpts).
    /// </summary>
    public static TeamHtmlRuleAttributionSummary ToTeamHtmlSummary(RuleAttributionReport report, int maxHighlightedRules = 30)
    {
        ArgumentNullException.ThrowIfNull(report);

        var highlighted = report.Rules
            .OrderBy(r => StatusPriority(r.Status))
            .ThenByDescending(r => r.ViolatedHits)
            .ThenByDescending(r => r.FollowedHits)
            .ThenBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.LineNumber)
            .Take(Math.Max(1, maxHighlightedRules))
            .Select(r => new TeamHtmlRuleAttributionItem
            {
                RelativePath = r.RelativePath,
                LineNumber = r.LineNumber,
                SectionHeading = r.SectionHeading,
                RulePreview = TextSafety.Truncate(SecretRedactor.RedactNonNull(r.RawLine), 140) ?? string.Empty,
                Polarity = r.Polarity,
                Status = r.Status,
                FollowedHits = r.FollowedHits,
                ViolatedHits = r.ViolatedHits,
                MatchedSessionCount = r.MatchedSessionCount
            })
            .ToList();

        return new TeamHtmlRuleAttributionSummary
        {
            AnalyzedSessions = report.AnalyzedSessions,
            ScannedAssetFiles = report.ScannedAssetFiles,
            TotalRules = report.TotalRules,
            FollowedRules = report.FollowedRules,
            ViolatedRules = report.ViolatedRules,
            MixedRules = report.MixedRules,
            UnobservedRules = report.UnobservedRules,
            SemanticOnlyRules = report.SemanticOnlyRules,
            Assets = report.Assets,
            HighlightedRules = highlighted
        };
    }

    private static List<ExtractedRule> ExtractAllRules(
        IReadOnlyList<CopilotAssetFile> assets,
        HashSet<string> observedToolNames,
        int maxPerFile,
        int maxTotal,
        out Dictionary<string, string> assetDeliveryModes)
    {
        assetDeliveryModes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var allRules = new List<ExtractedRule>();
        int globalSeq = 1;

        foreach (var asset in assets)
        {
            var normalized = (asset.Content ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            int startIndex = ParseFrontmatterStartLine(lines, out var applyTo);
            assetDeliveryModes[asset.RelativePath] = ResolveDeliveryMode(asset.Kind, applyTo);

            var fileCandidates = new List<ExtractedRule>();
            string? currentHeading = null;
            bool inFence = false;
            string fenceMarker = string.Empty;
            string fenceLang = string.Empty;
            var fenceLines = new List<string>();
            ExtractedRule? lastRuleBeforeFence = null;
            int blankLinesSinceLastRule = 0;

            for (int i = startIndex; i < lines.Length; i++)
            {
                var raw = lines[i];
                var trimmed = raw.Trim();
                int lineNumber = i + 1;

                if (inFence)
                {
                    if (trimmed.StartsWith(fenceMarker, StringComparison.Ordinal))
                    {
                        // Attach shell/CLI commands inside short fenced block right after a rule line
                        if (lastRuleBeforeFence is not null &&
                            blankLinesSinceLastRule <= 1 &&
                            ShellFenceLanguages.Contains(fenceLang) &&
                            fenceLines.Count > 0 &&
                            fenceLines.Count <= 12)
                        {
                            AttachShellBlockAnchors(lastRuleBeforeFence, fenceLines);
                        }

                        inFence = false;
                        fenceMarker = string.Empty;
                        fenceLang = string.Empty;
                        fenceLines.Clear();
                    }
                    else
                    {
                        fenceLines.Add(raw);
                    }
                    continue;
                }

                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                {
                    inFence = true;
                    fenceMarker = trimmed.StartsWith("```", StringComparison.Ordinal) ? "```" : "~~~";
                    fenceLang = trimmed.Length > 3 ? trimmed[3..].Trim().Split(' ', '\t')[0] : string.Empty;
                    fenceLines.Clear();
                    continue;
                }

                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    blankLinesSinceLastRule++;
                    continue;
                }

                if (trimmed.StartsWith('#'))
                {
                    var headingText = trimmed.TrimStart('#').Trim().TrimEnd('#').Trim();
                    if (!string.IsNullOrWhiteSpace(headingText))
                        currentHeading = TextSafety.Truncate(headingText, 90);
                    lastRuleBeforeFence = null;
                    blankLinesSinceLastRule = 0;
                    continue;
                }

                if (IsStructuralNonRuleLine(trimmed))
                {
                    blankLinesSinceLastRule++;
                    continue;
                }

                bool isListItem = ListBulletRegex().IsMatch(trimmed);
                var cleanedLine = StripLeadingMarkdownDecoration(trimmed);
                if (string.IsNullOrWhiteSpace(cleanedLine))
                    continue;

                var linePolarity = DetectPolarity(cleanedLine);
                var anchors = ExtractClauseAwareAnchors(cleanedLine, linePolarity, observedToolNames);

                bool isSubstantiveRule = isListItem ||
                                         anchors.Count > 0 ||
                                         linePolarity != "guidance" ||
                                         cleanedLine.Length >= 18;
                if (!isSubstantiveRule || cleanedLine.Length < 6)
                {
                    blankLinesSinceLastRule++;
                    continue;
                }

                var rule = new ExtractedRule(
                    RuleId: string.Empty,
                    RelativePath: asset.RelativePath,
                    AssetKind: asset.Kind,
                    LineNumber: lineNumber,
                    SectionHeading: currentHeading,
                    RawLine: TextSafety.Truncate(SecretRedactor.RedactNonNull(cleanedLine), 240) ?? cleanedLine,
                    Polarity: linePolarity,
                    AnchorSpecs: anchors);

                fileCandidates.Add(rule);
                lastRuleBeforeFence = rule;
                blankLinesSinceLastRule = 0;
            }

            // Cap per file while prioritizing lines with concrete anchors or explicit mandatory/prohibited directives
            IEnumerable<ExtractedRule> selectedForFile = fileCandidates;
            if (fileCandidates.Count > maxPerFile)
            {
                selectedForFile = fileCandidates
                    .OrderByDescending(r => r.AnchorSpecs.Count > 0 ? 2 : r.Polarity != "guidance" ? 1 : 0)
                    .ThenBy(r => r.LineNumber)
                    .Take(maxPerFile)
                    .OrderBy(r => r.LineNumber);
            }

            foreach (var r in selectedForFile)
            {
                if (allRules.Count >= maxTotal)
                    break;

                allRules.Add(r with { RuleId = string.Create(CultureInfo.InvariantCulture, $"R{globalSeq:D3}") });
                globalSeq++;
            }

            if (allRules.Count >= maxTotal)
                break;
        }

        return allRules;
    }

    private static List<RuleLineAttribution> EvaluateRulesAgainstSessions(
        IReadOnlyList<ExtractedRule> rules,
        IReadOnlyList<SessionAnalysisData> sessions)
    {
        // Pre-parse & deduplicate assistant messages once across all sessions for O(sessions * rules) speed
        var preparedSessions = new List<PreparedSession>(sessions.Count);
        foreach (var s in sessions)
        {
            var fallbackTraceId = s.ChatSpans.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.TraceId))?.TraceId
                                  ?? s.ToolCalls.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.TraceId))?.TraceId;

            var preparedTools = new List<PreparedToolCall>(s.ToolCalls.Count);
            foreach (var tc in s.ToolCalls)
            {
                var normArgs = NormalizeSearchText(tc.ArgumentsExcerpt);
                var normRes = NormalizeSearchText(tc.ResultExcerpt);
                preparedTools.Add(new PreparedToolCall(
                    Record: tc,
                    TraceId: !string.IsNullOrWhiteSpace(tc.TraceId) ? tc.TraceId : fallbackTraceId,
                    NormalizedArgs: normArgs,
                    NormalizedResult: normRes));
            }

            var assistantMsgs = new List<PreparedAssistantMessage>();
            var seenAssistant = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chat in s.ChatSpans)
            {
                if (string.IsNullOrWhiteSpace(chat.OutputMessages)) continue;
                var parsed = ChatMessageParser.Parse(chat.OutputMessages, isInput: false);
                foreach (var msg in parsed)
                {
                    if (!msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var content = msg.Content.Trim();
                    if (string.IsNullOrEmpty(content) || !seenAssistant.Add(content))
                        continue;

                    assistantMsgs.Add(new PreparedAssistantMessage(
                        TraceId: !string.IsNullOrWhiteSpace(chat.TraceId) ? chat.TraceId : fallbackTraceId,
                        StartTimeUtc: chat.StartTimeUtc,
                        RawContent: content,
                        NormalizedContent: NormalizeSearchText(content)));
                }
            }

            preparedSessions.Add(new PreparedSession(s.SessionId, preparedTools, assistantMsgs));
        }

        var results = new List<RuleLineAttribution>(rules.Count);
        foreach (var rule in rules)
        {
            bool isSemanticOnly = rule.AnchorSpecs.Count == 0;
            if (isSemanticOnly)
            {
                results.Add(new RuleLineAttribution
                {
                    RuleId = rule.RuleId,
                    RelativePath = rule.RelativePath,
                    AssetKind = rule.AssetKind,
                    LineNumber = rule.LineNumber,
                    SectionHeading = rule.SectionHeading,
                    RawLine = rule.RawLine,
                    Polarity = rule.Polarity,
                    Anchors = [],
                    IsSemanticOnly = true,
                    Status = "semantic_only",
                    FollowedHits = 0,
                    ViolatedHits = 0,
                    MatchedSessionCount = 0,
                    EvidenceConfidence = 0.0,
                    DiagnosticNote = "具体的なコマンド/ツール/パス等の機械照合アンカーがない方針・判断ルール（Phase 3 LLM 意味判定対象）",
                    EvidenceSamples = []
                });
                continue;
            }

            int followedHits = 0;
            int violatedHits = 0;
            double maxConfidence = 0.0;
            var matchedSessions = new HashSet<string>(StringComparer.Ordinal);
            var evidence = new List<RuleEvidenceItem>();

            void AddEvidence(string sid, string? traceId, string ts, string kind, string source, string anchorLabel, string rawExcerpt, double conf)
            {
                matchedSessions.Add(sid);
                if (conf > maxConfidence) maxConfidence = conf;
                if (kind == "violated") violatedHits++;
                else followedHits++;

                if (evidence.Count < MaxEvidencePerRule)
                {
                    var safeExcerpt = TextSafety.Truncate(
                        WhitespaceRegex().Replace(SecretRedactor.RedactNonNull(rawExcerpt), " ").Trim(),
                        180) ?? string.Empty;
                    evidence.Add(new RuleEvidenceItem
                    {
                        SessionId = sid,
                        TraceId = traceId,
                        StartTimeUtc = ts,
                        Kind = kind,
                        Source = source,
                        MatchedAnchor = anchorLabel,
                        Excerpt = safeExcerpt
                    });
                }
            }

            foreach (var ps in preparedSessions)
            {
                // 1. Evaluate tool calls
                foreach (var pt in ps.Tools)
                {
                    var tc = pt.Record;
                    bool matchedThisToolCall = false;

                    foreach (var spec in rule.AnchorSpecs)
                    {
                        if (matchedThisToolCall) break;

                        if (spec.Anchor.Kind == "tool")
                        {
                            if (MatchesToolName(tc.ToolName, spec.Anchor.Value))
                            {
                                matchedThisToolCall = true;
                                var label = spec.Anchor.Value;
                                var excerpt = string.IsNullOrWhiteSpace(tc.ArgumentsExcerpt)
                                    ? $"{tc.ToolName} (error={tc.IsError})"
                                    : $"{tc.ToolName}: {tc.ArgumentsExcerpt}";
                                if (spec.ClausePolarity == "prohibited")
                                {
                                    AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "violated", "tool_call", label, excerpt, 0.92);
                                }
                                else
                                {
                                    AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "followed", "tool_call", label, excerpt, 0.90);
                                }
                            }
                            continue;
                        }

                        if (spec.Anchor.Kind == "command")
                        {
                            if (!string.IsNullOrEmpty(pt.NormalizedArgs) && ContainsCommand(pt.NormalizedArgs, spec.Anchor.Value))
                            {
                                bool allFlagsPresent = spec.Anchor.RequiredFlags.Count == 0 ||
                                                       spec.Anchor.RequiredFlags.All(f => ContainsFlag(pt.NormalizedArgs, f));
                                var displayCmd = spec.Anchor.RequiredFlags.Count > 0
                                    ? $"{spec.Anchor.Value} {string.Join(' ', spec.Anchor.RequiredFlags)}"
                                    : spec.Anchor.Value;

                                if (spec.ClausePolarity == "prohibited")
                                {
                                    if (allFlagsPresent)
                                    {
                                        matchedThisToolCall = true;
                                        AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "violated", "tool_call", displayCmd, $"{tc.ToolName}: {tc.ArgumentsExcerpt}", 0.95);
                                    }
                                }
                                else if (spec.ClausePolarity == "mandatory")
                                {
                                    matchedThisToolCall = true;
                                    if (allFlagsPresent)
                                    {
                                        AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "followed", "tool_call", displayCmd, $"{tc.ToolName}: {tc.ArgumentsExcerpt}", 0.92);
                                    }
                                    else
                                    {
                                        AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "violated", "tool_call", displayCmd, $"必須オプション欠落 ({tc.ToolName}): {tc.ArgumentsExcerpt}", 0.88);
                                    }
                                }
                                else if (allFlagsPresent)
                                {
                                    matchedThisToolCall = true;
                                    AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "followed", "tool_call", displayCmd, $"{tc.ToolName}: {tc.ArgumentsExcerpt}", 0.88);
                                }
                            }
                            continue;
                        }

                        if (spec.Anchor.Kind == "path")
                        {
                            if (!string.IsNullOrEmpty(pt.NormalizedArgs) && ContainsPathReference(pt.NormalizedArgs, spec.Anchor.Value))
                            {
                                matchedThisToolCall = true;
                                var kind = spec.ClausePolarity == "prohibited" ? "violated" : "followed";
                                AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, kind, "tool_call", spec.Anchor.Value, $"{tc.ToolName}: {tc.ArgumentsExcerpt}", 0.86);
                            }
                            else if (tc.IsError && spec.ClausePolarity != "prohibited" &&
                                     !string.IsNullOrEmpty(pt.NormalizedResult) &&
                                     ContainsPathReference(pt.NormalizedResult, spec.Anchor.Value))
                            {
                                matchedThisToolCall = true;
                                AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "violated", "tool_error", spec.Anchor.Value, $"{tc.ToolName} ERROR: {tc.ResultExcerpt}", 0.78);
                            }
                            continue;
                        }

                        if (spec.Anchor.Kind == "code_token")
                        {
                            if (!string.IsNullOrEmpty(pt.NormalizedArgs) && ContainsToken(pt.NormalizedArgs, spec.Anchor.Value))
                            {
                                matchedThisToolCall = true;
                                var kind = spec.ClausePolarity == "prohibited" ? "violated" : "followed";
                                AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, kind, "tool_call", spec.Anchor.Value, $"{tc.ToolName}: {tc.ArgumentsExcerpt}", 0.82);
                            }
                            else if (tc.IsError && spec.ClausePolarity != "prohibited" &&
                                     !string.IsNullOrEmpty(pt.NormalizedResult) &&
                                     ContainsToken(pt.NormalizedResult, spec.Anchor.Value))
                            {
                                matchedThisToolCall = true;
                                AddEvidence(ps.SessionId, pt.TraceId, tc.StartTimeUtc, "violated", "tool_error", spec.Anchor.Value, $"{tc.ToolName} ERROR: {tc.ResultExcerpt}", 0.75);
                            }
                        }
                    }
                }

                // 2. Evaluate deduplicated assistant messages (never system messages!)
                foreach (var am in ps.AssistantMessages)
                {
                    bool matchedThisMsg = false;
                    foreach (var spec in rule.AnchorSpecs)
                    {
                        if (matchedThisMsg) break;

                        if (spec.Anchor.Kind is "code_token" or "path")
                        {
                            bool hit = spec.Anchor.Kind == "path"
                                ? ContainsPathReference(am.NormalizedContent, spec.Anchor.Value)
                                : ContainsToken(am.NormalizedContent, spec.Anchor.Value);
                            if (!hit) continue;

                            if (spec.ClausePolarity == "prohibited")
                            {
                                // Only flag prohibited token in assistant response if NOT inside a negation explanation
                                if (!IsMentionedWithNegation(am.RawContent, spec.Anchor.Value))
                                {
                                    matchedThisMsg = true;
                                    AddEvidence(ps.SessionId, am.TraceId, am.StartTimeUtc, "violated", "assistant_message", spec.Anchor.Value, ExtractWindow(am.RawContent, spec.Anchor.Value, 160), 0.70);
                                }
                            }
                            else
                            {
                                matchedThisMsg = true;
                                AddEvidence(ps.SessionId, am.TraceId, am.StartTimeUtc, "followed", "assistant_message", spec.Anchor.Value, ExtractWindow(am.RawContent, spec.Anchor.Value, 160), 0.68);
                            }
                        }
                        else if (spec.Anchor.Kind == "command" && ps.Tools.Count == 0)
                        {
                            // Chat-only trace (no execute_tool spans): check assistant code/instructions output
                            if (ContainsCommand(am.NormalizedContent, spec.Anchor.Value))
                            {
                                bool allFlags = spec.Anchor.RequiredFlags.Count == 0 ||
                                                spec.Anchor.RequiredFlags.All(f => ContainsFlag(am.NormalizedContent, f));
                                if (spec.ClausePolarity == "prohibited")
                                {
                                    if (allFlags && !IsMentionedWithNegation(am.RawContent, spec.Anchor.Value))
                                    {
                                        matchedThisMsg = true;
                                        AddEvidence(ps.SessionId, am.TraceId, am.StartTimeUtc, "violated", "assistant_message", spec.Anchor.Value, ExtractWindow(am.RawContent, spec.Anchor.Value, 160), 0.65);
                                    }
                                }
                                else if (allFlags)
                                {
                                    matchedThisMsg = true;
                                    AddEvidence(ps.SessionId, am.TraceId, am.StartTimeUtc, "followed", "assistant_message", spec.Anchor.Value, ExtractWindow(am.RawContent, spec.Anchor.Value, 160), 0.65);
                                }
                            }
                        }
                    }
                }
            }

            string status = (followedHits, violatedHits) switch
            {
                ( > 0, > 0) => "mixed",
                (0, > 0) => "violated",
                ( > 0, 0) => "followed",
                _ => "unobserved"
            };

            string note = BuildDiagnosticNote(rule, status, followedHits, violatedHits, matchedSessions.Count);

            results.Add(new RuleLineAttribution
            {
                RuleId = rule.RuleId,
                RelativePath = rule.RelativePath,
                AssetKind = rule.AssetKind,
                LineNumber = rule.LineNumber,
                SectionHeading = rule.SectionHeading,
                RawLine = rule.RawLine,
                Polarity = rule.Polarity,
                Anchors = rule.AnchorSpecs.Select(a => a.Anchor).ToList(),
                IsSemanticOnly = false,
                Status = status,
                FollowedHits = followedHits,
                ViolatedHits = violatedHits,
                MatchedSessionCount = matchedSessions.Count,
                EvidenceConfidence = Math.Round(maxConfidence, 2),
                DiagnosticNote = note,
                EvidenceSamples = evidence
            });
        }

        return results;
    }

    private static List<RuleLineAttribution> EnrichWithCrossSessionSignals(
        List<RuleLineAttribution> rules,
        CrossSessionSummary cross)
    {
        var toolUsageMap = cross.TopUsedTools
            .ToDictionary(t => t.ToolName, t => t, StringComparer.OrdinalIgnoreCase);
        var assetSignals = cross.ObservedAssetSignals;

        var enriched = new List<RuleLineAttribution>(rules.Count);
        foreach (var r in rules)
        {
            if (r.IsSemanticOnly || r.Status != "unobserved")
            {
                enriched.Add(r);
                continue;
            }

            int extraFollowed = 0;
            int extraViolated = 0;
            int extraSessions = 0;

            foreach (var anchor in r.Anchors)
            {
                if (anchor.Kind == "tool" && toolUsageMap.TryGetValue(anchor.Value, out var usage) && usage.TotalCalls > 0)
                {
                    if (r.Polarity == "prohibited") extraViolated += usage.TotalCalls;
                    else extraFollowed += usage.TotalCalls;
                }
                else if (anchor.Kind == "path")
                {
                    var matchingSig = assetSignals.FirstOrDefault(s =>
                        ContainsPathReference(NormalizeSearchText(s.Identifier), anchor.Value));
                    if (matchingSig is not null && matchingSig.InvocationCount > 0)
                    {
                        if (r.Polarity == "prohibited") extraViolated += matchingSig.InvocationCount;
                        else extraFollowed += matchingSig.InvocationCount;
                        extraSessions = Math.Max(extraSessions, matchingSig.SessionCount);
                    }
                }
            }

            if (extraFollowed == 0 && extraViolated == 0)
            {
                enriched.Add(r);
                continue;
            }

            var newStatus = (extraFollowed, extraViolated) switch
            {
                ( > 0, > 0) => "mixed",
                (0, > 0) => "violated",
                _ => "followed"
            };

            enriched.Add(r with
            {
                Status = newStatus,
                FollowedHits = r.FollowedHits + extraFollowed,
                ViolatedHits = r.ViolatedHits + extraViolated,
                MatchedSessionCount = Math.Max(r.MatchedSessionCount, extraSessions),
                EvidenceConfidence = Math.Max(r.EvidenceConfidence, 0.75),
                DiagnosticNote = $"横断集計シグナルから観測 (followed={extraFollowed}, violated={extraViolated})"
            });
        }

        return enriched;
    }

    private static List<SessionBehaviorDigest> BuildSessionBehaviorDigests(
        IReadOnlyList<SessionAnalysisData> sessions,
        int maxDigests)
    {
        if (sessions.Count == 0 || maxDigests <= 0)
            return [];

        // Pick a balanced sample: up to half with tool errors/high turns, half healthy representative sessions
        var ranked = sessions.Select(s =>
        {
            int errCount = s.ToolCalls.Count(t => t.IsError);
            int turns = s.ChatSpans.Count;
            return (Session: s, ErrCount: errCount, Turns: turns, HasIssues: errCount > 0 || turns >= 8);
        }).ToList();

        int issueQuota = Math.Max(1, maxDigests / 2);
        var selected = ranked
            .Where(x => x.HasIssues)
            .OrderByDescending(x => x.ErrCount)
            .ThenByDescending(x => x.Turns)
            .Take(issueQuota)
            .ToList();

        var selectedIds = new HashSet<string>(selected.Select(x => x.Session.SessionId), StringComparer.Ordinal);
        int remaining = maxDigests - selected.Count;
        if (remaining > 0)
        {
            selected.AddRange(ranked
                .Where(x => !selectedIds.Contains(x.Session.SessionId))
                .OrderByDescending(x => x.Session.ToolCalls.Count)
                .ThenByDescending(x => x.Turns)
                .Take(remaining));
        }

        var digests = new List<SessionBehaviorDigest>(selected.Count);
        foreach (var item in selected)
        {
            var s = item.Session;
            var primaryModel = s.ChatSpans
                .GroupBy(c => c.EffectiveModel, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault() ?? "unknown";

            var traceId = s.ChatSpans.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.TraceId))?.TraceId
                          ?? s.ToolCalls.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.TraceId))?.TraceId;

            var toolSeq = s.ToolCalls
                .Take(8)
                .Select(t => t.IsError ? $"{t.ToolName}(err)" : t.ToolName)
                .ToList();

            string? userGoal = null;
            string? assistantBehavior = null;
            foreach (var c in s.ChatSpans)
            {
                if (userGoal is null && !string.IsNullOrWhiteSpace(c.InputMessages))
                {
                    var u = ChatMessageParser.Parse(c.InputMessages, isInput: true)
                        .FirstOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content));
                    if (u is not null)
                    {
                        userGoal = TextSafety.Truncate(
                            WhitespaceRegex().Replace(SecretRedactor.RedactNonNull(u.Content), " ").Trim(),
                            140);
                    }
                }

                if (assistantBehavior is null && !string.IsNullOrWhiteSpace(c.OutputMessages))
                {
                    var a = ChatMessageParser.Parse(c.OutputMessages, isInput: false)
                        .FirstOrDefault(m => m.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content));
                    if (a is not null)
                    {
                        assistantBehavior = TextSafety.Truncate(
                            WhitespaceRegex().Replace(SecretRedactor.RedactNonNull(a.Content), " ").Trim(),
                            160);
                    }
                }

                if (userGoal is not null && assistantBehavior is not null)
                    break;
            }

            digests.Add(new SessionBehaviorDigest
            {
                SessionId = s.SessionId,
                TraceId = traceId,
                PrimaryModel = primaryModel,
                ChatTurns = s.ChatSpans.Count,
                ToolCalls = s.ToolCalls.Count,
                ToolErrors = item.ErrCount,
                ToolSequence = toolSeq,
                UserGoalExcerpt = userGoal,
                AssistantBehaviorExcerpt = assistantBehavior
            });
        }

        return digests;
    }

    private static RuleAttributionReport ComposeReport(
        string? repositoryLabel,
        string coverageMode,
        int analyzedSessions,
        IReadOnlyList<CopilotAssetFile> assets,
        Dictionary<string, string> assetDeliveryModes,
        List<RuleLineAttribution> evaluatedRules,
        List<SessionBehaviorDigest> digests)
    {
        var rulesByAsset = evaluatedRules
            .GroupBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var assetSummaries = new List<AssetRuleAttributionSummary>(assets.Count);
        foreach (var asset in assets)
        {
            rulesByAsset.TryGetValue(asset.RelativePath, out var fileRules);
            fileRules ??= [];
            assetDeliveryModes.TryGetValue(asset.RelativePath, out var mode);

            assetSummaries.Add(new AssetRuleAttributionSummary
            {
                RelativePath = asset.RelativePath,
                AssetKind = asset.Kind,
                DeliveryMode = mode ?? "on_demand",
                TotalRules = fileRules.Count,
                FollowedCount = fileRules.Count(r => r.Status == "followed"),
                ViolatedCount = fileRules.Count(r => r.Status == "violated"),
                MixedCount = fileRules.Count(r => r.Status == "mixed"),
                UnobservedCount = fileRules.Count(r => r.Status == "unobserved"),
                SemanticOnlyCount = fileRules.Count(r => r.Status == "semantic_only")
            });
        }

        return new RuleAttributionReport
        {
            RepositoryLabel = repositoryLabel,
            CoverageMode = coverageMode,
            AnalyzedSessions = analyzedSessions,
            ScannedAssetFiles = assets.Count,
            TotalRules = evaluatedRules.Count,
            FollowedRules = evaluatedRules.Count(r => r.Status == "followed"),
            ViolatedRules = evaluatedRules.Count(r => r.Status == "violated"),
            MixedRules = evaluatedRules.Count(r => r.Status == "mixed"),
            UnobservedRules = evaluatedRules.Count(r => r.Status == "unobserved"),
            SemanticOnlyRules = evaluatedRules.Count(r => r.Status == "semantic_only"),
            Assets = assetSummaries,
            Rules = evaluatedRules,
            SessionDigests = digests
        };
    }

    private static string BuildDiagnosticNote(
        ExtractedRule rule,
        string status,
        int followedHits,
        int violatedHits,
        int matchedSessions)
    {
        var inv = CultureInfo.InvariantCulture;
        var anchorSummary = string.Join(", ", rule.AnchorSpecs.Take(3).Select(a => $"`{a.Anchor.Value}`"));
        return status switch
        {
            "followed" => string.Create(inv, $"効いた痕跡あり: {anchorSummary} が {followedHits} 回 ({matchedSessions} セッション) 観測されました。"),
            "violated" => string.Create(inv, $"違反・エラー痕跡あり: {anchorSummary} に関して {violatedHits} 件 ({matchedSessions} セッション) の違反またはエラーを検出しました。"),
            "mixed" => string.Create(inv, $"混在: 遵守 {followedHits} 回 / 違反・エラー {violatedHits} 回 ({matchedSessions} セッション) — 表現の明確化または検証手順の強制化を検討してください。"),
            "unobserved" when rule.Polarity == "prohibited" => $"違反未観測: 禁止対象 {anchorSummary} の実行痕跡は 0 件でした。",
            _ => $"未観測: アンカー {anchorSummary} の実行・参照痕跡は期間内 0 件でした（不要または発火条件見直し候補）。"
        };
    }

    private static int StatusPriority(string status) => status switch
    {
        "violated" => 0,
        "mixed" => 1,
        "followed" => 2,
        "unobserved" => 3,
        "semantic_only" => 4,
        _ => 5
    };

    private static void AttachShellBlockAnchors(ExtractedRule targetRule, List<string> fenceLines)
    {
        var existingKeys = new HashSet<string>(
            targetRule.AnchorSpecs.Select(a => $"{a.Anchor.Kind}\0{a.Anchor.Value}"),
            StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in fenceLines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#') || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            // Strip leading prompt marker "$ " or "> "
            if (trimmed.StartsWith("$ ", StringComparison.Ordinal) || trimmed.StartsWith("> ", StringComparison.Ordinal))
                trimmed = trimmed[2..].Trim();

            if (TryParseCommandAnchor(trimmed, out var cmdAnchor))
            {
                var key = $"{cmdAnchor.Kind}\0{cmdAnchor.Value}";
                if (existingKeys.Add(key))
                {
                    targetRule.AnchorSpecs.Add(new AnchorSpec(cmdAnchor, targetRule.Polarity));
                }
            }
        }
    }

    private static List<AnchorSpec> ExtractClauseAwareAnchors(
        string cleanedLine,
        string linePolarity,
        HashSet<string> observedToolNames)
    {
        var specs = new List<AnchorSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(RuleAnchor anchor, string clausePolarity)
        {
            var key = $"{anchor.Kind}\0{anchor.Value}";
            if (seen.Add(key))
            {
                specs.Add(new AnchorSpec(anchor, clausePolarity));
            }
        }

        var clauses = SplitIntoClauses(cleanedLine);
        foreach (var clause in clauses)
        {
            var clausePol = DetectPolarity(clause);
            var effectivePol = clausePol != "guidance" ? clausePol : linePolarity;

            // 1. Backtick inline code spans
            foreach (Match m in InlineCodeRegex().Matches(clause))
            {
                var rawCode = m.Groups["code"].Value.Trim();
                if (string.IsNullOrWhiteSpace(rawCode) || rawCode.Length > 100)
                    continue;

                if (TryClassifyInlineCodeAnchor(rawCode, observedToolNames, out var anchor))
                {
                    TryAdd(anchor, effectivePol);
                }
            }

            // 2. Un-backticked known CLI commands (e.g. "dotnet test", "git push --force", "npm run lint")
            var strippedClause = InlineCodeRegex().Replace(clause, " ");
            foreach (Match m in PlainCommandRegex().Matches(strippedClause))
            {
                var candidate = m.Value.Trim();
                if (TryParseCommandAnchor(candidate, out var cmdAnchor))
                {
                    TryAdd(cmdAnchor, effectivePol);
                }
            }

            // 3. Un-backticked explicit file paths (e.g. ".github/copilot-instructions.md", "SKILL.md")
            foreach (Match m in PlainPathRegex().Matches(strippedClause))
            {
                var candidate = NormalizePathValue(m.Value);
                if (!string.IsNullOrEmpty(candidate) && IsValidPathAnchor(candidate))
                {
                    TryAdd(new RuleAnchor { Kind = "path", Value = candidate }, effectivePol);
                }
            }

            // 4. Un-backticked observed tool names (only specific tool names >= 6 chars)
            foreach (var tool in observedToolNames)
            {
                if (tool.Length < 6) continue;
                if (ContainsToken(NormalizeSearchText(strippedClause), tool))
                {
                    TryAdd(new RuleAnchor { Kind = "tool", Value = tool }, effectivePol);
                }
            }
        }

        return specs;
    }

    private static bool TryClassifyInlineCodeAnchor(
        string rawCode,
        HashSet<string> observedToolNames,
        out RuleAnchor anchor)
    {
        anchor = null!;
        var trimmed = rawCode.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return false;

        // Ignore placeholders like <file> or [REDACTED]
        if (trimmed.StartsWith('<') && trimmed.EndsWith('>'))
            return false;

        // 1. CLI command?
        if (TryParseCommandAnchor(trimmed, out var cmdAnchor))
        {
            anchor = cmdAnchor;
            return true;
        }

        // 2. Tool name?
        if (observedToolNames.Contains(trimmed) ||
            KnownBuiltInToolNames.Contains(trimmed) ||
            trimmed.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("skill_", StringComparison.OrdinalIgnoreCase))
        {
            anchor = new RuleAnchor { Kind = "tool", Value = trimmed };
            return true;
        }

        // 3. File path / filename?
        var normPath = NormalizePathValue(trimmed);
        if (!string.IsNullOrEmpty(normPath) && IsValidPathAnchor(normPath))
        {
            anchor = new RuleAnchor { Kind = "path", Value = normPath };
            return true;
        }

        // 4. Meaningful code / API / flag token?
        if (IsMeaningfulCodeToken(trimmed))
        {
            anchor = new RuleAnchor { Kind = "code_token", Value = trimmed };
            return true;
        }

        return false;
    }

    private static bool TryParseCommandAnchor(string text, out RuleAnchor anchor)
    {
        anchor = null!;
        var cleaned = text.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(cleaned))
            return false;

        var parts = cleaned.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        var rawBinary = parts[0];
        var binary = rawBinary.TrimStart('.', '/', '\\');
        if (binary.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            // Keep curl.exe if explicitly listed, else strip .exe for lookup
            if (!KnownCommandBinaries.Contains(binary))
                binary = binary[..^4];
        }

        bool isKnownBinary = KnownCommandBinaries.Contains(binary);
        bool isCustomCliWithFlags = !isKnownBinary &&
                                    parts.Length >= 2 &&
                                    parts.Skip(1).Any(p => p.StartsWith('-') && p.Length >= 2 && !p.Contains('<') && !p.Contains('>')) &&
                                    IsCustomCommandBinary(rawBinary, binary);

        if (!isKnownBinary && !isCustomCliWithFlags)
            return false;

        string baseCmd = binary.Replace('\\', '/').ToLowerInvariant();
        int idx = 1;

        // Capture subcommand(s) for multi-command CLIs (e.g. "dotnet test", "npm run lint", "git push")
        if (KnownSubcommandParents.Contains(baseCmd) && idx < parts.Length && IsSubcommandToken(parts[idx]))
        {
            var sub1 = parts[idx].ToLowerInvariant();
            baseCmd = $"{baseCmd} {sub1}";
            idx++;

            if ((baseCmd is "npm run" or "pnpm run" or "yarn run") && idx < parts.Length && IsSubcommandToken(parts[idx]))
            {
                baseCmd = $"{baseCmd} {parts[idx].ToLowerInvariant()}";
                idx++;
            }
        }
        else if (baseCmd == "rm" && idx < parts.Length && parts[idx].StartsWith('-'))
        {
            // Keep rm flags as required flags (e.g. rm -rf)
        }
        else if (KnownSubcommandParents.Contains(baseCmd) && parts.Length == 1)
        {
            // Bare binary like `docker` or `git` — allow `docker` / `sudo`, reject bare `go` (too noisy as English word)
            if (baseCmd is "go" or "node")
                return false;
        }

        var flags = new List<string>();
        for (int i = idx; i < parts.Length; i++)
        {
            var p = parts[i].Trim(',', ';', ')');
            if (p.StartsWith('-') && p.Length >= 2 && !p.Contains('<') && !p.Contains('>'))
            {
                // Normalize --flag=value -> --flag
                var eq = p.IndexOf('=');
                var flag = eq > 0 ? p[..eq] : p;
                if (!flags.Contains(flag, StringComparer.OrdinalIgnoreCase))
                    flags.Add(flag);
            }
        }

        anchor = new RuleAnchor
        {
            Kind = "command",
            Value = baseCmd,
            RequiredFlags = flags
        };
        return true;
    }

    private static bool IsSubcommandToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.StartsWith('-') || token.Contains('<') || token.Contains('/') || token.Contains('\\') || token.Contains('.'))
            return false;
        return SubcommandRegex().IsMatch(token);
    }

    private static bool IsCustomCommandBinary(string rawBinary, string strippedBinary)
    {
        if (string.IsNullOrWhiteSpace(strippedBinary) || strippedBinary.Length < 3 || strippedBinary.Length > 80)
            return false;
        if (rawBinary.StartsWith('-') || strippedBinary.Contains('<') || strippedBinary.Contains('>'))
            return false;

        // Script invocations (./scripts/foo.ps1, deploy.sh, build.bat, etc.)
        if (rawBinary.StartsWith("./", StringComparison.Ordinal) ||
            rawBinary.StartsWith(".\\", StringComparison.Ordinal) ||
            strippedBinary.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) ||
            strippedBinary.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) ||
            strippedBinary.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
            strippedBinary.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Custom CLI binaries with hyphen/underscore (e.g. legacy-verify-tool, my_linter)
        if ((strippedBinary.Contains('-') || strippedBinary.Contains('_')) &&
            strippedBinary.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            return char.IsLetter(strippedBinary[0]);
        }

        return false;
    }

    private static bool IsValidPathAnchor(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || normalizedPath.Length < 4 || normalizedPath.Length > 120)
            return false;
        if (normalizedPath.Contains('<') || normalizedPath.Contains('>') || normalizedPath.Contains(' '))
            return false;
        if (normalizedPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        var ext = Path.GetExtension(normalizedPath);
        if (!string.IsNullOrEmpty(ext) && KnownFileExtensions.Contains(ext))
        {
            // Reject bare wildcard-only like "*.md" unless directory-qualified
            var fileName = Path.GetFileName(normalizedPath);
            if (fileName.StartsWith('*') && !normalizedPath.Contains('/'))
                return false;
            return true;
        }

        if (normalizedPath.Contains('/') && !normalizedPath.StartsWith('/') &&
            (normalizedPath.StartsWith(".github/", StringComparison.OrdinalIgnoreCase) ||
             normalizedPath.StartsWith(".agents/", StringComparison.OrdinalIgnoreCase) ||
             normalizedPath.StartsWith("src/", StringComparison.OrdinalIgnoreCase) ||
             normalizedPath.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase) ||
             normalizedPath.StartsWith("docs/", StringComparison.OrdinalIgnoreCase) ||
             normalizedPath.StartsWith("otel-collector/", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool IsMeaningfulCodeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 4 || token.Length > 64)
            return false;
        if (token.Contains(' '))
            return false;
        if (GenericCodeTokenStopwords.Contains(token))
            return false;
        if (token.All(char.IsDigit))
            return false;

        // Require at least one structural/identifier signal (flag, camelCase, PascalCase, underscore, =, ., :, brackets, or >= 6 ASCII ident chars)
        bool hasStructuralChar = token.StartsWith("--", StringComparison.Ordinal) ||
                                 token.Contains('_') ||
                                 token.Contains('=') ||
                                 token.Contains('.') ||
                                 token.Contains("::", StringComparison.Ordinal) ||
                                 token.Contains('[') ||
                                 HasMixedCaseIdentifier(token);
        return hasStructuralChar;
    }

    private static bool HasMixedCaseIdentifier(string token)
    {
        bool hasUpper = false;
        bool hasLower = false;
        foreach (var ch in token)
        {
            if (char.IsUpper(ch)) hasUpper = true;
            else if (char.IsLower(ch)) hasLower = true;
            if (hasUpper && hasLower) return true;
        }
        return false;
    }

    private static List<string> SplitIntoClauses(string line)
    {
        var parts = ClauseSplitRegex().Split(line);
        var list = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            var trimmed = p.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
                list.Add(trimmed);
        }
        return list.Count > 0 ? list : [line];
    }

    private static string DetectPolarity(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "guidance";

        foreach (var marker in ProhibitedMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return "prohibited";
        }

        foreach (var marker in MandatoryMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return "mandatory";
        }

        return "guidance";
    }

    private static int ParseFrontmatterStartLine(string[] lines, out string? applyTo)
    {
        applyTo = null;
        if (lines.Length == 0 || lines[0].Trim() != "---")
            return 0;

        for (int i = 1; i < Math.Min(lines.Length, 40); i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed is "---" or "...")
                return i + 1;

            var colon = trimmed.IndexOf(':');
            if (colon > 0)
            {
                var key = trimmed[..colon].Trim();
                if (key.Equals("applyTo", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("apply_to", StringComparison.OrdinalIgnoreCase))
                {
                    applyTo = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
                }
            }
        }

        return 0;
    }

    private static string ResolveDeliveryMode(string kind, string? applyTo)
    {
        if (kind is "copilot-instructions" or "agents-instructions")
            return "always_loaded";
        if (kind == "instructions")
        {
            if (string.IsNullOrWhiteSpace(applyTo)) return "always_loaded";
            var parts = applyTo.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length == 0 || parts.Any(p => BroadApplyToGlobs.Contains(p))
                ? "always_loaded"
                : "conditional_auto";
        }
        return "on_demand";
    }

    private static bool IsStructuralNonRuleLine(string trimmed)
    {
        if (trimmed.StartsWith("<!--", StringComparison.Ordinal) || trimmed.EndsWith("-->", StringComparison.Ordinal))
            return true;
        if (trimmed is "---" or "***" or "___")
            return true;
        if (TableSeparatorRegex().IsMatch(trimmed))
            return true;
        return false;
    }

    private static string StripLeadingMarkdownDecoration(string trimmed)
    {
        var s = trimmed;
        while (s.StartsWith('>'))
            s = s[1..].TrimStart();
        s = ListBulletRegex().Replace(s, string.Empty).Trim();
        if (s.StartsWith("[ ] ", StringComparison.Ordinal) || s.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase))
            s = s[4..].Trim();
        return s;
    }

    private static string NormalizePathValue(string raw)
    {
        var s = raw.Trim().Trim('"', '\'', '(', ')', '[', ']', ',', ';', '。', '、');
        s = s.Replace('\\', '/');
        while (s.Contains("//", StringComparison.Ordinal))
            s = s.Replace("//", "/", StringComparison.Ordinal);
        if (s.StartsWith("./", StringComparison.Ordinal))
            s = s[2..];
        return s.TrimEnd('/');
    }

    private static string NormalizeSearchText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = raw.Replace("\\\\", "/").Replace('\\', '/');
        return WhitespaceRegex().Replace(s, " ");
    }

    private static bool MatchesToolName(string actualToolName, string anchorTool)
    {
        if (string.IsNullOrWhiteSpace(actualToolName))
            return false;
        if (actualToolName.Equals(anchorTool, StringComparison.OrdinalIgnoreCase))
            return true;
        return anchorTool.Length >= 6 &&
               actualToolName.Contains(anchorTool, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsCommand(string normalizedText, string command)
    {
        if (string.IsNullOrEmpty(normalizedText) || string.IsNullOrEmpty(command))
            return false;

        int idx = 0;
        while ((idx = normalizedText.IndexOf(command, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = idx == 0 || !IsWordChar(normalizedText[idx - 1]);
            int end = idx + command.Length;
            bool rightOk = end >= normalizedText.Length || !IsWordChar(normalizedText[end]);
            if (leftOk && rightOk)
                return true;
            idx = end;
        }
        return false;
    }

    private static bool ContainsFlag(string normalizedText, string flag)
    {
        int idx = 0;
        while ((idx = normalizedText.IndexOf(flag, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = idx == 0 || !IsWordChar(normalizedText[idx - 1]);
            int end = idx + flag.Length;
            bool rightOk = end >= normalizedText.Length ||
                           normalizedText[end] == '=' ||
                           !IsWordChar(normalizedText[end]);
            if (leftOk && rightOk)
                return true;
            idx = end;
        }
        return false;
    }

    private static bool ContainsPathReference(string normalizedText, string pathAnchor)
    {
        if (string.IsNullOrEmpty(normalizedText) || string.IsNullOrEmpty(pathAnchor))
            return false;

        if (ContainsToken(normalizedText, pathAnchor))
            return true;

        // Also match unique filename basename when anchor includes a directory prefix
        if (pathAnchor.Contains('/'))
        {
            var baseName = Path.GetFileName(pathAnchor);
            if (!string.IsNullOrEmpty(baseName) &&
                baseName.Length >= 8 &&
                !GenericFileBasenames.Contains(baseName) &&
                ContainsToken(normalizedText, baseName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsToken(string normalizedText, string token)
    {
        if (string.IsNullOrEmpty(normalizedText) || string.IsNullOrEmpty(token))
            return false;

        int idx = 0;
        while ((idx = normalizedText.IndexOf(token, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = idx == 0 || !IsWordChar(normalizedText[idx - 1]);
            int end = idx + token.Length;
            bool rightOk = end >= normalizedText.Length || !IsWordChar(normalizedText[end]);
            if (leftOk && rightOk)
                return true;
            idx = end;
        }
        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool IsMentionedWithNegation(string rawContent, string token)
    {
        int idx = rawContent.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return true;

        int start = Math.Max(0, idx - 40);
        int end = Math.Min(rawContent.Length, idx + token.Length + 40);
        var window = rawContent[start..end];
        return NegationContextWords.Any(w => window.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractWindow(string text, string anchor, int maxLen)
    {
        var idx = text.IndexOf(anchor, StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || text.Length <= maxLen)
            return TextSafety.Truncate(text, maxLen) ?? string.Empty;

        int half = Math.Max(20, (maxLen - anchor.Length) / 2);
        int start = Math.Max(0, idx - half);
        int len = Math.Min(maxLen, text.Length - start);
        var slice = text.Substring(start, len);
        return (start > 0 ? "..." : string.Empty) + slice + (start + len < text.Length ? "..." : string.Empty);
    }

    [GeneratedRegex(@"^(?:[-*+]\s+|\d+[.)]\s+)")]
    private static partial Regex ListBulletRegex();

    [GeneratedRegex(@"^\|?[\s:\-]+\|[\s:\-|]+$")]
    private static partial Regex TableSeparatorRegex();

    [GeneratedRegex(@"`(?<code>[^`\r\n]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[、。;；]|(?<=を使わず|使わずに|使用せず|利用せず|ではなくて|ではなく)|(?=\b(?:instead of|rather than)\b)|\s+but\s+", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseSplitRegex();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_-]{1,24}$")]
    private static partial Regex SubcommandRegex();

    [GeneratedRegex(@"\b(?:dotnet|npm|pnpm|yarn|npx|git|gh|pytest|cargo|go|docker|kubectl|helm|terraform|msbuild)\s+[a-zA-Z0-9_-]+(?:\s+--?[a-zA-Z0-9_-]+){0,3}", RegexOptions.IgnoreCase)]
    private static partial Regex PlainCommandRegex();

    [GeneratedRegex(@"(?:(?:\.github|\.agents|src|scripts|docs|otel-collector)/[A-Za-z0-9._/\-]+|\b(?:SKILL\.md|AGENTS\.md|copilot-instructions\.md|appsettings(?:\.[A-Za-z0-9]+)?\.json)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex PlainPathRegex();

    private sealed record AnchorSpec(RuleAnchor Anchor, string ClausePolarity);

    private sealed record ExtractedRule(
        string RuleId,
        string RelativePath,
        string AssetKind,
        int LineNumber,
        string? SectionHeading,
        string RawLine,
        string Polarity,
        List<AnchorSpec> AnchorSpecs);

    private sealed record PreparedToolCall(
        ToolCallRecord Record,
        string? TraceId,
        string NormalizedArgs,
        string NormalizedResult);

    private sealed record PreparedAssistantMessage(
        string? TraceId,
        string StartTimeUtc,
        string RawContent,
        string NormalizedContent);

    private sealed record PreparedSession(
        string SessionId,
        List<PreparedToolCall> Tools,
        List<PreparedAssistantMessage> AssistantMessages);
}
