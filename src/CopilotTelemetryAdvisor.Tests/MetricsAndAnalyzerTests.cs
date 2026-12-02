using System.Text;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Ingest;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class MetricsAndAnalyzerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _rawDir;
    private readonly string _dbPath;

    public MetricsAndAnalyzerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-metrics-" + Guid.NewGuid().ToString("N"));
        _rawDir = Path.Combine(_tempDir, "raw");
        _dbPath = Path.Combine(_tempDir, "telemetry.db");
        Directory.CreateDirectory(_rawDir);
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
    public async Task Aggregation_ExcludesInvokeAgentDoubleCounting_AndComputesTokenWeightedCacheHitRate()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;

        // Parent invoke_agent carries rolled-up totals (100,000 input / 89,100 cache_read).
        // Child chat spans carry:
        //   Turn 1: input=1,000,  cache_read=0      (0% simple)
        //   Turn 2: input=99,000, cache_read=89,100 (90% simple)
        // Unweighted simple average = 45.00% (WRONG)
        // Token-weighted average    = 89,100 / 100,000 * 100 = 89.10% (CORRECT)
        var trace = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("t1", "agent1", null, "sess-cache", "invoke_agent", "invoke_agent", now.AddMinutes(-5),
                model: "claude-sonnet-4", inputTokens: 100_000, outputTokens: 1_000, cacheReadTokens: 89_100),
            TestOtlpFactory.MakeSpan("t1", "chat1", "agent1", "sess-cache", "chat", "chat", now.AddMinutes(-4),
                model: "claude-sonnet-4", inputTokens: 1_000, outputTokens: 400, cacheReadTokens: 0),
            TestOtlpFactory.MakeSpan("t1", "chat2", "agent1", "sess-cache", "chat", "chat", now.AddMinutes(-3),
                model: "claude-sonnet-4", inputTokens: 99_000, outputTokens: 600, cacheReadTokens: 89_100));

        await File.WriteAllTextAsync(Path.Combine(_rawDir, "traces.jsonl"), trace + "\n", new UTF8Encoding(false));
        await ingest.IngestDirectoryAsync(_rawDir);

        var analyzer = new SessionAnalyzer(repo);
        var report = await analyzer.AnalyzePeriodAsync(now.AddHours(-1), now.AddHours(1));

        // No double counting from invoke_agent!
        Assert.Equal(2, report.Overall.TotalChatTurns);
        Assert.Equal(100_000, report.Overall.TotalInputTokens);
        Assert.Equal(1_000, report.Overall.TotalOutputTokens);
        Assert.Equal(89_100, report.Overall.TotalCacheReadInputTokens);
        Assert.Equal(89.10, report.Overall.WeightedCacheHitRatePct);

        Assert.Single(report.Models);
        Assert.Equal("claude-sonnet-4", report.Models[0].Model);
        Assert.Equal(100_000, report.Models[0].InputTokens);
        Assert.Equal(89.10, report.Models[0].WeightedCacheHitRatePct);
    }

    [Fact]
    public void Analyzer_DetectsAllFourInefficiencyRules_AndRespectsLongestModelTierMatch()
    {
        var options = new AnalysisOptions { TopPercent = 100.0, MaxSelectedSessions = 20 };
        var repo = new TelemetryRepository(_dbPath);
        var analyzer = new SessionAnalyzer(repo, options);
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);

        // Session 1: High turn count (10 turns) -> R1
        var s1Chats = Enumerable.Range(0, 10)
            .Select(i => new ChatSpanRecord(i + 1, "tr1", $"sp{i}", "claude-sonnet-4", i * 1_000_000_000L,
                TelemetryRepository.FormatUtc(t0.AddSeconds(i)), 300, 5_000, 300, 4_000, 0, $"turn {i}", "ok"))
            .ToList();
        var s1 = new SessionAnalysisData("sess-wandering", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddMinutes(5)), s1Chats, []);

        // Session 2: Tool failure chain (3 consecutive same tool calls, 2 consecutive errors) -> R2
        var s2Chats = new List<ChatSpanRecord>
        {
            new(100, "tr2", "sp1", "gpt-4.1", 1000, TelemetryRepository.FormatUtc(t0), 300, 4_000, 300, 3_000, 0, "run build", "running")
        };
        var s2Tools = new List<ToolCallRecord>
        {
            new(1, "sess-tool-fail", "run_in_terminal", "c1", true, "ExitCode1", 500, "dotnet build", "err1", 1000, TelemetryRepository.FormatUtc(t0.AddSeconds(1))),
            new(2, "sess-tool-fail", "run_in_terminal", "c2", true, "ExitCode1", 500, "dotnet build", "err2", 2000, TelemetryRepository.FormatUtc(t0.AddSeconds(2))),
            new(3, "sess-tool-fail", "run_in_terminal", "c3", false, null, 500, "dotnet build", "ok", 3000, TelemetryRepository.FormatUtc(t0.AddSeconds(3)))
        };
        var s2 = new SessionAnalysisData("sess-tool-fail", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddMinutes(2)), s2Chats, s2Tools);

        // Session 3: Context bloat & low cache hit rate -> R3
        var s3Chats = new List<ChatSpanRecord>
        {
            new(200, "tr3", "sp1", "claude-sonnet-4", 1000, TelemetryRepository.FormatUtc(t0), 400, 80_000, 500, 5_000, 0, "huge prompt", "ok"),
            new(201, "tr3", "sp2", "claude-sonnet-4", 2000, TelemetryRepository.FormatUtc(t0.AddSeconds(5)), 400, 85_000, 500, 5_000, 0, "huge prompt 2", "ok")
        };
        var s3 = new SessionAnalysisData("sess-bloat", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddMinutes(1)), s3Chats, []);

        // Session 4: Overprovisioned model (claude-opus-4 on 1-turn short task) -> R4
        var s4Chats = new List<ChatSpanRecord>
        {
            new(300, "tr4", "sp1", "claude-opus-4", 1000, TelemetryRepository.FormatUtc(t0), 200, 2_000, 120, 1_500, 0, "rename variable", "done")
        };
        var s4 = new SessionAnalysisData("sess-overprov", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddSeconds(10)), s4Chats, []);

        // Session 5: Lightweight model o3-mini on identical short task -> MUST NOT trigger R4 (o3-mini != o3)
        var s5Chats = new List<ChatSpanRecord>
        {
            new(400, "tr5", "sp1", "o3-mini", 1000, TelemetryRepository.FormatUtc(t0), 150, 2_000, 120, 1_500, 0, "rename variable", "done")
        };
        var s5 = new SessionAnalysisData("sess-healthy-mini", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddSeconds(10)), s5Chats, []);

        var report = analyzer.AnalyzeSessions([s1, s2, s3, s4, s5], t0.AddMinutes(-5), t0.AddHours(1));

        Assert.Equal(5, report.Selection.AnalyzedSessions);
        Assert.Equal(4, report.Selection.FlaggedSessions);

        var byId = report.InefficientSessions.ToDictionary(x => x.SessionId);
        Assert.Contains(byId["sess-wandering"].TriggeredRules, r => r.RuleId == "R1_HIGH_TURN_COUNT");
        Assert.Contains(byId["sess-tool-fail"].TriggeredRules, r => r.RuleId == "R2_TOOL_FAILURE_CHAIN");
        Assert.Equal("run_in_terminal", byId["sess-tool-fail"].MostRepeatedToolName);
        Assert.Equal(3, byId["sess-tool-fail"].MaxConsecutiveSameToolCalls);
        Assert.Equal(2, byId["sess-tool-fail"].MaxConsecutiveToolErrors);
        Assert.Contains(byId["sess-bloat"].TriggeredRules, r => r.RuleId == "R3_CONTEXT_BLOAT_OR_LOW_CACHE");
        Assert.Contains(byId["sess-overprov"].TriggeredRules, r => r.RuleId == "R4_OVERPROVISIONED_MODEL");
        Assert.DoesNotContain("sess-healthy-mini", byId.Keys);
    }

    [Fact]
    public void Analyzer_SelectsOnlyTopTenPercentOfAnalyzedSessions()
    {
        var options = new AnalysisOptions { TopPercent = 10.0, MinSelectedSessions = 1, MaxSelectedSessions = 20 };
        var repo = new TelemetryRepository(_dbPath);
        var analyzer = new SessionAnalyzer(repo, options);
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);

        var sessions = new List<SessionAnalysisData>();
        // 10 flagged sessions with increasing turn counts (8..17)
        for (int i = 0; i < 10; i++)
        {
            int turns = 8 + i;
            var chats = Enumerable.Range(0, turns)
                .Select(k => new ChatSpanRecord(i * 100 + k, $"tr{i}", $"sp{k}", "claude-sonnet-4", k * 1000L,
                    TelemetryRepository.FormatUtc(t0.AddSeconds(k)), 100, 3_000, 200, 2_500, 0, "msg", "ok"))
                .ToList();
            sessions.Add(new SessionAnalysisData($"flagged-{i}", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddMinutes(1)), chats, []));
        }
        // 10 healthy sessions
        for (int i = 0; i < 10; i++)
        {
            var chats = new List<ChatSpanRecord>
            {
                new(5000 + i, $"htr{i}", "sp1", "gpt-4.1-mini", 1000L, TelemetryRepository.FormatUtc(t0), 100, 2_000, 200, 1_800, 0, "ok", "ok")
            };
            sessions.Add(new SessionAnalysisData($"healthy-{i}", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddSeconds(5)), chats, []));
        }

        // 20 analyzed sessions -> top 10% = 2 sessions (highest turn counts: flagged-9 and flagged-8)
        var report = analyzer.AnalyzeSessions(sessions, t0.AddMinutes(-5), t0.AddHours(1));
        Assert.Equal(20, report.Selection.AnalyzedSessions);
        Assert.Equal(10, report.Selection.FlaggedSessions);
        Assert.Equal(2, report.Selection.SelectedSessions);
        Assert.Equal("flagged-9", report.InefficientSessions[0].SessionId);
        Assert.Equal("flagged-8", report.InefficientSessions[1].SessionId);
    }
}
