using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CopilotTelemetryAdvisor.Core.Advice;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Reporting;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CopilotTelemetryAdvisor.Cli.Web;

internal sealed record WebServerOptions
{
    public required string DbPath { get; init; }
    public required string ReportsDir { get; init; }
    public string? RepoDir { get; init; }
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 5000;
    public bool OpenBrowser { get; init; }
    public string? TlsCertPath { get; init; }
    public string? TlsKeyPath { get; init; }
    public string TlsMinVersion { get; init; } = "1.3";
    public AnalysisOptions AnalysisOptions { get; init; } = new();
    public AdviceOptions AdviceOptions { get; init; } = new();

    public bool UseHttps => !string.IsNullOrWhiteSpace(TlsCertPath) || !string.IsNullOrWhiteSpace(TlsKeyPath);
}

/// <summary>
/// Lightweight local ASP.NET Core Minimal API host (Part B) bound by default to 127.0.0.1:5000.
/// Queries SQLite strictly via Mode=ReadOnly and serves embedded offline static assets.
/// Optionally serves HTTPS with TLS 1.3 enforcement when PEM certificate/key files are provided.
/// </summary>
internal static class TelemetryWebHost
{
    private const string IndexResource = "CopilotTelemetryAdvisor.Cli.Web.wwwroot.index.html";
    private const string CssResource = "CopilotTelemetryAdvisor.Cli.Web.wwwroot.app.css";
    private const string JsResource = "CopilotTelemetryAdvisor.Cli.Web.wwwroot.app.js";

    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim();
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("127.0.0.1", StringComparison.Ordinal) ||
            h.Equals("::1", StringComparison.Ordinal) ||
            h.Equals("[::1]", StringComparison.Ordinal))
        {
            return true;
        }

        return IPAddress.TryParse(h.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
    }

    public static SslProtocols ResolveSslProtocols(string? tlsMinVersion)
    {
        var normalized = string.IsNullOrWhiteSpace(tlsMinVersion) ? "1.3" : tlsMinVersion.Trim();
        return normalized switch
        {
            "1.3" => SslProtocols.Tls13,
            "1.2" => SslProtocols.Tls13 | SslProtocols.Tls12,
            _ => throw new ArgumentException($"Invalid TLS minimum version '{tlsMinVersion}'. Supported values: '1.3', '1.2'.")
        };
    }

    private static X509Certificate2 LoadServerCertificate(string certPath, string keyPath)
    {
        if (!File.Exists(certPath))
            throw new FileNotFoundException($"TLS certificate file not found: {certPath}", certPath);
        if (!File.Exists(keyPath))
            throw new FileNotFoundException($"TLS private key file not found: {keyPath}", keyPath);

        var cert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        if (OperatingSystem.IsWindows())
        {
            var pfxBytes = cert.Export(X509ContentType.Pkcs12);
            cert.Dispose();
            return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null);
        }

        return cert;
    }

    public static WebApplication BuildApplication(WebServerOptions options)
    {
        var readRepo = new TelemetryReadRepository(options.DbPath);
        var reportsStore = new MarkdownReportsStore(options.ReportsDir);
        var assetScanner = new CopilotAssetScanner(options.AdviceOptions);

        X509Certificate2? serverCert = null;
        SslProtocols sslProtocols = ResolveSslProtocols(options.TlsMinVersion);
        if (options.UseHttps)
        {
            if (string.IsNullOrWhiteSpace(options.TlsCertPath) || string.IsNullOrWhiteSpace(options.TlsKeyPath))
                throw new ArgumentException("Both --tls-cert and --tls-key must be specified together to enable HTTPS.");

            serverCert = LoadServerCertificate(options.TlsCertPath, options.TlsKeyPath);
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var hostForUrl = options.Host.Contains(':') && !options.Host.StartsWith('[')
            ? $"[{options.Host}]"
            : options.Host;
        var scheme = options.UseHttps ? "https" : "http";
        builder.WebHost.UseUrls($"{scheme}://{hostForUrl}:{options.Port}");

        if (serverCert is not null)
        {
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.ConfigureHttpsDefaults(https =>
                {
                    https.ServerCertificate = serverCert;
                    https.SslProtocols = sslProtocols;
                });
            });
        }

        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.WriteIndented = false;
        });

        var app = builder.Build();
        if (serverCert is not null)
        {
            app.Lifetime.ApplicationStopped.Register(serverCert.Dispose);
        }

        // Security headers & safe JSON API error handling on every response
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (ctx.Request.IsHttps)
            {
                ctx.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
            }

            bool isApi = ctx.Request.Path.StartsWithSegments("/api");
            if (isApi)
            {
                ctx.Response.Headers["Cache-Control"] = "no-store";
            }

            try
            {
                await next();
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                // Client disconnected
            }
            catch (Exception ex) when (isApi && !ctx.Response.HasStarted)
            {
                int statusCode = ex is Microsoft.Data.Sqlite.SqliteException or FileNotFoundException
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status500InternalServerError;
                string safeMsg = ex is FileNotFoundException
                    ? "SQLite database file is currently unavailable."
                    : ex is Microsoft.Data.Sqlite.SqliteException sqlEx
                        ? $"Database query error (SQLite code {sqlEx.SqliteErrorCode})."
                        : "Unexpected server error while querying telemetry data.";

                ctx.Response.StatusCode = statusCode;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = safeMsg }, ApiJsonOptions));
            }
        });

        // Embedded offline static assets (zero npm build / zero CDN)
        var indexHtml = LoadEmbeddedText(IndexResource);
        var appCss = LoadEmbeddedText(CssResource);
        var appJs = LoadEmbeddedText(JsResource);
        var chartJs = VendorAssets.GetChartJsScript();

        app.MapGet("/", () => Results.Text(indexHtml, "text/html; charset=utf-8"));
        app.MapGet("/assets/app.css", () => Results.Text(appCss, "text/css; charset=utf-8"));
        app.MapGet("/assets/app.js", () => Results.Text(appJs, "application/javascript; charset=utf-8"));
        app.MapGet("/assets/vendor/chart.umd.min.js", () => Results.Text(chartJs, "application/javascript; charset=utf-8"));

        // Read-only API endpoints
        app.MapGet("/api/meta", async (CancellationToken ct) =>
        {
            var meta = await readRepo.GetMetadataAsync(ct, options.AnalysisOptions.AllowedRepositories);
            bool hasRuleRepo = !string.IsNullOrWhiteSpace(options.RepoDir) && Directory.Exists(options.RepoDir);
            string? repoLabel = hasRuleRepo
                ? Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RepoDir!)))
                : null;

            if (!hasRuleRepo)
            {
                var cached = await TryLoadCachedRuleAttributionAsync(options.ReportsDir, ct);
                if (cached is not null)
                {
                    hasRuleRepo = true;
                    repoLabel = cached.Value.Attribution.RepositoryLabel ?? cached.Value.FileName;
                }
            }

            return Results.Json(meta with
            {
                HasRuleAttributionRepo = hasRuleRepo,
                RuleAttributionRepoLabel = repoLabel
            }, ApiJsonOptions);
        });

        app.MapGet("/api/overview", async (HttpRequest req, CancellationToken ct) =>
        {
            if (!TryParseFilter(req.Query, out var filter, out var err))
                return Results.BadRequest(new { error = err });

            var data = await readRepo.GetOverviewAsync(filter, options.AnalysisOptions, ct);
            return Results.Json(data, ApiJsonOptions);
        });

        app.MapGet("/api/anomalies", async (HttpRequest req, CancellationToken ct) =>
        {
            if (!TryParseFilter(req.Query, out var filter, out var err))
                return Results.BadRequest(new { error = err });

            var rule = req.Query["rule"].FirstOrDefault();
            var sort = req.Query["sort"].FirstOrDefault();
            var dir = req.Query["dir"].FirstOrDefault();
            bool desc = !string.Equals(dir, "asc", StringComparison.OrdinalIgnoreCase);

            var data = await readRepo.GetAnomaliesAsync(filter, options.AnalysisOptions, rule, sort, desc, ct);
            return Results.Json(data, ApiJsonOptions);
        });

        app.MapGet("/api/rule-attribution", async (HttpRequest req, CancellationToken ct) =>
        {
            if (!TryParseFilter(req.Query, out var filter, out var err))
                return Results.BadRequest(new { error = err });

            var fileFilter = req.Query["file"].FirstOrDefault()?.Trim();
            var statusFilter = req.Query["status"].FirstOrDefault()?.Trim();
            var polarityFilter = req.Query["polarity"].FirstOrDefault()?.Trim();
            var queryFilter = req.Query["q"].FirstOrDefault()?.Trim();

            var latestAdvice = reportsStore.ListReports()
                .FirstOrDefault(r => string.Equals(r.Kind, "advice", StringComparison.OrdinalIgnoreCase))
                ?.FileName;

            RuleAttributionReport? attribution = null;
            string source;
            string? sourceDetail;
            string? fromUtc = null;
            string? toUtc = null;

            if (!string.IsNullOrWhiteSpace(options.RepoDir) && Directory.Exists(options.RepoDir))
            {
                var repoLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RepoDir)));
                var assets = await assetScanner.ScanAsync(options.RepoDir, ct);
                var effectiveFilter = filter with { AllowedRepositories = options.AnalysisOptions.AllowedRepositories };
                var (resolvedFrom, resolvedTo, sessions) = await readRepo.GetSessionsForRuleAttributionAsync(effectiveFilter, ct);
                attribution = RuleAttributionAnalyzer.Analyze(assets, sessions, repoLabel, options.AdviceOptions.AssetAudit);
                source = "live-repo";
                sourceDetail = repoLabel;
                fromUtc = resolvedFrom;
                toUtc = resolvedTo;
            }
            else
            {
                var cached = await TryLoadCachedRuleAttributionAsync(options.ReportsDir, ct);
                if (cached is not null)
                {
                    attribution = cached.Value.Attribution;
                    source = "cached-analysis-json";
                    sourceDetail = cached.Value.FileName;
                    fromUtc = cached.Value.FromUtc;
                    toUtc = cached.Value.ToUtc;
                }
                else
                {
                    source = "unavailable";
                    sourceDetail = "serve --repo <対象リポジトリ> を指定するか、analyze --repo <対象リポジトリ> で analysis-*.json を生成すると行別効き目分析を利用できます。";
                }
            }

            if (attribution is null)
            {
                return Results.Json(new RuleAttributionApiResponse
                {
                    Source = source,
                    SourceDetail = sourceDetail,
                    FromUtc = fromUtc,
                    ToUtc = toUtc,
                    LatestAdviceFileName = latestAdvice
                }, ApiJsonOptions);
            }

            var filteredRules = FilterRuleLines(attribution.Rules, fileFilter, statusFilter, polarityFilter, queryFilter);
            return Results.Json(new RuleAttributionApiResponse
            {
                Source = source,
                SourceDetail = sourceDetail,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                LatestAdviceFileName = latestAdvice,
                AnalyzedSessions = attribution.AnalyzedSessions,
                ScannedAssetFiles = attribution.ScannedAssetFiles,
                TotalRules = attribution.TotalRules,
                FollowedRules = attribution.FollowedRules,
                ViolatedRules = attribution.ViolatedRules,
                MixedRules = attribution.MixedRules,
                UnobservedRules = attribution.UnobservedRules,
                SemanticOnlyRules = attribution.SemanticOnlyRules,
                Assets = attribution.Assets,
                Rules = filteredRules
            }, ApiJsonOptions);
        });

        app.MapGet("/api/traces", async (HttpRequest req, CancellationToken ct) =>
        {
            if (!TryParsePeriod(req.Query, out var fromUtc, out var toUtc, out var err))
                return Results.BadRequest(new { error = err });

            var sessionId = req.Query["sessionId"].FirstOrDefault();
            int limit = ParseLimit(req.Query["limit"].FirstOrDefault(), defaultLimit: 50, maxLimit: 200);

            var traces = await readRepo.GetTracesAsync(
                sessionId,
                fromUtc,
                toUtc,
                limit,
                ct,
                options.AnalysisOptions.AllowedRepositories);
            return Results.Json(traces, ApiJsonOptions);
        });

        app.MapGet("/api/traces/{traceId}", async (string traceId, CancellationToken ct) =>
        {
            var detail = await readRepo.GetTraceDetailAsync(traceId, ct);
            if (detail is null)
                return Results.NotFound(new { error = $"Trace '{traceId}' not found." });

            return Results.Json(detail, ApiJsonOptions);
        });

        app.MapGet("/api/search", async (HttpRequest req, CancellationToken ct) =>
        {
            if (!TryParsePeriod(req.Query, out var fromUtc, out var toUtc, out var err))
                return Results.BadRequest(new { error = err });

            var query = req.Query["q"].FirstOrDefault() ?? string.Empty;
            var op = req.Query["op"].FirstOrDefault();
            var session = req.Query["session"].FirstOrDefault();
            int limit = ParseLimit(req.Query["limit"].FirstOrDefault(), defaultLimit: 30, maxLimit: 200);

            SearchFilter? filter = !string.IsNullOrWhiteSpace(session) ||
                                   !string.IsNullOrWhiteSpace(op) ||
                                   fromUtc.HasValue ||
                                   toUtc.HasValue
                ? new SearchFilter
                {
                    SessionId = session,
                    OperationName = op,
                    FromUtc = fromUtc,
                    ToUtc = toUtc
                }
                : null;

            var result = await readRepo.SearchMessagesAsync(query, limit, filter, ct);
            return Results.Json(result, ApiJsonOptions);
        });

        app.MapGet("/api/reports", () =>
        {
            var list = reportsStore.ListReports();
            return Results.Json(list, ApiJsonOptions);
        });

        app.MapGet("/api/reports/{fileName}", async (string fileName, CancellationToken ct) =>
        {
            if (!reportsStore.TryValidateFileName(fileName, out var fullPath))
                return Results.BadRequest(new { error = "Invalid report file name. Only top-level .md files are allowed." });

            var detail = await reportsStore.ReadReportAsync(fullPath, ct);
            if (detail is null)
                return Results.NotFound(new { error = $"Report '{fileName}' not found." });

            return Results.Json(detail, ApiJsonOptions);
        });

        return app;
    }

    private static IReadOnlyList<RuleLineAttribution> FilterRuleLines(
        IReadOnlyList<RuleLineAttribution> rules,
        string? fileFilter,
        string? statusFilter,
        string? polarityFilter,
        string? queryFilter)
    {
        IEnumerable<RuleLineAttribution> query = rules;

        if (!string.IsNullOrWhiteSpace(fileFilter) && !fileFilter.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(r => string.Equals(r.RelativePath, fileFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(statusFilter) && !statusFilter.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (statusFilter.Equals("issues", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(r => r.Status is "violated" or "mixed");
            }
            else
            {
                query = query.Where(r => string.Equals(r.Status, statusFilter, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (!string.IsNullOrWhiteSpace(polarityFilter) && !polarityFilter.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(r => string.Equals(r.Polarity, polarityFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(queryFilter))
        {
            query = query.Where(r =>
                r.RawLine.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) ||
                r.RelativePath.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) ||
                r.RuleId.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) ||
                (r.SectionHeading?.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (r.DiagnosticNote?.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                r.Anchors.Any(a =>
                    a.Value.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) ||
                    a.RequiredFlags.Any(f => f.Contains(queryFilter, StringComparison.OrdinalIgnoreCase))));
        }

        return query.ToList();
    }

    private static async Task<(RuleAttributionReport Attribution, string FileName, string? FromUtc, string? ToUtc)?> TryLoadCachedRuleAttributionAsync(
        string reportsDir,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reportsDir) || !Directory.Exists(reportsDir))
            return null;

        var candidates = Directory.EnumerateFiles(reportsDir, "analysis-*.json", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .ThenByDescending(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
            .Take(8);

        foreach (var file in candidates)
        {
            try
            {
                await using var fs = File.OpenRead(file.FullName);
                var parsed = await JsonSerializer.DeserializeAsync<AnalysisReport>(fs, ApiJsonOptions, ct);
                if (parsed?.RuleAttribution is { TotalRules: > 0 } ra)
                {
                    return (ra, file.Name, parsed.FromUtc, parsed.ToUtc);
                }
            }
            catch
            {
                // Ignore malformed or incompatible JSON files and keep checking older snapshots
            }
        }

        return null;
    }

    public static async Task RunAsync(
        WebServerOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(options.DbPath))
            throw new FileNotFoundException($"SQLite database file not found: {options.DbPath}. Run 'ingest' first.", options.DbPath);

        if (!IsLoopbackHost(options.Host))
        {
            var tlsNote = options.UseHttps
                ? $"HTTPS enabled (min TLS {options.TlsMinVersion})"
                : "HTTP plaintext! Consider specifying --tls-cert and --tls-key to enforce TLS 1.3";
            await stderr.WriteLineAsync($"[WARN] Non-loopback host '{options.Host}' was explicitly requested ({tlsNote}). Conversation contents and tool payloads may be exposed over the network.");
        }

        await using var app = BuildApplication(options);
        await app.StartAsync(cancellationToken);

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        var fallbackScheme = options.UseHttps ? "https" : "http";
        var listeningUrl = addresses?.FirstOrDefault() ?? $"{fallbackScheme}://{options.Host}:{options.Port}";

        await stdout.WriteLineAsync("=== Copilot Telemetry Advisor Web UI (Read-Only) ===");
        await stdout.WriteLineAsync($"Listening URL : {listeningUrl}");
        if (options.UseHttps)
        {
            var tlsLabel = string.Equals(options.TlsMinVersion, "1.2", StringComparison.Ordinal)
                ? "TLS 1.3 preferred / TLS 1.2 compat (min=1.2)"
                : "TLS 1.3 enforced (min=1.3)";
            await stdout.WriteLineAsync($"TLS Policy    : {tlsLabel}");
        }
        await stdout.WriteLineAsync($"SQLite DB     : {Path.GetFullPath(options.DbPath)} (Mode=ReadOnly)");
        await stdout.WriteLineAsync($"Reports Dir   : {Path.GetFullPath(options.ReportsDir)}");
        if (!string.IsNullOrWhiteSpace(options.RepoDir))
        {
            await stdout.WriteLineAsync($"Target Repo   : {Path.GetFullPath(options.RepoDir)}");
        }
        await stdout.WriteLineAsync("Press Ctrl+C to stop.");

        if (options.OpenBrowser)
        {
            TryOpenBrowser(listeningUrl, stderr);
        }

        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal graceful shutdown on Ctrl+C
        }
        finally
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(shutdownCts.Token);
        }
    }

    private static bool TryParseFilter(IQueryCollection query, out TelemetryQueryFilter filter, out string? error)
    {
        filter = new TelemetryQueryFilter();
        if (!TryParsePeriod(query, out var fromUtc, out var toUtc, out error))
            return false;

        filter = new TelemetryQueryFilter
        {
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Model = query["model"].FirstOrDefault(),
            Client = query["client"].FirstOrDefault(),
            Repository = query["repo"].FirstOrDefault()
        };
        return true;
    }

    private static bool TryParsePeriod(
        IQueryCollection query,
        out DateTimeOffset? fromUtc,
        out DateTimeOffset? toUtc,
        out string? error)
    {
        fromUtc = null;
        toUtc = null;
        error = null;

        var daysStr = query["days"].FirstOrDefault();
        var fromStr = query["from"].FirstOrDefault();
        var toStr = query["to"].FirstOrDefault();

        bool hasDays = !string.IsNullOrWhiteSpace(daysStr) && !daysStr.Equals("all", StringComparison.OrdinalIgnoreCase);
        bool hasFrom = !string.IsNullOrWhiteSpace(fromStr);
        bool hasTo = !string.IsNullOrWhiteSpace(toStr);

        if (hasFrom)
        {
            if (!TryParseDate(fromStr!, endOfDayIfDateOnly: false, out var parsedFrom))
            {
                error = $"Invalid 'from' date/time: '{fromStr}'.";
                return false;
            }
            fromUtc = parsedFrom;
        }

        if (hasTo)
        {
            if (!TryParseDate(toStr!, endOfDayIfDateOnly: true, out var parsedTo))
            {
                error = $"Invalid 'to' date/time: '{toStr}'.";
                return false;
            }
            toUtc = parsedTo;
        }

        if (!hasFrom && !hasTo && hasDays)
        {
            if (!int.TryParse(daysStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) || days <= 0 || days > 3650)
            {
                error = $"Invalid 'days' value: '{daysStr}'.";
                return false;
            }
            var now = DateTimeOffset.UtcNow;
            fromUtc = now.AddDays(-days);
            toUtc = now;
        }

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value >= toUtc.Value)
        {
            error = "'from' must be earlier than 'to'.";
            return false;
        }

        return true;
    }

    private static bool TryParseDate(string raw, bool endOfDayIfDateOnly, out DateTimeOffset result)
    {
        var trimmed = raw.Trim();
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var dt = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            result = endOfDayIfDateOnly ? dt.AddDays(1) : dt;
            return true;
        }

        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out result);
    }

    private static int ParseLimit(string? raw, int defaultLimit, int maxLimit)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultLimit;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return Math.Min(parsed, maxLimit);
        return defaultLimit;
    }

    private static string LoadEmbeddedText(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded web asset not found: {resourceName}");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static void TryOpenBrowser(string url, TextWriter stderr)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", url);
            }
            else if (OperatingSystem.IsLinux())
            {
                Process.Start("xdg-open", url);
            }
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"[WARN] Could not automatically open browser ({ex.Message}). Open {url} manually.");
        }
    }
}
