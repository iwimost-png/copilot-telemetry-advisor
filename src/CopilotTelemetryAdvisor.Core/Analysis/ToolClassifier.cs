using System.Text.Json;
using System.Text.RegularExpressions;

namespace CopilotTelemetryAdvisor.Core.Analysis;

/// <summary>
/// Classifies tool invocations into MCP / Skill / Built-in categories and extracts
/// optional repository metadata from existing span attributes without modifying the SQLite schema.
/// </summary>
public static class ToolClassifier
{
    public const string CategoryMcp = "MCP";
    public const string CategorySkill = "Skill";
    public const string CategoryBuiltIn = "Built-in";

    private static readonly string[] RepositoryAttributeKeys =
    [
        "github.copilot.git.repository",
        "copilot_chat.repo.remote_url",
        "vcs.repository.name",
        "github.repository",
        "git.repository",
        "repository.name",
        "repository",
        "repo",
        "workspace.name",
        "project.name"
    ];

    public static string ClassifyTool(string? toolName, string? attributesJson = null)
    {
        if (!string.IsNullOrWhiteSpace(attributesJson))
        {
            var attrs = ParseAttributesMap(attributesJson);
            if (attrs is not null)
            {
                if (attrs.TryGetValue("gen_ai.tool.type", out var toolType))
                {
                    if (toolType.Contains("mcp", StringComparison.OrdinalIgnoreCase))
                        return CategoryMcp;
                    if (toolType.Contains("skill", StringComparison.OrdinalIgnoreCase))
                        return CategorySkill;
                }

                if (attrs.ContainsKey("mcp.server.name") || attrs.ContainsKey("mcp.server") || attrs.ContainsKey("gen_ai.mcp.server"))
                    return CategoryMcp;

                if (attrs.ContainsKey("copilot.skill.name") || attrs.ContainsKey("skill.name") || attrs.ContainsKey("gen_ai.skill.name"))
                    return CategorySkill;
            }
        }

        if (string.IsNullOrWhiteSpace(toolName))
            return CategoryBuiltIn;

        var name = toolName.Trim();
        var lower = name.ToLowerInvariant();

        if (lower.StartsWith("mcp_", StringComparison.Ordinal) ||
            lower.StartsWith("mcp-", StringComparison.Ordinal) ||
            lower.StartsWith("mcp.", StringComparison.Ordinal) ||
            lower.StartsWith("mcp/", StringComparison.Ordinal) ||
            lower.StartsWith("mcp:", StringComparison.Ordinal) ||
            lower.Contains("::", StringComparison.Ordinal))
        {
            return CategoryMcp;
        }

        if (lower.StartsWith("skill_", StringComparison.Ordinal) ||
            lower.StartsWith("skill-", StringComparison.Ordinal) ||
            lower.StartsWith("skill.", StringComparison.Ordinal) ||
            lower.StartsWith("skill/", StringComparison.Ordinal) ||
            lower.StartsWith("skill:", StringComparison.Ordinal) ||
            lower is "skill" or "use_skill" or "run_skill" or "invoke_skill" or "load_skill" or "read_skill" ||
            lower.Contains("_skill", StringComparison.Ordinal) ||
            lower.Contains("-skill", StringComparison.Ordinal))
        {
            return CategorySkill;
        }

        return CategoryBuiltIn;
    }

