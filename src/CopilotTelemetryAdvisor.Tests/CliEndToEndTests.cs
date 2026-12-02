using System.Text;
using System.Text.Json;
using CopilotTelemetryAdvisor.Cli;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class CliEndToEndTests : IDisposable
{
    private readonly string _tempDir;

    public CliEndToEndTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-cli-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "raw"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "out"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Cli_IngestAnalyzeSearchPurge_EndToEndFlowWorks()
    {
        var rawDir = Path.Combine(_tempDir, "raw");
        var dbPath = Path.Combine(_tempDir, "telemetry.db");
        var outDir = Path.Combine(_tempDir, "out");
        var now = DateTimeOffset.UtcNow;

        // Write realistic OTLP JSONL with an inefficient session (overprovisioned opus + tool errors)
        var line = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("traceE2E", "agentE2E", null, "sess-e2e", "invoke_agent", "invoke_agent", now.AddMinutes(-10),
                model: "claude-opus-4", inputTokens: 15_000, outputTokens: 200, cacheReadTokens: 3_000),
            TestOtlpFactory.MakeSpan("traceE2E", "chatE2E", "agentE2E", "sess-e2e", "chat", "chat", now.AddMinutes(-9),
                model: "claude-opus-4", inputTokens: 15_000, outputTokens: 200, cacheReadTokens: 3_000,
                inputMessages: "単体テスト失敗の原因を調べて", outputMessages: "確認します"),
            TestOtlpFactory.MakeSpan("traceE2E", "tool1", "agentE2E", "sess-e2e", "execute_tool run_in_terminal", "execute_tool", now.AddMinutes(-8),
                toolName: "run_in_terminal", isError: true, statusMessage: "Build failed"),
            TestOtlpFactory.MakeSpan("traceE2E", "tool2", "agentE2E", "sess-e2e", "execute_tool run_in_terminal", "execute_tool", now.AddMinutes(-7),
                toolName: "run_in_terminal", isError: true, statusMessage: "Build failed again"));

        await File.WriteAllTextAsync(Path.Combine(rawDir, "traces.jsonl"), line + "\n", new UTF8Encoding(false));

        // 1. ingest
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var rcIngest = await CliRunner.RunAsync(["ingest", "--raw-dir", rawDir, "--db", dbPath], stdout, stderr, _tempDir);
        Assert.Equal(0, rcIngest);
        Assert.Contains("Spans Inserted    : 4", stdout.ToString());

        // 2. analyze
        stdout = new StringWriter();
        stderr = new StringWriter();
        var rcAnalyze = await CliRunner.RunAsync(["analyze", "--days", "7", "--db", dbPath, "--out-dir", outDir], stdout, stderr, _tempDir);
        Assert.Equal(0, rcAnalyze);
        Assert.Contains("Weighted Cache Hit Rate  : 20.00%", stdout.ToString());

        var jsonFiles = Directory.GetFiles(outDir, "analysis-*.json");
        var mdFiles = Directory.GetFiles(outDir, "summary-*.md");
        Assert.Single(jsonFiles);
        Assert.Single(mdFiles);

        var jsonDoc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonFiles[0]));
        Assert.Equal(15_000, jsonDoc.RootElement.GetProperty("overall").GetProperty("totalInputTokens").GetInt64());
        Assert.Equal(20.0, jsonDoc.RootElement.GetProperty("overall").GetProperty("weightedCacheHitRatePct").GetDouble());
        Assert.Equal(1, jsonDoc.RootElement.GetProperty("inefficientSessions").GetArrayLength());

        var mdText = await File.ReadAllTextAsync(mdFiles[0]);
        Assert.Contains("GitHub Copilot 利用分析サマリー", mdText);
        Assert.Contains("`claude-opus-4`", mdText);
        Assert.Contains("sess-e2e", mdText);

        // 3. search (FTS5 Japanese)
        stdout = new StringWriter();
        stderr = new StringWriter();
        var rcSearch = await CliRunner.RunAsync(["search", "--query", "単体テスト", "--db", dbPath], stdout, stderr, _tempDir);
        Assert.Equal(0, rcSearch);
        Assert.Contains("sess-e2e", stdout.ToString());

        // 4. purge --dry-run (90 days -> 0 affected)
        stdout = new StringWriter();
        stderr = new StringWriter();
        var rcPurge = await CliRunner.RunAsync(["purge", "--retention-days", "90", "--dry-run", "--db", dbPath], stdout, stderr, _tempDir);
        Assert.Equal(0, rcPurge);
        Assert.Contains("Sessions        : 0", stdout.ToString());
    }

    [Fact]
    public async Task Cli_RelativeWorkingDirPaths_HelpAsQueryValue_PeriodCombinations_AndWarnings()
    {
        var rawDir = Path.Combine(_tempDir, "raw");
        var t0 = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

        var line = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trHelp", "spHelp", null, "sess-help-query", "chat", "chat", t0,
                model: "gpt-4.1-mini", inputTokens: 1000, outputTokens: 100, cacheReadTokens: 800,
                inputMessages: "Please help with authentication setup"));
        await File.WriteAllTextAsync(Path.Combine(rawDir, "traces.jsonl"), line + "\n", new UTF8Encoding(false));

        // 1. Relative paths must resolve against workingDir (_tempDir), not process CWD
        var ingestOut = new StringWriter();
        var ingestErr = new StringWriter();
        var rcIngest = await CliRunner.RunAsync(["ingest", "--raw-dir", "./raw", "--db", "./telemetry.db", "--vacuum"], ingestOut, ingestErr, _tempDir);
        Assert.Equal(0, rcIngest);
        Assert.True(File.Exists(Path.Combine(_tempDir, "telemetry.db")));
        Assert.Contains("--vacuum has no effect", ingestErr.ToString());

        // 2. Searching for the literal word "help" must execute search, NOT print CLI usage
        var searchOut = new StringWriter();
        var searchErr = new StringWriter();
        var rcSearch = await CliRunner.RunAsync(["search", "--query", "help", "--db", "./telemetry.db"], searchOut, searchErr, _tempDir);
        Assert.Equal(0, rcSearch);
        Assert.Contains("sess-help-query", searchOut.ToString());
        Assert.DoesNotContain("Usage:", searchOut.ToString());

        // 3. --to + --days combination works intuitively
        var analyzeToOut = new StringWriter();
        var analyzeToErr = new StringWriter();
        var rcTo = await CliRunner.RunAsync(["analyze", "--to", "2026-12-03", "--days", "3", "--db", "./telemetry.db", "--out-dir", "./out"], analyzeToOut, analyzeToErr, _tempDir);
        Assert.Equal(0, rcTo);
        Assert.Contains("2026-12-01T00:00:00.000Z -> 2026-12-04T00:00:00.000Z", analyzeToOut.ToString());

        // 4. --from + --days combination works intuitively
        var analyzeFromOut = new StringWriter();
        var analyzeFromErr = new StringWriter();
        var rcFrom = await CliRunner.RunAsync(["analyze", "--from", "2026-12-01", "--days", "3", "--db", "./telemetry.db", "--out-dir", "./out-from"], analyzeFromOut, analyzeFromErr, _tempDir);
        Assert.Equal(0, rcFrom);
        Assert.Contains("2026-12-01T00:00:00.000Z -> 2026-12-04T00:00:00.000Z", analyzeFromOut.ToString());

        // 5. Specifying --from, --to, and --days together fails fast with exit code 2
        var invalidOut = new StringWriter();
        var invalidErr = new StringWriter();
        var rcInvalid = await CliRunner.RunAsync(["analyze", "--from", "2026-12-01", "--to", "2026-12-03", "--days", "3", "--db", "./telemetry.db"], invalidOut, invalidErr, _tempDir);
        Assert.Equal(2, rcInvalid);
        Assert.Contains("Cannot specify --days", invalidErr.ToString());

        // 6. advise --dry-run-prompt with explicit --input and --out does not create unused --out-dir
        var analysisJson = Directory.GetFiles(Path.Combine(_tempDir, "out"), "analysis-*.json").Single();
        var unusedOutDir = Path.Combine(_tempDir, "should-not-exist");
        var explicitPreview = Path.Combine(_tempDir, "custom-preview", "preview.md");
        var advOut = new StringWriter();
        var advErr = new StringWriter();
        var rcAdv = await CliRunner.RunAsync(
            ["advise", "--input", analysisJson, "--repo", ".", "--out-dir", unusedOutDir, "--out", explicitPreview, "--dry-run-prompt"],
            advOut, advErr, _tempDir);
        Assert.Equal(0, rcAdv);
        Assert.True(File.Exists(explicitPreview));
        Assert.False(Directory.Exists(unusedOutDir));
    }

    [Fact]
    public async Task ConfigurationLoader_ParsesExportAndCommentsInDotEnv_AndReplacesExcludedDirectories()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, ".env"), """
            # Test .env
            export CTA_RETENTION_DAYS=45 # keep 45 days
            CTA_COPILOT_CLI_EXECUTABLE=my-copilot # custom cli
            CTA_COPILOT_CLI_ARGUMENTS="-p --quiet"
            CTA_COPILOT_CLI_TIMEOUT_SECONDS=90
            """, new UTF8Encoding(false));

        await File.WriteAllTextAsync(Path.Combine(_tempDir, "appsettings.Local.json"), """
            {
              "Advice": {
                "ExcludedDirectories": [".git", "vendor"]
              }
            }
            """, new UTF8Encoding(false));

        var loaded = ConfigurationLoader.Load(_tempDir);
        Assert.Equal(45, loaded.Storage.RetentionDays);
        Assert.Equal("my-copilot", loaded.Advice.CopilotCli.Executable);
        Assert.Equal("-p --quiet", loaded.Advice.CopilotCli.Arguments);
        Assert.Equal(90, loaded.Advice.CopilotCli.TimeoutSeconds);
        Assert.Equal([".git", "vendor"], loaded.Advice.ExcludedDirectories);
    }

    [Fact]
    public async Task Cli_Stats_Weekly_AndFilteredJsonSearch_EndToEnd()
    {
        var rawDir = Path.Combine(_tempDir, "raw");
        var dbPath = Path.Combine(_tempDir, "telemetry.db");
        var outDir = Path.Combine(_tempDir, "out");
        var repoDir = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".github"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "copilot-instructions.md"), "# Rules\nKeep diffs small.");

        var t1 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 2, 11, 0, 0, TimeSpan.Zero);

        var line = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trW1", "spW1", null, "sess-w1", "chat", "chat", t1, durationMs: 420,
                model: "claude-opus-4", inputTokens: 12_000, outputTokens: 200, cacheReadTokens: 2_400,
                inputMessages: "ビルド失敗の原因を確認"),
            TestOtlpFactory.MakeSpan("trW1", "spW2", "spW1", "sess-w1", "execute_tool", "execute_tool", t1.AddSeconds(2), durationMs: 150,
                toolName: "run_in_terminal", isError: true, statusMessage: "ビルド失敗 exit 1"),
            TestOtlpFactory.MakeSpan("trW2", "spW3", null, "sess-w2", "chat", "chat", t2, durationMs: 180,
                model: "gpt-4.1-mini", inputTokens: 4_000, outputTokens: 100, cacheReadTokens: 3_200,
                inputMessages: "ビルド失敗の別件調査"));
        await File.WriteAllTextAsync(Path.Combine(rawDir, "traces.jsonl"), line + "\n", new UTF8Encoding(false));

        // 1. weekly --dry-run-prompt runs ingest -> analyze -> prompt preview in one shot
        var weeklyOut = new StringWriter();
        var weeklyErr = new StringWriter();
        var previewFile = Path.Combine(outDir, "weekly-preview.md");
        var rcWeekly = await CliRunner.RunAsync(
            ["weekly", "--raw-dir", rawDir, "--db", dbPath, "--out-dir", outDir, "--from", "2026-12-01", "--to", "2026-12-02", "--repo", repoDir, "--out", previewFile, "--dry-run-prompt"],
            weeklyOut, weeklyErr, _tempDir);
        Assert.Equal(0, rcWeekly);
        Assert.Contains("[1/3] Running ingest...", weeklyOut.ToString());
        Assert.Contains("[2/3] Running analyze...", weeklyOut.ToString());
        Assert.Contains("[3/3] Building advice prompt preview", weeklyOut.ToString());
        Assert.True(File.Exists(previewFile));
        Assert.Contains("sess-w1", await File.ReadAllTextAsync(previewFile));

        // 2. weekly --skip-advise skips LLM step cleanly
        var skipOut = new StringWriter();
        var skipErr = new StringWriter();
        var rcSkip = await CliRunner.RunAsync(
            ["weekly", "--raw-dir", rawDir, "--db", dbPath, "--out-dir", outDir, "--from", "2026-12-01", "--to", "2026-12-02", "--skip-advise"],
            skipOut, skipErr, _tempDir);
        Assert.Equal(0, rcSkip);
        Assert.Contains("[3/3] Advise step skipped (--skip-advise).", skipOut.ToString());

        // 3. stats (human-readable & --json)
        var statsTextOut = new StringWriter();
        var rcStats = await CliRunner.RunAsync(["stats", "--db", dbPath], statsTextOut, new StringWriter(), _tempDir);
        Assert.Equal(0, rcStats);
        Assert.Contains("=== Database Statistics ===", statsTextOut.ToString());
        Assert.Contains("Sessions            : 2", statsTextOut.ToString());

        var statsJsonOut = new StringWriter();
        var rcStatsJson = await CliRunner.RunAsync(["stats", "--db", dbPath, "--json"], statsJsonOut, new StringWriter(), _tempDir);
        Assert.Equal(0, rcStatsJson);
        using (var doc = JsonDocument.Parse(statsJsonOut.ToString()))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("totalSessions").GetInt32());
            Assert.Equal(3, doc.RootElement.GetProperty("totalSpans").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("totalChatSpans").GetInt32());
            Assert.Equal(16_000, doc.RootElement.GetProperty("totalChatInputTokens").GetInt64());
        }

        // 4. search with --session, --op, --from/--to, and --json
        var searchJsonOut = new StringWriter();
        var rcSearch = await CliRunner.RunAsync(
            ["search", "--query", "ビルド失敗", "--op", "chat", "--from", "2026-12-02", "--to", "2026-12-02", "--json", "--db", dbPath],
            searchJsonOut, new StringWriter(), _tempDir);
        Assert.Equal(0, rcSearch);
        using (var doc = JsonDocument.Parse(searchJsonOut.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetArrayLength());
            Assert.Equal("sess-w2", doc.RootElement[0].GetProperty("sessionId").GetString());
        }

        // 5. search with invalid date range (--from >= --to) returns exit code 2
        var badErr = new StringWriter();
        var rcBad = await CliRunner.RunAsync(
            ["search", "--query", "ビルド失敗", "--from", "2026-12-05", "--to", "2026-12-01", "--db", dbPath],
            new StringWriter(), badErr, _tempDir);
        Assert.Equal(2, rcBad);
        Assert.Contains("must be earlier than --to", badErr.ToString());
    }
}
