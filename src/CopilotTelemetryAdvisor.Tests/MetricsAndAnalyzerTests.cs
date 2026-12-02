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

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("", "unknown")]
    [InlineData("unknown", "unknown")]
    [InlineData("UNKNOWN", "unknown")]
    [InlineData("mistral-nemo1", "standard")]
    [InlineData("video3-encoder", "standard")]
    [InlineData("o1", "high")]
    [InlineData("o1-preview", "high")]
    [InlineData("openai/o3", "high")]
    [InlineData("o3-2025-04-16", "high")]
    [InlineData("o3-mini", "light")]
    [InlineData("o4-mini", "light")]
    [InlineData("claude-3-opus-20240229", "high")]
    [InlineData("claude-opus-4", "high")]
    [InlineData("claude-3-7-sonnet", "standard")]
    [InlineData("gpt-5", "standard")]
    [InlineData("gpt-5-pro", "high")]
    [InlineData("gpt-5-nano", "light")]
    [InlineData("gpt-5.1-codex-mini", "light")]
    [InlineData("gemini-2.0-flash-lite", "light")]
    public void ResolveModelTier_RespectsBoundaries_Unknown_AndModifiers(string? model, string expectedTier)
    {
        var rules = new AnalysisOptions().ModelTiers;
        Assert.Equal(expectedTier, MetricsCalculator.ResolveModelTier(model, rules));
    }

    [Fact]
    public void Analyzer_SelectRepresentativeTurns_RespectsCap_AndIncludesLowestCacheHitTurn()
    {
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);
        // 8 turns: turn 1 (idx 0, 0% cold), turn 3 (idx 2, peak input), turn 5 (idx 4, mid-session cache drop 5%), turn 8 (idx 7, last)
        var chats = new List<ChatSpanRecord>
        {
            new(1, "tr", "s1", "claude-sonnet-4", 1000, TelemetryRepository.FormatUtc(t0.AddSeconds(1)), 100, 10_000, 200, 0, 0, "turn1", "ok"),
            new(2, "tr", "s2", "claude-sonnet-4", 2000, TelemetryRepository.FormatUtc(t0.AddSeconds(2)), 100, 12_000, 200, 10_800, 0, "turn2", "ok"),
            new(3, "tr", "s3", "claude-sonnet-4", 3000, TelemetryRepository.FormatUtc(t0.AddSeconds(3)), 100, 45_000, 200, 40_500, 0, "turn3-peak", "ok"),
            new(4, "tr", "s4", "claude-sonnet-4", 4000, TelemetryRepository.FormatUtc(t0.AddSeconds(4)), 100, 14_000, 200, 12_600, 0, "turn4", "ok"),
            new(5, "tr", "s5", "claude-sonnet-4", 5000, TelemetryRepository.FormatUtc(t0.AddSeconds(5)), 100, 20_000, 200, 1_000, 0, "turn5-cache-drop", "ok"),
            new(6, "tr", "s6", "claude-sonnet-4", 6000, TelemetryRepository.FormatUtc(t0.AddSeconds(6)), 100, 16_000, 200, 14_400, 0, "turn6", "ok"),
            new(7, "tr", "s7", "claude-sonnet-4", 7000, TelemetryRepository.FormatUtc(t0.AddSeconds(7)), 100, 17_000, 200, 15_300, 0, "turn7", "ok"),
            new(8, "tr", "s8", "claude-sonnet-4", 8000, TelemetryRepository.FormatUtc(t0.AddSeconds(8)), 100, 18_000, 200, 16_200, 0, "turn8-last", "ok"),
        };
        var session = new SessionAnalysisData("sess-turns", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddMinutes(1)), chats, []);

        var repo = new TelemetryRepository(_dbPath);

        // Cap = 4 must include turn 1 (first), turn 3 (peak), turn 5 (lowest cache hit), turn 8 (last)
        var analyzer4 = new SessionAnalyzer(repo, new AnalysisOptions { MaxTurnExcerptsPerSession = 4 });
        var report4 = analyzer4.AnalyzeSessions([session], t0.AddMinutes(-1), t0.AddHours(1));
        var indices4 = report4.InefficientSessions[0].TurnExcerpts.Select(e => e.TurnIndex).ToList();
        Assert.Equal([1, 3, 5, 8], indices4);
        // Exact threshold (8 == 8) uses accurate wording ("に到達", not "超過")
        var r1 = Assert.Single(report4.InefficientSessions[0].TriggeredRules, r => r.RuleId == "R1_HIGH_TURN_COUNT");
        Assert.Contains("に到達", r1.Reason);

        // Cap = 1 and Cap = 2 must be strictly respected
        var analyzer1 = new SessionAnalyzer(repo, new AnalysisOptions { MaxTurnExcerptsPerSession = 1 });
        var report1 = analyzer1.AnalyzeSessions([session], t0.AddMinutes(-1), t0.AddHours(1));
        Assert.Single(report1.InefficientSessions[0].TurnExcerpts);

        var analyzer2 = new SessionAnalyzer(repo, new AnalysisOptions { MaxTurnExcerptsPerSession = 2 });
        var report2 = analyzer2.AnalyzeSessions([session], t0.AddMinutes(-1), t0.AddHours(1));
        Assert.Equal(2, report2.InefficientSessions[0].TurnExcerpts.Count);
    }

    [Fact]
    public void Analyzer_SupportsSubOnePercentTopPercent_AndRendererEscapesMarkdown()
    {
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);
        var sessions = new List<SessionAnalysisData>();
        for (int i = 0; i < 200; i++)
        {
            var chats = new List<ChatSpanRecord>
            {
                new(i + 1, $"tr{i}", $"sp{i}", "claude-opus-4", 1000, TelemetryRepository.FormatUtc(t0.AddSeconds(i)), 100, 2_000, 100, 0, 500, "fix typo", "done")
            };
            var tools = i == 0
                ? new List<ToolCallRecord>
                {
                    new(1, $"s-{i}", "tool|with|pipes", "c1", true, "Error line1\nError line2 | `bad`", 10, null, null, 1000, TelemetryRepository.FormatUtc(t0))
                }
                : [];
            sessions.Add(new SessionAnalysisData($"s-{i}", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddSeconds(10)), chats, tools));
        }

        var repo = new TelemetryRepository(_dbPath);
        var analyzer = new SessionAnalyzer(repo, new AnalysisOptions { TopPercent = 0.5, MinSelectedSessions = 1, MaxSelectedSessions = 20 });
        var report = analyzer.AnalyzeSessions(sessions, t0.AddMinutes(-1), t0.AddHours(1));

        // 0.5% of 200 = 1 (previously clamped to 1.0% = 2!)
        Assert.Equal(1, report.Selection.SelectedSessions);

        var md = WeeklySummaryMarkdownRenderer.Render(report);
        Assert.Contains("総キャッシュ作成トークン数", md);
        Assert.Contains("tool\\|with\\|pipes", md);
        Assert.DoesNotContain("Error line1\nError line2", md);
    }

    [Fact]
    public void TextSafety_PreservesSurrogatePairs_AndComputesSafeMarkdownFence()
    {
        var emojiText = "abc🚀def"; // index 3 is high surrogate, index 4 is low surrogate
        var sliced = CopilotTelemetryAdvisor.Core.TextSafety.SafeSlice(emojiText, 4);
        Assert.Equal("abc", sliced);
        Assert.False(char.IsHighSurrogate(sliced[^1]));

        Assert.Equal("````", CopilotTelemetryAdvisor.Core.TextSafety.ComputeMarkdownFence("```csharp\nvar x = 1;\n```", minBackticks: 3));
        Assert.Equal("```", CopilotTelemetryAdvisor.Core.TextSafety.ComputeMarkdownFence("plain markdown", minBackticks: 3));
    }

    [Fact]
    public void Analyzer_ComputesLatencyPercentiles_AndClientBreakdown_AndRendersSummary()
    {
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);
        // 20 chat turns for claude-sonnet-4 with durations 100, 200, ..., 2000 ms -> avg = 1050.0, P95 = 1900 ms
        var vscodeChats = Enumerable.Range(1, 20)
            .Select(i => new ChatSpanRecord(i, "trV", $"spV{i}", "claude-sonnet-4", i * 1_000_000L,
                TelemetryRepository.FormatUtc(t0.AddSeconds(i)), DurationMs: i * 100L,
                InputTokens: 5_000, OutputTokens: 200, CacheReadInputTokens: 4_000, CacheCreationInputTokens: 500,
                InputMessages: $"msg {i}", OutputMessages: "ok"))
            .ToList();
        var vscodeTools = new List<ToolCallRecord>
        {
            new(1, "sess-vscode", "read_file", "c1", false, null, 250, "{}", "ok", 1000, TelemetryRepository.FormatUtc(t0.AddSeconds(1)))
        };
        var sVscode = new SessionAnalysisData("sess-vscode", "vscode-chat", TelemetryRepository.FormatUtc(t0), TelemetryRepository.FormatUtc(t0.AddMinutes(2)), vscodeChats, vscodeTools);

        var cliChats = new List<ChatSpanRecord>
        {
            new(100, "trC", "spC1", "gpt-4.1-mini", 1000, TelemetryRepository.FormatUtc(t0.AddMinutes(3)),
                DurationMs: 600, InputTokens: 2_000, OutputTokens: 150, CacheReadInputTokens: 1_000, CacheCreationInputTokens: 0,
                InputMessages: "cli question", OutputMessages: "cli answer")
        };
        var sCli = new SessionAnalysisData("sess-cli", "copilot-cli", TelemetryRepository.FormatUtc(t0.AddMinutes(3)), TelemetryRepository.FormatUtc(t0.AddMinutes(4)), cliChats, []);

        var repo = new TelemetryRepository(_dbPath);
        var analyzer = new SessionAnalyzer(repo, new AnalysisOptions { TopPercent = 100.0 });
        var report = analyzer.AnalyzeSessions([sVscode, sCli], t0.AddMinutes(-1), t0.AddHours(1));

        Assert.Equal(21_600, report.Overall.TotalChatDurationMs);
        Assert.Equal(Math.Round(21_600.0 / 21, 1), report.Overall.AvgChatLatencyMs);
        Assert.Equal(250, report.Overall.TotalToolDurationMs);

        var sonnet = Assert.Single(report.Models, m => m.Model == "claude-sonnet-4");
        Assert.Equal(1050.0, sonnet.AvgLatencyMs);
        Assert.Equal(1900, sonnet.P95LatencyMs);

        Assert.Equal(2, report.Clients.Count);
        var vscodeClient = Assert.Single(report.Clients, c => c.SourceClient == "vscode-chat");
        Assert.Equal(1, vscodeClient.SessionCount);
        Assert.Equal(20, vscodeClient.ChatTurns);
        Assert.Equal(80.0, vscodeClient.WeightedCacheHitRatePct);

        var cliClient = Assert.Single(report.Clients, c => c.SourceClient == "copilot-cli");
        Assert.Equal(1, cliClient.SessionCount);
        Assert.Equal(50.0, cliClient.WeightedCacheHitRatePct);

        var flagged = Assert.Single(report.InefficientSessions, s => s.SessionId == "sess-vscode");
        Assert.Equal(21_000, flagged.TotalDurationMs);
        Assert.Equal(10_000, flagged.TotalCacheCreationInputTokens);

        var md = WeeklySummaryMarkdownRenderer.Render(report);
        Assert.Contains("平均 `chat` 応答レイテンシ", md);
        Assert.Contains("P95応答(ms)", md);
        Assert.Contains("### クライアント別利用状況", md);
        Assert.Contains("`vscode-chat`", md);
        Assert.Contains("`copilot-cli`", md);
    }

    [Fact]
    public void ExtractReadableTurnExcerpt_ExtractsUserAndAssistantFromGenAiJsonArrays_AndFallsBackGracefully()
    {
        var hugeSystem = new string('S', 2000);
        var openAiInputJson = $$"""
            [
              {"role": "system", "content": "{{hugeSystem}}"},
              {"role": "user", "content": "Old earlier turn"},
              {"role": "assistant", "content": "Earlier reply"},
              {"role": "user", "content": "Fix NullReferenceException in Parser.cs"}
            ]
            """;

        var userExcerpt = SessionAnalyzer.ExtractReadableTurnExcerpt(openAiInputJson, 200, isInput: true);
        Assert.Equal("Fix NullReferenceException in Parser.cs", userExcerpt);

        var otelPartsJson = """
            [
              {
                "role": "assistant",
                "parts": [
                  {"type": "text", "content": "Running unit tests now."},
                  {"type": "tool_call", "name": "run_in_terminal", "arguments": {"cmd": "dotnet test"}}
                ]
              }
            ]
            """;
        var partsExcerpt = SessionAnalyzer.ExtractReadableTurnExcerpt(otelPartsJson, 200, isInput: false);
        Assert.Equal("Running unit tests now. [tool_call: run_in_terminal]", partsExcerpt);

        var choiceWrapperJson = """
            [
              {
                "finish_reason": "tool_calls",
                "message": {
                  "role": "assistant",
                  "content": "Updating file",
                  "tool_calls": [
                    {"id": "call_1", "function": {"name": "replace_string_in_file"}}
                  ]
                }
              }
            ]
            """;
        var choiceExcerpt = SessionAnalyzer.ExtractReadableTurnExcerpt(choiceWrapperJson, 200, isInput: false);
        Assert.Equal("Updating file [tool_call: replace_string_in_file]", choiceExcerpt);

        // Plain text starting with '[' (invalid JSON) falls back cleanly
        var plainExcerpt = SessionAnalyzer.ExtractReadableTurnExcerpt("[INFO] Plain text message", 200, isInput: true);
        Assert.Equal("[INFO] Plain text message", plainExcerpt);
    }
}
