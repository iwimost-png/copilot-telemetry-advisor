using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CopilotTelemetryAdvisor.Cli.Web;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class WebUiApiTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _reportsDir;

    public WebUiApiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-webui-tests-" + Guid.NewGuid().ToString("N"));
        _reportsDir = Path.Combine(_tempDir, "reports");
        _dbPath = Path.Combine(_tempDir, "telemetry.db");
        Directory.CreateDirectory(_reportsDir);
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
    public async Task WebUi_AllApiEndpoints_PreventDoubleCount_ComputeWeightedCache_SupportFts2And3Chars_AndNeutralizeXss()
    {
        await SeedRichTelemetryDatabaseAsync();
        await File.WriteAllTextAsync(
            Path.Combine(_reportsDir, "advice-20261203.md"),
            "# AI 改善提案\n\nXSSテスト: <script>alert(1)</script> と <img src=x onerror=alert(2)> と [bad](javascript:alert(3))\n\n- 通常提案項目\n",
            new UTF8Encoding(false));

        await using var app = TelemetryWebHost.BuildApplication(new WebServerOptions
        {
            DbPath = _dbPath,
            ReportsDir = _reportsDir,
            Host = "127.0.0.1",
            Port = 0
        });

        await app.StartAsync();
        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var baseUrl = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
            Assert.StartsWith("http://127.0.0.1:", baseUrl, StringComparison.Ordinal);

            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 1. Static offline assets & security headers (no CDN)
            var indexRes = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, indexRes.StatusCode);
            Assert.True(indexRes.Headers.Contains("Content-Security-Policy"));
            Assert.Equal("nosniff", indexRes.Headers.GetValues("X-Content-Type-Options").First());
            Assert.Equal("DENY", indexRes.Headers.GetValues("X-Frame-Options").First());
            var indexHtml = await indexRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain("http://", indexHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", indexHtml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/assets/vendor/chart.umd.min.js", indexHtml);

            var chartRes = await http.GetAsync("/assets/vendor/chart.umd.min.js");
            Assert.Equal(HttpStatusCode.OK, chartRes.StatusCode);
            var chartJs = await chartRes.Content.ReadAsStringAsync();
            Assert.Contains("Chart.js v4.6.2", chartJs);

            var appJsRes = await http.GetAsync("/assets/app.js");
            Assert.Equal(HttpStatusCode.OK, appJsRes.StatusCode);
            var appJs = await appJsRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain("innerHTML", appJs, StringComparison.Ordinal);

            // 2. /api/meta
            var metaDoc = JsonDocument.Parse(await http.GetStringAsync("/api/meta"));
            Assert.Equal(2, metaDoc.RootElement.GetProperty("stats").GetProperty("totalSessions").GetInt32());
            Assert.Contains("repo-alpha", metaDoc.RootElement.GetProperty("availableRepositories").EnumerateArray().Select(e => e.GetString()));

            // 3. /api/overview: verify NO invoke_agent double counting & exact token-weighted cache rate
            // Chat span 1: input=10,000, cache_read=8,000 (80%)
            // Chat span 2: input=100,000, cache_read=20,000 (20%)
            // Parent invoke_agent has input=999,999 -> MUST be ignored!
            // Simple avg would be 50%, token-weighted MUST be 28,000 / 110,000 * 100 = 25.45%
            var ovDoc = JsonDocument.Parse(await http.GetStringAsync("/api/overview"));
            var ovOverall = ovDoc.RootElement.GetProperty("overall");
            Assert.Equal(2, ovOverall.GetProperty("totalChatTurns").GetInt32());
            Assert.Equal(110_000, ovOverall.GetProperty("totalInputTokens").GetInt64());
            Assert.Equal(28_000, ovOverall.GetProperty("totalCacheReadInputTokens").GetInt64());
            Assert.Equal(25.45, ovOverall.GetProperty("weightedCacheHitRatePct").GetDouble());

            // Verify MCP / Skill categorization in overview tools
            var toolsArr = ovDoc.RootElement.GetProperty("tools").EnumerateArray().ToList();
            Assert.Contains(toolsArr, t => t.GetProperty("toolName").GetString() == "mcp_docs_query" && t.GetProperty("category").GetString() == "MCP");
            Assert.Contains(toolsArr, t => t.GetProperty("toolName").GetString() == "skill_code_review" && t.GetProperty("category").GetString() == "Skill");

            // Repository & model filter on /api/overview
            var filteredOvDoc = JsonDocument.Parse(await http.GetStringAsync("/api/overview?repo=repo-alpha"));
            Assert.Equal(1, filteredOvDoc.RootElement.GetProperty("overall").GetProperty("totalSessions").GetInt32());
            Assert.Equal(10_000, filteredOvDoc.RootElement.GetProperty("overall").GetProperty("totalInputTokens").GetInt64());
            Assert.Equal(80.0, filteredOvDoc.RootElement.GetProperty("overall").GetProperty("weightedCacheHitRatePct").GetDouble());

            // 4. /api/anomalies: verify 4-pattern scoring, rule filter, and traceId navigation link
            var anomDoc = JsonDocument.Parse(await http.GetStringAsync("/api/anomalies?sort=score&dir=desc"));
            var anomSessions = anomDoc.RootElement.GetProperty("sessions").EnumerateArray().ToList();
            Assert.True(anomSessions.Count >= 1);
            Assert.Contains(anomSessions, s => s.GetProperty("sessionId").GetString() == "sess-trace-1" && s.GetProperty("primaryTraceId").GetString() == "trace-alpha-001");

            var r4Doc = JsonDocument.Parse(await http.GetStringAsync("/api/anomalies?rule=R4_OVERPROVISIONED_MODEL"));
            var r4Sessions = r4Doc.RootElement.GetProperty("sessions").EnumerateArray().ToList();
            Assert.Single(r4Sessions);
            Assert.Equal("sess-trace-1", r4Sessions[0].GetProperty("sessionId").GetString());

            // 5. /api/traces/{traceId}: verify invoke_agent -> chat -> execute_tool tree, role-parsed messages, collapsed long system prompt, tool payloads, and XSS preservation in JSON
            var traceDoc = JsonDocument.Parse(await http.GetStringAsync("/api/traces/trace-alpha-001"));
            Assert.Equal("trace-alpha-001", traceDoc.RootElement.GetProperty("traceId").GetString());
            Assert.Equal(10_000, traceDoc.RootElement.GetProperty("totalInputTokens").GetInt64()); // invoke_agent 999,999 excluded
            Assert.Equal(80.0, traceDoc.RootElement.GetProperty("weightedCacheHitRatePct").GetDouble());

            var spans = traceDoc.RootElement.GetProperty("spans").EnumerateArray().ToList();
            Assert.Equal(3, spans.Count);
            Assert.Equal(0, spans[0].GetProperty("depth").GetInt32());
            Assert.Equal("invoke_agent", spans[0].GetProperty("operationName").GetString());
            Assert.Equal(1, spans[1].GetProperty("depth").GetInt32());
            Assert.Equal("chat", spans[1].GetProperty("operationName").GetString());

            var toolSpan = spans.First(s => s.GetProperty("operationName").GetString() == "execute_tool");
            var payload = toolSpan.GetProperty("toolPayload");
            Assert.Equal("mcp_docs_query", payload.GetProperty("toolName").GetString());
            Assert.Equal("MCP", payload.GetProperty("category").GetString());
            Assert.Contains("<script>alert(1)</script>", payload.GetProperty("argumentsExcerpt").GetString());

            var convs = traceDoc.RootElement.GetProperty("conversations").EnumerateArray().ToList();
            Assert.Single(convs);
            var inMsgs = convs[0].GetProperty("inputMessages").EnumerateArray().ToList();
            Assert.Equal(2, inMsgs.Count);
            Assert.Equal("system", inMsgs[0].GetProperty("role").GetString());
            Assert.True(inMsgs[0].GetProperty("collapseByDefault").GetBoolean()); // long system prompt collapses by default
            Assert.Equal("user", inMsgs[1].GetProperty("role").GetString());
            Assert.Contains("<script>alert(1)</script>", inMsgs[1].GetProperty("content").GetString());

            // 6. /api/search: verify >=3 chars uses FTS5 trigram MATCH, <=2 chars falls back to LIKE, mixed uses fts5+like
            var fts3Doc = JsonDocument.Parse(await http.GetStringAsync("/api/search?q=" + Uri.EscapeDataString("認証エラー")));
            Assert.Equal("fts5-trigram", fts3Doc.RootElement.GetProperty("searchMode").GetString());
            Assert.Equal(1, fts3Doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("trace-alpha-001", fts3Doc.RootElement.GetProperty("hits")[0].GetProperty("traceId").GetString());

            var like2Doc = JsonDocument.Parse(await http.GetStringAsync("/api/search?q=" + Uri.EscapeDataString("認証")));
            Assert.Equal("like-fallback", like2Doc.RootElement.GetProperty("searchMode").GetString());
            Assert.Equal(1, like2Doc.RootElement.GetProperty("count").GetInt32());

            var mixedDoc = JsonDocument.Parse(await http.GetStringAsync("/api/search?q=" + Uri.EscapeDataString("認証エラー DI")));
            Assert.Equal("fts5+like", mixedDoc.RootElement.GetProperty("searchMode").GetString());
            Assert.Equal(1, mixedDoc.RootElement.GetProperty("count").GetInt32());

            // 7. /api/reports & XSS neutralization + path traversal protection
            var repListDoc = JsonDocument.Parse(await http.GetStringAsync("/api/reports"));
            Assert.Single(repListDoc.RootElement.EnumerateArray());

            var repDetailDoc = JsonDocument.Parse(await http.GetStringAsync("/api/reports/advice-20261203.md"));
            var renderedHtml = repDetailDoc.RootElement.GetProperty("renderedHtml").GetString()!;
            Assert.DoesNotContain("<script>alert(1)</script>", renderedHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<img ", renderedHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("javascript:", renderedHtml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", renderedHtml);
            Assert.Contains("通常提案項目", renderedHtml);

            var traversalRes = await http.GetAsync("/api/reports/..%2Ftelemetry.db");
            Assert.Equal(HttpStatusCode.BadRequest, traversalRes.StatusCode);

            var badExtRes = await http.GetAsync("/api/reports/telemetry.db");
            Assert.Equal(HttpStatusCode.BadRequest, badExtRes.StatusCode);

            // 8. Concurrent WAL write during active ReadOnly Web UI reads must NOT fail or deadlock
            var writerRepo = new TelemetryRepository(_dbPath);
            var tNew = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
            await writerRepo.InsertSpansBatchAsync([
                new ParsedSpan
                {
                    TraceId = "trace-concurrent-003",
                    SpanId = "sp-conc-1",
                    ParentSpanId = null,
                    SessionId = "sess-conc-3",
                    SourceClient = "copilot-cli",
                    SpanName = "chat gpt-4.1-mini",
                    OperationName = "chat",
                    RequestModel = "gpt-4.1-mini",
                    ResponseModel = "gpt-4.1-mini",
                    StartTimeUnixNano = ToUnixNano(tNew),
                    EndTimeUnixNano = ToUnixNano(tNew.AddSeconds(1)),
                    StartTimeUtc = TelemetryRepository.FormatUtc(tNew),
                    EndTimeUtc = TelemetryRepository.FormatUtc(tNew.AddSeconds(1)),
                    DurationMs = 1000,
                    StatusCode = "OK",
                    InputTokens = 2_000,
                    OutputTokens = 100,
                    CacheReadInputTokens = 1_000
                }
            ]);

            var afterWriteMeta = JsonDocument.Parse(await http.GetStringAsync("/api/meta"));
            Assert.Equal(3, afterWriteMeta.RootElement.GetProperty("stats").GetProperty("totalSessions").GetInt32());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task CliServe_ValidatesPortAndMissingDb_AndDefaultsToLoopback()
    {
        var outBadPort = new StringWriter();
        var errBadPort = new StringWriter();
        var rcBadPort = await CopilotTelemetryAdvisor.Cli.CliRunner.RunAsync(
            ["serve", "--db", _dbPath, "--port", "99999"],
            outBadPort, errBadPort, _tempDir);
        Assert.Equal(2, rcBadPort);
        Assert.Contains("--port", errBadPort.ToString());

        var outMissingDb = new StringWriter();
        var errMissingDb = new StringWriter();
        var rcMissingDb = await CopilotTelemetryAdvisor.Cli.CliRunner.RunAsync(
            ["serve", "--db", _dbPath],
            outMissingDb, errMissingDb, _tempDir);
        Assert.Equal(1, rcMissingDb);
        Assert.Contains("not found", errMissingDb.ToString(), StringComparison.OrdinalIgnoreCase);

        Assert.True(TelemetryWebHost.IsLoopbackHost("127.0.0.1"));
        Assert.True(TelemetryWebHost.IsLoopbackHost("localhost"));
        Assert.False(TelemetryWebHost.IsLoopbackHost("0.0.0.0"));
    }

    private async Task SeedRichTelemetryDatabaseAsync()
    {
        var repo = new TelemetryRepository(_dbPath);
        await repo.InitializeAsync();

        var t0 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var longSystemPrompt = "You are GitHub Copilot. " + new string('X', 260);
        var xssUserPrompt = "DI コンテナの認証エラーを修正して <script>alert(1)</script>";
        var relaxedJson = new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var inputMessagesJson = JsonSerializer.Serialize(new[]
        {
            new { role = "system", content = longSystemPrompt },
            new { role = "user", content = xssUserPrompt }
        }, relaxedJson);
        var outputMessagesJson = JsonSerializer.Serialize(new[]
        {
            new { role = "assistant", content = "確認して修正します。<img src=x onerror=alert(1)>" }
        }, relaxedJson);

        await repo.InsertSpansBatchAsync([
            // Session 1 (repo-alpha, high-tier opus on lightweight task: 1 chat turn, 1 tool call, 200 out tokens -> triggers R4_OVERPROVISIONED_MODEL)
            new ParsedSpan
            {
                TraceId = "trace-alpha-001",
                SpanId = "sp-agent-1",
                ParentSpanId = null,
                SessionId = "sess-trace-1",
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
                InputTokens = 999_999, // MUST NOT be counted in chat metrics!
                OutputTokens = 555_555,
                CacheReadInputTokens = 444_444,
                AttributesJson = "{\"vcs.repository.name\":\"repo-alpha\"}"
            },
            new ParsedSpan
            {
                TraceId = "trace-alpha-001",
                SpanId = "sp-chat-1",
                ParentSpanId = "sp-agent-1",
                SessionId = "sess-trace-1",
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
                InputMessages = inputMessagesJson,
                OutputMessages = outputMessagesJson,
                AttributesJson = "{\"vcs.repository.name\":\"repo-alpha\"}"
            },
            new ParsedSpan
            {
                TraceId = "trace-alpha-001",
                SpanId = "sp-tool-1",
                ParentSpanId = "sp-agent-1",
                SessionId = "sess-trace-1",
                SourceClient = "vscode-chat",
                SpanName = "execute_tool mcp_docs_query",
                OperationName = "execute_tool",
                StartTimeUnixNano = ToUnixNano(t0.AddSeconds(4)),
                EndTimeUnixNano = ToUnixNano(t0.AddSeconds(5)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(4)),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(5)),
                DurationMs = 1000,
                StatusCode = "ERROR",
                StatusMessage = "MCP query failed",
                ToolCall = new ParsedToolCall
                {
                    ToolName = "mcp_docs_query",
                    IsError = true,
                    ErrorType = "QueryError",
                    ArgumentsExcerpt = "{\"q\":\"<script>alert(1)</script>\"}",
                    ResultExcerpt = "Error: <img src=x onerror=alert(9)>"
                }
            },
            // Session 2 (repo-beta, low cache efficiency -> triggers R3, plus 0-error Skill tool)
            new ParsedSpan
            {
                TraceId = "trace-beta-002",
                SpanId = "sp-chat-2",
                ParentSpanId = null,
                SessionId = "sess-trace-2",
                SourceClient = "copilot-cli",
                SpanName = "chat claude-sonnet-4",
                OperationName = "chat",
                RequestModel = "claude-sonnet-4",
                ResponseModel = "claude-sonnet-4",
                StartTimeUnixNano = ToUnixNano(t0.AddDays(1)),
                EndTimeUnixNano = ToUnixNano(t0.AddDays(1).AddSeconds(4)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddDays(1)),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddDays(1).AddSeconds(4)),
                DurationMs = 4000,
                StatusCode = "OK",
                InputTokens = 100_000,
                OutputTokens = 1_200,
                CacheReadInputTokens = 20_000,
                InputMessages = "[{\"role\":\"user\",\"content\":\"大規模マイグレーション設計\"}]",
                OutputMessages = "[{\"role\":\"assistant\",\"content\":\"設計案を作成しました\"}]",
                AttributesJson = "{\"vcs.repository.name\":\"repo-beta\"}"
            },
            new ParsedSpan
            {
                TraceId = "trace-beta-002",
                SpanId = "sp-tool-2",
                ParentSpanId = "sp-chat-2",
                SessionId = "sess-trace-2",
                SourceClient = "copilot-cli",
                SpanName = "execute_tool skill_code_review",
                OperationName = "execute_tool",
                StartTimeUnixNano = ToUnixNano(t0.AddDays(1).AddSeconds(5)),
                EndTimeUnixNano = ToUnixNano(t0.AddDays(1).AddSeconds(6)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddDays(1).AddSeconds(5)),
                EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddDays(1).AddSeconds(6)),
                DurationMs = 900,
                StatusCode = "OK",
                ToolCall = new ParsedToolCall
                {
                    ToolName = "skill_code_review",
                    IsError = false,
                    ArgumentsExcerpt = "{\"target\":\"src/Auth.cs\"}",
                    ResultExcerpt = "No issues found."
                }
            }
        ]);
    }

    [Fact]
    public async Task TracesSummaryAndDetail_AgreeOnToolErrorCount_AndKeepEarliestRootSpan()
    {
        var repo = new TelemetryRepository(_dbPath);
        await repo.InitializeAsync();
        var t0 = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

        await repo.InsertSpansBatchAsync([
            // Earliest explicit root span
            new ParsedSpan
            {
                TraceId = "trace-multiroot", SpanId = "sp-root-1", ParentSpanId = null, SessionId = "sess-mr",
                SourceClient = "vscode-chat", SpanName = "invoke_agent", OperationName = "invoke_agent",
                StartTimeUnixNano = ToUnixNano(t0), EndTimeUnixNano = ToUnixNano(t0.AddSeconds(5)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0), EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(5)),
                DurationMs = 5000, StatusCode = "OK"
            },
            // Second root span with StatusCode=UNSET but tool_calls.is_error=true (e.g. gen_ai.tool.call.error=true)
            new ParsedSpan
            {
                TraceId = "trace-multiroot", SpanId = "sp-root-2", ParentSpanId = null, SessionId = "sess-mr",
                SourceClient = "vscode-chat", SpanName = "execute_tool run_in_terminal", OperationName = "execute_tool",
                StartTimeUnixNano = ToUnixNano(t0.AddSeconds(2)), EndTimeUnixNano = ToUnixNano(t0.AddSeconds(3)),
                StartTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(2)), EndTimeUtc = TelemetryRepository.FormatUtc(t0.AddSeconds(3)),
                DurationMs = 1000, StatusCode = "UNSET",
                ToolCall = new ParsedToolCall
                {
                    ToolName = "run_in_terminal",
                    IsError = true,
                    ErrorType = "NonZeroExit"
                }
            }
        ]);

        var readRepo = new TelemetryReadRepository(_dbPath);
        var summaries = await readRepo.GetTracesAsync(sessionId: "sess-mr");
        var detail = await readRepo.GetTraceDetailAsync("trace-multiroot");

        Assert.Single(summaries);
        Assert.NotNull(detail);
        Assert.Equal("invoke_agent", summaries[0].RootSpanName);
        Assert.Equal(1, summaries[0].ToolCallCount);
        Assert.Equal(1, summaries[0].ErrorCount);
        Assert.Equal(1, detail!.ToolCallCount);
        Assert.Equal(1, detail.ErrorCount);
    }

    [Fact]
    public async Task WebUi_ReturnsCleanJson503_WhenSqliteDbBecomesUnavailable()
    {
        var missingDb = Path.Combine(_tempDir, "does-not-exist.db");
        await using var app = TelemetryWebHost.BuildApplication(new WebServerOptions
        {
            DbPath = missingDb,
            ReportsDir = _reportsDir,
            Host = "127.0.0.1",
            Port = 0
        });

        await app.StartAsync();
        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var baseUrl = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            var res = await http.GetAsync("/api/meta");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(body);
            Assert.Contains("unavailable", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(missingDb, body, StringComparison.Ordinal); // must not leak full server path
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task WebUi_Https_EnforcesTls13ByDefault_RejectsTls12_AndSetsHstsHeader()
    {
        await SeedRichTelemetryDatabaseAsync();
        var (certPath, keyPath) = CreateSelfSignedPemPair();

        await using var app = TelemetryWebHost.BuildApplication(new WebServerOptions
        {
            DbPath = _dbPath,
            ReportsDir = _reportsDir,
            Host = "127.0.0.1",
            Port = 0,
            TlsCertPath = certPath,
            TlsKeyPath = keyPath,
            TlsMinVersion = "1.3"
        });

        await app.StartAsync();
        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var baseUrl = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
            Assert.StartsWith("https://127.0.0.1:", baseUrl, StringComparison.Ordinal);
            var uri = new Uri(baseUrl);

            // 1. Direct SslStream probe confirms TLS 1.3 negotiation
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(uri.Host, uri.Port);
                using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = uri.Host,
                    EnabledSslProtocols = SslProtocols.Tls13
                });
                Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol);
            }

            // 2. HTTPS GET /api/meta over TLS 1.3 succeeds and returns HSTS header
            using (var tls13Handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true
                }
            })
            using (var tls13Http = new HttpClient(tls13Handler) { BaseAddress = uri })
            {
                var res = await tls13Http.GetAsync("/api/meta");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.True(res.Headers.Contains("Strict-Transport-Security"));
                var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(2, doc.RootElement.GetProperty("stats").GetProperty("totalSessions").GetInt32());
            }

            // 3. TLS 1.2-only client MUST be rejected when TlsMinVersion = "1.3"
            using (var tls12Handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true
                }
            })
            using (var tls12Http = new HttpClient(tls12Handler) { BaseAddress = uri })
            {
                await Assert.ThrowsAnyAsync<Exception>(() => tls12Http.GetAsync("/api/meta"));
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task WebUi_Https_AllowsTls12Fallback_WhenTlsMinVersionIs12()
    {
        await SeedRichTelemetryDatabaseAsync();
        var (certPath, keyPath) = CreateSelfSignedPemPair();

        await using var app = TelemetryWebHost.BuildApplication(new WebServerOptions
        {
            DbPath = _dbPath,
            ReportsDir = _reportsDir,
            Host = "127.0.0.1",
            Port = 0,
            TlsCertPath = certPath,
            TlsKeyPath = keyPath,
            TlsMinVersion = "1.2"
        });

        await app.StartAsync();
        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var uri = new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses.First());

            foreach (var proto in new[] { SslProtocols.Tls13, SslProtocols.Tls12 })
            {
                using var handler = new SocketsHttpHandler
                {
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        EnabledSslProtocols = proto,
                        RemoteCertificateValidationCallback = (_, _, _, _) => true
                    }
                };
                using var http = new HttpClient(handler) { BaseAddress = uri };
                var res = await http.GetAsync("/api/meta");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task CliServe_ValidatesTlsFlags()
    {
        await SeedRichTelemetryDatabaseAsync();

        var errPartial = new StringWriter();
        var rcPartial = await CopilotTelemetryAdvisor.Cli.CliRunner.RunAsync(
            ["serve", "--db", _dbPath, "--tls-cert", "server.crt"],
            new StringWriter(), errPartial, _tempDir);
        Assert.Equal(2, rcPartial);
        Assert.Contains("--tls-key", errPartial.ToString());

        var errBadVer = new StringWriter();
        var rcBadVer = await CopilotTelemetryAdvisor.Cli.CliRunner.RunAsync(
            ["serve", "--db", _dbPath, "--tls-min-version", "1.1"],
            new StringWriter(), errBadVer, _tempDir);
        Assert.Equal(2, rcBadVer);
        Assert.Contains("1.3", errBadVer.ToString());

        var errMissing = new StringWriter();
        var rcMissing = await CopilotTelemetryAdvisor.Cli.CliRunner.RunAsync(
            ["serve", "--db", _dbPath, "--tls-cert", "missing.crt", "--tls-key", "missing.key"],
            new StringWriter(), errMissing, _tempDir);
        Assert.Equal(1, rcMissing);
        Assert.Contains("not found", errMissing.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private (string CertPath, string KeyPath) CreateSelfSignedPemPair()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddDays(7));
        var certPath = Path.Combine(_tempDir, "server.crt");
        var keyPath = Path.Combine(_tempDir, "server.key");
        File.WriteAllText(certPath, cert.ExportCertificatePem(), new UTF8Encoding(false));
        File.WriteAllText(keyPath, rsa.ExportRSAPrivateKeyPem(), new UTF8Encoding(false));
        return (certPath, keyPath);
    }

    private static long ToUnixNano(DateTimeOffset dto) =>
        (dto.ToUniversalTime() - DateTimeOffset.UnixEpoch).Ticks * 100L;
}
