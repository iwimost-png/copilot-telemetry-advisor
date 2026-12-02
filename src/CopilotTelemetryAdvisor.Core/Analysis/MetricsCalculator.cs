namespace CopilotTelemetryAdvisor.Core.Analysis;

public static class MetricsCalculator
{
    /// <summary>
    /// Computes token-weighted cache hit rate:
    /// SUM(cache_read_input_tokens) / SUM(input_tokens) * 100.
    /// Never uses an unweighted simple average across turns or sessions.
    /// </summary>
    public static double ComputeWeightedCacheHitRatePct(long totalCacheReadInputTokens, long totalInputTokens)
    {
        if (totalInputTokens <= 0 || totalCacheReadInputTokens <= 0)
            return 0.0;

        return Math.Round((double)totalCacheReadInputTokens / totalInputTokens * 100.0, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Classifies a model name into "high", "standard", "light", or "unknown".
    /// Uses longest-match substring precedence so specific names (e.g. "o3-mini", "gpt-5-pro")
    /// take priority over shorter prefixes ("o3", "gpt-5").
    /// </summary>
    public static string ResolveModelTier(string? modelName, IReadOnlyDictionary<string, string> tierRules)
    {
        if (string.IsNullOrWhiteSpace(modelName) || tierRules.Count == 0)
            return "unknown";

        string? bestTier = null;
        int bestMatchLen = -1;

        foreach (var (pattern, tier) in tierRules)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            if (modelName.Contains(pattern, StringComparison.OrdinalIgnoreCase) && pattern.Length > bestMatchLen)
            {
                bestMatchLen = pattern.Length;
                bestTier = tier.Trim().ToLowerInvariant();
            }
        }

        return bestTier ?? "standard";
    }
}
