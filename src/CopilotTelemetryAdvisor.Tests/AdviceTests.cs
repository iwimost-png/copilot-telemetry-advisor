using System.Runtime.CompilerServices;
using System.Text;
using CopilotTelemetryAdvisor.Cli;
using CopilotTelemetryAdvisor.Core.Advice;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class AdviceTests : IDisposable
{
    private readonly string _tempDir;

    public AdviceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-advice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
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
    public async Task AssetScanner_FindsInstructionsAndSkills_AndSkipsExcludedDirs()
    {
        var repoDir = Path.Combine(_tempDir, "sample-repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "instructions"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "prompts"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "dotnet-test"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".agents", "skills", "deploy"));
        Directory.CreateDirectory(Path.Combine(repoDir, "node_modules", "some-pkg"));
        Directory.CreateDirectory(Path.Combine(repoDir, "bin", "Debug"));

        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "copilot-instructions.md"), "# Main Instructions\nUse .NET 10.");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "instructions", "csharp.instructions.md"), "# C# Rules\nEnable nullable.");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "prompts", "review.prompt.md"), "# Review Prompt");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "skills", "dotnet-test", "SKILL.md"), "# Dotnet Test Skill");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".agents", "skills", "deploy", "SKILL.md"), "# Deploy Skill");
        // Must be ignored
        await File.WriteAllTextAsync(Path.Combine(repoDir, "node_modules", "some-pkg", "SKILL.md"), "# Ignored Vendor Skill");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "bin", "Debug", "SKILL.md"), "# Ignored Build Output Skill");

        var scanner = new CopilotAssetScanner();
        var assets = await scanner.ScanAsync(repoDir);

        var paths = assets.Select(a => a.RelativePath).ToList();
        Assert.Equal(5, assets.Count);
        Assert.Equal(".github/copilot-instructions.md", paths[0]);
        Assert.Contains(".github/instructions/csharp.instructions.md", paths);
        Assert.Contains(".github/prompts/review.prompt.md", paths);
        Assert.Contains(".github/skills/dotnet-test/SKILL.md", paths);
        Assert.Contains(".agents/skills/deploy/SKILL.md", paths);
        Assert.DoesNotContain(paths, p => p.Contains("node_modules") || p.Contains("bin/"));
    }

    [Fact]
    public void PromptBuilder_AdaptsToEmptyAssets_AndEnforcesCharacterBudget()
    {
        var report = BuildSampleReport(sessionCount: 6);

        // 1. Empty repository -> switches to initial template guidance
        var emptyBuilder = new AdvicePromptBuilder();
        var emptyPrompt = emptyBuilder.Build(report, []);
        Assert.Contains("未整備", emptyPrompt.SystemPrompt);
        Assert.Contains("初回導入用の具体テンプレート", emptyPrompt.UserPrompt);
        Assert.Equal(0, emptyPrompt.IncludedAssetsCount);

        // 2. Oversized instruction file & tight total prompt budget -> truncates gracefully preserving headings
        var hugeInstruction = "# Root Guide\n" + new string('A', 3000) + "\n## Important Subheading\n" + new string('B', 2000);
        var assets = new List<CopilotAssetFile>
        {
            new(".github/copilot-instructions.md", "copilot-instructions", hugeInstruction, hugeInstruction.Length)
        };

        var tightOptions = new AdviceOptions
        {
            MaxInstructionCharsPerFile = 1200,
            MaxInstructionsTotalChars = 1500,
            MaxPromptChars = 7000
        };
        var tightBuilder = new AdvicePromptBuilder(tightOptions);
        var tightPrompt = tightBuilder.Build(report, assets);

        Assert.True(tightPrompt.WasTruncated);
        Assert.Contains("TRUNCATED", tightPrompt.UserPrompt);
        Assert.Contains("## Important Subheading", tightPrompt.UserPrompt);
        Assert.Contains("追記・削除・分割の差分提案", tightPrompt.SystemPrompt);
    }

    [Fact]
    public void ChatClientFactory_ConstructsOpenAICompatible_AzureOpenAI_AndCopilotCli()
    {
        // 1. OpenAI-compatible remote with API key
        using (var openAi = AdvisorChatClientFactory.Create(new AdviceOptions
        {
            Provider = "OpenAICompatible",
            OpenAICompatible = new OpenAICompatibleOptions
            {
                Endpoint = "https://api.openai.com/v1",
                ApiKey = "sk-dummy-test-key",
                Model = "gpt-4.1-mini"
            }
        }))
        {
            Assert.Equal("OpenAICompatible", openAi.ProviderName);
            Assert.Equal("gpt-4.1-mini", openAi.ModelName);
            Assert.NotNull(openAi.Client);
        }

        // 2. OpenAI-compatible loopback (e.g. Ollama) allows empty API key
        using (var local = AdvisorChatClientFactory.Create(new AdviceOptions
        {
            Provider = "OpenAICompatible",
            OpenAICompatible = new OpenAICompatibleOptions
            {
                Endpoint = "http://127.0.0.1:11434/v1",
                ApiKey = "",
                Model = "qwen2.5-coder"
            }
        }))
        {
            Assert.Equal("OpenAICompatible", local.ProviderName);
            Assert.NotNull(local.Client);
        }

        // 3. Remote OpenAI-compatible without API key must fail fast
        Assert.Throws<InvalidOperationException>(() => AdvisorChatClientFactory.Create(new AdviceOptions
        {
            Provider = "OpenAICompatible",
            OpenAICompatible = new OpenAICompatibleOptions
            {
                Endpoint = "https://api.openai.com/v1",
                ApiKey = "",
                Model = "gpt-4.1-mini"
            }
        }));

        // 4. Azure OpenAI instantiation (verifies Azure.AI.OpenAI + Microsoft.Extensions.AI.OpenAI runtime compatibility)
        using (var azure = AdvisorChatClientFactory.Create(new AdviceOptions
        {
            Provider = "AzureOpenAI",
            AzureOpenAI = new AzureOpenAIOptions
            {
                Endpoint = "https://example-resource.openai.azure.com/",
                ApiKey = "dummy-azure-key",
                Deployment = "gpt-4.1-mini"
            }
        }))
        {
            Assert.Equal("AzureOpenAI", azure.ProviderName);
            Assert.Equal("gpt-4.1-mini", azure.ModelName);
            Assert.NotNull(azure.Client);
        }

        // 5. Local CLI provider
        using (var cli = AdvisorChatClientFactory.Create(new AdviceOptions
        {
            Provider = "CopilotCli",
            CopilotCli = new CopilotCliProviderOptions { Executable = "copilot", Arguments = "-p" }
        }))
        {
            Assert.Equal("CopilotCli", cli.ProviderName);
            Assert.NotNull(cli.Client);
        }
    }

    [Fact]
    public async Task Cli_Phase2ToPhase3_EndToEnd_DryRunAndInjectedChatClient()
    {
        var rawDir = Path.Combine(_tempDir, "raw");
        var dbPath = Path.Combine(_tempDir, "telemetry.db");
        var outDir = Path.Combine(_tempDir, "out");
        var repoDir = Path.Combine(_tempDir, "target-repo");

        Directory.CreateDirectory(rawDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "build-fix"));

        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "copilot-instructions.md"),
            "# Project Instructions\nAlways run dotnet test after edits.");
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "skills", "build-fix", "SKILL.md"),
            "# Build Fix Skill\nCheck compilation errors before retrying.");

        var now = DateTimeOffset.UtcNow;
        var line = TestOtlpFactory.BuildOtlpLine(
            TestOtlpFactory.MakeSpan("trAdv", "spA", null, "sess-adv-1", "invoke_agent", "invoke_agent", now.AddMinutes(-10),
                model: "claude-opus-4", inputTokens: 20_000, outputTokens: 250, cacheReadTokens: 2_000),
            TestOtlpFactory.MakeSpan("trAdv", "spC", "spA", "sess-adv-1", "chat", "chat", now.AddMinutes(-9),
                model: "claude-opus-4", inputTokens: 20_000, outputTokens: 250, cacheReadTokens: 2_000,
                inputMessages: "ビルドエラーを直して", outputMessages: "修正しました"),
            TestOtlpFactory.MakeSpan("trAdv", "spT1", "spA", "sess-adv-1", "execute_tool run_in_terminal", "execute_tool", now.AddMinutes(-8),
                toolName: "run_in_terminal", isError: true, statusMessage: "CS0246 missing using"),
            TestOtlpFactory.MakeSpan("trAdv", "spT2", "spA", "sess-adv-1", "execute_tool run_in_terminal", "execute_tool", now.AddMinutes(-7),
                toolName: "run_in_terminal", isError: true, statusMessage: "CS0246 missing using"));

        await File.WriteAllTextAsync(Path.Combine(rawDir, "traces.jsonl"), line + "\n", new UTF8Encoding(false));

        // Phase 2: ingest + analyze
        Assert.Equal(0, await CliRunner.RunAsync(["ingest", "--raw-dir", rawDir, "--db", dbPath], new StringWriter(), new StringWriter(), _tempDir));
        Assert.Equal(0, await CliRunner.RunAsync(["analyze", "--days", "7", "--db", dbPath, "--out-dir", outDir], new StringWriter(), new StringWriter(), _tempDir));

        // Phase 3a: advise --dry-run-prompt (auto-discovers latest analysis-*.json in outDir, zero LLM calls!)
        var dryOut = new StringWriter();
        var dryErr = new StringWriter();
        var rcDry = await CliRunner.RunAsync(
            ["advise", "--repo", repoDir, "--out-dir", outDir, "--dry-run-prompt"],
            dryOut, dryErr, _tempDir);
        Assert.Equal(0, rcDry);
        Assert.Contains("Scanned Assets      : 2", dryOut.ToString());
        var previewFiles = Directory.GetFiles(outDir, "prompt-preview-*.md");
        Assert.Single(previewFiles);
        var previewText = await File.ReadAllTextAsync(previewFiles[0]);
        Assert.Contains(".github/copilot-instructions.md", previewText);
        Assert.Contains("sess-adv-1", previewText);

        // Phase 3b: advise with injected fake IChatClient
        var fakeClient = new FakeChatClient("## 1. エグゼクティブサマリー\n- `sess-adv-1` で `claude-opus-4` 過剰使用と `run_in_terminal` 連続失敗を検出。\n\n## 2. copilot-instructions.md / SKILL.md 改善提案\n```diff\n+ ビルド前に using 名前空間を確認する\n```");
        var advOut = new StringWriter();
        var advErr = new StringWriter();
        var adviceFile = Path.Combine(outDir, "weekly-advice.md");

        var rcAdv = await CliRunner.RunAsync(
            ["advise", "--repo", repoDir, "--out-dir", outDir, "--out", adviceFile, "--provider", "AzureOpenAI", "--model", "gpt-4.1-mini"],
            advOut,
            advErr,
            _tempDir,
            chatClientFactory: opt => new ResolvedChatClient(fakeClient, opt.Provider, opt.AzureOpenAI.Deployment));

        Assert.Equal(0, rcAdv);
        Assert.Equal(1, fakeClient.CallCount);
        Assert.Contains("sess-adv-1", fakeClient.LastUserPrompt);
        Assert.Contains("Always run dotnet test after edits.", fakeClient.LastUserPrompt);
        Assert.True(File.Exists(adviceFile));

        var reportMd = await File.ReadAllTextAsync(adviceFile);
        Assert.Contains("# GitHub Copilot AI 改善提案レポート", reportMd);
        Assert.Contains("`AzureOpenAI` / `gpt-4.1-mini`", reportMd);
        Assert.Contains("input=1,234, output=567", reportMd);
        Assert.Contains("`.github/copilot-instructions.md`", reportMd);
        Assert.Contains("`.github/skills/build-fix/SKILL.md`", reportMd);
        Assert.Contains("+ ビルド前に using 名前空間を確認する", reportMd);
    }

    private static AnalysisReport BuildSampleReport(int sessionCount)
    {
        var sessions = Enumerable.Range(1, sessionCount).Select(i => new InefficientSessionReport
        {
            SessionId = $"sess-{i}",
            SourceClient = "vscode-chat",
            StartedAtUtc = "2026-12-01T00:00:00.000Z",
            EndedAtUtc = "2026-12-01T00:10:00.000Z",
            PrimaryModel = "claude-opus-4",
            PrimaryModelTier = "high",
            InefficiencyScore = 50 + i,
            ChatTurns = 10,
            ToolCallCount = 5,
            ToolErrorCount = 3,
            MaxConsecutiveSameToolCalls = 3,
            MostRepeatedToolName = "run_in_terminal",
            MaxConsecutiveToolErrors = 2,
            TotalInputTokens = 160_000,
            TotalOutputTokens = 1_200,
            TotalCacheReadInputTokens = 32_000,
            MaxSingleTurnInputTokens = 55_000,
            WeightedCacheHitRatePct = 20.0,
            TriggeredRules =
            [
                new TriggeredRule { RuleId = "R1_HIGH_TURN_COUNT", Category = "迷走・手戻りセッション", Score = 31, Reason = "10 turns" },
                new TriggeredRule { RuleId = "R2_TOOL_FAILURE_CHAIN", Category = "ツール失敗連鎖", Score = 25, Reason = "3 tool errors" }
            ],
            FailedTools =
            [
                new FailedToolCallDetail { ToolName = "run_in_terminal", StartTimeUtc = "2026-12-01T00:03:00.000Z", ErrorType = "ExitCode1", ArgumentsExcerpt = "dotnet build", ResultExcerpt = "Error CS0246" }
            ],
            TurnExcerpts =
            [
                new SessionTurnExcerpt { TurnIndex = 1, StartTimeUtc = "2026-12-01T00:00:00.000Z", Model = "claude-opus-4", InputTokens = 15_000, OutputTokens = 200, CacheReadInputTokens = 3_000, InputExcerpt = new string('X', 500), OutputExcerpt = new string('Y', 500) }
            ]
        }).ToList();

        return new AnalysisReport
        {
            GeneratedAtUtc = "2026-12-03T00:00:00.000Z",
            FromUtc = "2026-11-26T00:00:00.000Z",
            ToUtc = "2026-12-03T00:00:00.000Z",
            Overall = new OverallMetrics
            {
                TotalSessions = 60,
                TotalChatTurns = 300,
                TotalToolCalls = 120,
                TotalToolErrors = 24,
                TotalInputTokens = 1_000_000,
                TotalOutputTokens = 50_000,
                TotalCacheReadInputTokens = 450_000,
                WeightedCacheHitRatePct = 45.0
            },
            Models =
            [
                new ModelMetrics { Model = "claude-opus-4", Tier = "high", ChatTurns = 100, SessionCount = 20, InputTokens = 600_000, OutputTokens = 20_000, CacheReadInputTokens = 180_000, WeightedCacheHitRatePct = 30.0, AvgInputTokensPerTurn = 6000, AvgOutputTokensPerTurn = 200 }
            ],
            TopFailedTools =
            [
                new ToolFailureSummary { ToolName = "run_in_terminal", TotalCalls = 60, ErrorCount = 18, ErrorRatePct = 30.0 }
            ],
            Selection = new SelectionSummary
            {
                AnalyzedSessions = 60,
                FlaggedSessions = 12,
                SelectedSessions = sessionCount,
                ConfiguredTopPercent = 10.0
            },
            InefficientSessions = sessions
        };
    }

    private sealed class FakeChatClient(string replyText) : IChatClient
    {
        public int CallCount { get; private set; }
        public string LastUserPrompt { get; private set; } = string.Empty;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastUserPrompt = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, replyText))
            {
                ModelId = "fake-model",
                Usage = new UsageDetails
                {
                    InputTokenCount = 1234,
                    OutputTokenCount = 567,
                    TotalTokenCount = 1801
                }
            };
            return Task.FromResult(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, replyText);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
