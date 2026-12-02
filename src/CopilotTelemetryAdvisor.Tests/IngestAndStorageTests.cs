using System.Text;
using System.Text.Json;
using CopilotTelemetryAdvisor.Core.Ingest;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class TestOtlpFactory
{
    public static string BuildOtlpLine(params object[] spans)
    {
        var payload = new
        {
            resourceSpans = new[]
            {
                new
                {
                    resource = new
                    {
                        attributes = new object[]
                        {
                            new { key = "service.name", value = new { stringValue = "github.copilot.chat" } }
                        }
                    },
                    scopeSpans = new[]
                    {
                        new
                        {
                            scope = new { name = "test-suite" },
                            spans
                        }
                    }
                }
            }
        };

        return JsonSerializer.Serialize(payload);
    }

    public static object MakeSpan(
        string traceId,
        string spanId,
        string? parentSpanId,
        string sessionId,
        string name,
        string operationName,
        DateTimeOffset startUtc,
        long durationMs = 500,
        string? model = null,
        long? inputTokens = null,
        long? outputTokens = null,
        long? cacheReadTokens = null,
        string? inputMessages = null,
        string? outputMessages = null,
        string? toolName = null,
        bool isError = false,
        string? statusMessage = null)
    {
        var startNs = (startUtc.ToUniversalTime() - DateTimeOffset.UnixEpoch).Ticks * 100L;
        var endNs = startNs + durationMs * 1_000_000L;

        var attrs = new List<object>
        {
            new { key = "gen_ai.operation.name", value = new { stringValue = operationName } },
            new { key = "gen_ai.conversation.id", value = new { stringValue = sessionId } }
        };

        if (model is not null)
        {
            attrs.Add(new { key = "gen_ai.request.model", value = new { stringValue = model } });
            attrs.Add(new { key = "gen_ai.response.model", value = new { stringValue = model } });
        }
        if (inputTokens.HasValue)
            attrs.Add(new { key = "gen_ai.usage.input_tokens", value = new { intValue = inputTokens.Value.ToString() } });
        if (outputTokens.HasValue)
            attrs.Add(new { key = "gen_ai.usage.output_tokens", value = new { intValue = outputTokens.Value.ToString() } });
        if (cacheReadTokens.HasValue)
            attrs.Add(new { key = "gen_ai.usage.cache_read.input_tokens", value = new { intValue = cacheReadTokens.Value.ToString() } });
        if (inputMessages is not null)
            attrs.Add(new { key = "gen_ai.input.messages", value = new { stringValue = inputMessages } });
        if (outputMessages is not null)
            attrs.Add(new { key = "gen_ai.output.messages", value = new { stringValue = outputMessages } });
        if (toolName is not null)
        {
            attrs.Add(new { key = "gen_ai.tool.name", value = new { stringValue = toolName } });
            attrs.Add(new { key = "gen_ai.tool.call.arguments", value = new { stringValue = "{\"cmd\":\"dotnet test\"}" } });
        }

        return new
        {
            traceId,
            spanId,
            parentSpanId = parentSpanId ?? "",
            name,
            kind = operationName == "chat" ? 3 : 1,
            startTimeUnixNano = startNs.ToString(),
            endTimeUnixNano = endNs.ToString(),
            attributes = attrs,
            status = new { code = isError ? 2 : 1, message = statusMessage ?? "" }
        };
    }
}