    public static string? ExtractRepository(string? attributesJson)
    {
        if (string.IsNullOrWhiteSpace(attributesJson))
            return null;

        var attrs = ParseAttributesMap(attributesJson);
        if (attrs is null || attrs.Count == 0)
            return null;

        foreach (var key in RepositoryAttributeKeys)
        {
            if (attrs.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }

        return null;
    }

    public static bool HasConfiguredRepositoryAllowlist(IReadOnlyList<string>? allowedRepositories)
    {
        if (allowedRepositories is null || allowedRepositories.Count == 0)
            return false;

        foreach (var entry in allowedRepositories)
        {
            if (!string.IsNullOrWhiteSpace(entry))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Normalizes a Git remote URL or repository identifier into a canonical slash-separated form
    /// (e.g. "https://github.com/org/repo.git" or "git@github.com:org/repo.git" -> "github.com/org/repo").
    /// </summary>
    public static string NormalizeRepositoryIdentifier(string value)
    {
        var s = value.Trim();
        if (s.Length == 0)
            return string.Empty;

        // Strip URL scheme (https://, http://, ssh://, git://)
        var schemeIdx = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx > 0)
        {
            s = s[(schemeIdx + 3)..];
        }

        // Strip userinfo (e.g. "git@", "user:token@")
        var slashIdx = s.IndexOf('/');
        var atIdx = s.IndexOf('@');
        if (atIdx >= 0 && (slashIdx < 0 || atIdx < slashIdx))
        {
            s = s[(atIdx + 1)..];
        }

        // Convert SCP-style "host:owner/repo" to "host/owner/repo"
        slashIdx = s.IndexOf('/');
        var colonIdx = s.IndexOf(':');
        if (colonIdx > 0 && (slashIdx < 0 || colonIdx < slashIdx))
        {
            // Keep port if followed solely by digits before slash, otherwise treat as SCP path separator
            var afterColon = slashIdx > colonIdx ? s[(colonIdx + 1)..slashIdx] : s[(colonIdx + 1)..];
            bool isPort = afterColon.Length > 0 && afterColon.All(char.IsDigit);
            if (!isPort)
            {
                s = string.Concat(s.AsSpan(0, colonIdx), "/", s.AsSpan(colonIdx + 1));
            }
        }

        s = s.Replace('\\', '/').Trim().Trim('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            s = s[..^4].TrimEnd('/');
        }

        return s;
    }

    /// <summary>
    /// Returns true if <paramref name="repository"/> matches any configured allowlist pattern,
    /// or if the allowlist is empty/unset.
    /// </summary>
    public static bool MatchesAllowedRepositories(
        string? repository,
        IReadOnlyList<string>? allowedRepositories)
    {
        if (!HasConfiguredRepositoryAllowlist(allowedRepositories))
            return true;

        if (string.IsNullOrWhiteSpace(repository))
            return false;

        var normalizedRepo = NormalizeRepositoryIdentifier(repository);
        if (normalizedRepo.Length == 0)
            return false;

        // Path portion after host (e.g. "github.com/org/repo" -> "org/repo") for shorthand pattern matching
        string? repoWithoutHost = null;
        var firstSlash = normalizedRepo.IndexOf('/');
        if (firstSlash > 0 && normalizedRepo.AsSpan(0, firstSlash).Contains('.'))
        {
            repoWithoutHost = normalizedRepo[(firstSlash + 1)..];
        }

        foreach (var rawPattern in allowedRepositories!)
        {
            if (string.IsNullOrWhiteSpace(rawPattern))
                continue;

            var pattern = NormalizeRepositoryIdentifier(rawPattern);
            if (pattern.Length == 0)
                continue;

            if (pattern.Contains('*') || pattern.Contains('?'))
            {
                if (IsGlobMatch(normalizedRepo, pattern))
                    return true;

                if (repoWithoutHost is not null && IsGlobMatch(repoWithoutHost, pattern))
                    return true;

                continue;
            }

            if (string.Equals(normalizedRepo, pattern, StringComparison.OrdinalIgnoreCase))
                return true;

            // Boundary-safe suffix match so "org/repo" or "repo" matches "github.com/org/repo"
            if (normalizedRepo.EndsWith("/" + pattern, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsGlobMatch(string input, string globPattern)
    {
        var regexPattern = "^" + Regex.Escape(globPattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return Regex.IsMatch(input, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static Dictionary<string, string>? ParseAttributesMap(string? attributesJson)
    {
        if (string.IsNullOrWhiteSpace(attributesJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(attributesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.GetRawText();
            }

            return dict;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
