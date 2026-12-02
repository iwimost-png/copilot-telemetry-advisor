using System.Text;

namespace CopilotTelemetryAdvisor.Core;

public static class TextSafety
{
    /// <summary>
    /// Slices a string to at most <paramref name="maxLength"/> UTF-16 chars without splitting a surrogate pair.
    /// </summary>
    public static string SafeSlice(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength <= 0)
            return string.Empty;

        if (value.Length <= maxLength)
            return value;

        int len = maxLength;
        if (len > 0 && char.IsHighSurrogate(value[len - 1]))
        {
            len--;
        }

        return len <= 0 ? string.Empty : value[..len];
    }

    public static string? Truncate(string? value, int maxLength, string suffix = "...")
    {
        if (string.IsNullOrEmpty(value))
            return value;

        if (maxLength <= 0)
            return string.Empty;

        if (value.Length <= maxLength)
            return value;

        return SafeSlice(value, maxLength) + suffix;
    }

    /// <summary>
    /// Truncates a string so that the entire result (including <paramref name="suffix"/>) fits within <paramref name="maxTotalLength"/>.
    /// </summary>
    public static string TruncateWithinBudget(string value, int maxTotalLength, string suffix = "...")
    {
        if (string.IsNullOrEmpty(value) || maxTotalLength <= 0)
            return string.Empty;

        if (value.Length <= maxTotalLength)
            return value;

        if (maxTotalLength <= suffix.Length)
            return SafeSlice(value, maxTotalLength);

        return SafeSlice(value, maxTotalLength - suffix.Length) + suffix;
    }

    /// <summary>
    /// Returns a backtick fence strictly longer than any consecutive backtick run in <paramref name="content"/>.
    /// </summary>
    public static string ComputeMarkdownFence(string? content, int minBackticks = 3)
    {
        int maxRun = 0;
        if (!string.IsNullOrEmpty(content))
        {
            int currentRun = 0;
            foreach (char ch in content)
            {
                if (ch == '`')
                {
                    currentRun++;
                    if (currentRun > maxRun) maxRun = currentRun;
                }
                else
                {
                    currentRun = 0;
                }
            }
        }

        return new string('`', Math.Max(minBackticks, maxRun + 1));
    }

    public static string FormatInlineCode(string? value)
    {
        var sanitized = SanitizeInlineMarkdown(value);
        if (string.IsNullOrEmpty(sanitized))
            return "``";

        var fence = ComputeMarkdownFence(sanitized, minBackticks: 1);
        bool needsPad = sanitized.StartsWith('`') || sanitized.EndsWith('`');
        return needsPad ? $"{fence} {sanitized} {fence}" : $"{fence}{sanitized}{fence}";
    }

    public static string EscapeMarkdownTableCell(string? value)
    {
        var sanitized = SanitizeInlineMarkdown(value);
        return sanitized.Replace("|", "\\|", StringComparison.Ordinal);
    }

    public static string SanitizeInlineMarkdown(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length);
        bool prevWasSpace = false;
        foreach (char ch in value.Trim())
        {
            if (ch is '\r' or '\n' or '\t')
            {
                if (!prevWasSpace)
                {
                    sb.Append(' ');
                    prevWasSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevWasSpace = ch == ' ';
            }
        }

        return sb.ToString();
    }
}