public sealed class IngestAndStorageTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _rawDir;
    private readonly string _dbPath;

    public IngestAndStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-tests-" + Guid.NewGuid().ToString("N"));
        _rawDir = Path.Combine(_tempDir, "raw");
        _dbPath = Path.Combine(_tempDir, "telemetry.db");
        Directory.CreateDirectory(_rawDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore cleanup lock */ }
        }
    }

    [Fact]
    public async Task Ingest_IsIdempotent_AndHandlesRotationAndPartialLines()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;

        var activeFile = Path.Combine(_rawDir, "traces.jsonl");
        var line1 = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trace01", "span01", null, "sess-1", "chat", "chat", now.AddMinutes(-10), model: "claude-sonnet-4", inputTokens: 1000, outputTokens: 200, cacheReadTokens: 800, inputMessages: "日本語プロンプト確認"));

        // Write partial line without newline first -> must not ingest prematurely
        await File.WriteAllTextAsync(activeFile, line1, new UTF8Encoding(false));
        var partialSummary = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(0, partialSummary.SpansInserted);

        // Append newline -> now ingests line 1 cleanly
        await File.AppendAllTextAsync(activeFile, "\n", new UTF8Encoding(false));
        var firstSummary = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(1, firstSummary.SpansInserted);
        Assert.Equal(0, firstSummary.SpansSkippedDuplicate);

        // Re-running ingest with no changes does nothing
        var secondSummary = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(0, secondSummary.FilesWithNewData);
        Assert.Equal(0, secondSummary.SpansInserted);

        // Simulate file rotation:
        // 1) traces.jsonl is renamed to rotated archive (plus 1 tail line written right before rotation)
        // 2) a brand-new traces.jsonl starts with a new first line (different hash -> offset resets to 0)
        //    and also contains a duplicate of line1 on line 2 to verify DB-level (trace_id, span_id) deduplication.
        var rotatedFile = Path.Combine(_rawDir, "traces-2026-12-03T01-00-00.000-size.jsonl");
        File.Move(activeFile, rotatedFile);

        var tailBeforeRotation = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trace01b", "span01b", null, "sess-1", "chat", "chat", now.AddMinutes(-8), model: "claude-sonnet-4", inputTokens: 1500, outputTokens: 250, cacheReadTokens: 1200, inputMessages: "ローテーション直前の追記"));
        await File.AppendAllTextAsync(rotatedFile, tailBeforeRotation + "\n", new UTF8Encoding(false));

        var line2 = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trace02", "span02", null, "sess-1", "chat", "chat", now.AddMinutes(-5), model: "claude-sonnet-4", inputTokens: 2000, outputTokens: 300, cacheReadTokens: 1500, inputMessages: "DB調査テスト"));

        // Put new line2 first (triggers fresh-file hash reset) and duplicate line1 second (tests SQLite UNIQUE(trace_id, span_id))
        await File.WriteAllTextAsync(activeFile, line2 + "\n" + line1 + "\n", new UTF8Encoding(false));

        var rotatedSummary = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(2, rotatedSummary.SpansInserted);       // tailBeforeRotation + line2
        Assert.Equal(1, rotatedSummary.SpansSkippedDuplicate); // duplicate line1 skipped cleanly by SQLite UNIQUE(trace_id, span_id)

        // Verify WAL mode enabled
        await using var conn = await repo.OpenConnectionAsync();
        using var walCmd = conn.CreateCommand();
        walCmd.CommandText = "PRAGMA journal_mode;";
        var mode = (string?)await walCmd.ExecuteScalarAsync();
        Assert.Equal("wal", mode?.ToLowerInvariant());

        // Verify FTS5 trigram search (Japanese >=3 chars) and LIKE fallback (<=2 chars)
        var jpHits = await repo.SearchMessagesAsync("日本語", 10);
        Assert.Single(jpHits);
        Assert.Equal("fts5-trigram", jpHits[0].SearchMode);

        var shortHits = await repo.SearchMessagesAsync("DB", 10);
        Assert.Single(shortHits);
        Assert.Equal("like-fallback", shortHits[0].SearchMode);
    }

    [Fact]
    public async Task Purge_DeletesExpiredRecords_AndMaintainsFts5Integrity()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;

        var oldTime = now.AddDays(-120);
        var recentTime = now.AddDays(-2);

        var lineOld = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("traceOld", "spanOld1", null, "sess-old", "chat", "chat", oldTime, model: "gpt-4.1", inputTokens: 5000, outputTokens: 200, cacheReadTokens: 2000, inputMessages: "期限切れの古い会話データ"),
            TestOtlpFactory.MakeSpan("traceOld", "spanOld2", "spanOld1", "sess-old", "execute_tool", "execute_tool", oldTime.AddSeconds(1), toolName: "read_file", isError: true, statusMessage: "file missing"));

        var lineRecent = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("traceNew", "spanNew1", null, "sess-new", "chat", "chat", recentTime, model: "gpt-4.1", inputTokens: 3000, outputTokens: 150, cacheReadTokens: 2400, inputMessages: "最近の有効な会話データ"));

        var activeFile = Path.Combine(_rawDir, "traces.jsonl");
        await File.WriteAllTextAsync(activeFile, lineOld + "\n" + lineRecent + "\n", new UTF8Encoding(false));
        await ingest.IngestDirectoryAsync(_rawDir);

        // Verify old message is searchable before purge
        Assert.Single(await repo.SearchMessagesAsync("期限切れ", 10));

        var cutoff = now.AddDays(-90);
        var dryRun = await repo.PurgeAsync(cutoff, dryRun: true, vacuum: false);
        Assert.Equal(1, dryRun.SessionsAffected);
        Assert.Equal(2, dryRun.SpansAffected);
        Assert.Equal(1, dryRun.ToolCallsAffected);
        Assert.Single(await repo.SearchMessagesAsync("期限切れ", 10)); // unchanged

        var actual = await repo.PurgeAsync(cutoff, dryRun: false, vacuum: true);
        Assert.Equal(1, actual.SessionsAffected);
        Assert.Equal(2, actual.SpansAffected);
        Assert.Equal(1, actual.ToolCallsAffected);
        Assert.True(actual.VacuumExecuted);

        // Old message gone from FTS5, recent message still found
        Assert.Empty(await repo.SearchMessagesAsync("期限切れ", 10));
        Assert.Single(await repo.SearchMessagesAsync("最近の有効", 10));

        // Verify SQLite FTS5 internal index integrity check passes without error
        await using var conn = await repo.OpenConnectionAsync();
        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "INSERT INTO spans_fts(spans_fts) VALUES('integrity-check');";
        await checkCmd.ExecuteNonQueryAsync();
    }
}
