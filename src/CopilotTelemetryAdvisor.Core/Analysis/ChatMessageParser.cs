using System.Text.Json;
using CopilotTelemetryAdvisor.Core.Models;

namespace CopilotTelemetryAdvisor.Core.Analysis;

/// <summary>
/// Parses OTel GenAI chat message payloads (JSON arrays/objects or raw text fallback)
/// into role-tagged messages for Trace &amp; Chat Viewer display.
/// </summary>
public static class ChatMessageParser
{
    private const int LongSystemThresholdChars = 180;

    public static IReadOnlyList<ParsedChatMessage> Parse(string? raw, bool isInput)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var trimmed = raw.Trim();
        var results = new List<ParsedChatMessage>();

        if (TryParseJsonPayload(trimmed, isInput, results) && results.Count > 0)
            return results;

        // Handle newline-concatenated payloads (e.g., span attributes + span events)
        if (trimmed.Contains('\n'))
        {
            var lines = trimmed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var lineResults = new List<ParsedChatMessage>();
            bool parsedAnyJson = false;
            foreach (var line in lines)
            {
                var before = lineResults.Count;
                if (TryParseJsonPayload(line, isInput, lineResults) && lineResults.Count > before)
                {
                    parsedAnyJson = true;
                }
                else if (!string.IsNullOrWhiteSpace(line))
                {
                    lineResults.Add(CreateMessage(isInput ? "user" : "assistant", line));
                }
            }

            if (parsedAnyJson && lineResults.Count > 0)
                return lineResults;
        }

        return [CreateMessage(isInput ? "user" : "assistant", trimmed)];
    }

    private static bool TryParseJsonPayload(string text, bool isInput, List<ParsedChatMessage> target)
    {
        if (!text.StartsWith('[') && !text.StartsWith('{'))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    CollectMessage(item, isInput, target);
                }
                return target.Count > 0;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                CollectMessage(root, isInput, target);
                return target.Count > 0;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static void CollectMessage(JsonElement item, bool isInput, List<ParsedChatMessage> target)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return;

        if (item.TryGetProperty("message", out var nestedMsg) && nestedMsg.ValueKind == JsonValueKind.Object)
        {
            CollectMessage(nestedMsg, isInput, target);
            return;
        }

        string rawRole = item.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String
            ? roleEl.GetString() ?? string.Empty
            : string.Empty;
        string role = NormalizeRole(rawRole);
        if (role == "unknown")
        {
            if (item.TryGetProperty("tool_call_id", out _))
                role = "tool";
            else if (string.IsNullOrWhiteSpace(rawRole))
                role = isInput ? "user" : "assistant";
        }

        var parts = new List<string>();

        if (item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String &&
            role == "tool")
        {
            var toolName = nameEl.GetString();
            if (!string.IsNullOrWhiteSpace(toolName))
                parts.Add($"[tool: {toolName}]");
        }

        if (item.TryGetProperty("content", out var contentEl))
        {
            CollectContentElement(contentEl, parts);
        }

        if (item.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in partsEl.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                    continue;

                var partType = part.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String
                    ? pt.GetString()
                    : null;

                if (string.Equals(partType, "tool_call", StringComparison.OrdinalIgnoreCase))
                {
                    var toolName = part.TryGetProperty("name", out var tn) && tn.ValueKind == JsonValueKind.String
                        ? tn.GetString()
                        : "tool";
                    var args = part.TryGetProperty("arguments", out var argEl) ? argEl.ToString() : null;
                    parts.Add(string.IsNullOrWhiteSpace(args)
                        ? $"[tool_call: {toolName}]"
                        : $"[tool_call: {toolName}]\n{args}");
                    continue;
                }

                if (string.Equals(partType, "tool_call_response", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(partType, "tool_result", StringComparison.OrdinalIgnoreCase))
                {
                    var resp = part.TryGetProperty("response", out var rEl) ? rEl.ToString()
                        : part.TryGetProperty("result", out var resEl) ? resEl.ToString()
                        : part.TryGetProperty("content", out var cEl) ? cEl.ToString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(resp))
                        parts.Add($"[tool_result]\n{resp}");
                    continue;
                }

                if (part.TryGetProperty("content", out var pc))
                    CollectContentElement(pc, parts);
                else if (part.TryGetProperty("text", out var ptext))
                    CollectContentElement(ptext, parts);
            }
        }

        if (item.TryGetProperty("tool_calls", out var toolCallsEl) && toolCallsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in toolCallsEl.EnumerateArray())
            {
                if (tc.ValueKind != JsonValueKind.Object)
                    continue;

                string? name = null;
                string? args = null;
                if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                {
                    if (fn.TryGetProperty("name", out var fnName) && fnName.ValueKind == JsonValueKind.String)
                        name = fnName.GetString();
                    if (fn.TryGetProperty("arguments", out var fnArgs))
                        args = fnArgs.ValueKind == JsonValueKind.String ? fnArgs.GetString() : fnArgs.GetRawText();
                }
                else
                {
                    if (tc.TryGetProperty("name", out var tcName) && tcName.ValueKind == JsonValueKind.String)
                        name = tcName.GetString();
                    if (tc.TryGetProperty("arguments", out var tcArgs))
                        args = tcArgs.ValueKind == JsonValueKind.String ? tcArgs.GetString() : tcArgs.GetRawText();
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    parts.Add(string.IsNullOrWhiteSpace(args)
                        ? $"[tool_call: {name}]"
                        : $"[tool_call: {name}]\n{args}");
                }
            }
        }

        var combined = string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
        if (!string.IsNullOrEmpty(combined))
        {
            target.Add(CreateMessage(role, combined));
        }
    }

    private static void CollectContentElement(JsonElement el, List<string> target)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s))
                target.Add(s);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in el.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.String)
                {
                    var s = child.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        target.Add(s);
                }
                else if (child.ValueKind == JsonValueKind.Object)
                {
                    if (child.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    {
                        var s = t.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            target.Add(s);
                    }
                    else if (child.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    {
                        var s = c.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            target.Add(s);
                    }
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            target.Add(el.GetRawText());
        }
    }

    private static string NormalizeRole(string rawRole)
    {
        var r = rawRole.Trim().ToLowerInvariant();
        return r switch
        {
            "system" or "developer" => "system",
            "user" or "human" => "user",
            "assistant" or "model" or "ai" => "assistant",
            "tool" or "function" => "tool",
            _ => "unknown"
        };
    }

    private static ParsedChatMessage CreateMessage(string role, string content)
    {
        bool collapse = (role == "system" && content.Length >= LongSystemThresholdChars)
            || (role == "tool" && content.Length >= 400);
        return new ParsedChatMessage
        {
            Role = role,
            Content = content,
            CollapseByDefault = collapse
        };
    }
}
