using System.Text;
using System.Text.Json;
using CopilotTelemetryAdvisor.Cli;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Ingest;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class RepositoryAllowlistTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _rawDir;
    private readonly string _dbPath;

    public RepositoryAllowlistTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-allowlist-" + Guid.NewGuid().ToString("N"));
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

    [Theory]
    [InlineData("""{"github.copilot.git.repository":"https://github.com/my-org/target-repo.git"}""", "https://github.com/my-org/target-repo.git")]
    [InlineData("""{"copilot_chat.repo.remote_url":"git@github.com:my-org/legacy-repo.git"}""", "git@github.com:my-org/legacy-repo.git")]
    [InlineData("""{"github.copilot.git.repository":"https://github.com/my-org/preferred","copilot_chat.repo.remote_url":"https://github.com/my-org/legacy"}""", "https://github.com/my-org/preferred")]
    public void ExtractRepository_SupportsCopilotOtelAttributes(string attributesJson, string expected)
    {
        Assert.Equal(expected, ToolClassifier.ExtractRepository(attributesJson));
    }

    [Theory]
    [InlineData("https://github.com/my-org/app.git", "github.com/my-org/app")]
    [InlineData("git@github.com:my-org/app.git", "github.com/my-org/app")]
    [InlineData("ssh://git@gitlab.corp.local:2222/team/app.git/", "gitlab.corp.local:2222/team/app")]
    [InlineData("https://github.com/my-org/app/", "github.com/my-org/app")]
    public void NormalizeRepositoryIdentifier_NormalizesCommonGitUrls(string raw, string expected)
    {
        Assert.Equal(expected, ToolClassifier.NormalizeRepositoryIdentifier(raw));
    }

    [Theory]
    [InlineData("https://github.com/my-org/app.git", "https://github.com/my-org/app", true)]
    [InlineData("https://github.com/my-org/app.git", "git@github.com:my-org/app.git", true)]
    [InlineData("https://github.com/my-org/app.git", "my-org/app", true)]
    [InlineData("https://github.com/my-org/app.git", "app", true)]
    [InlineData("https://github.com/my-org/app.git", "my-org/*", true)]
    [InlineData("https://github.com/my-org/app.git", "github.com/my-org/*", true)]
    [InlineData("https://github.com/my-org/my-app.git", "app", false)]
    [InlineData("https://github.com/my-org/app-2.git", "app", false)]
    [InlineData("https://github.com/other-org/app.git", "my-org/app", false)]
    [InlineData(null, "my-org/app", false)]
    public void MatchesAllowedRepositories_HandlesExactSuffixAndGlobWithoutFalsePositives(
        string? repo,
        string pattern,
        bool expected)
    {
        Assert.Equal(expected, ToolClassifier.MatchesAllowedRepositories(repo, [pattern]));
    }

    [Fact]
    public void MatchesAllowedRepositories_EmptyAllowlist_AllowsEverything()
    {
        Assert.True(ToolClassifier.MatchesAllowedRepositories(null, []));
        Assert.True(ToolClassifier.MatchesAllowedRepositories("https://github.com/any/repo", null));
        Assert.True(ToolClassifier.MatchesAllowedRepositories(null, ["", "   "]));
    }

    [Fact]
    public async Task AnalysisAndReadRepository_FilterSessionsByAllowedRepositories_EvenWhenRepoOnlyOnInvokeAgent()
    {
        var repo = new TelemetryRepository(_dbPath);
        var ingest = new JsonlIngestService(repo);
        var now = DateTimeOffset.UtcNow;

        // Session A: target repo on invoke_agent only; child chat span has NO repo attribute
        var lineA = BuildOtlpLine(
            MakeSpanWithRepo("tA", "agentA", null, "sess-target", "invoke_agent", "invoke_agent", now.AddMinutes(-20),
                repoAttrKey: "github.copilot.git.repository", repoAttrVal: "https://github.com/my-org/target-repo.git",
                model: "claude-sonnet-4", inputTokens: 12_000, outputTokens: 500, cacheReadTokens: 9_000),
            MakeSpanWithRepo("tA", "chatA1", "agentA", "sess-target", "chat", "chat", now.AddMinutes(-19),
                repoAttrKey: null, repoAttrVal: null,
                model: "claude-sonnet-4", inputTokens: 12_000, outputTokens: 500, cacheReadTokens: 9_000));

        // Session B: non-target repo via legacy copilot_chat.repo.remote_url
        var lineB = BuildOtlpLine(
            MakeSpanWithRepo("tB", "agentB", null, "sess-other", "invoke_agent", "invoke_agent", now.AddMinutes(-15),
                repoAttrKey: "copilot_chat.repo.remote_url", repoAttrVal: "git@github.com:my-org/other-repo.git",
                model: "claude-opus-4", inputTokens: 80_000, outputTokens: 300, cacheReadTokens: 0),
            MakeSpanWithRepo("tB", "chatB1", "agentB", "sess-other", "chat", "chat", now.AddMinutes(-14),
                repoAttrKey: null, repoAttrVal: null,
                model: "claude-opus-4", inputTokens: 80_000, outputTokens: 300, cacheReadTokens: 0));

        // Session C: no repository attribute at all
        var lineC = BuildOtlpLine(
            MakeSpanWithRepo("tC", "agentC", null, "sess-norepo", "invoke_agent", "invoke_agent", now.AddMinutes(-10),
                repoAttrKey: null, repoAttrVal: null,
                model: "gpt-4.1", inputTokens: 5_000, outputTokens: 200, cacheReadTokens: 2_000),
            MakeSpanWithRepo("tC", "chatC1", "agentC", "sess-norepo", "chat", "chat", now.AddMinutes(-9),
                repoAttrKey: null, repoAttrVal: null,
                model: "gpt-4.1", inputTokens: 5_000, outputTokens: 200, cacheReadTokens: 2_000));

        await File.WriteAllTextAsync(
            Path.Combine(_rawDir, "traces.jsonl"),
            string.Join('\n', lineA, lineB, lineC) + "\n",
            new UTF8Encoding(false));
        await ingest.IngestDirectoryAsync(_rawDir);

        var analysisOptions = new AnalysisOptions
        {
            AllowedRepositories = ["my-org/target-repo"]
        };

        // 1. SessionAnalyzer (analyze / weekly)
        var analyzer = new SessionAnalyzer(repo, analysisOptions);
        var report = await analyzer.AnalyzePeriodAsync(now.AddHours(-1), now.AddHours(1));
        Assert.Equal(1, report.Overall.TotalSessions);
        Assert.Equal(1, report.Overall.TotalChatTurns);
        Assert.Equal(12_000, report.Overall.TotalInputTokens);

        // 2. TelemetryReadRepository (report / serve)
        var readRepo = new TelemetryReadRepository(_dbPath);
        var filter = new TelemetryQueryFilter { FromUtc = now.AddHours(-1), ToUtc = now.AddHours(1) };

        var overview = await readRepo.GetOverviewAsync(filter, analysisOptions);
        Assert.Equal(1, overview.Overall.TotalSessions);
        Assert.Equal(12_000, overview.Overall.TotalInputTokens);

        var anomalies = await readRepo.GetAnomaliesAsync(filter, analysisOptions);
        Assert.All(anomalies.Sessions, s => Assert.Equal("sess-target", s.SessionId));

        var teamReport = await readRepo.GetTeamReportModelAsync(now.AddHours(-1), now.AddHours(1), analysisOptions);
        Assert.Equal(1, teamReport.Overall.TotalSessions);
        Assert.Equal(12_000, teamReport.Overall.TotalInputTokens);

        var meta = await readRepo.GetMetadataAsync(allowedRepositories: analysisOptions.AllowedRepositories);
        Assert.Single(meta.AvailableRepositories);
        Assert.Equal("https://github.com/my-org/target-repo.git", meta.AvailableRepositories[0]);

        var traces = await readRepo.GetTracesAsync(
            fromUtc: now.AddHours(-1),
            toUtc: now.AddHours(1),
            limit: 50,
            allowedRepositories: analysisOptions.AllowedRepositories);
        Assert.Single(traces);
        Assert.Equal("tA", traces[0].TraceId);
    }

    [Fact]
    public void ConfigurationLoader_ParsesAllowedRepositoriesFromEnv()
    {
        var previous = Environment.GetEnvironmentVariable("CTA_ALLOWED_REPOSITORIES");
        try
        {
            Environment.SetEnvironmentVariable("CTA_ALLOWED_REPOSITORIES", "my-org/repo-a, github.com/my-org/repo-b ; repo-c");
            var opts = ConfigurationLoader.Load(_tempDir);
            Assert.Equal(["my-org/repo-a", "github.com/my-org/repo-b", "repo-c"], opts.Analysis.AllowedRepositories);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CTA_ALLOWED_REPOSITORIES", previous);
        }
    }

    private static string BuildOtlpLine(params object[] spans)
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
                            new { key = "service.name", value = new { stringValue = "copilot-chat" } }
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

    private static object MakeSpanWithRepo(
        string traceId,
        string spanId,
        string? parentSpanId,
        string sessionId,
        string name,
        string operationName,
        DateTimeOffset startUtc,
        string? repoAttrKey,
        string? repoAttrVal,
        string model,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens)
    {
        var startNs = (startUtc.ToUniversalTime() - DateTimeOffset.UnixEpoch).Ticks * 100L;
        var endNs = startNs + 500 * 1_000_000L;

        var attrs = new List<object>
        {
            new { key = "gen_ai.operation.name", value = new { stringValue = operationName } },
            new { key = "gen_ai.conversation.id", value = new { stringValue = sessionId } },
            new { key = "gen_ai.request.model", value = new { stringValue = model } },
            new { key = "gen_ai.response.model", value = new { stringValue = model } },
            new { key = "gen_ai.usage.input_tokens", value = new { intValue = inputTokens.ToString() } },
            new { key = "gen_ai.usage.output_tokens", value = new { intValue = outputTokens.ToString() } },
            new { key = "gen_ai.usage.cache_read.input_tokens", value = new { intValue = cacheReadTokens.ToString() } }
        };

        if (!string.IsNullOrEmpty(repoAttrKey) && !string.IsNullOrEmpty(repoAttrVal))
        {
            attrs.Add(new { key = repoAttrKey, value = new { stringValue = repoAttrVal } });
        }

        return new
        {
            traceId,
            spanId,
            parentSpanId,
            name,
            kind = 1,
            startTimeUnixNano = startNs.ToString(),
            endTimeUnixNano = endNs.ToString(),
            attributes = attrs,
            status = new { code = 1 }
        };
    }
}
