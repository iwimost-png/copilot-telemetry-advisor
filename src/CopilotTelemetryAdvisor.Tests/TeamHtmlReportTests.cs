using System.Text;
using System.Text.RegularExpressions;
using CopilotTelemetryAdvisor.Cli;
using CopilotTelemetryAdvisor.Core.Ingest;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Reporting;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class TeamHtmlReportTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _rawDir;
    private readonly string _dbPath;
    private readonly string _outDir;

    public TeamHtmlReportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-html-tests-" + Guid.NewGuid().ToString("N"));
        _rawDir = Path.Combine(_tempDir, "raw");
        _outDir = Path.Combine(_tempDir, "out");
        _dbPath = Path.Combine(_tempDir, "telemetry.db");
        Directory.CreateDirectory(_rawDir);
        Directory.CreateDirectory(_outDir);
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
    public async Task TeamHtmlReport_ExcludesChatMessagesToolPayloadsSecretsAndSessionIds_AndHasNoExternalCdnUrls()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        const string secretChatPrompt = "PRIVATE_CHAT_PROMPT_MARKER_998123";
        const string secretChatReply = "PRIVATE_CHAT_REPLY_MARKER_445678";
        const string secretToolArgs = "PRIVATE_TOOL_ARGUMENT_SECRET_771122";
        const string secretToolResult = "PRIVATE_TOOL_RESULT_SECRET_334455";
        const string rawPat = "ghp_1234567890abcdef1234567890abcdef1234";
        const string privateSessionId = "sess-alice-private-001";
        const string privateTraceId = "trace-alice-private-001";

        var repo = new TelemetryRepository(_dbPath);
        await repo.InitializeAsync();
        await repo.InsertSpansBatchAsync([
            // Parent invoke_agent span with huge tokens that MUST NOT be double-counted
            new ParsedSpan
            {
                TraceId = privateTraceId,
                SpanId = "sp-agent-1",
                ParentSpanId = null,
                SessionId = privateSessionId,
                SourceClient = "vscode-chat",
                SpanName = "invoke_agent",
                OperationName = "invoke_agent",
                RequestModel = "claude-opus-4",
                ResponseModel = "claude-opus-4",
                StartTimeUnixNano = ToUnixNano(t0),
                EndTimeUnixNano = ToUnixNano(t0.AddSeconds(10)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(10)),
                DurationMs = 10_000,
                StatusCode = "OK",
                InputTokens = 999_999,
                OutputTokens = 888_888,
                CacheReadInputTokens = 777_777
            },
            // Chat span 1: input=10,000, cache_read=8,000 (80%)
            new ParsedSpan
            {
                TraceId = privateTraceId,
                SpanId = "sp-chat-1",
                ParentSpanId = "sp-agent-1",
                SessionId = privateSessionId,
                SourceClient = "vscode-chat",
                SpanName = "chat claude-opus-4",
                OperationName = "chat",
                RequestModel = "claude-opus-4",
                ResponseModel = "claude-opus-4",
                StartTimeUnixNano = ToUnixNano(t0.AddSeconds(1)),
                EndTimeUnixNano = ToUnixNano(t0.AddSeconds(3)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(1)),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(3)),
                DurationMs = 2000,
                StatusCode = "OK",
                InputTokens = 10_000,
                OutputTokens = 200,
                CacheReadInputTokens = 8_000,
                InputMessages = $"[{{\"role\":\"user\",\"content\":\"{secretChatPrompt} {rawPat}\"}}]",
                OutputMessages = $"[{{\"role\":\"assistant\",\"content\":\"{secretChatReply}\"}}]"
            },
            // Chat span 2 (next day): input=100,000, cache_read=10,000 (10%)
            // Simple average would be 45%, token-weighted MUST be 18,000 / 110,000 = 16.36%
            new ParsedSpan
            {
                TraceId = "trace-bob-002",
                SpanId = "sp-chat-2",
                ParentSpanId = null,
                SessionId = "sess-bob-private-002",
                SourceClient = "copilot-cli",
                SpanName = "chat gpt-4.1-mini",
                OperationName = "chat",
                RequestModel = "gpt-4.1-mini",
                ResponseModel = "gpt-4.1-mini",
                StartTimeUnixNano = ToUnixNano(t0.AddDays(1)),
                EndTimeUnixNano = ToUnixNano(t0.AddDays(1).AddSeconds(2)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddDays(1)),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddDays(1).AddSeconds(2)),
                DurationMs = 1500,
                StatusCode = "OK",
                InputTokens = 100_000,
                OutputTokens = 500,
                CacheReadInputTokens = 10_000,
                InputMessages = "別の会話本文 SECRET_BODY_SECOND_999",
                OutputMessages = "別の応答 SECRET_REPLY_SECOND_888"
            },
            // MCP tool span with secret args/result
            new ParsedSpan
            {
                TraceId = privateTraceId,
                SpanId = "sp-tool-1",
                ParentSpanId = "sp-agent-1",
                SessionId = privateSessionId,
                SourceClient = "vscode-chat",
                SpanName = "execute_tool mcp_github_search",
                OperationName = "execute_tool",
                StartTimeUnixNano = ToUnixNano(t0.AddSeconds(4)),
                EndTimeUnixNano = ToUnixNano(t0.AddSeconds(5)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(4)),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(5)),
                DurationMs = 1000,
                StatusCode = "ERROR",
                StatusMessage = "MCP timeout",
                ToolCall = new ParsedToolCall
                {
                    ToolName = "mcp_github_search",
                    IsError = true,
                    ErrorType = "Timeout",
                    ArgumentsExcerpt = secretToolArgs,
                    ResultExcerpt = secretToolResult
                }
            },
            // Skill tool span (0 errors - should still appear in usage ranking)
            new ParsedSpan
            {
                TraceId = privateTraceId,
                SpanId = "sp-tool-2",
                ParentSpanId = "sp-agent-1",
                SessionId = privateSessionId,
                SourceClient = "vscode-chat",
                SpanName = "execute_tool skill_dotnet_test",
                OperationName = "execute_tool",
                StartTimeUnixNano = ToUnixNano(t0.AddSeconds(6)),
                EndTimeUnixNano = ToUnixNano(t0.AddSeconds(7)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(6)),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(7)),
                DurationMs = 800,
                StatusCode = "OK",
                ToolCall = new ParsedToolCall
                {
                    ToolName = "skill_dotnet_test",
                    IsError = false,
                    ArgumentsExcerpt = "SKILL_SECRET_ARGS_000",
                    ResultExcerpt = "SKILL_SECRET_RESULT_111"
                }
            }
        ]);

        var readRepo = new TelemetryReadRepository(_dbPath);
        var model = await readRepo.GetTeamReportModelAsync(
            t0.AddHours(-1),
            t0.AddDays(2),
            adviceMarkdown: $"# 改善提案\n\n- 機密 {rawPat} は必ずマスクされること\n- <script>alert(1)</script> を無害化",
            adviceSourceName: "advice-20261202.md");

        // Verify double-count prevention & token-weighted cache hit rate
        Assert.Equal(2, model.Overall.TotalChatTurns);
        Assert.Equal(110_000, model.Overall.TotalInputTokens);
        Assert.Equal(18_000, model.Overall.TotalCacheReadInputTokens);
        Assert.Equal(16.36, model.Overall.WeightedCacheHitRatePct);

        // Verify MCP / Skill classification (including 0-error skill)
        Assert.Contains(model.Tools, t => t.ToolName == "mcp_github_search" && t.Category == "MCP" && t.ErrorCount == 1);
        Assert.Contains(model.Tools, t => t.ToolName == "skill_dotnet_test" && t.Category == "Skill" && t.ErrorCount == 0);
        Assert.Equal(4, model.AnomalyPatterns.Count);

        var html = TeamHtmlReportRenderer.Render(model);

        // 1. Privacy guarantee: NO chat messages, NO tool payloads, NO raw secrets, NO session/trace IDs
        Assert.DoesNotContain(secretChatPrompt, html, StringComparison.Ordinal);
        Assert.DoesNotContain(secretChatReply, html, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_BODY_SECOND_999", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_REPLY_SECOND_888", html, StringComparison.Ordinal);
        Assert.DoesNotContain(secretToolArgs, html, StringComparison.Ordinal);
        Assert.DoesNotContain(secretToolResult, html, StringComparison.Ordinal);
        Assert.DoesNotContain("SKILL_SECRET_ARGS_000", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SKILL_SECRET_RESULT_111", html, StringComparison.Ordinal);
        Assert.DoesNotContain(rawPat, html, StringComparison.Ordinal);
        Assert.DoesNotContain(privateSessionId, html, StringComparison.Ordinal);
        Assert.DoesNotContain("sess-bob-private-002", html, StringComparison.Ordinal);
        Assert.DoesNotContain(privateTraceId, html, StringComparison.Ordinal);
        Assert.DoesNotContain("999,999", html, StringComparison.Ordinal); // invoke_agent tokens excluded

        // 2. Offline / zero-CDN guarantee: NO external script/link/fetch CDN URLs
        Assert.DoesNotMatch(new Regex(@"<script[^>]+src\s*=", RegexOptions.IgnoreCase), html);
        Assert.DoesNotMatch(new Regex(@"<link[^>]+href\s*=\s*[""']https?://", RegexOptions.IgnoreCase), html);
        Assert.DoesNotContain("cdn.jsdelivr.net", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cdnjs.cloudflare.com", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unpkg.com", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fonts.googleapis.com", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Chart.js v4.6.2", html, StringComparison.Ordinal);
        Assert.Contains("Content-Security-Policy", html, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", html, StringComparison.Ordinal);

        // 3. XSS neutralization
        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);

        // 4. Correct weighted cache hit rate and required sections present
        Assert.Contains("16.36%", html, StringComparison.Ordinal);
        Assert.Contains("mcp_github_search", html, StringComparison.Ordinal);
        Assert.Contains("skill_dotnet_test", html, StringComparison.Ordinal);
        Assert.Contains("R1_HIGH_TURN_COUNT", html, StringComparison.Ordinal);
        Assert.Contains("R4_OVERPROVISIONED_MODEL", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SafeMarkdownRenderer_NeutralizesXssPayloadsAndUnsafeSchemes()
    {
        var md = """
            # Title <script>alert(1)</script>

            Paragraph with <img src=x onerror=alert(2)> and [bad](javascript:alert(3)) and [data](data:text/html,<script>alert(4)</script>) and [ok](https://example.com/docs).

            ```diff
            - old </pre><script>alert(5)</script>
            + new safe line
            ```

            | Col | Val |
            | :--- | :--- |
            | `<svg onload=alert(6)>` | **bold** |
            """;

        var html = SafeMarkdownRenderer.Render(md);

        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img ", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<svg ", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(2)&gt;", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/docs\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"diff-add\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"diff-del\"", html, StringComparison.Ordinal);
        Assert.Contains("<strong>bold</strong>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TelemetryReadRepository_EnforcesReadOnlyMode()
    {
        var repo = new TelemetryRepository(_dbPath);
        await repo.InitializeAsync();

        var readRepo = new TelemetryReadRepository(_dbPath);
        Assert.Contains("Mode=ReadOnly", readRepo.ConnectionString, StringComparison.OrdinalIgnoreCase);

        await using var conn = await readRepo.OpenReadOnlyConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO sessions(session_id, source_client, started_at_utc, ended_at_utc, updated_at_utc) VALUES ('x','y','2026-12-01T00:00:00.000Z','2026-12-01T00:00:00.000Z','2026-12-01T00:00:00.000Z');";
        await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Cli_ReportAndAnalyzeHtmlOut_GenerateValidOfflineHtmlEndToEnd()
    {
        var now = DateTimeOffset.UtcNow;
        var line = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trRep1", "spAgent1", null, "sess-rep-1", "invoke_agent", "invoke_agent", now.AddMinutes(-5),
                model: "claude-sonnet-4", inputTokens: 50_000, outputTokens: 1_000, cacheReadTokens: 40_000),
            TestOtlpFactory.MakeSpan("trRep1", "spChat1", "spAgent1", "sess-rep-1", "chat", "chat", now.AddMinutes(-4),
                model: "claude-sonnet-4", inputTokens: 20_000, outputTokens: 500, cacheReadTokens: 15_000,
                inputMessages: "PRIVATE_E2E_MESSAGE_SHOULD_NOT_LEAK", outputMessages: "PRIVATE_E2E_REPLY"));
        await File.WriteAllTextAsync(Path.Combine(_rawDir, "traces.jsonl"), line + "\n", new UTF8Encoding(false));

        // 1. ingest
        var rcIngest = await CliRunner.RunAsync(["ingest", "--raw-dir", _rawDir, "--db", _dbPath], new StringWriter(), new StringWriter(), _tempDir);
        Assert.Equal(0, rcIngest);

        // Write a dummy advice markdown in outDir (including XSS payload)
        var advicePath = Path.Combine(_outDir, "advice-20261203.md");
        await File.WriteAllTextAsync(advicePath, "## 提案\n\n<script>alert('xss')</script>\nテスト提案本文です。\n", new UTF8Encoding(false));

        // 2. report subcommand (auto-discovers advice-*.md)
        var reportOut = Path.Combine(_outDir, "custom-team.html");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var rcReport = await CliRunner.RunAsync(
            ["report", "--db", _dbPath, "--days", "7", "--out-dir", _outDir, "--out", reportOut],
            stdout, stderr, _tempDir);
        Assert.Equal(0, rcReport);
        Assert.True(File.Exists(reportOut));
        var reportHtml = await File.ReadAllTextAsync(reportOut, Encoding.UTF8);
        Assert.Contains("テスト提案本文です。", reportHtml);
        Assert.Contains("75.00%", reportHtml); // 15,000 / 20,000
        Assert.DoesNotContain("PRIVATE_E2E_MESSAGE_SHOULD_NOT_LEAK", reportHtml);
        Assert.DoesNotContain("sess-rep-1", reportHtml);
        Assert.DoesNotContain("<script>alert('xss')</script>", reportHtml);

        // 3. analyze --html-out --no-advice
        var analyzeHtmlOut = Path.Combine(_outDir, "from-analyze.html");
        var rcAnalyze = await CliRunner.RunAsync(
            ["analyze", "--db", _dbPath, "--days", "7", "--out-dir", _outDir, "--html-out", analyzeHtmlOut, "--no-advice"],
            new StringWriter(), new StringWriter(), _tempDir);
        Assert.Equal(0, rcAnalyze);
        Assert.True(File.Exists(analyzeHtmlOut));
        var analyzeHtml = await File.ReadAllTextAsync(analyzeHtmlOut, Encoding.UTF8);
        Assert.DoesNotContain("テスト提案本文です。", analyzeHtml);

        // 4. weekly --skip-advise --html-out
        var weeklyHtmlOut = Path.Combine(_outDir, "from-weekly.html");
        var rcWeekly = await CliRunner.RunAsync(
            ["weekly", "--raw-dir", _rawDir, "--db", _dbPath, "--days", "7", "--out-dir", _outDir, "--skip-advise", "--html-out", weeklyHtmlOut],
            new StringWriter(), new StringWriter(), _tempDir);
        Assert.Equal(0, rcWeekly);
        Assert.True(File.Exists(weeklyHtmlOut));
    }

    [Fact]
    public void SafeMarkdownRenderer_PreservesCSharpHeadings_ProtectsUrlUnderscores_AndSupportsCodeInLinks()
    {
        var md = """
            ## C# 設計ガイド
            ### Title With Closing Hashes ###
            See [API Docs](https://example.com/my_repo_name/v2_guide) and [`Program.cs`](https://example.com/src_a_b/Program.cs).

            - [ ] Pending task
            - [x] Done task

            ```diff
             unchanged
            +added line
            -removed line
            ```
            """;

        var html = SafeMarkdownRenderer.Render(md);

        Assert.Contains("<h2>C# 設計ガイド</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<h3>Title With Closing Hashes</h3>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/my_repo_name/v2_guide\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<em>repo</em>", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://example.com/src_a_b/Program.cs\" target=\"_blank\" rel=\"noopener noreferrer\"><code>Program.cs</code></a>", html, StringComparison.Ordinal);
        Assert.Contains("<li class=\"md-task-item\"><span class=\"md-check md-check-off\">&#9744;</span> Pending task</li>", html, StringComparison.Ordinal);
        Assert.Contains("<li class=\"md-task-item\"><span class=\"md-check md-check-on\">&#9745;</span> Done task</li>", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"diff-add\">+added line</span>\n<span class=\"diff-del\">-removed line</span></code></pre>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatMessageParser_InfersFallbackRole_WhenRoleIsOmitted()
    {
        var inputMsgs = CopilotTelemetryAdvisor.Core.Analysis.ChatMessageParser.Parse("[{\"content\":\"質問テキスト\"}]", isInput: true);
        Assert.Single(inputMsgs);
        Assert.Equal("user", inputMsgs[0].Role);

        var outputMsgs = CopilotTelemetryAdvisor.Core.Analysis.ChatMessageParser.Parse("[{\"content\":\"応答テキスト\"}]", isInput: false);
        Assert.Single(outputMsgs);
        Assert.Equal("assistant", outputMsgs[0].Role);

        var toolMsgs = CopilotTelemetryAdvisor.Core.Analysis.ChatMessageParser.Parse("[{\"tool_call_id\":\"call_1\",\"content\":\"result\"}]", isInput: true);
        Assert.Single(toolMsgs);
        Assert.Equal("tool", toolMsgs[0].Role);
    }

    [Fact]
    public async Task Overview_UnifiesCaseInsensitiveModelKeysInDailyBreakdown()
    {
        var repo = new TelemetryRepository(_dbPath);
        await repo.InitializeAsync();
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        await repo.InsertSpansBatchAsync([
            new ParsedSpan
            {
                TraceId = "tr-case-1", SpanId = "sp-1", ParentSpanId = null, SessionId = "sess-case",
                SourceClient = "vscode-chat", SpanName = "chat", OperationName = "chat",
                RequestModel = "GPT-4.1", ResponseModel = "GPT-4.1",
                StartTimeUnixNano = ToUnixNano(t0), EndTimeUnixNano = ToUnixNano(t0.AddSeconds(1)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0), EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(1)),
                DurationMs = 1000, StatusCode = "OK", InputTokens = 3_000, OutputTokens = 100, CacheReadInputTokens = 1_500
            },
            new ParsedSpan
            {
                TraceId = "tr-case-1", SpanId = "sp-2", ParentSpanId = null, SessionId = "sess-case",
                SourceClient = "vscode-chat", SpanName = "chat", OperationName = "chat",
                RequestModel = "gpt-4.1", ResponseModel = "gpt-4.1",
                StartTimeUnixNano = ToUnixNano(t0.AddSeconds(2)), EndTimeUnixNano = ToUnixNano(t0.AddSeconds(3)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(2)), EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(3)),
                DurationMs = 1000, StatusCode = "OK", InputTokens = 7_000, OutputTokens = 200, CacheReadInputTokens = 5_500
            }
        ]);

        var readRepo = new TelemetryReadRepository(_dbPath);
        var ov = await readRepo.GetOverviewAsync(new TelemetryQueryFilter());

        Assert.Single(ov.Models);
        Assert.Single(ov.Daily);
        var canonicalModel = ov.Models[0].Model;
        Assert.True(ov.Daily[0].ModelInputTokens.TryGetValue(canonicalModel, out var combined));
        Assert.Equal(10_000, combined);
    }

    [Fact]
    public async Task ExampleTeamHtmlReport_IsStored_OfflineSafe_AndExcludesChatPayloads()
    {
        var repoRoot = FindRepoRoot();
        var sampleHtmlPath = Path.Combine(repoRoot, "docs", "examples", "team-report.example.html");
        Assert.True(File.Exists(sampleHtmlPath), $"Expected sample HTML at {sampleHtmlPath}");

        var html = await File.ReadAllTextAsync(sampleHtmlPath, Encoding.UTF8);

        // Matches analysis.example.json metrics (chat-only, weighted cache hit rate)
        Assert.Contains("49.46%", html, StringComparison.Ordinal);
        Assert.Contains("403,700", html, StringComparison.Ordinal);
        Assert.Contains("Chart", html, StringComparison.Ordinal);

        // Zero external CDN script/link references
        Assert.DoesNotMatch(new Regex(@"<(?:script|link|img)[^>]+(?:src|href)\s*=\s*[""']https?://", RegexOptions.IgnoreCase), html);

        // Zero chat messages or tool execution payloads from docs/examples/traces.example.jsonl
        Assert.DoesNotContain("AuthService のトークン検証をリファクタして", html, StringComparison.Ordinal);
        Assert.DoesNotContain("リポジトリ全体のレガシーコントローラ20ファイル", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Patch failed: target context mismatch", html, StringComparison.Ordinal);
        Assert.DoesNotContain("OrderDto のマッピングメソッドを追加して", html, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "CopilotTelemetryAdvisor.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root containing src/CopilotTelemetryAdvisor.sln not found.");
    }

    private static long ToUnixNano(DateTimeOffset dto) =>
        (dto.ToUniversalTime() - DateTimeOffset.UnixEpoch).Ticks * 100L;
}
