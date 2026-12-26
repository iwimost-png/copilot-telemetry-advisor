using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CopilotTelemetryAdvisor.Cli.Web;
using CopilotTelemetryAdvisor.Core;
using CopilotTelemetryAdvisor.Core.Advice;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Ingest;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Reporting;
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
                "weekly" => await RunWeeklyAsync(subArgs, options, baseDir, stdout, stderr, chatClientFactory, cancellationToken),
                "report" => await RunReportAsync(subArgs, options, baseDir, stdout, stderr, cancellationToken),
                "serve" => await RunServeAsync(subArgs, options, baseDir, stdout, stderr, cancellationToken),
                "stats" => await RunStatsAsync(subArgs, options, baseDir, stdout, stderr, cancellationToken),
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

        await ExecuteIngestAsync(rawDir, dbPath, purgeExpired, vacuum, retentionDays, options, stdout, stderr, cancellationToken);
        return 0;
    }

    private static async Task ExecuteIngestAsync(
        string rawDir,
        string dbPath,
        bool purgeExpired,
        bool vacuum,
        int retentionDays,
        AdvisorOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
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
            valueFlags: ["--db", "--out-dir", "--days", "--from", "--to", "--top-percent", "--baseline", "--repo", "--html-out", "--advice"],
            switchFlags: ["--no-advice"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var outDir = ResolvePath(parsed.GetValue("--out-dir") ?? options.Storage.OutputDir, baseDir);
        var baselineFlag = parsed.GetValue("--baseline");
        var repoDir = parsed.GetValue("--repo") is string explicitRepo
            ? ResolvePath(explicitRepo, baseDir)
            : null;
        var htmlOutFlag = parsed.GetValue("--html-out");
        var adviceFlag = parsed.GetValue("--advice");
        var noAdvice = parsed.HasSwitch("--no-advice");

        if (!string.IsNullOrWhiteSpace(adviceFlag) && noAdvice)
            throw new ArgumentException("Cannot specify both --advice and --no-advice.");

        if (repoDir is not null && !Directory.Exists(repoDir))
            throw new DirectoryNotFoundException($"Repository directory not found: {repoDir}");

        ValidateExplicitBaselinePathIfFile(baselineFlag, baseDir);

        if (parsed.GetValue("--top-percent") is string topPctStr)
        {
            if (!double.TryParse(topPctStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) || double.IsNaN(pct) || pct <= 0 || pct > 100)
                throw new ArgumentException("--top-percent must be a number in (0, 100].");
            options.Analysis.TopPercent = pct;
        }

        var (fromUtc, toUtc) = ResolvePeriod(parsed.GetValue("--days"), parsed.GetValue("--from"), parsed.GetValue("--to"));
        var explicitAdvicePath = ResolveAdviceMarkdownPath(adviceFlag, noAdvice, outDir, baseDir, autoDiscover: !string.IsNullOrWhiteSpace(htmlOutFlag));

        var (report, _, _) = await ExecuteAnalyzeAsync(dbPath, outDir, fromUtc, toUtc, baselineFlag, repoDir, baseDir, options, stdout, cancellationToken);

        if (!string.IsNullOrWhiteSpace(htmlOutFlag))
        {
            var htmlOutPath = ResolvePath(htmlOutFlag, baseDir);
            var teamRuleSummary = report.RuleAttribution is not null
                ? RuleAttributionAnalyzer.ToTeamHtmlSummary(report.RuleAttribution)
                : null;
            await ExecuteGenerateTeamHtmlReportAsync(dbPath, htmlOutPath, fromUtc, toUtc, explicitAdvicePath, teamRuleSummary, options, stdout, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(adviceFlag) || noAdvice)
        {
            await stderr.WriteLineAsync("[WARN] --advice / --no-advice has no effect on 'analyze' unless --html-out is also specified.");
        }

        return 0;
    }

    private static async Task<(AnalysisReport Report, string JsonPath, string MarkdownPath)> ExecuteAnalyzeAsync(
        string dbPath,
        string outDir,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? baselineFlag,
        string? repoDir,
        string baseDir,
        AdvisorOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CopilotAssetFile>? scannedAssets = null;
        string? repoLabel = null;
        if (!string.IsNullOrWhiteSpace(repoDir) && Directory.Exists(repoDir))
        {
            var scanner = new CopilotAssetScanner(options.Advice);
            scannedAssets = await scanner.ScanAsync(repoDir, cancellationToken);
            if (scannedAssets.Count > 0)
            {
                repoLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoDir)));
            }
            else
            {
                scannedAssets = null;
            }
        }

        var repo = new TelemetryRepository(dbPath);
        var analyzer = new SessionAnalyzer(repo, options.Analysis);
        AnalysisReport report;

        if (string.IsNullOrWhiteSpace(baselineFlag))
        {
            report = await analyzer.AnalyzePeriodAsync(fromUtc, toUtc, scannedAssets, repoLabel, options.Advice.AssetAudit, cancellationToken);
        }
        else if (IsAutoBaselineSpec(baselineFlag, baseDir))
        {
            report = await analyzer.AnalyzePeriodWithPreviousBaselineAsync(fromUtc, toUtc, scannedAssets, repoLabel, options.Advice.AssetAudit, cancellationToken);
        }
        else
        {
            var baselinePath = ResolvePath(baselineFlag, baseDir);
            var baselineReport = await LoadAndValidateAnalysisReportAsync(baselinePath, cancellationToken);
            var current = await analyzer.AnalyzePeriodAsync(fromUtc, toUtc, scannedAssets, repoLabel, options.Advice.AssetAudit, cancellationToken);
            var comparison = BaselineComparator.Compare(current, baselineReport, Path.GetFileName(baselinePath));
            report = current with { BaselineComparison = comparison };
        }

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
        if (ToolClassifier.HasConfiguredRepositoryAllowlist(options.Analysis.AllowedRepositories))
        {
            var allowlistDisplay = string.Join(", ", options.Analysis.AllowedRepositories.Where(r => !string.IsNullOrWhiteSpace(r)));
            await stdout.WriteLineAsync($"Allowed Repositories     : {allowlistDisplay}");
        }
        await stdout.WriteLineAsync($"Sessions Analyzed        : {report.Overall.TotalSessions}");
        await stdout.WriteLineAsync($"Chat Turns (op='chat')   : {report.Overall.TotalChatTurns}");
        await stdout.WriteLineAsync(string.Create(inv, $"Total Input Tokens       : {report.Overall.TotalInputTokens:N0}"));
        await stdout.WriteLineAsync(string.Create(inv, $"Total Cache Read Tokens  : {report.Overall.TotalCacheReadInputTokens:N0}"));
        await stdout.WriteLineAsync(string.Create(inv, $"Weighted Cache Hit Rate  : {report.Overall.WeightedCacheHitRatePct:F2}%"));
        if (report.Overall.AvgChatLatencyMs > 0)
        {
            await stdout.WriteLineAsync(string.Create(inv, $"Avg Chat Latency         : {report.Overall.AvgChatLatencyMs:F0} ms"));
        }
        await stdout.WriteLineAsync(string.Create(inv, $"Flagged / Selected       : {report.Selection.FlaggedSessions} / {report.Selection.SelectedSessions} (top {report.Selection.ConfiguredTopPercent:F1}%)"));
        if (report.CrossSession is { } cs)
        {
            await stdout.WriteLineAsync(string.Create(inv,
                $"Cross-Session Signals    : recurring_errors={cs.RecurringToolErrors.Count}, observed_assets={cs.ObservedAssetSignals.Count}"));
        }
        if (report.RuleAttribution is { TotalRules: > 0 } ra)
        {
            await stdout.WriteLineAsync(string.Create(inv,
                $"Rule Attribution         : {ra.TotalRules} rules ({ra.ScannedAssetFiles} files) | followed={ra.FollowedRules}, violated={ra.ViolatedRules}, mixed={ra.MixedRules}, unobserved={ra.UnobservedRules}, semantic={ra.SemanticOnlyRules}"));
        }
        if (report.BaselineComparison is { } bc)
        {
            var d = bc.Overall;
            int persistentErrs = bc.RecurringToolErrors.Count(e => e.Status is "worsened" or "persistent");
            await stdout.WriteLineAsync(string.Create(inv,
                $"Baseline Comparison      : {bc.BaselineFromUtc} -> {bc.BaselineToUtc} ({bc.BaselineSource}) | cache {(d.WeightedCacheHitRateDeltaPt > 0 ? "+" : "")}{d.WeightedCacheHitRateDeltaPt:F2}pt, tool_err {(d.ToolErrorRateDeltaPt > 0 ? "+" : "")}{d.ToolErrorRateDeltaPt:F2}pt, persistent_errs={persistentErrs}"));
        }
        await stdout.WriteLineAsync($"JSON Report              : {jsonPath}");
        await stdout.WriteLineAsync($"Markdown Summary         : {mdPath}");

        return (report, jsonPath, mdPath);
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
            valueFlags: ["--input", "--baseline", "--repo", "--db", "--out", "--out-dir", "--provider", "--model", "--max-prompt-chars", "--advice-mode"],
            switchFlags: ["--dry-run-prompt", "--two-stage"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var outDir = ResolvePath(parsed.GetValue("--out-dir") ?? options.Storage.OutputDir, baseDir);
        var inputPath = ResolveAnalysisInputPath(parsed.GetValue("--input"), outDir, baseDir);
        var baselineFlag = parsed.GetValue("--baseline");
        var repoDir = parsed.GetValue("--repo") is string explicitRepo
            ? ResolvePath(explicitRepo, baseDir)
            : baseDir;
        var explicitDbPath = parsed.GetValue("--db") is string dbFlag
            ? ResolvePath(dbFlag, baseDir)
            : null;
        if (explicitDbPath is not null && !File.Exists(explicitDbPath))
            throw new FileNotFoundException($"SQLite database file not found: {explicitDbPath}", explicitDbPath);
        var defaultDbPath = ResolvePath(options.Storage.DbPath, baseDir);
        var explicitOut = parsed.GetValue("--out") is string outFlag
            ? ResolvePath(outFlag, baseDir)
            : null;
        var dryRunPrompt = parsed.HasSwitch("--dry-run-prompt");

        ApplyAdviceOverrides(parsed, options);
        ValidateExplicitBaselinePathIfFile(baselineFlag, baseDir);

        await ExecuteAdviseAsync(
            inputPath,
            baselineFlag,
            baseDir,
            repoDir,
            outDir,
            explicitOut,
            dryRunPrompt,
            options,
            stdout,
            stderr,
            chatClientFactory,
            cancellationToken,
            precomputedRuleAttribution: null,
            explicitDbPath: explicitDbPath,
            fallbackDbPath: defaultDbPath);
        return 0;
    }

    private static void ApplyAdviceOverrides(ParsedArgs parsed, AdvisorOptions options)
    {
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

        bool hasTwoStageSwitch = parsed.HasSwitch("--two-stage");
        var explicitMode = parsed.GetValue("--advice-mode");
        if (!string.IsNullOrWhiteSpace(explicitMode))
        {
            var normalized = ImprovementAdvisorService.NormalizeMode(explicitMode);
            if (hasTwoStageSwitch && normalized != ImprovementAdvisorService.ModeTwoStage)
            {
                throw new ArgumentException("Cannot specify --two-stage together with --advice-mode SingleStage.");
            }
            options.Advice.Mode = normalized;
        }
        else if (hasTwoStageSwitch)
        {
            options.Advice.Mode = ImprovementAdvisorService.ModeTwoStage;
        }
        else
        {
            options.Advice.Mode = ImprovementAdvisorService.NormalizeMode(options.Advice.Mode);
        }
    }

    private static async Task<string?> ExecuteAdviseAsync(
        string inputPath,
        string? baselineFlag,
        string baseDir,
        string repoDir,
        string outDir,
        string? explicitOutPath,
        bool dryRunPrompt,
        AdvisorOptions options,
        TextWriter stdout,
        TextWriter stderr,
        Func<AdviceOptions, ResolvedChatClient>? chatClientFactory,
        CancellationToken cancellationToken,
        RuleAttributionReport? precomputedRuleAttribution = null,
        string? explicitDbPath = null,
        string? fallbackDbPath = null)
    {
        var report = await LoadAndValidateAnalysisReportAsync(inputPath, cancellationToken);
        var (baselineReport, baselineSource) = await ResolveAdviseBaselineAsync(
            baselineFlag, inputPath, outDir, baseDir, stderr, cancellationToken);

        IReadOnlyList<SessionAnalysisData>? fullSessions = null;
        if (precomputedRuleAttribution is null && (explicitDbPath is not null || report.RuleAttribution is null))
        {
            fullSessions = await TryLoadSessionsForRuleAttributionAsync(
                report,
                explicitDbPath,
                fallbackDbPath,
                options.Analysis.AllowedRepositories,
                cancellationToken);
        }

        var inv = CultureInfo.InvariantCulture;
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", inv);

        if (dryRunPrompt)
        {
            var previewService = new ImprovementAdvisorService(chatClient: null, options.Advice);
            var prepared = await previewService.PrepareExecutionAsync(
                report,
                repoDir,
                baselineReport,
                baselineSource,
                precomputedRuleAttribution,
                fullSessions,
                cancellationToken);

            var previewPath = explicitOutPath ?? Path.Combine(outDir, $"prompt-preview-{stamp}.md");
            var previewDir = Path.GetDirectoryName(previewPath);
            if (!string.IsNullOrEmpty(previewDir)) Directory.CreateDirectory(previewDir);

            var previewBody = FormatPromptPreviewMarkdown(inputPath, repoDir, prepared, inv);
            await File.WriteAllTextAsync(previewPath, previewBody, new UTF8Encoding(false), cancellationToken);

            await stdout.WriteLineAsync("=== Advise Prompt Preview (Dry Run) ===");
            await stdout.WriteLineAsync($"Input Analysis JSON : {inputPath}");
            await stdout.WriteLineAsync($"Execution Mode      : {prepared.ExecutionMode}");
            if (prepared.BaselineComparison is { } bc)
            {
                await stdout.WriteLineAsync($"Baseline            : {bc.BaselineFromUtc} -> {bc.BaselineToUtc} ({bc.BaselineSource})");
            }
            await stdout.WriteLineAsync($"Target Repository   : {repoDir}");
            await stdout.WriteLineAsync($"Scanned Assets      : {prepared.Assets.Count}");
            await stdout.WriteLineAsync(string.Create(inv,
                $"Asset Diagnostics   : bloat={prepared.AssetDiagnostics.BloatFindings.Count}, overlaps={prepared.AssetDiagnostics.OverlapFindings.Count}, dormant_skills={prepared.AssetDiagnostics.DormantAssets.Count}, structure_warns={prepared.AssetDiagnostics.StructureWarnings.Count}"));
            if (prepared.RuleAttribution is { TotalRules: > 0 } prepRa)
            {
                await stdout.WriteLineAsync(string.Create(inv,
                    $"Rule Attribution    : {prepRa.TotalRules} rules ({prepRa.CoverageMode}) | followed={prepRa.FollowedRules}, violated={prepRa.ViolatedRules}, mixed={prepRa.MixedRules}, unobserved={prepRa.UnobservedRules}, semantic={prepRa.SemanticOnlyRules}"));
            }

            if (prepared.Stage2PreviewPrompt is { } s2Preview)
            {
                await stdout.WriteLineAsync($"Included Sessions   : {s2Preview.IncludedSessionsCount} (Stage 2)");
                await stdout.WriteLineAsync(string.Create(inv,
                    $"Stage 1 Prompt Size : {prepared.PrimaryPrompt.TotalChars:N0} chars (est. ~{prepared.PrimaryPrompt.EstimatedTokens:N0} tokens, truncated={prepared.PrimaryPrompt.WasTruncated})"));
                await stdout.WriteLineAsync(string.Create(inv,
                    $"Stage 2 Prompt Size : {s2Preview.TotalChars:N0} chars (est. ~{s2Preview.EstimatedTokens:N0} tokens, truncated={s2Preview.WasTruncated})"));
            }
            else
            {
                await stdout.WriteLineAsync($"Included Sessions   : {prepared.PrimaryPrompt.IncludedSessionsCount}");
                await stdout.WriteLineAsync(string.Create(inv, $"Prompt Size         : {prepared.PrimaryPrompt.TotalChars:N0} chars (est. ~{prepared.PrimaryPrompt.EstimatedTokens:N0} tokens)"));
                await stdout.WriteLineAsync($"Truncated           : {prepared.PrimaryPrompt.WasTruncated}");
            }
            await stdout.WriteLineAsync($"Preview Written To  : {previewPath}");
            return null;
        }

        var factory = chatClientFactory ?? AdvisorChatClientFactory.Create;
        using var resolved = factory(options.Advice);

        var advisor = new ImprovementAdvisorService(
            resolved.Client,
            options.Advice,
            onWarning: msg => stderr.WriteLine($"[WARN] {msg}"));
        var result = await advisor.GenerateAdviceAsync(
            report,
            repoDir,
            resolved.ProviderName,
            resolved.ModelName,
            baselineReport,
            baselineSource,
            precomputedRuleAttribution,
            fullSessions,
            cancellationToken);

        var outPath = explicitOutPath ?? Path.Combine(outDir, $"advice-{stamp}.md");
        var outFileDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outFileDir)) Directory.CreateDirectory(outFileDir);

        await File.WriteAllTextAsync(outPath, result.MarkdownReport, new UTF8Encoding(false), cancellationToken);

        await stdout.WriteLineAsync("=== AI Improvement Advice Generated ===");
        await stdout.WriteLineAsync($"Input Analysis JSON : {inputPath}");
        await stdout.WriteLineAsync($"Execution Mode      : {result.ExecutionMode}");
        if (result.BaselineComparison is { } resBc)
        {
            await stdout.WriteLineAsync($"Baseline            : {resBc.BaselineFromUtc} -> {resBc.BaselineToUtc} ({resBc.BaselineSource})");
        }
        await stdout.WriteLineAsync($"Target Repository   : {repoDir}");
        await stdout.WriteLineAsync($"Scanned Assets      : {result.ScannedAssets.Count}");
        if (result.AssetDiagnostics is { } diag)
        {
            await stdout.WriteLineAsync(string.Create(inv,
                $"Asset Diagnostics   : bloat={diag.BloatFindings.Count}, overlaps={diag.OverlapFindings.Count}, dormant_skills={diag.DormantAssets.Count}"));
        }
        if (result.RuleAttribution is { TotalRules: > 0 } resRa)
        {
            await stdout.WriteLineAsync(string.Create(inv,
                $"Rule Attribution    : {resRa.TotalRules} rules ({resRa.CoverageMode}) | followed={resRa.FollowedRules}, violated={resRa.ViolatedRules}, mixed={resRa.MixedRules}, unobserved={resRa.UnobservedRules}, semantic={resRa.SemanticOnlyRules}"));
        }
        await stdout.WriteLineAsync($"Provider / Model    : {result.ProviderName} / {result.ModelName}");
        if (result.Stage2PromptInfo is { } s2Info)
        {
            await stdout.WriteLineAsync(string.Create(inv,
                $"Stage 1 Prompt Size : {result.PromptInfo.TotalChars:N0} chars (est. ~{result.PromptInfo.EstimatedTokens:N0} tokens)"));
            await stdout.WriteLineAsync(string.Create(inv,
                $"Stage 2 Prompt Size : {s2Info.TotalChars:N0} chars (est. ~{s2Info.EstimatedTokens:N0} tokens)"));
        }
        else
        {
            await stdout.WriteLineAsync(string.Create(inv, $"Prompt Size         : {result.PromptInfo.TotalChars:N0} chars (est. ~{result.PromptInfo.EstimatedTokens:N0} tokens)"));
        }
        if (result.LlmInputTokens.HasValue || result.LlmOutputTokens.HasValue)
        {
            var inStr = result.LlmInputTokens.HasValue ? result.LlmInputTokens.Value.ToString("N0", inv) : "-";
            var outStr = result.LlmOutputTokens.HasValue ? result.LlmOutputTokens.Value.ToString("N0", inv) : "-";
            await stdout.WriteLineAsync($"LLM Usage Tokens    : input={inStr}, output={outStr}");
        }
        await stdout.WriteLineAsync($"Advice Report       : {outPath}");
        return outPath;
    }

    private static async Task<IReadOnlyList<SessionAnalysisData>?> TryLoadSessionsForRuleAttributionAsync(
        AnalysisReport report,
        string? explicitDbPath,
        string? fallbackDbPath,
        IReadOnlyList<string>? allowedRepositories,
        CancellationToken cancellationToken)
    {
        var candidateDb = explicitDbPath ?? fallbackDbPath;
        if (string.IsNullOrWhiteSpace(candidateDb) || !File.Exists(candidateDb))
            return null;

        if (!DateTimeOffset.TryParse(report.FromUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var fromUtc) ||
            !DateTimeOffset.TryParse(report.ToUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var toUtc))
        {
            return null;
        }

        try
        {
            var readRepo = new TelemetryReadRepository(candidateDb);
            var (_, _, sessions) = await readRepo.GetSessionsForRuleAttributionAsync(
                new TelemetryQueryFilter
                {
                    FromUtc = fromUtc,
                    ToUtc = toUtc,
                    AllowedRepositories = allowedRepositories
                },
                cancellationToken);
            return sessions.Count > 0 ? sessions : null;
        }
        catch when (explicitDbPath is null)
        {
            return null;
        }
    }

    private static string FormatPromptPreviewMarkdown(
        string inputPath,
        string repoDir,
        PreparedAdviceExecution prepared,
        CultureInfo inv)
    {
        var sb = new StringBuilder();
        var diag = prepared.AssetDiagnostics;

        sb.AppendLine("# Advise Prompt Preview (Dry Run)");
        sb.AppendLine();
        sb.AppendLine($"- Input JSON       : `{inputPath}`");
        sb.AppendLine($"- Execution Mode   : `{prepared.ExecutionMode}`");
        if (prepared.BaselineComparison is { } bc)
        {
            sb.AppendLine($"- Baseline         : `{bc.BaselineFromUtc}` .. `{bc.BaselineToUtc}` ({bc.BaselineSource})");
        }
        sb.AppendLine($"- Target Repo      : `{repoDir}`");
        sb.AppendLine($"- Scanned Assets   : {prepared.Assets.Count}");
        sb.AppendLine(string.Create(inv,
            $"- Asset Diagnostics: bloat={diag.BloatFindings.Count}, overlaps={diag.OverlapFindings.Count}, dormant_skills={diag.DormantAssets.Count}, structure_warns={diag.StructureWarnings.Count}"));
        if (prepared.RuleAttribution is { TotalRules: > 0 } ra)
        {
            sb.AppendLine(string.Create(inv,
                $"- Rule Attribution : {ra.TotalRules} rules ({ra.CoverageMode}) | followed={ra.FollowedRules}, violated={ra.ViolatedRules}, mixed={ra.MixedRules}, unobserved={ra.UnobservedRules}, semantic={ra.SemanticOnlyRules}"));
        }

        if (prepared.Stage2PreviewPrompt is { } s2)
        {
            sb.AppendLine(string.Create(inv, $"- Stage 1 Chars    : {prepared.PrimaryPrompt.TotalChars:N0} (Est. ~{prepared.PrimaryPrompt.EstimatedTokens:N0} tokens, Truncated={prepared.PrimaryPrompt.WasTruncated})"));
            sb.AppendLine(string.Create(inv, $"- Stage 2 Chars    : {s2.TotalChars:N0} (Est. ~{s2.EstimatedTokens:N0} tokens, Sessions={s2.IncludedSessionsCount}, Truncated={s2.WasTruncated})"));
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            AppendSinglePreviewBlock(sb, "STAGE 1: ASSET AUDIT", prepared.PrimaryPrompt);
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            AppendSinglePreviewBlock(sb, "STAGE 2: ISSUE REMEDIATION (PREVIEW)", s2);
        }
        else
        {
            var prompt = prepared.PrimaryPrompt;
            sb.AppendLine($"- Sessions in Prompt: {prompt.IncludedSessionsCount}");
            sb.AppendLine(string.Create(inv, $"- Total Chars      : {prompt.TotalChars:N0} (Est. ~{prompt.EstimatedTokens:N0} tokens)"));
            sb.AppendLine($"- Truncated        : {prompt.WasTruncated}");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            AppendSinglePreviewBlock(sb, labelPrefix: null, prompt);
        }

        return sb.ToString();
    }

    private static void AppendSinglePreviewBlock(StringBuilder sb, string? labelPrefix, BuiltAdvicePrompt prompt)
    {
        var sysFence = TextSafety.ComputeMarkdownFence(prompt.SystemPrompt, minBackticks: 3);
        var userFence = TextSafety.ComputeMarkdownFence(prompt.UserPrompt, minBackticks: 4);
        var prefix = string.IsNullOrEmpty(labelPrefix) ? string.Empty : $"{labelPrefix} - ";

        sb.AppendLine($"## {prefix}SYSTEM PROMPT");
        sb.AppendLine();
        sb.Append(sysFence).AppendLine("text");
        sb.AppendLine(prompt.SystemPrompt);
        sb.AppendLine(sysFence);
        sb.AppendLine();
        sb.AppendLine($"## {prefix}USER PROMPT");
        sb.AppendLine();
        sb.Append(userFence).AppendLine("markdown");
        sb.AppendLine(prompt.UserPrompt);
        sb.AppendLine(userFence);
    }

    private static bool IsAutoBaselineSpec(string baselineFlag, string baseDir)
    {
        var trimmed = baselineFlag.Trim();
        if (!trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Equals("previous", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // If a literal file named "auto" or "previous" exists, treat it as a file path instead
        var candidate = ResolvePath(trimmed, baseDir);
        return !File.Exists(candidate);
    }

    private static void ValidateExplicitBaselinePathIfFile(string? baselineFlag, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baselineFlag) || IsAutoBaselineSpec(baselineFlag, baseDir))
            return;

        var full = ResolvePath(baselineFlag, baseDir);
        if (!File.Exists(full))
            throw new FileNotFoundException($"Baseline analysis JSON file not found: {full}", full);
    }

    private static async Task<AnalysisReport> LoadAndValidateAnalysisReportAsync(string path, CancellationToken cancellationToken)
    {
        var jsonText = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken);
        var report = JsonSerializer.Deserialize<AnalysisReport>(jsonText, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize AnalysisReport JSON: {path}");
        ValidateAnalysisReport(report, path);
        return report;
    }

    private static async Task<(AnalysisReport? BaselineReport, string? BaselineSource)> ResolveAdviseBaselineAsync(
        string? baselineFlag,
        string inputPath,
        string fullOutDir,
        string baseDir,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baselineFlag))
            return (null, null);

        if (IsAutoBaselineSpec(baselineFlag, baseDir))
        {
            if (!Directory.Exists(fullOutDir))
            {
                await stderr.WriteLineAsync($"[WARN] --baseline auto requested, but output directory does not exist: {fullOutDir}");
                return (null, null);
            }

            var normalizedInput = Path.GetFullPath(inputPath);
            var previous = Directory.EnumerateFiles(fullOutDir, "analysis-*.json", SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .Where(fi => !string.Equals(fi.FullName, normalizedInput, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .ThenByDescending(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (previous is null)
            {
                await stderr.WriteLineAsync($"[WARN] --baseline auto requested, but no earlier analysis-*.json file was found in '{fullOutDir}'. Continuing without baseline comparison.");
                return (null, null);
            }

            var loadedPrev = await LoadAndValidateAnalysisReportAsync(previous.FullName, cancellationToken);
            return (loadedPrev, previous.Name);
        }

        var baselinePath = ResolvePath(baselineFlag, baseDir);
        if (!File.Exists(baselinePath))
            throw new FileNotFoundException($"Baseline analysis JSON file not found: {baselinePath}", baselinePath);

        var loaded = await LoadAndValidateAnalysisReportAsync(baselinePath, cancellationToken);
        return (loaded, Path.GetFileName(baselinePath));
    }

    private static async Task<int> RunWeeklyAsync(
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
            valueFlags: [
                "--raw-dir", "--db", "--out-dir", "--days", "--from", "--to", "--top-percent", "--baseline",
                "--repo", "--out", "--provider", "--model", "--max-prompt-chars", "--advice-mode", "--retention-days",
                "--html-out", "--advice"
            ],
            switchFlags: ["--purge-expired", "--vacuum", "--dry-run-prompt", "--skip-advise", "--no-advice", "--two-stage"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        // Validate all flags up front before mutating storage or calling external LLM APIs
        var rawDir = ResolvePath(parsed.GetValue("--raw-dir") ?? options.Storage.RawDir, baseDir);
        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var outDir = ResolvePath(parsed.GetValue("--out-dir") ?? options.Storage.OutputDir, baseDir);
        var baselineFlag = parsed.GetValue("--baseline");
        var repoDir = parsed.GetValue("--repo") is string explicitRepo
            ? ResolvePath(explicitRepo, baseDir)
            : baseDir;
        var explicitOut = parsed.GetValue("--out") is string outFlag
            ? ResolvePath(outFlag, baseDir)
            : null;
        var htmlOutFlag = parsed.GetValue("--html-out");
        var adviceFlag = parsed.GetValue("--advice");
        var noAdvice = parsed.HasSwitch("--no-advice");
        var purgeExpired = parsed.HasSwitch("--purge-expired");
        var vacuum = parsed.HasSwitch("--vacuum");
        var retentionFlag = parsed.GetValue("--retention-days");
        var retentionDays = ParsePositiveInt(retentionFlag, options.Storage.RetentionDays, "--retention-days");
        var dryRunPrompt = parsed.HasSwitch("--dry-run-prompt");
        var skipAdvise = parsed.HasSwitch("--skip-advise");

        if (!string.IsNullOrWhiteSpace(adviceFlag) && noAdvice)
            throw new ArgumentException("Cannot specify both --advice and --no-advice.");

        ValidateExplicitBaselinePathIfFile(baselineFlag, baseDir);

        if (!string.IsNullOrWhiteSpace(adviceFlag))
        {
            var resolvedExplicitAdvice = ResolvePath(adviceFlag, baseDir);
            if (!File.Exists(resolvedExplicitAdvice))
                throw new FileNotFoundException($"Advice Markdown file not found: {resolvedExplicitAdvice}", resolvedExplicitAdvice);
        }

        if (parsed.GetValue("--top-percent") is string topPctStr)
        {
            if (!double.TryParse(topPctStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) || double.IsNaN(pct) || pct <= 0 || pct > 100)
                throw new ArgumentException("--top-percent must be a number in (0, 100].");
            options.Analysis.TopPercent = pct;
        }

        var (fromUtc, toUtc) = ResolvePeriod(parsed.GetValue("--days"), parsed.GetValue("--from"), parsed.GetValue("--to"));
        ApplyAdviceOverrides(parsed, options);

        if (!purgeExpired)
        {
            if (vacuum)
                await stderr.WriteLineAsync("[WARN] --vacuum has no effect on 'weekly' unless --purge-expired is also specified.");
            if (!string.IsNullOrWhiteSpace(retentionFlag))
                await stderr.WriteLineAsync("[WARN] --retention-days has no effect on 'weekly' unless --purge-expired is also specified.");
        }

        if (skipAdvise && dryRunPrompt)
        {
            await stderr.WriteLineAsync("[WARN] --dry-run-prompt is ignored when --skip-advise is specified.");
        }

        if (string.IsNullOrWhiteSpace(htmlOutFlag) && (!string.IsNullOrWhiteSpace(adviceFlag) || noAdvice))
        {
            await stderr.WriteLineAsync("[WARN] --advice / --no-advice has no effect on 'weekly' unless --html-out is also specified.");
        }

        await stdout.WriteLineAsync("[1/3] Running ingest...");
        await ExecuteIngestAsync(rawDir, dbPath, purgeExpired, vacuum, retentionDays, options, stdout, stderr, cancellationToken);
        await stdout.WriteLineAsync();

        await stdout.WriteLineAsync("[2/3] Running analyze...");
        var (analysisReport, jsonPath, _) = await ExecuteAnalyzeAsync(dbPath, outDir, fromUtc, toUtc, baselineFlag, repoDir, baseDir, options, stdout, cancellationToken);
        await stdout.WriteLineAsync();

        string? generatedAdvicePath = null;
        if (skipAdvise)
        {
            await stdout.WriteLineAsync("[3/3] Advise step skipped (--skip-advise).");
        }
        else
        {
            await stdout.WriteLineAsync(dryRunPrompt ? "[3/3] Building advice prompt preview (--dry-run-prompt)..." : "[3/3] Generating AI improvement advice...");
            // Baseline comparison and RuleAttribution (if assets were found) are already embedded in analysisReport from step [2/3]
            generatedAdvicePath = await ExecuteAdviseAsync(
                jsonPath,
                baselineFlag: null,
                baseDir,
                repoDir,
                outDir,
                explicitOut,
                dryRunPrompt,
                options,
                stdout,
                stderr,
                chatClientFactory,
                cancellationToken,
                precomputedRuleAttribution: analysisReport.RuleAttribution,
                explicitDbPath: null,
                fallbackDbPath: dbPath);
        }

        if (!string.IsNullOrWhiteSpace(htmlOutFlag))
        {
            await stdout.WriteLineAsync();
            var htmlOutPath = ResolvePath(htmlOutFlag, baseDir);
            string? adviceForHtml = noAdvice
                ? null
                : !string.IsNullOrWhiteSpace(adviceFlag)
                    ? ResolvePath(adviceFlag, baseDir)
                    : generatedAdvicePath ?? ResolveAdviceMarkdownPath(null, false, outDir, baseDir, autoDiscover: true);
            var teamRuleSummary = analysisReport.RuleAttribution is not null
                ? RuleAttributionAnalyzer.ToTeamHtmlSummary(analysisReport.RuleAttribution)
                : null;
            await ExecuteGenerateTeamHtmlReportAsync(dbPath, htmlOutPath, fromUtc, toUtc, adviceForHtml, teamRuleSummary, options, stdout, cancellationToken);
        }

        return 0;
    }

    private static async Task<int> RunReportAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(
            args,
            valueFlags: ["--db", "--out-dir", "--out", "--days", "--from", "--to", "--repo", "--advice"],
            switchFlags: ["--no-advice"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var outDir = ResolvePath(parsed.GetValue("--out-dir") ?? options.Storage.OutputDir, baseDir);
        var repoDir = parsed.GetValue("--repo") is string explicitRepo
            ? ResolvePath(explicitRepo, baseDir)
            : null;
        var adviceFlag = parsed.GetValue("--advice");
        var noAdvice = parsed.HasSwitch("--no-advice");

        if (!string.IsNullOrWhiteSpace(adviceFlag) && noAdvice)
            throw new ArgumentException("Cannot specify both --advice and --no-advice.");

        if (repoDir is not null && !Directory.Exists(repoDir))
            throw new DirectoryNotFoundException($"Repository directory not found: {repoDir}");

        var (fromUtc, toUtc) = ResolvePeriod(parsed.GetValue("--days"), parsed.GetValue("--from"), parsed.GetValue("--to"));
        var advicePath = ResolveAdviceMarkdownPath(adviceFlag, noAdvice, outDir, baseDir, autoDiscover: true);

        TeamHtmlRuleAttributionSummary? teamRuleSummary = null;
        if (repoDir is not null)
        {
            var scanner = new CopilotAssetScanner(options.Advice);
            var assets = await scanner.ScanAsync(repoDir, cancellationToken);
            if (assets.Count > 0)
            {
                var readRepo = new TelemetryReadRepository(dbPath);
                var (_, _, sessions) = await readRepo.GetSessionsForRuleAttributionAsync(
                    new TelemetryQueryFilter
                    {
                        FromUtc = fromUtc,
                        ToUtc = toUtc,
                        AllowedRepositories = options.Analysis.AllowedRepositories
                    },
                    cancellationToken);
                var repoLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoDir)));
                var ra = RuleAttributionAnalyzer.Analyze(assets, sessions, repoLabel, options.Advice.AssetAudit);
                teamRuleSummary = RuleAttributionAnalyzer.ToTeamHtmlSummary(ra);
            }
        }

        var inv = CultureInfo.InvariantCulture;
        var stamp = string.Create(inv, $"{fromUtc:yyyyMMdd}_to_{toUtc:yyyyMMdd}");
        var htmlOutPath = parsed.GetValue("--out") is string explicitOut
            ? ResolvePath(explicitOut, baseDir)
            : Path.Combine(outDir, $"team-report-{stamp}.html");

        await ExecuteGenerateTeamHtmlReportAsync(dbPath, htmlOutPath, fromUtc, toUtc, advicePath, teamRuleSummary, options, stdout, cancellationToken);

        _ = stderr;
        return 0;
    }

    private static async Task ExecuteGenerateTeamHtmlReportAsync(
        string dbPath,
        string htmlOutPath,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? adviceMarkdownPath,
        TeamHtmlRuleAttributionSummary? ruleAttributionSummary,
        AdvisorOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        string? adviceMarkdown = null;
        string? adviceSourceName = null;
        if (!string.IsNullOrWhiteSpace(adviceMarkdownPath))
        {
            adviceMarkdown = await File.ReadAllTextAsync(adviceMarkdownPath, Encoding.UTF8, cancellationToken);
            adviceSourceName = Path.GetFileName(adviceMarkdownPath);
        }

        var readRepo = new TelemetryReadRepository(dbPath);
        var model = await readRepo.GetTeamReportModelAsync(
            fromUtc,
            toUtc,
            options.Analysis,
            adviceMarkdown,
            adviceSourceName,
            cancellationToken: cancellationToken,
            ruleAttribution: ruleAttributionSummary);

        var html = TeamHtmlReportRenderer.Render(model);
        var outDir = Path.GetDirectoryName(htmlOutPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        await File.WriteAllTextAsync(htmlOutPath, html, new UTF8Encoding(false), cancellationToken);

        var inv = CultureInfo.InvariantCulture;
        await stdout.WriteLineAsync("=== Team HTML Report Generated ===");
        await stdout.WriteLineAsync($"Period (UTC)             : {model.FromUtc} -> {model.ToUtc}");
        await stdout.WriteLineAsync($"Sessions / Chat Turns    : {model.Overall.TotalSessions:N0} / {model.Overall.TotalChatTurns:N0}");
        await stdout.WriteLineAsync(string.Create(inv, $"Weighted Cache Hit Rate  : {model.Overall.WeightedCacheHitRatePct:F2}%"));
        if (model.RuleAttribution is { TotalRules: > 0 } ra)
        {
            await stdout.WriteLineAsync(string.Create(inv,
                $"Rule Attribution         : {ra.TotalRules} rules ({ra.ScannedAssetFiles} files) | followed={ra.FollowedRules}, violated={ra.ViolatedRules}, mixed={ra.MixedRules}"));
        }
        await stdout.WriteLineAsync($"Embedded Advice          : {adviceSourceName ?? "(none)"}");
        await stdout.WriteLineAsync($"HTML Report              : {htmlOutPath} ({FormatBytes(new FileInfo(htmlOutPath).Length)})");
    }

    private static string? ResolveAdviceMarkdownPath(
        string? explicitAdviceFlag,
        bool noAdvice,
        string fullOutDir,
        string baseDir,
        bool autoDiscover)
    {
        if (noAdvice)
            return null;

        if (!string.IsNullOrWhiteSpace(explicitAdviceFlag))
        {
            var full = ResolvePath(explicitAdviceFlag, baseDir);
            if (!File.Exists(full))
                throw new FileNotFoundException($"Advice Markdown file not found: {full}", full);
            return full;
        }

        if (!autoDiscover || !Directory.Exists(fullOutDir))
            return null;

        return Directory.EnumerateFiles(fullOutDir, "advice-*.md", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .ThenByDescending(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault()?.FullName;
    }

    private static async Task<int> RunServeAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(
            args,
            valueFlags: ["--db", "--port", "--host", "--reports-dir", "--repo", "--tls-cert", "--tls-key", "--tls-min-version"],
            switchFlags: ["--open"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var reportsDir = ResolvePath(parsed.GetValue("--reports-dir") ?? options.Storage.OutputDir, baseDir);
        var repoDir = parsed.GetValue("--repo") is string explicitRepo
            ? ResolvePath(explicitRepo, baseDir)
            : null;
        if (repoDir is not null && !Directory.Exists(repoDir))
            throw new DirectoryNotFoundException($"Repository directory not found: {repoDir}");

        var host = parsed.GetValue("--host")?.Trim();
        if (string.IsNullOrEmpty(host))
            host = "127.0.0.1";

        int port = 5000;
        if (parsed.GetValue("--port") is string portStr)
        {
            if (!int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                throw new ArgumentException("--port must be an integer between 1 and 65535.");
        }

        var tlsCertFlag = parsed.GetValue("--tls-cert");
        var tlsKeyFlag = parsed.GetValue("--tls-key");
        var tlsMinVersion = parsed.GetValue("--tls-min-version")?.Trim();
        if (string.IsNullOrEmpty(tlsMinVersion))
            tlsMinVersion = "1.3";

        _ = TelemetryWebHost.ResolveSslProtocols(tlsMinVersion);

        bool hasCert = !string.IsNullOrWhiteSpace(tlsCertFlag);
        bool hasKey = !string.IsNullOrWhiteSpace(tlsKeyFlag);
        if (hasCert != hasKey)
            throw new ArgumentException("Both --tls-cert and --tls-key must be specified together to enable HTTPS.");

        string? tlsCertPath = hasCert ? ResolvePath(tlsCertFlag!, baseDir) : null;
        string? tlsKeyPath = hasKey ? ResolvePath(tlsKeyFlag!, baseDir) : null;
        if (tlsCertPath is not null && !File.Exists(tlsCertPath))
            throw new FileNotFoundException($"TLS certificate file not found: {tlsCertPath}", tlsCertPath);
        if (tlsKeyPath is not null && !File.Exists(tlsKeyPath))
            throw new FileNotFoundException($"TLS private key file not found: {tlsKeyPath}", tlsKeyPath);

        var openBrowser = parsed.HasSwitch("--open");

        var webOptions = new WebServerOptions
        {
            DbPath = dbPath,
            ReportsDir = reportsDir,
            RepoDir = repoDir,
            Host = host,
            Port = port,
            OpenBrowser = openBrowser,
            TlsCertPath = tlsCertPath,
            TlsKeyPath = tlsKeyPath,
            TlsMinVersion = tlsMinVersion,
            AnalysisOptions = options.Analysis,
            AdviceOptions = options.Advice
        };

        await TelemetryWebHost.RunAsync(webOptions, stdout, stderr, cancellationToken);
        return 0;
    }

    private static async Task<int> RunStatsAsync(
        string[] args,
        AdvisorOptions options,
        string baseDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var parsed = ParseOptions(args, valueFlags: ["--db"], switchFlags: ["--json"]);
        if (parsed.HelpRequested)
        {
            PrintUsage(stdout);
            return 0;
        }

        var dbPath = ResolvePath(parsed.GetValue("--db") ?? options.Storage.DbPath, baseDir);
        var asJson = parsed.HasSwitch("--json");

        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync(cancellationToken);
        var stats = await repo.GetDatabaseStatsAsync(cancellationToken);

        if (asJson)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(stats, JsonOptions));
            _ = stderr;
            return 0;
        }

        var inv = CultureInfo.InvariantCulture;
        await stdout.WriteLineAsync("=== Database Statistics ===");
        await stdout.WriteLineAsync($"SQLite DB           : {stats.DbPath}");
        await stdout.WriteLineAsync($"DB Size / WAL Size  : {FormatBytes(stats.DbSizeBytes)} / {FormatBytes(stats.WalSizeBytes)} (journal_mode={stats.JournalMode})");
        await stdout.WriteLineAsync(string.Create(inv, $"Tracked Ingest Files: {stats.TrackedIngestFiles:N0}"));
        await stdout.WriteLineAsync(string.Create(inv, $"Sessions            : {stats.TotalSessions:N0}"));
        await stdout.WriteLineAsync(string.Create(inv, $"Spans               : {stats.TotalSpans:N0} (chat: {stats.TotalChatSpans:N0})"));
        await stdout.WriteLineAsync(string.Create(inv, $"Tool Calls          : {stats.TotalToolCalls:N0} (errors: {stats.TotalToolErrors:N0})"));
        var range = stats.EarliestSpanUtc is not null && stats.LatestSpanUtc is not null
            ? $"{stats.EarliestSpanUtc} .. {stats.LatestSpanUtc}"
            : "(empty)";
        await stdout.WriteLineAsync($"Time Range (UTC)    : {range}");
        await stdout.WriteLineAsync(string.Create(inv, $"Chat Tokens         : input={stats.TotalChatInputTokens:N0}, output={stats.TotalChatOutputTokens:N0}, cache_read={stats.TotalChatCacheReadTokens:N0}, cache_create={stats.TotalChatCacheCreationTokens:N0}"));
        await stdout.WriteLineAsync(string.Create(inv, $"Weighted Cache Hit  : {stats.WeightedCacheHitRatePct:F2}%"));

        if (stats.Clients.Count > 0)
        {
            var clientsText = string.Join(", ", stats.Clients.Select(c => string.Create(inv, $"{c.SourceClient} ({c.SessionCount:N0})")));
            await stdout.WriteLineAsync($"Clients             : {clientsText}");
        }

        if (stats.TopModels.Count > 0)
        {
            await stdout.WriteLineAsync("Top Models (chat)   :");
            foreach (var m in stats.TopModels)
            {
                await stdout.WriteLineAsync(string.Create(inv,
                    $"  - {m.Model}: turns={m.ChatTurns:N0}, input={m.InputTokens:N0}, cache_read={m.CacheReadInputTokens:N0} ({m.WeightedCacheHitRatePct:F2}%)"));
            }
        }

        _ = stderr;
        return 0;
    }

    private static string FormatBytes(long bytes)
    {
        var inv = CultureInfo.InvariantCulture;
        if (bytes < 1024) return string.Create(inv, $"{bytes} B");
        if (bytes < 1024 * 1024) return string.Create(inv, $"{bytes / 1024.0:F1} KB");
        if (bytes < 1024L * 1024L * 1024L) return string.Create(inv, $"{bytes / (1024.0 * 1024.0):F2} MB");
        return string.Create(inv, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB");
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
        var parsed = ParseOptions(
            args,
            valueFlags: ["--query", "-q", "--limit", "--db", "--session", "--op", "--from", "--to"],
            switchFlags: ["--json"]);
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
        var asJson = parsed.HasSwitch("--json");

        var sessionFilter = parsed.GetValue("--session");
        var opFilter = parsed.GetValue("--op");
        DateTimeOffset? fromUtc = parsed.GetValue("--from") is string fromStr && !string.IsNullOrWhiteSpace(fromStr)
            ? ParseDateTimeOffsetUtc(fromStr, "--from", endOfDayIfDateOnly: false)
            : null;
        DateTimeOffset? toUtc = parsed.GetValue("--to") is string toStr && !string.IsNullOrWhiteSpace(toStr)
            ? ParseDateTimeOffsetUtc(toStr, "--to", endOfDayIfDateOnly: true)
            : null;

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value >= toUtc.Value)
            throw new ArgumentException($"--from ({fromUtc.Value:O}) must be earlier than --to ({toUtc.Value:O}).");

        SearchFilter? filter = !string.IsNullOrWhiteSpace(sessionFilter)
            || !string.IsNullOrWhiteSpace(opFilter)
            || fromUtc.HasValue
            || toUtc.HasValue
            ? new SearchFilter
            {
                SessionId = sessionFilter,
                OperationName = opFilter,
                FromUtc = fromUtc,
                ToUtc = toUtc
            }
            : null;

        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync(cancellationToken);

        var hits = await repo.SearchMessagesAsync(query, limit, filter, cancellationToken);

        if (asJson)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(hits, JsonOptions));
            _ = stderr;
            return 0;
        }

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
              ingest    Incrementally & idempotently ingest OTel Collector JSONL (.jsonl / .jsonl.gz) into SQLite
                        Options:
                          --raw-dir <dir>         Directory containing traces.jsonl (default: config/env)
                          --db <path>             SQLite DB path (default: ./data/telemetry.db)
                          --purge-expired         Also purge records older than retention period after ingest
                          --retention-days <N>    Retention days when --purge-expired is set (default: 90)
                          --vacuum                Run WAL checkpoint + VACUUM after auto-purge

              analyze   Aggregate chat-span metrics, cross-session signals & extract top inefficient sessions (JSON + Markdown)
                        Options:
                          --days <N>              Lookback window in days (default: 7; also works with --from or --to)
                          --from <yyyy-MM-dd|ISO> Start UTC timestamp (inclusive)
                          --to <yyyy-MM-dd|ISO>   End UTC timestamp (exclusive; date-only includes that full day)
                          --top-percent <P>       Top percentage of sessions to extract (default: 10.0)
                          --baseline <path|auto>  Compare against prior analysis-*.json or previous equal DB window ('auto')
                          --repo <dir>            Optional target repo to evaluate line-by-line instruction/Skill effectiveness
                          --db <path>             SQLite DB path
                          --out-dir <dir>         Output directory for JSON/Markdown reports (default: ./output)
                          --html-out <path>       Also generate a privacy-safe offline single-file HTML team report
                          --advice <path>         Advice Markdown to embed when --html-out is set (default: latest)
                          --no-advice             Omit AI advice section when --html-out is set

              advise    Generate AI improvement report (asset audit, hybrid rule-line attribution, dead-skill & bloat cleanup, model guide)
                        Options:
                          --input <path>          Phase 2 analysis-*.json path (default: latest in --out-dir)
                          --baseline <path|auto>  Compare against prior analysis-*.json (or previous file in --out-dir with 'auto')
                          --repo <dir>            Target repo directory to scan .github/ & SKILL.md (default: cwd)
                          --db <path>             Optional SQLite DB path for full-session line-by-line rule attribution
                          --out <path>            Explicit output Markdown file path
                          --out-dir <dir>         Output directory when --out is omitted (default: ./output)
                          --provider <name>       Override LLM provider: OpenAICompatible | AzureOpenAI | CopilotCli
                          --model <name>          Override LLM model or Azure OpenAI deployment name
                          --two-stage             Use 2-stage LLM calls (Stage 1: Asset Audit -> Stage 2: Issue Remediation)
                          --advice-mode <mode>    Override Advice.Mode: SingleStage | TwoStage
                          --max-prompt-chars <N>  Prompt character budget cap (default: 32000)
                          --dry-run-prompt        Save/inspect optimized prompt(s) without calling any LLM API

              weekly    Run end-to-end pipeline in one command: ingest -> analyze -> advise (-> optional HTML report)
                        Options:
                          Accepts ingest, analyze, and advise options (including --baseline, --two-stage, --repo) plus:
                          --skip-advise           Stop after analyze without running LLM advice generation
                          --html-out <path>       Also write a privacy-safe single-file HTML report after pipeline

              report    Generate a privacy-safe offline single-file HTML report for team sharing (read-only SQLite)
                        Options:
                          --db <path>             SQLite DB path (Mode=ReadOnly; default: ./data/telemetry.db)
                          --days <N>              Lookback window in days (default: 7; also works with --from or --to)
                          --from <yyyy-MM-dd|ISO> Start UTC timestamp (inclusive)
                          --to <yyyy-MM-dd|ISO>   End UTC timestamp (exclusive; date-only includes that full day)
                          --repo <dir>            Optional target repo to embed privacy-safe aggregate rule-line effectiveness
                          --advice <path>         AI improvement advice Markdown to embed (default: latest in --out-dir)
                          --no-advice             Do not embed any AI advice Markdown
                          --out <path>            Explicit output HTML file path
                          --out-dir <dir>         Output directory when --out is omitted (default: ./output)

              serve     Start local read-only ASP.NET Core Web UI (Overview, Anomalies, Trace & Chat Viewer, Search & Advice, Rules & Skills)
                        Options:
                          --db <path>             SQLite DB path (Mode=ReadOnly; default: ./data/telemetry.db)
                          --port <N>              TCP port to listen on (default: 5000)
                          --host <addr>           Bind address (default: 127.0.0.1; localhost-only unless overridden)
                          --reports-dir <dir>     Directory containing Markdown advice/summary reports (default: ./output)
                          --repo <dir>            Optional target repo for live line-by-line rule & Skill effectiveness analysis
                          --tls-cert <pem>        Enable HTTPS with PEM server certificate (requires --tls-key)
                          --tls-key <pem>         PEM private key for HTTPS (unencrypted; requires --tls-cert)
                          --tls-min-version <ver> Minimum TLS version when HTTPS is enabled: 1.3 (default) | 1.2
                          --open                  Open default browser automatically after startup

              stats     Show SQLite database health, storage size, token totals, clients, and top models
                        Options:
                          --db <path>             SQLite DB path
                          --json                  Output statistics as machine-readable JSON

              purge     Delete records older than retention days from SQLite (syncs FTS5 index)
                        Options:
                          --retention-days <N>    Retention days (default: 90)
                          --dry-run               Preview affected counts without deleting
                          --vacuum                Run WAL checkpoint + VACUUM after deletion
                          --db <path>             SQLite DB path

              search    Full-text search sanitized chat messages via SQLite FTS5 trigram (LIKE fallback <=2 chars)
                        Options:
                          --query, -q <text>      Search keyword (Japanese / English supported)
                          --session <id>          Filter results to a specific session ID
                          --op <name>             Filter by operation name (e.g., chat, execute_tool, invoke_agent)
                          --from <yyyy-MM-dd|ISO> Filter spans at or after UTC timestamp
                          --to <yyyy-MM-dd|ISO>   Filter spans before UTC timestamp (date-only includes full day)
                          --limit <N>             Max hits to display (default: 20)
                          --json                  Output search hits as machine-readable JSON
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
