using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CopilotTelemetryAdvisor.Core.Reporting;

/// <summary>
/// Strict XSS-safe Markdown-to-HTML renderer with zero third-party dependencies.
/// All raw HTML in the Markdown source is HTML-encoded (never interpreted as executable tags),
/// and links are strictly restricted to http/https schemes (rejecting javascript:, data:, etc.).
/// </summary>
public static partial class SafeMarkdownRenderer
{
    public static string Render(string? markdown, bool allowExternalLinks = true)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;

        var normalized = markdown
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\u0001", string.Empty, StringComparison.Ordinal)
            .Replace("\u0002", string.Empty, StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(normalized.Length + 256);

        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            // 1. Fenced code block (``` or ~~~)
            if (TryParseFenceStart(trimmed, out char fenceChar, out int fenceLen, out var lang))
            {
                i++;
                var codeLines = new List<string>();
                while (i < lines.Length)
                {
                    var closeTrimmed = lines[i].Trim();
                    if (IsFenceEnd(closeTrimmed, fenceChar, fenceLen))
                    {
                        i++;
                        break;
                    }
                    codeLines.Add(lines[i]);
                    i++;
                }

                RenderCodeBlock(sb, lang, codeLines);
                continue;
            }

            // 2. Horizontal rule (---, ***, ___)
            if (IsHorizontalRule(trimmed))
            {
                sb.AppendLine("<hr />");
                i++;
                continue;
            }

            // 3. ATX Heading (# .. ######)
            if (TryParseHeading(trimmed, out int level, out var headingText))
            {
                sb.Append('<').Append('h').Append(level).Append('>');
                sb.Append(RenderInline(headingText, allowExternalLinks));
                sb.Append("</h").Append(level).AppendLine(">");
                i++;
                continue;
            }

            // 4. Blockquote (> ...)
            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    var q = lines[i].TrimStart();
                    q = q.Length > 1 && q[1] == ' ' ? q[2..] : q[1..];
                    quoteLines.Add(q);
                    i++;
                }
                sb.AppendLine("<blockquote>");
                sb.Append(Render(string.Join("\n", quoteLines), allowExternalLinks));
                sb.AppendLine("</blockquote>");
                continue;
            }

            // 5. GFM Table (header row + separator row)
            if (i + 1 < lines.Length && LooksLikeTableRow(trimmed) && IsTableSeparator(lines[i + 1].Trim()))
            {
                var headers = SplitTableCells(trimmed);
                var alignments = ParseTableAlignments(lines[i + 1].Trim(), headers.Count);
                i += 2;
                var rows = new List<List<string>>();
                while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && LooksLikeTableRow(lines[i].Trim()))
                {
                    rows.Add(SplitTableCells(lines[i].Trim()));
                    i++;
                }

                RenderTable(sb, headers, alignments, rows, allowExternalLinks);
                continue;
            }

            // 6. Unordered or Ordered List
            if (TryParseListItem(line, out bool isOrdered, out int baseIndent, out var firstItemText))
            {
                i = RenderList(sb, lines, i, isOrdered, baseIndent, allowExternalLinks);
                _ = firstItemText;
                continue;
            }

            // 7. Paragraph (collect consecutive plain lines until blank line or block starter)
            var paraLines = new List<string> { trimmed };
            i++;
            while (i < lines.Length)
            {
                var nextTrim = lines[i].Trim();
                if (string.IsNullOrEmpty(nextTrim) ||
                    TryParseFenceStart(nextTrim, out _, out _, out _) ||
                    IsHorizontalRule(nextTrim) ||
                    TryParseHeading(nextTrim, out _, out _) ||
                    nextTrim.StartsWith('>') ||
                    TryParseListItem(lines[i], out _, out _, out _) ||
                    (i + 1 < lines.Length && LooksLikeTableRow(nextTrim) && IsTableSeparator(lines[i + 1].Trim())))
                {
                    break;
                }
                paraLines.Add(nextTrim);
                i++;
            }

            sb.Append("<p>");
            for (int p = 0; p < paraLines.Count; p++)
            {
                if (p > 0) sb.Append("<br />");
                sb.Append(RenderInline(paraLines[p], allowExternalLinks));
            }
            sb.AppendLine("</p>");
        }

        return sb.ToString();
    }

    private static int RenderList(StringBuilder sb, string[] lines, int startIndex, bool ordered, int baseIndent, bool allowExternalLinks)
    {
        var tag = ordered ? "ol" : "ul";
        sb.Append('<').Append(tag).AppendLine(">");
        int i = startIndex;

        while (i < lines.Length)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                // Peek ahead: if next non-empty line continues same list at same/greater indent, keep going
                int peek = i + 1;
                while (peek < lines.Length && string.IsNullOrWhiteSpace(lines[peek])) peek++;
                if (peek < lines.Length && TryParseListItem(lines[peek], out bool nextOrdered, out int nextIndent, out _) &&
                    nextIndent >= baseIndent && (nextIndent > baseIndent || nextOrdered == ordered))
                {
                    i = peek;
                    continue;
                }
                break;
            }

            if (!TryParseListItem(lines[i], out bool itemOrdered, out int indent, out var itemText))
            {
                break;
            }

            if (indent < baseIndent)
                break;

            if (indent > baseIndent)
            {
                // Nested sub-list
                i = RenderList(sb, lines, i, itemOrdered, indent, allowExternalLinks);
                continue;
            }

            if (itemOrdered != ordered)
                break;

            if (!ordered && itemText.Length >= 4 && itemText[0] == '[' && itemText[2] == ']' && itemText[3] == ' ' &&
                itemText[1] is ' ' or 'x' or 'X')
            {
                bool isChecked = itemText[1] is 'x' or 'X';
                var checkSpan = isChecked
                    ? "<span class=\"md-check md-check-on\">&#9745;</span> "
                    : "<span class=\"md-check md-check-off\">&#9744;</span> ";
                sb.Append("<li class=\"md-task-item\">").Append(checkSpan).Append(RenderInline(itemText[4..].TrimStart(), allowExternalLinks));
            }
            else
            {
                sb.Append("<li>").Append(RenderInline(itemText, allowExternalLinks));
            }
            i++;

            // Collect indented continuation lines (including nested lists or fenced code inside list item)
            while (i < lines.Length)
            {
                var next = lines[i];
                if (string.IsNullOrWhiteSpace(next))
                    break;

                if (TryParseListItem(next, out bool subOrdered, out int subIndent, out _))
                {
                    if (subIndent > baseIndent)
                    {
                        sb.AppendLine();
                        i = RenderList(sb, lines, i, subOrdered, subIndent, allowExternalLinks);
                        continue;
                    }
                    break;
                }

                int leadingSpaces = CountLeadingSpaces(next);
                var nextTrim = next.Trim();
                if (leadingSpaces >= baseIndent + 2)
                {
                    if (TryParseFenceStart(nextTrim, out char fc, out int fl, out var lang))
                    {
                        i++;
                        var codeLines = new List<string>();
                        while (i < lines.Length)
                        {
                            var closeTrim = lines[i].Trim();
                            if (IsFenceEnd(closeTrim, fc, fl))
                            {
                                i++;
                                break;
                            }
                            codeLines.Add(StripLeadingIndent(lines[i], leadingSpaces));
                            i++;
                        }
                        sb.AppendLine();
                        RenderCodeBlock(sb, lang, codeLines);
                        continue;
                    }

                    sb.Append("<br />").Append(RenderInline(nextTrim, allowExternalLinks));
                    i++;
                    continue;
                }

                break;
            }

            sb.AppendLine("</li>");
        }

        sb.Append("</").Append(tag).AppendLine(">");
        return i;
    }

    private static void RenderCodeBlock(StringBuilder sb, string lang, List<string> codeLines)
    {
        var safeLang = SanitizeLanguageClass(lang);
        bool isDiff = safeLang.Equals("diff", StringComparison.OrdinalIgnoreCase);

        sb.Append("<pre class=\"md-code");
        if (!string.IsNullOrEmpty(safeLang))
            sb.Append(" lang-").Append(safeLang);
        sb.Append("\"><code>");

        if (isDiff)
        {
            for (int idx = 0; idx < codeLines.Count; idx++)
            {
                if (idx > 0) sb.Append('\n');
                var rawLine = codeLines[idx];
                var encoded = WebUtility.HtmlEncode(rawLine);
                if (rawLine.StartsWith('+') && !rawLine.StartsWith("+++", StringComparison.Ordinal))
                    sb.Append("<span class=\"diff-add\">").Append(encoded).Append("</span>");
                else if (rawLine.StartsWith('-') && !rawLine.StartsWith("---", StringComparison.Ordinal))
                    sb.Append("<span class=\"diff-del\">").Append(encoded).Append("</span>");
                else
                    sb.Append(encoded);
            }
        }
        else
        {
            sb.Append(WebUtility.HtmlEncode(string.Join("\n", codeLines)));
        }

        sb.AppendLine("</code></pre>");
    }

    private static void RenderTable(
        StringBuilder sb,
        List<string> headers,
        List<string> alignments,
        List<List<string>> rows,
        bool allowExternalLinks)
    {
        sb.AppendLine("<div class=\"md-table-wrap\"><table class=\"md-table\">");
        sb.AppendLine("<thead><tr>");
        for (int c = 0; c < headers.Count; c++)
        {
            var align = c < alignments.Count ? alignments[c] : "";
            sb.Append(string.IsNullOrEmpty(align) ? "<th>" : $"<th style=\"text-align:{align}\">");
            sb.Append(RenderInline(headers[c], allowExternalLinks));
            sb.Append("</th>");
        }
        sb.AppendLine("</tr></thead>");
        sb.AppendLine("<tbody>");
        foreach (var row in rows)
        {
            sb.Append("<tr>");
            int colCount = Math.Max(headers.Count, row.Count);
            for (int c = 0; c < colCount; c++)
            {
                var cell = c < row.Count ? row[c] : string.Empty;
                var align = c < alignments.Count ? alignments[c] : "";
                sb.Append(string.IsNullOrEmpty(align) ? "<td>" : $"<td style=\"text-align:{align}\">");
                sb.Append(RenderInline(cell, allowExternalLinks));
                sb.Append("</td>");
            }
            sb.AppendLine("</tr>");
        }
        sb.AppendLine("</tbody></table></div>");
    }

    private static string RenderInline(string text, bool allowExternalLinks)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        // Protect inline code spans with null-delimited placeholders first so neither link nor
        // emphasis regexes corrupt code content, while still allowing links whose labels contain code (e.g. [`foo`](https://...)).
        var codeTokens = new List<string>();
        var tokenized = new StringBuilder(text.Length + 16);
        int i = 0;

        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                int ticks = 0;
                while (i + ticks < text.Length && text[i + ticks] == '`') ticks++;
                var delim = new string('`', ticks);
                int closeIdx = text.IndexOf(delim, i + ticks, StringComparison.Ordinal);
                if (closeIdx > i + ticks)
                {
                    var codeInner = text[(i + ticks)..closeIdx].Trim();
                    int idx = codeTokens.Count;
                    codeTokens.Add($"<code>{WebUtility.HtmlEncode(codeInner)}</code>");
                    tokenized.Append('\u0001').Append('C').Append(idx).Append('\u0002');
                    i = closeIdx + ticks;
                    continue;
                }
            }

            tokenized.Append(text[i]);
            i++;
        }

        var rendered = RenderFormattedPlain(tokenized.ToString(), allowExternalLinks);

        if (codeTokens.Count > 0)
        {
            for (int c = 0; c < codeTokens.Count; c++)
            {
                rendered = rendered.Replace($"\u0001C{c}\u0002", codeTokens[c], StringComparison.Ordinal);
            }
        }

        return rendered;
    }

    private static string RenderFormattedPlain(string plain, bool allowExternalLinks)
    {
        // Encode all raw HTML first so NO user-supplied tags can ever survive.
        var encoded = WebUtility.HtmlEncode(plain);

        // Extract safe links into placeholders BEFORE applying emphasis regexes so underscores/asterisks
        // inside href URLs (e.g. https://example.com/my_repo_name) are never mangled into <em> tags.
        var linkTokens = new List<string>();
        encoded = MarkdownLinkRegex().Replace(encoded, match =>
        {
            var label = match.Groups[1].Value;
            var rawUrl = WebUtility.HtmlDecode(match.Groups[2].Value).Trim();
            if (allowExternalLinks && IsSafeHttpUrl(rawUrl))
            {
                var safeHref = WebUtility.HtmlEncode(rawUrl);
                var formattedLabel = ApplyEmphasis(label);
                int idx = linkTokens.Count;
                linkTokens.Add($"<a href=\"{safeHref}\" target=\"_blank\" rel=\"noopener noreferrer\">{formattedLabel}</a>");
                return $"\u0001L{idx}\u0002";
            }

            // Unsafe or disallowed scheme: render label text only (no executable href)
            return label;
        });

        encoded = ApplyEmphasis(encoded);

        if (linkTokens.Count > 0)
        {
            for (int l = 0; l < linkTokens.Count; l++)
            {
                encoded = encoded.Replace($"\u0001L{l}\u0002", linkTokens[l], StringComparison.Ordinal);
            }
        }

        return encoded;
    }

    private static string ApplyEmphasis(string encoded)
    {
        // Bold (**text**)
        encoded = BoldRegex().Replace(encoded, "<strong>$1</strong>");
        // Strikethrough (~~text~~)
        encoded = StrikeRegex().Replace(encoded, "<del>$1</del>");
        // Italic (*text* or _text_)
        encoded = ItalicStarRegex().Replace(encoded, "<em>$1</em>");
        encoded = ItalicUnderscoreRegex().Replace(encoded, "$1<em>$2</em>$3");
        return encoded;
    }

    private static bool IsSafeHttpUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseFenceStart(string trimmed, out char fenceChar, out int fenceLen, out string lang)
    {
        fenceChar = '\0';
        fenceLen = 0;
        lang = string.Empty;

        if (trimmed.Length < 3 || (trimmed[0] != '`' && trimmed[0] != '~'))
            return false;

        char ch = trimmed[0];
        int count = 0;
        while (count < trimmed.Length && trimmed[count] == ch) count++;
        if (count < 3)
            return false;

        var info = trimmed[count..].Trim();
        // Backtick info string cannot contain backticks
        if (ch == '`' && info.Contains('`'))
            return false;

        fenceChar = ch;
        fenceLen = count;
        lang = info.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return true;
    }

    private static bool IsFenceEnd(string trimmed, char fenceChar, int minLen)
    {
        if (trimmed.Length < minLen) return false;
        int count = 0;
        while (count < trimmed.Length && trimmed[count] == fenceChar) count++;
        return count >= minLen && count == trimmed.Length;
    }

    private static bool IsHorizontalRule(string trimmed)
    {
        if (trimmed.Length < 3) return false;
        var compact = trimmed.Replace(" ", "", StringComparison.Ordinal);
        if (compact.Length < 3) return false;
        char c = compact[0];
        return (c is '-' or '*' or '_') && compact.All(ch => ch == c);
    }

    private static bool TryParseHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        if (!trimmed.StartsWith('#')) return false;

        int hashes = 0;
        while (hashes < trimmed.Length && hashes < 6 && trimmed[hashes] == '#') hashes++;
        if (hashes == 0 || hashes >= trimmed.Length || trimmed[hashes] != ' ')
            return false;

        level = hashes;
        var content = trimmed[(hashes + 1)..].Trim();
        // CommonMark: only strip an optional closing '#' sequence if preceded by whitespace (keeps headings like "## C#" intact)
        var withoutTrailingHashes = content.TrimEnd('#');
        if (withoutTrailingHashes.Length < content.Length &&
            (withoutTrailingHashes.Length == 0 || char.IsWhiteSpace(withoutTrailingHashes[^1])))
        {
            content = withoutTrailingHashes.TrimEnd();
        }
        text = content;
        return true;
    }

    private static bool LooksLikeTableRow(string trimmed) =>
        trimmed.Contains('|') && trimmed.Length >= 3;

    private static bool IsTableSeparator(string trimmed)
    {
        if (!trimmed.Contains('|') || !trimmed.Contains('-'))
            return false;

        var cells = SplitTableCells(trimmed);
        if (cells.Count == 0) return false;
        foreach (var cell in cells)
        {
            var c = cell.Trim();
            if (c.Length == 0) return false;
            var stripped = c.Trim(':');
            if (stripped.Length == 0 || !stripped.All(ch => ch == '-'))
                return false;
        }
        return true;
    }

    private static List<string> SplitTableCells(string trimmed)
    {
        var inner = trimmed;
        if (inner.StartsWith('|')) inner = inner[1..];
        if (inner.EndsWith('|') && !inner.EndsWith("\\|", StringComparison.Ordinal)) inner = inner[..^1];

        var cells = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length && inner[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (inner[i] == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(inner[i]);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static List<string> ParseTableAlignments(string separatorRow, int count)
    {
        var cells = SplitTableCells(separatorRow);
        var aligns = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            var c = i < cells.Count ? cells[i].Trim() : string.Empty;
            bool left = c.StartsWith(':');
            bool right = c.EndsWith(':');
            aligns.Add(left && right ? "center" : right ? "right" : left ? "left" : string.Empty);
        }
        return aligns;
    }

    private static bool TryParseListItem(string line, out bool ordered, out int indent, out string text)
    {
        ordered = false;
        indent = CountLeadingSpaces(line);
        text = string.Empty;

        var trimmed = line.TrimStart();
        if (trimmed.Length >= 2 && (trimmed[0] is '-' or '*' or '+') && trimmed[1] == ' ')
        {
            text = trimmed[2..].Trim();
            return true;
        }

        int digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits])) digits++;
        if (digits > 0 && digits + 1 < trimmed.Length && trimmed[digits] == '.' && trimmed[digits + 1] == ' ')
        {
            ordered = true;
            text = trimmed[(digits + 2)..].Trim();
            return true;
        }

        return false;
    }

    private static int CountLeadingSpaces(string line)
    {
        int count = 0;
        foreach (var ch in line)
        {
            if (ch == ' ') count++;
            else if (ch == '\t') count += 2;
            else break;
        }
        return count;
    }

    private static string StripLeadingIndent(string line, int maxSpaces)
    {
        int removed = 0;
        int idx = 0;
        while (idx < line.Length && removed < maxSpaces)
        {
            if (line[idx] == ' ') { removed++; idx++; }
            else if (line[idx] == '\t') { removed += 2; idx++; }
            else break;
        }
        return line[idx..];
    }

    private static string SanitizeLanguageClass(string lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return string.Empty;
        var sb = new StringBuilder(lang.Length);
        foreach (var ch in lang)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)", RegexOptions.None, 250)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*([^\*\n]+)\*\*", RegexOptions.None, 250)]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"~~([^~\n]+)~~", RegexOptions.None, 250)]
    private static partial Regex StrikeRegex();

    [GeneratedRegex(@"(?<!\*)\*([^\*\n]+)\*(?!\*)", RegexOptions.None, 250)]
    private static partial Regex ItalicStarRegex();

    [GeneratedRegex(@"(^|\s)_([^_\n]+)_(\s|[.,!?:;]|$)", RegexOptions.None, 250)]
    private static partial Regex ItalicUnderscoreRegex();
}
