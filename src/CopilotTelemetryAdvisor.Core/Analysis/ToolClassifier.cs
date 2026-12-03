using System.Text.Json;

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
