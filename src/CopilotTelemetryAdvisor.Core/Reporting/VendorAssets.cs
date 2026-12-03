using System.Reflection;
using System.Text;

namespace CopilotTelemetryAdvisor.Core.Reporting;

/// <summary>
/// Provides locally bundled third-party assets embedded into the assembly so both
/// single-file HTML reports and the local Web UI operate 100% offline with zero CDN dependencies.
/// </summary>
public static class VendorAssets
{
    private const string ChartJsResourceName = "CopilotTelemetryAdvisor.Core.Assets.vendor.chart.umd.min.js";

    private static readonly Lazy<string> ChartJsSource = new(LoadChartJs);

    public static string ChartJsFileName => "chart.umd.min.js";

    /// <summary>
    /// Returns bundled Chart.js (MIT) source with trailing sourceMappingURL stripped
    /// to prevent offline DevTools 404 warnings while keeping the original file byte-identical on disk.
    /// </summary>
    public static string GetChartJsScript() => ChartJsSource.Value;

    private static string LoadChartJs()
    {
        var assembly = typeof(VendorAssets).Assembly;
        using var stream = assembly.GetManifestResourceStream(ChartJsResourceName)
            ?? throw new InvalidOperationException($"Embedded vendor resource not found: {ChartJsResourceName}");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var raw = reader.ReadToEnd();

        // Strip trailing //# sourceMappingURL=... line to avoid missing .map 404 noise in browsers
        var lines = raw.Split('\n');
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("//# sourceMappingURL=", StringComparison.Ordinal))
                continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(lines[i].TrimEnd('\r'));
        }

        // Extra defense for inline <script> embedding
        return sb.ToString().Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
    }
}
