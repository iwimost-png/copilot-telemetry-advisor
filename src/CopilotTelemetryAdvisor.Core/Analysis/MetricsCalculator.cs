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
    /// Uses longest-match precedence with token-boundary guards for short patterns (e.g. "o1", "o3")
    /// so specific names (e.g. "o3-mini", "gpt-5-pro") take priority over shorter prefixes and
    /// unrelated names (e.g. "mistral-nemo1") are not falsely matched.
    /// </summary>
    public static string ResolveModelTier(string? modelName, IReadOnlyDictionary<string, string> tierRules)
    {
        if (string.IsNullOrWhiteSpace(modelName) || tierRules.Count == 0)
            return "unknown";

        var normalizedModel = modelName.Trim();
        if (normalizedModel.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            return "unknown";

        string? bestTier = null;
        string? bestPattern = null;
        int bestMatchLen = -1;
        bool bestBoundaryAligned = false;
        int bestTierPriority = -1;

        foreach (var (pattern, tier) in tierRules)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;

            var trimmedPattern = pattern.Trim();
            if (!TryMatchPattern(normalizedModel, trimmedPattern, out bool isBoundaryAligned))
                continue;

            var normalizedTier = tier.Trim().ToLowerInvariant();
            int tierPriority = TierSpecificity(normalizedTier);

            bool isBetter =
                trimmedPattern.Length > bestMatchLen
                || (trimmedPattern.Length == bestMatchLen && isBoundaryAligned && !bestBoundaryAligned)
                || (trimmedPattern.Length == bestMatchLen && isBoundaryAligned == bestBoundaryAligned && tierPriority > bestTierPriority)
                || (trimmedPattern.Length == bestMatchLen && isBoundaryAligned == bestBoundaryAligned && tierPriority == bestTierPriority &&
                    bestPattern is not null && string.Compare(trimmedPattern, bestPattern, StringComparison.OrdinalIgnoreCase) < 0);

            if (isBetter)
            {
                bestMatchLen = trimmedPattern.Length;
                bestBoundaryAligned = isBoundaryAligned;
                bestTierPriority = tierPriority;
                bestPattern = trimmedPattern;
                bestTier = normalizedTier;
            }
        }

        return bestTier ?? "standard";
    }

    private static bool TryMatchPattern(string modelName, string pattern, out bool isBoundaryAligned)
    {
        bool requireStrictBoundary = pattern.Length <= 3 && pattern.All(char.IsLetterOrDigit);
        int searchFrom = 0;
        bool matchedAny = false;
        isBoundaryAligned = false;

        while (searchFrom <= modelName.Length - pattern.Length)
        {
            int idx = modelName.IndexOf(pattern, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                break;

            int end = idx + pattern.Length;
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(modelName[idx - 1]) || !char.IsLetterOrDigit(pattern[0]);
            bool rightOk = end == modelName.Length || !char.IsLetterOrDigit(modelName[end]) || !char.IsLetterOrDigit(pattern[^1]);
            bool aligned = leftOk && rightOk;

            if (aligned)
            {
                isBoundaryAligned = true;
                return true;
            }

            if (!requireStrictBoundary)
            {
                matchedAny = true;
            }

            searchFrom = idx + 1;
        }

        return matchedAny;
    }

    private static int TierSpecificity(string tier) => tier switch
    {
        "light" => 2,
        "high" => 1,
        _ => 0
    };
}
