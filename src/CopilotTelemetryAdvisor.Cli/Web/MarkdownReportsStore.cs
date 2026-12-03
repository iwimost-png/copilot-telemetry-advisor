using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Reporting;
using CopilotTelemetryAdvisor.Core.Security;

namespace CopilotTelemetryAdvisor.Cli.Web;

/// <summary>
/// Read-only safe loader for generated Markdown advice/summary reports inside a configured directory.
/// Prevents path traversal and renders HTML exclusively via <see cref="SafeMarkdownRenderer"/>.
/// </summary>
internal sealed class MarkdownReportsStore
{
    private readonly string _reportsDir;

    public MarkdownReportsStore(string reportsDir)
    {
        _reportsDir = Path.GetFullPath(reportsDir);
    }

    public string ReportsDir => _reportsDir;

    public IReadOnlyList<MarkdownReportSummary> ListReports()
    {
        if (!Directory.Exists(_reportsDir))
            return [];

        return Directory.EnumerateFiles(_reportsDir, "*.md", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .Where(fi => !fi.Name.StartsWith('.'))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .ThenByDescending(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
            .Select(fi => new MarkdownReportSummary
            {
                FileName = fi.Name,
                Kind = ClassifyReportKind(fi.Name),
                LastModifiedUtc = fi.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                SizeBytes = fi.Length
            })
            .ToList();
    }

    public bool TryValidateFileName(string? fileName, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var trimmed = fileName.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.StartsWith('.') || !trimmed.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
            return false;

        var candidate = Path.GetFullPath(Path.Combine(_reportsDir, trimmed));
        var rootWithSep = _reportsDir.EndsWith(Path.DirectorySeparatorChar)
            ? _reportsDir
            : _reportsDir + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;

        fullPath = candidate;
        return true;
    }

    public async Task<MarkdownReportDetail?> ReadReportAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(fullPath))
            return null;

        var fi = new FileInfo(fullPath);
        var raw = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken);
        var redacted = SecretRedactor.RedactNonNull(raw);
        var safeHtml = SafeMarkdownRenderer.Render(redacted, allowExternalLinks: true);

        return new MarkdownReportDetail
        {
            FileName = fi.Name,
            Kind = ClassifyReportKind(fi.Name),
            LastModifiedUtc = fi.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            SizeBytes = fi.Length,
            RenderedHtml = safeHtml,
            RawMarkdown = redacted
        };
    }

    private static string ClassifyReportKind(string fileName)
    {
        if (fileName.StartsWith("advice", StringComparison.OrdinalIgnoreCase))
            return "advice";
        if (fileName.StartsWith("summary", StringComparison.OrdinalIgnoreCase))
            return "summary";
        if (fileName.StartsWith("prompt-preview", StringComparison.OrdinalIgnoreCase))
            return "preview";
        return "markdown";
    }
}
