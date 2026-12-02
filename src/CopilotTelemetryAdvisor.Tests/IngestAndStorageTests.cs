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

    [Fact]
    public async Task Ingest_HandlesUtf8Bom_LeadingBlanks_NonObjectJson_ExtremeTimestamps_NegativeTokens_AndResourceSession()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo, new Core.Options.IngestOptions { BatchCommitSize = 2 });
        var now = DateTimeOffset.UtcNow;
        var startNs = (now.AddMinutes(-5).ToUniversalTime() - DateTimeOffset.UnixEpoch).Ticks * 100L;
        var endNs = startNs + 500_000_000L;

        // OTLP line with:
        // - unknown_service in resource + scope name fallback -> copilot-cli
        // - session.id on resource attributes (not span attributes)
        // - mixed-case operation name "Chat"
        // - negative sentinel cache_read token (-1)
        // - OTLP arrayValue for finish_reasons
        var customLine = JsonSerializer.Serialize(new
        {
            resourceSpans = new[]
            {
                new
                {
                    resource = new
                    {
                        attributes = new object[]
                        {
                            new { key = "service.name", value = new { stringValue = "unknown_service:node" } },
                            new { key = "session.id", value = new { stringValue = "sess-resource-level" } }
                        }
                    },
                    scopeSpans = new[]
                    {
                        new
                        {
                            scope = new { name = "github.copilot.cli" },
                            spans = new object[]
                            {
                                new
                                {
                                    traceId = "trace-res-1",
                                    spanId = "span-res-1",
                                    name = "chat",
                                    startTimeUnixNano = startNs.ToString(),
                                    endTimeUnixNano = endNs.ToString(),
                                    attributes = new object[]
                                    {
                                        new { key = "gen_ai.operation.name", value = new { stringValue = " Chat " } },
                                        new { key = "gen_ai.request.model", value = new { stringValue = "gpt-4.1" } },
                                        new { key = "gen_ai.usage.input_tokens", value = new { intValue = "1200" } },
                                        new { key = "gen_ai.usage.output_tokens", value = new { intValue = "100" } },
                                        new { key = "gen_ai.usage.cache_read.input_tokens", value = new { intValue = "-1" } },
                                        new
                                        {
                                            key = "gen_ai.response.finish_reasons",
                                            value = new
                                            {
                                                arrayValue = new
                                                {
                                                    values = new object[] { new { stringValue = "stop" } }
                                                }
                                            }
                                        },
                                        new { key = "gen_ai.input.messages", value = new { stringValue = "BOM付きファイル検証" } }
                                    },
                                    status = new { code = 1 }
                                },
                                new
                                {
                                    traceId = "trace-res-1",
                                    spanId = "span-res-2",
                                    name = "chat-overflow-ts",
                                    startTimeUnixNano = long.MaxValue.ToString(),
                                    endTimeUnixNano = long.MaxValue.ToString(),
                                    attributes = new object[]
                                    {
                                        new { key = "gen_ai.operation.name", value = new { stringValue = "chat" } },
                                        new { key = "gen_ai.request.model", value = new { stringValue = "gpt-4.1" } },
                                        new { key = "gen_ai.usage.input_tokens", value = new { intValue = "300" } },
                                        new { key = "gen_ai.usage.output_tokens", value = new { intValue = "50" } }
                                    },
                                    status = new { code = 1 }
                                },
                                new
                                {
                                    traceId = "trace-res-1",
                                    spanId = "span-res-3",
                                    name = "chat-third",
                                    startTimeUnixNano = (startNs + 1_000_000_000L).ToString(),
                                    endTimeUnixNano = (endNs + 1_000_000_000L).ToString(),
                                    attributes = new object[]
                                    {
                                        new { key = "gen_ai.operation.name", value = new { stringValue = "chat" } },
                                        new { key = "gen_ai.request.model", value = new { stringValue = "gpt-4.1" } },
                                        new { key = "gen_ai.usage.input_tokens", value = new { intValue = "500" } },
                                        new { key = "gen_ai.usage.output_tokens", value = new { intValue = "50" } }
                                    },
                                    status = new { code = 1 }
                                }
                            }
                        }
                    }
                }
            }
        });

        // Write File 1 with UTF-8 BOM, leading blank line, non-object JSON lines ("null", "[]"), and valid line
        var file1 = Path.Combine(_rawDir, "bom-and-blanks.jsonl");
        await File.WriteAllTextAsync(
            file1,
            "\n" + customLine + "\nnull\n[]\n123\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // Write File 2 ALSO starting with a blank line to ensure first-line hashes do NOT collide
        var lineFile2 = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trace-f2", "span-f2", null, "sess-resource-level", "chat", "chat", now.AddMinutes(-2),
                model: "gpt-4.1", inputTokens: 400, outputTokens: 20, cacheReadTokens: 200));
        var file2 = Path.Combine(_rawDir, "second-with-blank.jsonl");
        await File.WriteAllTextAsync(file2, "\n" + lineFile2 + "\n", new UTF8Encoding(false));

        var summary = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(4, summary.SpansInserted);
        Assert.Equal(3, summary.MalformedLines); // null, [], 123
        Assert.Equal(1, summary.SessionsUpdated); // distinct across batches and files!

        await using var conn = await repo.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source_client, chat_turns, total_input_tokens, total_cache_read_tokens FROM sessions WHERE session_id = 'sess-resource-level';";
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("copilot-cli", reader.GetString(0));
        Assert.Equal(4, reader.GetInt32(1));
        Assert.Equal(2400, reader.GetInt64(2));
        Assert.Equal(200, reader.GetInt64(3)); // -1 sentinel ignored, not subtracted!

        using var frCmd = conn.CreateCommand();
        frCmd.CommandText = "SELECT finish_reasons FROM spans WHERE span_id = 'span-res-1';";
        var finishReasons = (string?)await frCmd.ExecuteScalarAsync();
        Assert.Equal("[\"stop\"]", finishReasons);
    }

    [Fact]
    public async Task Purge_RecomputesSurvivingStraddlingSession_AndDeletesEmptyStraddlingSession()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-90);

        // Session A straddles cutoff: old chat + old tool error, plus recent chat + recent ok tool
        var lineA = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trA", "spA1", null, "sess-straddle-keep", "chat", "chat", now.AddDays(-100),
                model: "claude-opus-4", inputTokens: 50_000, outputTokens: 500, cacheReadTokens: 1_000, inputMessages: "古いターンデータ"),
            TestOtlpFactory.MakeSpan("trA", "spAT1", "spA1", "sess-straddle-keep", "execute_tool", "execute_tool", now.AddDays(-100).AddSeconds(1),
                toolName: "run_in_terminal", isError: true, statusMessage: "old error"),
            TestOtlpFactory.MakeSpan("trA", "spA2", null, "sess-straddle-keep", "chat", "chat", now.AddDays(-2),
                model: "gpt-4.1-mini", inputTokens: 10_000, outputTokens: 200, cacheReadTokens: 8_000, inputMessages: "新しいターンデータ"),
            TestOtlpFactory.MakeSpan("trA", "spAT2", "spA2", "sess-straddle-keep", "execute_tool", "execute_tool", now.AddDays(-2).AddSeconds(1),
                toolName: "read_file", isError: false));

        // Session B started 91 days ago and had a single long span ending 89 days ago (so ended_at_utc >= cutoff, start_time_utc < cutoff)
        var longSpanDurationMs = (long)TimeSpan.FromDays(2).TotalMilliseconds;
        var lineB = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trB", "spB1", null, "sess-straddle-empty", "chat", "chat", now.AddDays(-91),
                durationMs: longSpanDurationMs, model: "gpt-4.1", inputTokens: 5_000, outputTokens: 100, cacheReadTokens: 0, inputMessages: "境界跨ぎ単一スパン"));

        await File.WriteAllTextAsync(Path.Combine(_rawDir, "traces.jsonl"), lineA + "\n" + lineB + "\n", new UTF8Encoding(false));
        await ingest.IngestDirectoryAsync(_rawDir);

        var dryRun = await repo.PurgeAsync(cutoff, dryRun: true, vacuum: false);
        Assert.Equal(1, dryRun.SessionsAffected); // Session B becomes empty and will be deleted
        Assert.Equal(3, dryRun.SpansAffected);    // spA1, spAT1, spB1
        Assert.Equal(1, dryRun.ToolCallsAffected); // spAT1

        var actual = await repo.PurgeAsync(cutoff, dryRun: false, vacuum: false);
        Assert.Equal(dryRun.SessionsAffected, actual.SessionsAffected);
        Assert.Equal(dryRun.SpansAffected, actual.SpansAffected);
        Assert.Equal(dryRun.ToolCallsAffected, actual.ToolCallsAffected);

        await using var conn = await repo.OpenConnectionAsync();

        // Session B must not be left orphaned
        using var checkB = conn.CreateCommand();
        checkB.CommandText = "SELECT COUNT(*) FROM sessions WHERE session_id = 'sess-straddle-empty';";
        Assert.Equal(0L, (long)(await checkB.ExecuteScalarAsync() ?? -1L));

        // Session A must have recomputed aggregates reflecting ONLY remaining spans
        using var checkA = conn.CreateCommand();
        checkA.CommandText = "SELECT primary_model, chat_turns, total_input_tokens, total_cache_read_tokens, tool_call_count, tool_error_count FROM sessions WHERE session_id = 'sess-straddle-keep';";
        await using var reader = await checkA.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("gpt-4.1-mini", reader.GetString(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(10_000, reader.GetInt64(2));
        Assert.Equal(8_000, reader.GetInt64(3));
        Assert.Equal(1, reader.GetInt32(4));
        Assert.Equal(0, reader.GetInt32(5));

        // Verify FTS5 integrity
        using var ftsCheck = conn.CreateCommand();
        ftsCheck.CommandText = "INSERT INTO spans_fts(spans_fts) VALUES('integrity-check');";
        await ftsCheck.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Search_SupportsHybridShortAndLongTokens_MultiShortTokens_AndTokenSnippets()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;

        var longPrefix = new string('あ', 150);
        var line = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trS1", "spS1", null, "sess-match-both", "chat", "chat", now.AddMinutes(-3),
                model: "gpt-4.1", inputMessages: $"{longPrefix} DB 接続時のエラー調査を実施しました"),
            TestOtlpFactory.MakeSpan("trS2", "spS2", null, "sess-long-only", "chat", "chat", now.AddMinutes(-2),
                model: "gpt-4.1", inputMessages: "フロントエンドのエラー調査を実施しました"),
            TestOtlpFactory.MakeSpan("trS3", "spS3", null, "sess-short-only", "chat", "chat", now.AddMinutes(-1),
                model: "gpt-4.1", inputMessages: "DB の設定変更のみ"));

        await File.WriteAllTextAsync(Path.Combine(_rawDir, "traces.jsonl"), line + "\n", new UTF8Encoding(false));
        await ingest.IngestDirectoryAsync(_rawDir);

        // Mixed short ("DB", 2 chars) + long ("エラー調査", 5 chars) must NOT drop "DB"
        var hybridHits = await repo.SearchMessagesAsync("DB エラー調査", 10);
        Assert.Single(hybridHits);
        Assert.Equal("sess-match-both", hybridHits[0].SessionId);
        Assert.Equal("fts5+like", hybridHits[0].SearchMode);
        Assert.Contains("エラー調査", hybridHits[0].MatchedExcerpt);

        // Multi short tokens ("DB" + "調査") separated by other words must match via AND LIKE fallback
        var multiShortHits = await repo.SearchMessagesAsync("DB 調査", 10);
        Assert.Single(multiShortHits);
        Assert.Equal("sess-match-both", multiShortHits[0].SessionId);
        Assert.Equal("like-fallback", multiShortHits[0].SearchMode);
    }

    [Fact]
    public void SecretRedactor_RedactsAllSensitivePatterns_AndPreservesBenignText()
    {
        // Construct synthetic test tokens dynamically so static secret scanners do not flag test fixtures
        var pemHeader = "-----BEGIN " + "RSA PRIVATE KEY-----";
        var pemFooter = "-----END " + "RSA PRIVATE KEY-----";
        var ghClassic = "ghp" + "_DummyTestToken1234567890abcdef1234";
        var ghFineGrained = "github_pat" + "_11DUMMY000000000000000_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var openAiKey = "sk-proj" + "-DummyOpenAiKey1234567890abcdef1234";
        var awsKey = "AKIA" + "IOSFODNN7DUMMY99";
        var gcpKey = "AIza" + "SyDummyGoogleKey1234567890abcdef123";
        var slackTok = "xoxb" + "-1234567890-1234567890-AbCdEfGhIjKlMnOpQrStUvWx";

        var input = $"""
            Guide: task-implementation-guide-v2
            Benign URL: https://example.com:8080/foo?email=a@b.com
            {pemHeader}
            MIIEpAIBAAKCAQEA1234567890SECRETKEYDATA
            {pemFooter}
            GH1: {ghClassic}
            GH2: {ghFineGrained}
            SK: {openAiKey}
            AWS: {awsKey}
            GCP: {gcpKey}
            Slack: {slackTok}
            Auth1: Bearer eyJhbGci.dummy.sig
            Auth2: Basic dXNlcjpzdXBlcnNlY3JldA==
            ConnUrl: postgres://appuser:UrlDummySecret789!@db.local:5432/app
            SasUrl: https://acct.blob.core.windows.net/c/f?sv=2022-11-02&sig=AbCdEfGhIjKlMnOpQrStUvWxYz%2B123%3D&se=2026-12-31
            KV1: Password=SuperSecretDummyPass123!
            KV2: ApiKey="QuotedDummySecret456!"
            KV3: secret_key='SingleQuoted789!'
            Json1: {"{"}"password": "JsonSecret000"{"}"}
            Json2: {"{"}\"api_key\":\"EscapedJsonSecret999\"{"}"}
            """;

        var redacted = CopilotTelemetryAdvisor.Core.Security.SecretRedactor.RedactNonNull(input);

        var forbidden = new[]
        {
            "MIIEpAIBAAKCAQEA1234567890SECRETKEYDATA",
            ghClassic,
            ghFineGrained,
            openAiKey,
            awsKey,
            gcpKey,
            slackTok,
            "eyJhbGci.dummy.sig",
            "dXNlcjpzdXBlcnNlY3JldA==",
            "UrlDummySecret789!",
            "AbCdEfGhIjKlMnOpQrStUvWxYz%2B123%3D",
            "SuperSecretDummyPass123!",
            "QuotedDummySecret456!",
            "SingleQuoted789!",
            "JsonSecret000",
            "EscapedJsonSecret999"
        };

        foreach (var secret in forbidden)
        {
            Assert.DoesNotContain(secret, redacted);
        }

        Assert.Contains("task-implementation-guide-v2", redacted);
        Assert.Contains("https://example.com:8080/foo?email=a@b.com", redacted);
        Assert.Contains("postgres://[REDACTED]@db.local:5432/app", redacted);
        Assert.Contains("&sig=[REDACTED]&se=2026-12-31", redacted);
        Assert.Contains("ApiKey=\"[REDACTED]\"", redacted);
        Assert.Contains("secret_key='[REDACTED]'", redacted);
        Assert.Contains("{\"password\": \"[REDACTED]\"}", redacted);
        Assert.Contains("\\\"api_key\\\":\\\"[REDACTED]\\\"", redacted);
    }

    [Fact]
    public async Task Ingest_AppliesDefenseInDepthRedaction_BeforePersistingToSqlite()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;

        var rawGhToken = "ghp" + "_RawLeakedToken1234567890abcdef12";
        var rawOpenAiKey = "sk-proj" + "-LeakedOpenAiKey1234567890abcdef";
        var rawLine = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan(
                "trSec1", "spSec1", null, "sess-sec", "chat", "chat", now.AddMinutes(-2),
                model: "gpt-4.1", inputTokens: 1000, outputTokens: 100, cacheReadTokens: 0,
                inputMessages: $"Use token {rawGhToken} and https://acct.blob.core.windows.net/c?sig=AbCdEfGhIjKlMnOpQrStUvWxYz",
                outputMessages: "Configured Password=VerySecretValue123!",
                statusMessage: $"Auth failed for {rawOpenAiKey}"));

        await File.WriteAllTextAsync(Path.Combine(_rawDir, "traces.jsonl"), rawLine + "\n", new UTF8Encoding(false));
        var summary = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(1, summary.SpansInserted);

        await using var conn = await repo.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT input_messages, output_messages, status_message FROM spans WHERE span_id = 'spSec1';";
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var inMsg = reader.GetString(0);
        var outMsg = reader.GetString(1);
        var statusMsg = reader.GetString(2);

        Assert.DoesNotContain(rawGhToken, inMsg);
        Assert.DoesNotContain("AbCdEfGhIjKlMnOpQrStUvWxYz", inMsg);
        Assert.Contains("[REDACTED]", inMsg);
        Assert.DoesNotContain("VerySecretValue123!", outMsg);
        Assert.Contains("Password=[REDACTED]", outMsg);
        Assert.DoesNotContain(rawOpenAiKey, statusMsg);
        Assert.Contains("[REDACTED]", statusMsg);
    }

    [Fact]
    public async Task Ingest_SupportsGzipJsonlArchives_AndIsIdempotent()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;

        var line1 = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trGz1", "spGz1", null, "sess-gz", "chat", "chat", now.AddMinutes(-5),
                model: "claude-sonnet-4", inputTokens: 2000, outputTokens: 300, cacheReadTokens: 1000,
                inputMessages: "圧縮アーカイブ取り込み検証"));
        var line2 = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trGz2", "spGz2", null, "sess-gz", "chat", "chat", now.AddMinutes(-4),
                model: "claude-sonnet-4", inputTokens: 3000, outputTokens: 400, cacheReadTokens: 2500,
                inputMessages: "二行目アーカイブ"));

        // Write valid gzipped JSONL without trailing newline on last line (tests EOF handling in archives)
        var gzPath = Path.Combine(_rawDir, "traces-2026-12-01.jsonl.gz");
        await using (var fs = File.Create(gzPath))
        await using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Optimal))
        await using (var writer = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            await writer.WriteAsync(line1 + "\n" + line2);
        }

        // Write a corrupt gzip file to ensure ingestion warns and continues cleanly
        var corruptGzPath = Path.Combine(_rawDir, "corrupt-archive.jsonl.gz");
        await File.WriteAllBytesAsync(corruptGzPath, [0x00, 0x01, 0x02, 0x03]);

        var first = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(2, first.FilesScanned);
        Assert.Equal(2, first.SpansInserted);
        Assert.Equal(0, first.SpansSkippedDuplicate);
        Assert.Contains(first.Warnings, w => w.Contains("corrupt-archive.jsonl.gz"));

        // Remove corrupt file and re-run -> valid gzip archive is skipped without re-inserting
        File.Delete(corruptGzPath);
        var second = await ingest.IngestDirectoryAsync(_rawDir);
        Assert.Equal(1, second.FilesScanned);
        Assert.Equal(0, second.FilesWithNewData);
        Assert.Equal(0, second.SpansInserted);
        Assert.Equal(0, second.SpansSkippedDuplicate);

        var hits = await repo.SearchMessagesAsync("圧縮アーカイブ", 10);
        Assert.Single(hits);
    }

    [Fact]
    public async Task Repository_GetDatabaseStats_AndFilteredSearch_ReturnAccurateResults()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var t1 = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

        var line1 = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trSt1", "spSt1", null, "sess-alpha", "chat", "chat", t1,
                model: "claude-sonnet-4", inputTokens: 10_000, outputTokens: 500, cacheReadTokens: 8_000,
                inputMessages: "ビルド失敗の原因分析"),
            TestOtlpFactory.MakeSpan("trSt1", "spSt2", "spSt1", "sess-alpha", "execute_tool", "execute_tool", t1.AddSeconds(2),
                toolName: "run_in_terminal", isError: true, statusMessage: "ビルド失敗 exit code 1"));

        var line2 = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trSt2", "spSt3", null, "sess-beta", "chat", "chat", t2,
                model: "gpt-4.1-mini", inputTokens: 10_000, outputTokens: 200, cacheReadTokens: 2_000,
                inputMessages: "ビルド失敗の別セッション調査"));

        await File.WriteAllTextAsync(Path.Combine(_rawDir, "traces.jsonl"), line1 + "\n" + line2 + "\n", new UTF8Encoding(false));
        await ingest.IngestDirectoryAsync(_rawDir);

        var stats = await repo.GetDatabaseStatsAsync();
        Assert.Equal("wal", stats.JournalMode.ToLowerInvariant());
        Assert.Equal(1, stats.TrackedIngestFiles);
        Assert.Equal(2, stats.TotalSessions);
        Assert.Equal(3, stats.TotalSpans);
        Assert.Equal(2, stats.TotalChatSpans);
        Assert.Equal(1, stats.TotalToolCalls);
        Assert.Equal(1, stats.TotalToolErrors);
        Assert.Equal(20_000, stats.TotalChatInputTokens);
        Assert.Equal(10_000, stats.TotalChatCacheReadTokens);
        Assert.Equal(50.0, stats.WeightedCacheHitRatePct);
        Assert.Single(stats.Clients);
        Assert.Equal(2, stats.TopModels.Count);

        // Filtered search by session
        var bySession = await repo.SearchMessagesAsync("ビルド失敗", 20, new Core.Models.SearchFilter { SessionId = "sess-beta" });
        Assert.Single(bySession);
        Assert.Equal("sess-beta", bySession[0].SessionId);

        // Filtered search by operation
        var byOp = await repo.SearchMessagesAsync("ビルド失敗", 20, new Core.Models.SearchFilter { OperationName = "execute_tool" });
        Assert.Single(byOp);
        Assert.Equal("execute_tool", byOp[0].OperationName);

        // Filtered search by date range
        var byDate = await repo.SearchMessagesAsync("ビルド失敗", 20, new Core.Models.SearchFilter
        {
            FromUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            ToUtc = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero)
        });
        Assert.Single(byDate);
        Assert.Equal("sess-beta", byDate[0].SessionId);
    }
}
