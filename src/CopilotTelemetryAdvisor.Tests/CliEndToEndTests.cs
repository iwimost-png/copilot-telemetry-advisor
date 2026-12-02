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
}
