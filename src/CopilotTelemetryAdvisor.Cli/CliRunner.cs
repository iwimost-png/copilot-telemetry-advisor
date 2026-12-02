using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CopilotTelemetryAdvisor.Core;
using CopilotTelemetryAdvisor.Core.Advice;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Ingest;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Storage;

namespace CopilotTelemetryAdvisor.Cli;

public static class CliRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        string? workingDir = null,
        CancellationToken cancellationToken = default,
        Func<AdviceOptions, ResolvedChatClient>? chatClientFactory = null)
    {
        if (args.Length == 0 || IsTopLevelHelpArg(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        var command = args[0].Trim().ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();
        var baseDir = string.IsNullOrWhiteSpace(workingDir)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(workingDir);

        var options = ConfigurationLoader.Load(baseDir);

        try
        {
            return command switch
            {
                "ingest" => await RunIngestAsync(subArgs, options, baseDir, stdout, stderr, cancellationToken),
                "analyze" => await RunAnalyzeAsync(subArgs, options, baseDir, stdout, stderr, cancellationToken),
                "advise" => await RunAdviseAsync(subArgs, options, baseDir, stdout, stderr, chatClientFactory, cancellationToken),
                "purge" => await RunPurgeAsync(subArgs, options, baseDir, stdout, stderr, cancellationToken),
                "search" => await RunSearchAsync(subArgs, options, baseDir, stdout, stderr, cancellationToken),
                _ => UnknownCommand(command, stderr)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await stderr.WriteLineAsync("[WARN] Operation cancelled.");
            return 130;
        }
        catch (ArgumentException ex)
        {
            await stderr.WriteLineAsync($"[ERROR] Invalid argument: {ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunIngestAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(args, valueFlags: ["--raw-dir", "--db", "--retention-days"], switchFlags: ["--purge-expired", "--vacuum"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var rawDir = ResolvePath(parsed.GetValue("--raw-dir") ?? options.Storage.RawDir, baseDir);
        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var purgeExpired = parsed.HasSwitch("--purge-expired");
        var vacuum = parsed.HasSwitch("--vacuum");
        var retentionFlag = parsed.GetValue("--retention-days");
        var retentionDays = ParsePositiveInt(retentionFlag, options.Storage.RetentionDays, "--retention-days");

        if (!purgeExpired)
        {
            if (vacuum)
                await stderr.WriteLineAsync("[WARN] --vacuum has no effect on 'ingest' unless --purge-expired is also specified.");
            if (!string.IsNullOrWhiteSpace(retentionFlag))
                await stderr.WriteLineAsync("[WARN] --retention-days has no effect on 'ingest' unless --purge-expired is also specified.");
        }

        var repo = new TelemetryRepository(dbPath);
        var ingestService = new JsonlIngestService(repo, options.Ingest);

        var summary = await ingestService.IngestDirectoryAsync(rawDir, cancellationToken);

        await stdout.WriteLineAsync("=== Ingest Summary ===");
        await stdout.WriteLineAsync($"Raw Dir           : {rawDir}");
        await stdout.WriteLineAsync($"SQLite DB         : {repo.DbPath}");
        await stdout.WriteLineAsync($"Files Scanned     : {summary.FilesScanned} (with new data: {summary.FilesWithNewData})");
        await stdout.WriteLineAsync($"Lines Processed   : {summary.LinesProcessed} (malformed: {summary.MalformedLines})");
        await stdout.WriteLineAsync($"Spans Parsed      : {summary.SpansParsed}");
        await stdout.WriteLineAsync($"Spans Inserted    : {summary.SpansInserted}");
        await stdout.WriteLineAsync($"Duplicates Skipped: {summary.SpansSkippedDuplicate}");
        await stdout.WriteLineAsync($"Sessions Updated  : {summary.SessionsUpdated}");

        foreach (var w in summary.Warnings)
        {
            await stderr.WriteLineAsync($"[WARN] {w}");
        }

        if (purgeExpired)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays);
            var purge = await repo.PurgeAsync(cutoff, dryRun: false, vacuum: vacuum, cancellationToken);
            await stdout.WriteLineAsync($"[Auto-Purge] Cutoff={purge.CutoffUtc} | Deleted sessions={purge.SessionsAffected}, spans={purge.SpansAffected}, tool_calls={purge.ToolCallsAffected}, vacuum={purge.VacuumExecuted}");
        }

        return 0;
    }

    private static async Task<int> RunAnalyzeAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(
            args,
            valueFlags: ["--db", "--out-dir", "--days", "--from", "--to", "--top-percent"],
            switchFlags: []);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var outDir = ResolvePath(parsed.GetValue("--out-dir") ?? options.Storage.OutputDir, baseDir);

        if (parsed.GetValue("--top-percent") is string topPctStr)
        {
            if (!double.TryParse(topPctStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) || double.IsNaN(pct) || pct <= 0 || pct > 100)
                throw new ArgumentException("--top-percent must be a number in (0, 100].");
            options.Analysis.TopPercent = pct;
        }

        var (fromUtc, toUtc) = ResolvePeriod(parsed.GetValue("--days"), parsed.GetValue("--from"), parsed.GetValue("--to"));

        var repo = new TelemetryRepository(dbPath);
        var analyzer = new SessionAnalyzer(repo, options.Analysis);
        var report = await analyzer.AnalyzePeriodAsync(fromUtc, toUtc, cancellationToken);

        Directory.CreateDirectory(outDir);

        var inv = CultureInfo.InvariantCulture;
        var stamp = string.Create(inv, $"{fromUtc:yyyyMMdd}_to_{toUtc:yyyyMMdd}");
        var jsonPath = Path.Combine(outDir, $"analysis-{stamp}.json");
        var mdPath = Path.Combine(outDir, $"summary-{stamp}.md");

        var jsonText = JsonSerializer.Serialize(report, JsonOptions);
        var mdText = WeeklySummaryMarkdownRenderer.Render(report);

        await File.WriteAllTextAsync(jsonPath, jsonText, new UTF8Encoding(false), cancellationToken);
        await File.WriteAllTextAsync(mdPath, mdText, new UTF8Encoding(false), cancellationToken);

        await stdout.WriteLineAsync("=== Analysis Summary ===");
        await stdout.WriteLineAsync($"Period (UTC)             : {report.FromUtc} -> {report.ToUtc}");
        await stdout.WriteLineAsync($"Sessions Analyzed        : {report.Overall.TotalSessions}");
        await stdout.WriteLineAsync($"Chat Turns (op='chat')   : {report.Overall.TotalChatTurns}");
        await stdout.WriteLineAsync(string.Create(inv, $"Total Input Tokens       : {report.Overall.TotalInputTokens:N0}"));
        await stdout.WriteLineAsync(string.Create(inv, $"Total Cache Read Tokens  : {report.Overall.TotalCacheReadInputTokens:N0}"));
        await stdout.WriteLineAsync(string.Create(inv, $"Weighted Cache Hit Rate  : {report.Overall.WeightedCacheHitRatePct:F2}%"));
        await stdout.WriteLineAsync(string.Create(inv, $"Flagged / Selected       : {report.Selection.FlaggedSessions} / {report.Selection.SelectedSessions} (top {report.Selection.ConfiguredTopPercent:F1}%)"));
        await stdout.WriteLineAsync($"JSON Report              : {jsonPath}");
        await stdout.WriteLineAsync($"Markdown Summary         : {mdPath}");

        _ = stderr;
        return 0;
    }

    private static async Task<int> RunAdviseAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        Func<AdviceOptions, ResolvedChatClient>? chatClientFactory,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(
            args,
            valueFlags: ["--input", "--repo", "--out", "--out-dir", "--provider", "--model", "--max-prompt-chars"],
            switchFlags: ["--dry-run-prompt"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var outDir = ResolvePath(parsed.GetValue("--out-dir") ?? options.Storage.OutputDir, baseDir);
        var inputPath = ResolveAnalysisInputPath(parsed.GetValue("--input"), outDir, baseDir);
        var repoDir = parsed.GetValue("--repo") is string explicitRepo
            ? ResolvePath(explicitRepo, baseDir)
            : baseDir;
        var dryRunPrompt = parsed.HasSwitch("--dry-run-prompt");

        if (parsed.GetValue("--provider") is string providerOverride)
            options.Advice.Provider = providerOverride;

        if (parsed.GetValue("--model") is string modelOverride)
        {
            options.Advice.OpenAICompatible.Model = modelOverride;
            options.Advice.AzureOpenAI.Deployment = modelOverride;
        }

        if (parsed.GetValue("--max-prompt-chars") is string maxCharsStr)
        {
            options.Advice.MaxPromptChars = ParsePositiveInt(maxCharsStr, options.Advice.MaxPromptChars, "--max-prompt-chars");
        }

        var jsonText = await File.ReadAllTextAsync(inputPath, Encoding.UTF8, cancellationToken);
        var report = JsonSerializer.Deserialize<AnalysisReport>(jsonText, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize AnalysisReport JSON: {inputPath}");
        ValidateAnalysisReport(report, inputPath);

        var inv = CultureInfo.InvariantCulture;
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", inv);

        if (dryRunPrompt)
        {
            var previewService = new ImprovementAdvisorService(chatClient: null, options.Advice);
            var (prompt, assets) = await previewService.PreparePromptAsync(report, repoDir, cancellationToken);

            var previewPath = parsed.GetValue("--out") is string explicitPreviewOut
                ? ResolvePath(explicitPreviewOut, baseDir)
                : Path.Combine(outDir, $"prompt-preview-{stamp}.md");
            var previewDir = Path.GetDirectoryName(previewPath);
            if (!string.IsNullOrEmpty(previewDir)) Directory.CreateDirectory(previewDir);

            var sysFence = TextSafety.ComputeMarkdownFence(prompt.SystemPrompt, minBackticks: 3);
            var userFence = TextSafety.ComputeMarkdownFence(prompt.UserPrompt, minBackticks: 4);
            var previewBody = string.Create(inv, $"""
                # Advise Prompt Preview (Dry Run)

                - Input JSON      : `{inputPath}`
                - Target Repo     : `{repoDir}`
                - Scanned Assets  : {assets.Count}
                - Sessions in Prompt: {prompt.IncludedSessionsCount}
                - Total Chars     : {prompt.TotalChars:N0} (Est. ~{prompt.EstimatedTokens:N0} tokens)
                - Truncated       : {prompt.WasTruncated}

                ---

                ## SYSTEM PROMPT

                {sysFence}text
                {prompt.SystemPrompt}
                {sysFence}

                ## USER PROMPT

                {userFence}markdown
                {prompt.UserPrompt}
                {userFence}
                """);
            await File.WriteAllTextAsync(previewPath, previewBody, new UTF8Encoding(false), cancellationToken);

            await stdout.WriteLineAsync("=== Advise Prompt Preview (Dry Run) ===");
            await stdout.WriteLineAsync($"Input Analysis JSON : {inputPath}");
            await stdout.WriteLineAsync($"Target Repository   : {repoDir}");
            await stdout.WriteLineAsync($"Scanned Assets      : {assets.Count}");
            await stdout.WriteLineAsync($"Included Sessions   : {prompt.IncludedSessionsCount}");
            await stdout.WriteLineAsync(string.Create(inv, $"Prompt Size         : {prompt.TotalChars:N0} chars (est. ~{prompt.EstimatedTokens:N0} tokens)"));
            await stdout.WriteLineAsync($"Truncated           : {prompt.WasTruncated}");
            await stdout.WriteLineAsync($"Preview Written To  : {previewPath}");
            return 0;
        }

        var factory = chatClientFactory ?? AdvisorChatClientFactory.Create;
        using var resolved = factory(options.Advice);

        var advisor = new ImprovementAdvisorService(resolved.Client, options.Advice);
        var result = await advisor.GenerateAdviceAsync(
            report,
            repoDir,
            resolved.ProviderName,
            resolved.ModelName,
            cancellationToken);

        var outPath = parsed.GetValue("--out") is string explicitOut
            ? ResolvePath(explicitOut, baseDir)
            : Path.Combine(outDir, $"advice-{stamp}.md");
        var outFileDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outFileDir)) Directory.CreateDirectory(outFileDir);

        await File.WriteAllTextAsync(outPath, result.MarkdownReport, new UTF8Encoding(false), cancellationToken);

        await stdout.WriteLineAsync("=== AI Improvement Advice Generated ===");
        await stdout.WriteLineAsync($"Input Analysis JSON : {inputPath}");
        await stdout.WriteLineAsync($"Target Repository   : {repoDir}");
        await stdout.WriteLineAsync($"Scanned Assets      : {result.ScannedAssets.Count}");
        await stdout.WriteLineAsync($"Provider / Model    : {result.ProviderName} / {result.ModelName}");
        await stdout.WriteLineAsync(string.Create(inv, $"Prompt Size         : {result.PromptInfo.TotalChars:N0} chars (est. ~{result.PromptInfo.EstimatedTokens:N0} tokens)"));
        if (result.LlmInputTokens.HasValue || result.LlmOutputTokens.HasValue)
        {
            var inStr = result.LlmInputTokens.HasValue ? result.LlmInputTokens.Value.ToString("N0", inv) : "-";
            var outStr = result.LlmOutputTokens.HasValue ? result.LlmOutputTokens.Value.ToString("N0", inv) : "-";
            await stdout.WriteLineAsync($"LLM Usage Tokens    : input={inStr}, output={outStr}");
        }
        await stdout.WriteLineAsync($"Advice Report       : {outPath}");

        _ = stderr;
        return 0;
    }

    private static void ValidateAnalysisReport(AnalysisReport report, string inputPath)
    {
        if (report.Overall is null ||
            report.Selection is null ||
            report.Models is null ||
            report.TopFailedTools is null ||
            report.InefficientSessions is null)
        {
            throw new InvalidOperationException($"AnalysisReport JSON is missing required sections: {inputPath}");
        }
    }

    private static string ResolveAnalysisInputPath(string? explicitInput, string fullOutDir, string baseDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitInput))
        {
            var full = ResolvePath(explicitInput, baseDir);
            if (!File.Exists(full))
                throw new FileNotFoundException($"Analysis JSON file not found: {full}", full);
            return full;
        }

        if (!Directory.Exists(fullOutDir))
            throw new FileNotFoundException($"No --input specified and output directory does not exist: {fullOutDir}");

        var latest = Directory.EnumerateFiles(fullOutDir, "analysis-*.json", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .ThenByDescending(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (latest is null)
            throw new FileNotFoundException($"No analysis-*.json files found in '{fullOutDir}'. Run 'analyze' first or specify --input <path>.");

        return latest.FullName;
    }

    private static async Task<int> RunPurgeAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(
            args,
            valueFlags: ["--db", "--retention-days"],
            switchFlags: ["--dry-run", "--vacuum"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var retentionDays = ParsePositiveInt(parsed.GetValue("--retention-days"), options.Storage.RetentionDays, "--retention-days");
        var dryRun = parsed.HasSwitch("--dry-run");
        var vacuum = parsed.HasSwitch("--vacuum");

        var cutoffUtc = DateTimeOffset.UtcNow.AddDays(-retentionDays);
        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync(cancellationToken);

        var result = await repo.PurgeAsync(cutoffUtc, dryRun, vacuum, cancellationToken);

        await stdout.WriteLineAsync(dryRun ? "=== Purge Preview (Dry Run) ===" : "=== Purge Summary ===");
        await stdout.WriteLineAsync($"SQLite DB       : {repo.DbPath}");
        await stdout.WriteLineAsync($"Retention Days  : {retentionDays}");
        await stdout.WriteLineAsync($"Cutoff (UTC)    : {result.CutoffUtc}");
        await stdout.WriteLineAsync($"Sessions        : {result.SessionsAffected}");
        await stdout.WriteLineAsync($"Spans           : {result.SpansAffected}");
        await stdout.WriteLineAsync($"Tool Calls      : {result.ToolCallsAffected}");
        await stdout.WriteLineAsync($"Vacuum Executed : {result.VacuumExecuted}");

        _ = stderr;
        return 0;
    }

    private static async Task<int> RunSearchAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(args, valueFlags: ["--query", "-q", "--limit", "--db"], switchFlags: []);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var query = parsed.GetValue("--query") ?? parsed.GetValue("-q");
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("--query <text> is required for 'search'.");

        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var limit = ParsePositiveInt(parsed.GetValue("--limit"), 20, "--limit");

        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync(cancellationToken);

        var hits = await repo.SearchMessagesAsync(query, limit, cancellationToken);

        await stdout.WriteLineAsync($"=== Search Results ({hits.Count} hit(s)) ===");
        foreach (var h in hits)
        {
            await stdout.WriteLineAsync($"[{h.StartTimeUtc}] session={h.SessionId} op={h.OperationName ?? "-"} model={h.Model ?? "-"} ({h.SearchMode})");
            await stdout.WriteLineAsync($"  {h.MatchedExcerpt}");
        }

        _ = stderr;
        return 0;
    }

    private static string ResolvePath(string path, string baseDir) =>
        Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(path, baseDir);

    private static (DateTimeOffset FromUtc, DateTimeOffset ToUtc) ResolvePeriod(string? daysStr, string? fromStr, string? toStr)
    {
        bool hasDays = !string.IsNullOrWhiteSpace(daysStr);
        bool hasFrom = !string.IsNullOrWhiteSpace(fromStr);
        bool hasTo = !string.IsNullOrWhiteSpace(toStr);

        if (hasDays && hasFrom && hasTo)
            throw new ArgumentException("Cannot specify --days together with both --from and --to.");

        if (hasFrom || hasTo)
        {
            int? days = hasDays ? ParsePositiveInt(daysStr, 7, "--days") : null;

            DateTimeOffset fromUtc;
            DateTimeOffset toUtc;

            if (hasFrom && hasTo)
            {
                fromUtc = ParseDateTimeOffsetUtc(fromStr!, "--from", endOfDayIfDateOnly: false);
                toUtc = ParseDateTimeOffsetUtc(toStr!, "--to", endOfDayIfDateOnly: true);
            }
            else if (hasTo)
            {
                toUtc = ParseDateTimeOffsetUtc(toStr!, "--to", endOfDayIfDateOnly: true);
                fromUtc = toUtc.AddDays(-(days ?? 7));
            }
            else
            {
                fromUtc = ParseDateTimeOffsetUtc(fromStr!, "--from", endOfDayIfDateOnly: false);
                toUtc = days.HasValue ? fromUtc.AddDays(days.Value) : DateTimeOffset.UtcNow;
            }

            if (fromUtc >= toUtc)
                throw new ArgumentException($"--from ({fromUtc:O}) must be earlier than --to ({toUtc:O}).");

            return (fromUtc, toUtc);
        }

        var lookbackDays = ParsePositiveInt(daysStr, 7, "--days");
        var now = DateTimeOffset.UtcNow;
        return (now.AddDays(-lookbackDays), now);
    }

    private static DateTimeOffset ParseDateTimeOffsetUtc(string raw, string flagName, bool endOfDayIfDateOnly)
    {
        // Pure date format yyyy-MM-dd
        if (DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            var dt = new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            return endOfDayIfDateOnly ? dt.AddDays(1) : dt;
        }

        if (DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return dto;

        throw new ArgumentException($"Invalid date/time for {flagName}: '{raw}'. Use yyyy-MM-dd or ISO-8601 UTC.");
    }

    private static int ParsePositiveInt(string? raw, int defaultValue, string flagName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) || val <= 0)
            throw new ArgumentException($"{flagName} must be a positive integer.");
        return val;
    }

    private static ParsedArgs ParseOptions(string[] args, string[] valueFlags, string[] switchFlags)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowedValue = new HashSet<string>(valueFlags, StringComparer.OrdinalIgnoreCase);
        var allowedSwitch = new HashSet<string>(switchFlags, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsSubcommandHelpFlag(token))
            {
                return new ParsedArgs(values, switches, helpRequested: true);
            }

            if (allowedSwitch.Contains(token))
            {
                switches.Add(token);
                continue;
            }

            if (allowedValue.Contains(token))
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Option '{token}' requires a value.");
                values[token] = args[++i];
                continue;
            }

            // Support --flag=value form
            var eqIdx = token.IndexOf('=');
            if (eqIdx > 0)
            {
                var flag = token[..eqIdx];
                var val = token[(eqIdx + 1)..];
                if (allowedValue.Contains(flag))
                {
                    values[flag] = val;
                    continue;
                }
            }

            throw new ArgumentException($"Unknown option: '{token}'.");
        }

        return new ParsedArgs(values, switches, helpRequested: false);
    }

    private static bool IsTopLevelHelpArg(string arg) =>
        IsSubcommandHelpFlag(arg) || arg.Equals("help", StringComparison.OrdinalIgnoreCase);

    private static bool IsSubcommandHelpFlag(string arg) =>
        arg.Equals("-h", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--help", StringComparison.OrdinalIgnoreCase);

    private static int UnknownCommand(string cmd, TextWriter stderr)
    {
        stderr.WriteLine($"[ERROR] Unknown command: '{cmd}'. Run with --help to see available commands.");
        return 2;
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("""
            Copilot Telemetry Advisor CLI (.NET 10 / SQLite WAL + FTS5)

            Usage:
              dotnet run --project src/CopilotTelemetryAdvisor.Cli -- <command> [options]

            Commands:
              ingest    Incrementally & idempotently ingest OTel Collector JSONL files into SQLite
                        Options:
                          --raw-dir <dir>         Directory containing traces.jsonl (default: config/env)
                          --db <path>             SQLite DB path (default: ./data/telemetry.db)
                          --purge-expired         Also purge records older than retention period after ingest
                          --retention-days <N>    Retention days when --purge-expired is set (default: 90)
                          --vacuum                Run WAL checkpoint + VACUUM after auto-purge

              analyze   Aggregate chat-span metrics & extract top inefficient sessions (JSON + Markdown)
                        Options:
                          --days <N>              Lookback window in days (default: 7; also works with --from or --to)
                          --from <yyyy-MM-dd|ISO> Start UTC timestamp (inclusive)
                          --to <yyyy-MM-dd|ISO>   End UTC timestamp (exclusive; date-only includes that full day)
                          --top-percent <P>       Top percentage of sessions to extract (default: 10.0)
                          --db <path>             SQLite DB path
                          --out-dir <dir>         Output directory for JSON/Markdown reports (default: ./output)

              advise    Generate AI improvement report (instructions/SKILL diffs, new skill candidates, model guide)
                        Options:
                          --input <path>          Phase 2 analysis-*.json path (default: latest in --out-dir)
                          --repo <dir>            Target repo directory to scan .github/ & SKILL.md (default: cwd)
                          --out <path>            Explicit output Markdown file path
                          --out-dir <dir>         Output directory when --out is omitted (default: ./output)
                          --provider <name>       Override LLM provider: OpenAICompatible | AzureOpenAI | CopilotCli
                          --model <name>          Override LLM model or Azure OpenAI deployment name
                          --max-prompt-chars <N>  Prompt character budget cap (default: 32000)
                          --dry-run-prompt        Save/inspect the optimized prompt without calling any LLM API

              purge     Delete records older than retention days from SQLite (syncs FTS5 index)
                        Options:
                          --retention-days <N>    Retention days (default: 90)
                          --dry-run               Preview affected counts without deleting
                          --vacuum                Run WAL checkpoint + VACUUM after deletion
                          --db <path>             SQLite DB path

              search    Full-text search sanitized chat messages via SQLite FTS5 trigram (LIKE fallback <=2 chars)
                        Options:
                          --query, -q <text>      Search keyword (Japanese / English supported)
                          --limit <N>             Max hits to display (default: 20)
                          --db <path>             SQLite DB path
            """);
    }

    private sealed class ParsedArgs(Dictionary<string, string> values, HashSet<string> switches, bool helpRequested)
    {
        public bool HelpRequested { get; } = helpRequested;
        public string? GetValue(string flag) => values.TryGetValue(flag, out var v) ? v : null;
        public bool HasSwitch(string flag) => switches.Contains(flag);
    }
}
