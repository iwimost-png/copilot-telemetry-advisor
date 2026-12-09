using System.Text.Json;
using System.Text.RegularExpressions;
using CopilotTelemetryAdvisor.Core.Storage;

namespace CopilotTelemetryAdvisor.Core.Analysis;

/// <summary>
/// Deterministic cross-session signal extraction utilities:
/// 1. Normalizes tool error payloads into stable signatures so recurring failures across
///    different sessions/files cluster cleanly ("何度言っても直らないツールエラー").
/// 2. Extracts Skill / Prompt / Agent / Instruction usage signals from tool calls and
///    non-system chat messages without false positives from system prompt catalogs.
/// </summary>
internal static partial class CrossSessionSignalExtractor
{
    private static readonly HashSet<string> GenericErrorTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "error",
        "toolerror",
        "tool_error",
        "exception",
        "failed",
        "failure",
        "command exited with code 1",
        "exitcode1",
        "exit code 1"
    };

    private static readonly HashSet<string> GenericSkillToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "skill", "use_skill", "run_skill", "invoke_skill", "load_skill", "read_skill",
        "use", "run", "invoke", "load", "read", "call", "execute"
    };

    private static readonly string[] SkillAttributeKeys =
    [
        "copilot.skill.name",
        "skill.name",
        "gen_ai.skill.name"
    ];

    private static readonly string[] SkillArgumentJsonKeys =
    [
        "skill",
        "skill_name",
        "skillName",
        "name"
    ];

    public static string NormalizeToolErrorSignature(string? errorType, string? resultExcerpt)
    {
        var cleanErrType = CleanSingleLine(errorType);
        var bestResultLine = PickDiagnosticLine(resultExcerpt);

        string raw;
        if (string.IsNullOrEmpty(bestResultLine))
        {
            raw = string.IsNullOrEmpty(cleanErrType) ? "UNKNOWN_ERROR" : cleanErrType;
        }
        else if (string.IsNullOrEmpty(cleanErrType) ||
                 GenericErrorTypes.Contains(cleanErrType) ||
                 bestResultLine.Contains(cleanErrType, StringComparison.OrdinalIgnoreCase))
        {
            raw = bestResultLine;
        }
        else
        {
            raw = $"{cleanErrType}: {bestResultLine}";
        }

        // Normalize volatile details while preserving compiler/tool error codes and config filenames
        var normalized = IsoTimestampRegex().Replace(raw, "<ts>");
        normalized = GuidRegex().Replace(normalized, "<guid>");
        normalized = WindowsPathRegex().Replace(normalized, "<path>");
        normalized = UnixAbsPathRegex().Replace(normalized, "<path>");
        normalized = RelativeMultiSegmentPathRegex().Replace(normalized, "<path>");
        normalized = LineColParenRegex().Replace(normalized, "(<line>)");
        normalized = LineColColonRegex().Replace(normalized, ":<line>");
        normalized = LineWordNumberRegex().Replace(normalized, "$1 <N>");
        normalized = LongHexRegex().Replace(normalized, "<hex>");
        normalized = WhitespaceRegex().Replace(normalized, " ").Trim();

        if (string.IsNullOrEmpty(normalized))
            return "UNKNOWN_ERROR";

        return TextSafety.Truncate(normalized, 120, "...") ?? "UNKNOWN_ERROR";
    }

    public static IReadOnlyList<(string Identifier, string SignalKind)> ExtractToolCallAssetSignals(ToolCallRecord tc)
    {
        var results = new List<(string Identifier, string SignalKind)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(string identifier, string kind)
        {
            var cleaned = identifier.Trim();
            if (string.IsNullOrEmpty(cleaned)) return;
            var key = $"{kind}\0{cleaned}";
            if (seen.Add(key))
            {
                results.Add((cleaned, kind));
            }
        }

        var category = ToolClassifier.ClassifyTool(tc.ToolName, tc.AttributesJson);
        if (category == ToolClassifier.CategorySkill)
        {
            bool foundSpecificSkill = false;

            // 1. Span attributes (copilot.skill.name, skill.name, gen_ai.skill.name)
            if (!string.IsNullOrWhiteSpace(tc.AttributesJson))
            {
                var attrs = ToolClassifier.ParseAttributesMap(tc.AttributesJson);
                if (attrs is not null)
                {
                    foreach (var key in SkillAttributeKeys)
                    {
                        if (attrs.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                        {
                            AddUnique(val, "skill_tool");
                            foundSpecificSkill = true;
                        }
                    }
                }
            }

            // 2. JSON arguments specifying skill name (e.g. {"skill": "dotnet-test"} or {"name": "deploy"})
            if (!string.IsNullOrWhiteSpace(tc.ArgumentsExcerpt))
            {
                foreach (var skillFromArgs in ExtractSkillNamesFromJsonArgs(tc.ArgumentsExcerpt))
                {
                    AddUnique(skillFromArgs, "skill_tool");
                    foundSpecificSkill = true;
                }
            }

            // 3. Tool name suffix/prefix (e.g. skill_dotnet-test -> dotnet-test)
            var slugFromTool = ExtractSkillSlugFromToolName(tc.ToolName);
            if (!string.IsNullOrEmpty(slugFromTool))
            {
                AddUnique(slugFromTool, "skill_tool");
                foundSpecificSkill = true;
            }

            if (!foundSpecificSkill && !string.IsNullOrWhiteSpace(tc.ToolName))
            {
                AddUnique(tc.ToolName, "skill_tool");
            }
        }

        // 4. Explicit asset file paths in tool arguments (read_file / view_file / get_file / terminal etc.)
        if (!string.IsNullOrWhiteSpace(tc.ArgumentsExcerpt))
        {
            foreach (var assetPath in ExtractAssetPaths(tc.ArgumentsExcerpt))
            {
                AddUnique(assetPath, "file_read");
            }
        }

        return results;
    }

    public static IReadOnlyList<(string Identifier, string SignalKind, string StartTimeUtc)> ExtractChatAssetSignals(
        IReadOnlyList<ChatSpanRecord> chatSpans,
        bool hasToolCallSpans)
    {
        if (chatSpans.Count == 0)
            return [];

        var results = new List<(string Identifier, string SignalKind, string StartTimeUtc)>();
        var seenUserMessages = new HashSet<string>(StringComparer.Ordinal);
        var seenAssistantMessages = new HashSet<string>(StringComparer.Ordinal);

        foreach (var chat in chatSpans)
        {
            if (!string.IsNullOrWhiteSpace(chat.InputMessages))
            {
                var parsedInputs = ChatMessageParser.Parse(chat.InputMessages, isInput: true);
                foreach (var msg in parsedInputs)
                {
                    // Never scan system prompts (which often list all available skills/instructions as a catalog)
                    if (!msg.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var content = msg.Content.Trim();
                    if (string.IsNullOrEmpty(content) || !seenUserMessages.Add(content))
                        continue;

                    var msgSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var assetPath in ExtractAssetPaths(content))
                    {
                        if (msgSeen.Add($"path_mention\0{assetPath}"))
                            results.Add((assetPath, "path_mention", chat.StartTimeUtc));
                    }

                    foreach (Match m in SlashCommandRegex().Matches(content))
                    {
                        var cmd = "/" + m.Groups["cmd"].Value;
                        if (msgSeen.Add($"slash_command\0{cmd}"))
                            results.Add((cmd, "slash_command", chat.StartTimeUtc));
                    }

                    foreach (Match m in AgentMentionRegex().Matches(content))
                    {
                        var agent = "@" + m.Groups["agent"].Value;
                        if (msgSeen.Add($"agent_mention\0{agent}"))
                            results.Add((agent, "agent_mention", chat.StartTimeUtc));
                    }
                }
            }

            if (!hasToolCallSpans && !string.IsNullOrWhiteSpace(chat.OutputMessages))
            {
                var parsedOutputs = ChatMessageParser.Parse(chat.OutputMessages, isInput: false);
                foreach (var msg in parsedOutputs)
                {
                    if (!msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var content = msg.Content.Trim();
                    if (string.IsNullOrEmpty(content) || !seenAssistantMessages.Add(content))
                        continue;

                    var msgSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (Match m in AssistantToolCallRegex().Matches(content))
                    {
                        var toolName = m.Groups["name"].Value.Trim();
                        if (ToolClassifier.ClassifyTool(toolName) == ToolClassifier.CategorySkill)
                        {
                            var slug = ExtractSkillSlugFromToolName(toolName) ?? toolName;
                            if (msgSeen.Add($"skill_tool\0{slug}"))
                                results.Add((slug, "skill_tool", chat.StartTimeUtc));
                        }
                    }

                    if (content.Contains("[tool_call:", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var assetPath in ExtractAssetPaths(content))
                        {
                            if (msgSeen.Add($"file_read\0{assetPath}"))
                                results.Add((assetPath, "file_read", chat.StartTimeUtc));
                        }
                    }
                }
            }
        }

        return results;
    }

    internal static IReadOnlyList<string> ExtractAssetPaths(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var matches = AssetPathRegex().Matches(text);
        if (matches.Count == 0)
            return [];

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in matches)
        {
            var normalized = NormalizeExtractedAssetPath(m.Value);
            if (!string.IsNullOrEmpty(normalized) && seen.Add(normalized))
            {
                results.Add(normalized);
            }
        }
        return results;
    }

    internal static string NormalizeExtractedAssetPath(string rawPath)
    {
        var p = rawPath.Trim().Trim('"', '\'', '`', '(', ')', '[', ']', '<', '>', ',', ';');
        p = p.Replace('\\', '/');
        while (p.Contains("//", StringComparison.Ordinal))
            p = p.Replace("//", "/", StringComparison.Ordinal);
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];

        // Canonicalize absolute/prefixed paths down to repo-relative Copilot asset paths when recognized
        int githubIdx = p.IndexOf(".github/", StringComparison.OrdinalIgnoreCase);
        if (githubIdx >= 0)
            return p[githubIdx..];

        int agentsIdx = p.IndexOf(".agents/", StringComparison.OrdinalIgnoreCase);
        if (agentsIdx >= 0)
            return p[agentsIdx..];

        // Strip drive letter / leading root slash for other paths (e.g. /repo/skills/foo/SKILL.md -> skills/foo/SKILL.md)
        int skillsIdx = p.IndexOf("/skills/", StringComparison.OrdinalIgnoreCase);
        if (skillsIdx >= 0)
            return p[(skillsIdx + 1)..];

        if (p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && p[2] == '/')
            p = p[3..];
        p = p.TrimStart('/');

        return p;
    }

    private static IEnumerable<string> ExtractSkillNamesFromJsonArgs(string argumentsExcerpt)
    {
        var trimmed = argumentsExcerpt.Trim();
        if (!trimmed.StartsWith('{'))
            yield break;

        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(trimmed);
        }
        catch (JsonException)
        {
            yield break;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                yield break;

            foreach (var key in SkillArgumentJsonKeys)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(val) && val.Length <= 120)
                            yield return val;
                    }
                }
            }
        }
    }

    internal static string? ExtractSkillSlugFromToolName(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return null;

        var trimmed = toolName.Trim();
        if (GenericSkillToolNames.Contains(trimmed))
            return null;

        string[] prefixes = ["skill_", "skill-", "skill.", "skill/", "skill:"];
        foreach (var prefix in prefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
            {
                var candidate = trimmed[prefix.Length..].Trim();
                if (!string.IsNullOrEmpty(candidate) && !GenericSkillToolNames.Contains(candidate))
                    return candidate;
            }
        }

        string[] suffixes = ["_skill", "-skill"];
        foreach (var suffix in suffixes)
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > suffix.Length)
            {
                var candidate = trimmed[..^suffix.Length].Trim();
                if (!string.IsNullOrEmpty(candidate) && !GenericSkillToolNames.Contains(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? PickDiagnosticLine(string? resultExcerpt)
    {
        if (string.IsNullOrWhiteSpace(resultExcerpt))
            return null;

        var lines = resultExcerpt
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return null;

        foreach (var line in lines)
        {
            if (DiagnosticLineRegex().IsMatch(line))
                return line;
        }

        return lines[0];
    }

    private static string CleanSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        return WhitespaceRegex().Replace(text, " ").Trim();
    }

    [GeneratedRegex(@"(?:error\s+[A-Z]{2,6}\d+|exception\s*:|error\s*:|\bERR!|\bFATAL\b|\bFAIL\b|mismatch|not found|denied|timed?\s*out|unable to|cannot find|no such file|exit(?:ed)?\s+(?:with\s+)?code\s+\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticLineRegex();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?", RegexOptions.CultureInvariant)]
    private static partial Regex IsoTimestampRegex();

    [GeneratedRegex(@"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"[A-Za-z]:\\[^\s:()""'`<>|,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"/(?:home|Users|tmp|var|opt|workspace|workspaces|mnt|root)/[^\s:()""'`<>|,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnixAbsPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])(?:src|tests|test|lib|packages|app|apps|scripts|docs|client|server)/[^\s:()""'`<>|,;]+\.[A-Za-z0-9]{1,8}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativeMultiSegmentPathRegex();

    [GeneratedRegex(@"\(\d+(?:,\s*\d+)+\)", RegexOptions.CultureInvariant)]
    private static partial Regex LineColParenRegex();

    [GeneratedRegex(@":\d+(?::\d+)+", RegexOptions.CultureInvariant)]
    private static partial Regex LineColColonRegex();

    [GeneratedRegex(@"\b(line|行)\s*\d+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineWordNumberRegex();

    [GeneratedRegex(@"\b(?:0x)?[0-9a-f]{8,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LongHexRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"(?:[A-Za-z]:[\\/]+[^\s""'`<>|,;){}]+|(?:\.?\.?[\\/]+)?[^\s""'`<>|,;():{}]*)?(?:\.github[\\/]+copilot-instructions\.md|(?<![A-Za-z0-9_.-])AGENTS\.md|[^\s""'`<>|,;():{}]+\.(?:instructions|prompt|agent)\.md|(?:[^\s""'`<>|,;():{}]+[\\/]+)?SKILL\.md)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssetPathRegex();

    [GeneratedRegex(@"(?:^|[\s（(「『])/(?<cmd>[a-zA-Z][a-zA-Z0-9_-]{1,63})(?=$|[\s.,:;!?）)」』])", RegexOptions.CultureInvariant)]
    private static partial Regex SlashCommandRegex();

    [GeneratedRegex(@"(?:^|[\s（(「『])@(?<agent>[a-zA-Z][a-zA-Z0-9_-]{1,63})(?=$|[\s,:;!?）)」』])", RegexOptions.CultureInvariant)]
    private static partial Regex AgentMentionRegex();

    [GeneratedRegex(@"\[tool_call:\s*(?<name>[^\]\r\n]+)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssistantToolCallRegex();
}
