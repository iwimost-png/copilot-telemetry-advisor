using System.Globalization;
using System.Text.Json;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;

namespace CopilotTelemetryAdvisor.Core.Ingest;

public sealed class OtlpJsonlParser
{
    private static readonly HashSet<string> LargeOrPromotedAttributeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "gen_ai.tool.definitions",
        "gen_ai.input.messages",
        "gen_ai.output.messages",
        "gen_ai.prompt",
        "gen_ai.completion",
        "gen_ai.tool.call.arguments",
        "gen_ai.tool.call.result"
    };

    private readonly IngestOptions _options;

    public OtlpJsonlParser(IngestOptions? options = null)
    {
        _options = options ?? new IngestOptions();
    }

    public IReadOnlyList<ParsedSpan> ParseLine(string jsonLine)
    {
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;
        if (!root.TryGetProperty("resourceSpans", out var resourceSpans) ||
            resourceSpans.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<ParsedSpan>();

        foreach (var rs in resourceSpans.EnumerateArray())
        {
            var resourceAttrs = ExtractAttributes(rs.TryGetProperty("resource", out var resEl) ? resEl : default);
            var serviceName = GetString(resourceAttrs, "service.name");
            var sourceClient = InferSourceClient(serviceName);

            if (!rs.TryGetProperty("scopeSpans", out var scopeSpans) ||
                scopeSpans.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var ss in scopeSpans.EnumerateArray())
            {
                if (!ss.TryGetProperty("spans", out var spans) ||
                    spans.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var spanEl in spans.EnumerateArray())
                {
                    var parsed = ParseSpanElement(spanEl, sourceClient);
                    if (parsed is not null)
                    {
                        results.Add(parsed);
                    }
                }
            }
        }

        return results;
    }

    private ParsedSpan? ParseSpanElement(JsonElement spanEl, string sourceClient)
    {
        var traceId = GetJsonString(spanEl, "traceId");
        var spanId = GetJsonString(spanEl, "spanId");
        if (string.IsNullOrWhiteSpace(traceId) || string.IsNullOrWhiteSpace(spanId))
        {
            return null;
        }

        var parentSpanId = GetJsonString(spanEl, "parentSpanId");
        if (string.IsNullOrWhiteSpace(parentSpanId)) parentSpanId = null;

        var spanName = GetJsonString(spanEl, "name") ?? "unnamed";
        var startNs = ParseUnixNano(spanEl, "startTimeUnixNano");
        var endNs = ParseUnixNano(spanEl, "endTimeUnixNano");
        if (endNs < startNs) endNs = startNs;

        var startUtc = UnixNanoToUtcString(startNs);
        var endUtc = UnixNanoToUtcString(endNs);
        var durationMs = Math.Max(0, (endNs - startNs) / 1_000_000L);

        var (statusCode, statusMessage) = ParseStatus(spanEl);
        var attrs = ExtractAttributes(spanEl);

        var sessionId =
            GetString(attrs, "gen_ai.conversation.id")
            ?? GetString(attrs, "session.id")
            ?? GetString(attrs, "copilot.session.id")
            ?? GetString(attrs, "github.copilot.session.id")
            ?? traceId;

        var operationName = GetString(attrs, "gen_ai.operation.name");
        var providerName = GetString(attrs, "gen_ai.provider.name") ?? GetString(attrs, "gen_ai.system");
        var requestModel = GetString(attrs, "gen_ai.request.model");
        var responseModel = GetString(attrs, "gen_ai.response.model");

        var inputTokens = GetInt64(attrs, "gen_ai.usage.input_tokens")
            ?? GetInt64(attrs, "gen_ai.usage.prompt_tokens");
        var outputTokens = GetInt64(attrs, "gen_ai.usage.output_tokens")
            ?? GetInt64(attrs, "gen_ai.usage.completion_tokens");
        var cacheReadTokens = GetInt64(attrs, "gen_ai.usage.cache_read.input_tokens")
            ?? GetInt64(attrs, "gen_ai.usage.input_tokens.cached")
            ?? GetInt64(attrs, "gen_ai.usage.cached_tokens");
        var cacheCreationTokens = GetInt64(attrs, "gen_ai.usage.cache_creation.input_tokens");

        var finishReasons = GetString(attrs, "gen_ai.response.finish_reasons");

        // Gather chat prompt/completion from span attributes and/or span events
        var (eventPrompts, eventCompletions) = ExtractEventMessages(spanEl);

        var inputMessages = CombineNonEmpty(
            GetString(attrs, "gen_ai.input.messages") ?? GetString(attrs, "gen_ai.prompt"),
            eventPrompts);
        var outputMessages = CombineNonEmpty(
            GetString(attrs, "gen_ai.output.messages") ?? GetString(attrs, "gen_ai.completion"),
            eventCompletions);

        inputMessages = Truncate(inputMessages, _options.MaxMessageLength);
        outputMessages = Truncate(outputMessages, _options.MaxMessageLength);

        ParsedToolCall? toolCall = null;
        var toolName = GetString(attrs, "gen_ai.tool.name");
        if (string.Equals(operationName, "execute_tool", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(toolName) &&
             !string.Equals(operationName, "chat", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(operationName, "invoke_agent", StringComparison.OrdinalIgnoreCase)))
        {
            var resolvedToolName = !string.IsNullOrWhiteSpace(toolName)
                ? toolName
                : InferToolNameFromSpanName(spanName);

            var errorType = GetString(attrs, "error.type");
            var toolErrorFlag = GetString(attrs, "gen_ai.tool.call.error");
            var isError = string.Equals(statusCode, "ERROR", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(errorType)
                || string.Equals(toolErrorFlag, "true", StringComparison.OrdinalIgnoreCase);

            toolCall = new ParsedToolCall
            {
                ToolName = resolvedToolName,
                ToolCallId = GetString(attrs, "gen_ai.tool.call.id"),
                IsError = isError,
                ErrorType = errorType ?? (isError ? Truncate(statusMessage, 200) : null),
                ArgumentsExcerpt = Truncate(GetString(attrs, "gen_ai.tool.call.arguments"), _options.MaxToolExcerptLength),
                ResultExcerpt = Truncate(GetString(attrs, "gen_ai.tool.call.result"), _options.MaxToolExcerptLength)
            };
        }

        // Persist remaining lightweight attributes as JSON (excluding bloated definitions and promoted messages)
        string? remainingAttrsJson = null;
        var filtered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in attrs)
        {
            if (LargeOrPromotedAttributeKeys.Contains(k)) continue;
            filtered[k] = Truncate(v, 500) ?? string.Empty;
        }
        if (filtered.Count > 0)
        {
            remainingAttrsJson = JsonSerializer.Serialize(filtered);
        }

        return new ParsedSpan
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = parentSpanId,
            SessionId = sessionId,
            SourceClient = sourceClient,
            SpanName = spanName,
            OperationName = operationName,
            ProviderName = providerName,
            RequestModel = requestModel,
            ResponseModel = responseModel,
            StartTimeUnixNano = startNs,
            EndTimeUnixNano = endNs,
            StartTimeUtc = startUtc,
            EndTimeUtc = endUtc,
            DurationMs = durationMs,
            StatusCode = statusCode,
            StatusMessage = Truncate(statusMessage, 2000),
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CacheReadInputTokens = cacheReadTokens,
            CacheCreationInputTokens = cacheCreationTokens,
            FinishReasons = finishReasons,
            InputMessages = inputMessages,
            OutputMessages = outputMessages,
            AttributesJson = remainingAttrsJson,
            ToolCall = toolCall
        };
    }

    private static (string? Prompts, string? Completions) ExtractEventMessages(JsonElement spanEl)
    {
        if (!spanEl.TryGetProperty("events", out var eventsEl) ||
            eventsEl.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        var prompts = new List<string>();
        var completions = new List<string>();

        foreach (var ev in eventsEl.EnumerateArray())
        {
            var evName = GetJsonString(ev, "name") ?? string.Empty;
            var evAttrs = ExtractAttributes(ev);

            if (evName.Contains("prompt", StringComparison.OrdinalIgnoreCase) ||
                evName.Contains("user.message", StringComparison.OrdinalIgnoreCase) ||
                evName.Contains("system.message", StringComparison.OrdinalIgnoreCase))
            {
                var content = GetString(evAttrs, "gen_ai.prompt")
                    ?? GetString(evAttrs, "content")
                    ?? GetString(evAttrs, "message");
                if (!string.IsNullOrWhiteSpace(content))
                    prompts.Add(content);
            }
            else if (evName.Contains("completion", StringComparison.OrdinalIgnoreCase) ||
                     evName.Contains("choice", StringComparison.OrdinalIgnoreCase) ||
                     evName.Contains("assistant.message", StringComparison.OrdinalIgnoreCase))
            {
                var content = GetString(evAttrs, "gen_ai.completion")
                    ?? GetString(evAttrs, "content")
                    ?? GetString(evAttrs, "message");
                if (!string.IsNullOrWhiteSpace(content))
                    completions.Add(content);
            }
        }

        return (
            prompts.Count > 0 ? string.Join("\n", prompts) : null,
            completions.Count > 0 ? string.Join("\n", completions) : null);
    }

    private static Dictionary<string, string> ExtractAttributes(JsonElement container)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (container.ValueKind != JsonValueKind.Object ||
            !container.TryGetProperty("attributes", out var attrsEl) ||
            attrsEl.ValueKind != JsonValueKind.Array)
        {
            return map;
        }

        foreach (var kv in attrsEl.EnumerateArray())
        {
            var key = GetJsonString(kv, "key");
            if (string.IsNullOrEmpty(key)) continue;
            if (!kv.TryGetProperty("value", out var valEl)) continue;

            var extracted = ExtractAnyValue(valEl);
            if (extracted is not null)
            {
                map[key] = extracted;
            }
        }

        return map;
    }

    private static string? ExtractAnyValue(JsonElement valEl)
    {
        if (valEl.ValueKind != JsonValueKind.Object)
            return valEl.ValueKind == JsonValueKind.Null ? null : valEl.ToString();

        if (valEl.TryGetProperty("stringValue", out var sv))
            return sv.ValueKind == JsonValueKind.String ? sv.GetString() : sv.ToString();
        if (valEl.TryGetProperty("intValue", out var iv))
            return iv.ValueKind == JsonValueKind.String ? iv.GetString() : iv.GetRawText();
        if (valEl.TryGetProperty("doubleValue", out var dv))
            return dv.ValueKind == JsonValueKind.String ? dv.GetString() : dv.GetRawText();
        if (valEl.TryGetProperty("boolValue", out var bv))
            return bv.ValueKind == JsonValueKind.True ? "true" : bv.ValueKind == JsonValueKind.False ? "false" : bv.GetRawText();
        if (valEl.TryGetProperty("arrayValue", out var av))
            return av.GetRawText();
        if (valEl.TryGetProperty("kvlistValue", out var kv))
            return kv.GetRawText();

        return null;
    }

    private static (string Code, string? Message) ParseStatus(JsonElement spanEl)
    {
        if (!spanEl.TryGetProperty("status", out var statusEl) || statusEl.ValueKind != JsonValueKind.Object)
            return ("UNSET", null);

        string code = "UNSET";
        if (statusEl.TryGetProperty("code", out var codeEl))
        {
            if (codeEl.ValueKind == JsonValueKind.Number && codeEl.TryGetInt32(out var codeNum))
            {
                code = codeNum switch
                {
                    1 => "OK",
                    2 => "ERROR",
                    _ => "UNSET"
                };
            }
            else if (codeEl.ValueKind == JsonValueKind.String)
            {
                var raw = codeEl.GetString() ?? "";
                if (raw.Contains("ERROR", StringComparison.OrdinalIgnoreCase)) code = "ERROR";
                else if (raw.Contains("OK", StringComparison.OrdinalIgnoreCase)) code = "OK";
            }
        }

        var msg = GetJsonString(statusEl, "message");
        if (string.IsNullOrWhiteSpace(msg)) msg = null;
        return (code, msg);
    }

    private static long ParseUnixNano(JsonElement el, string propName)
    {
        if (!el.TryGetProperty(propName, out var prop))
            return 0;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var num))
            return num;

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        return 0;
    }

    private static string UnixNanoToUtcString(long unixNano)
    {
        if (unixNano <= 0)
            return DateTimeOffset.UnixEpoch.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        // 1 tick = 100 nanoseconds
        var ticks = unixNano / 100L;
        var dto = DateTimeOffset.UnixEpoch.AddTicks(ticks);
        return dto.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    private static string InferSourceClient(string? serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return "unknown";
        if (serviceName.Contains("cli", StringComparison.OrdinalIgnoreCase)) return "copilot-cli";
        if (serviceName.Contains("chat", StringComparison.OrdinalIgnoreCase) ||
            serviceName.Contains("vscode", StringComparison.OrdinalIgnoreCase) ||
            serviceName.Contains("copilot", StringComparison.OrdinalIgnoreCase))
            return "vscode-chat";
        return serviceName;
    }

    private static string InferToolNameFromSpanName(string spanName)
    {
        const string prefix = "execute_tool ";
        if (spanName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && spanName.Length > prefix.Length)
            return spanName[prefix.Length..].Trim();
        return spanName;
    }

    private static string? GetJsonString(JsonElement el, string propName)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(propName, out var prop))
            return null;
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : prop.ToString();
    }

    private static string? GetString(Dictionary<string, string> attrs, string key) =>
        attrs.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val) ? val : null;

    private static long? GetInt64(Dictionary<string, string> attrs, string key)
    {
        if (!attrs.TryGetValue(key, out var val)) return null;
        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl))
            return (long)dbl;
        return null;
    }

    private static string? CombineNonEmpty(string? primary, string? secondary)
    {
        if (string.IsNullOrWhiteSpace(primary)) return string.IsNullOrWhiteSpace(secondary) ? null : secondary;
        if (string.IsNullOrWhiteSpace(secondary)) return primary;
        if (primary.Contains(secondary, StringComparison.Ordinal)) return primary;
        return primary + "\n" + secondary;
    }

    private static string? Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLen) return value;
        return value[..maxLen] + "...(truncated)";
    }
}
