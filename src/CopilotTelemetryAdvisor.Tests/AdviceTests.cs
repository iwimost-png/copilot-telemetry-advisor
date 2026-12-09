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

    [Fact]
    public async Task AssetScanner_FindsBuildAndDataNamedSkills_AgentsMd_AndCustomAgents()
    {
        var repoDir = Path.Combine(_tempDir, "topic-skills-repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "build"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "data"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "agents"));
        Directory.CreateDirectory(Path.Combine(repoDir, "build", "generated"));

        await File.WriteAllTextAsync(Path.Combine(repoDir, "AGENTS.md"), "# Agent Guidelines");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "agents", "reviewer.agent.md"), "# Reviewer Agent");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "skills", "build", "SKILL.md"), "# Build Skill");
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "skills", "data", "SKILL.md"), "# Data Skill");
        // Outside .github/skills -> still excluded
        await File.WriteAllTextAsync(Path.Combine(repoDir, "build", "generated", "SKILL.md"), "# Ignored Build Output");

        var scanner = new CopilotAssetScanner();
        var assets = await scanner.ScanAsync(repoDir);
        var paths = assets.Select(a => a.RelativePath).ToList();

        Assert.Contains("AGENTS.md", paths);
        Assert.Contains(".github/agents/reviewer.agent.md", paths);
        Assert.Contains(".github/skills/build/SKILL.md", paths);
        Assert.Contains(".github/skills/data/SKILL.md", paths);
        Assert.DoesNotContain(paths, p => p.StartsWith("build/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PromptBuilder_EnforcesMaxPromptCharsWithLargeAssets_AndUsesDynamicFences()
    {
        var report = BuildSampleReport(sessionCount: 5);
        var instructionWithFence = "# Guide\n```csharp\nConsole.WriteLine(\"hello\");\n```\n" + new string('Z', 9000);
        var assets = new List<CopilotAssetFile>
        {
            new(".github/copilot-instructions.md", "copilot-instructions", instructionWithFence, instructionWithFence.Length)
        };

        // Tight MaxPromptChars with default large MaxInstructionsTotalChars (14,000) must STILL fit and include sessions
        var options = new AdviceOptions { MaxPromptChars = 5500 };
        var prompt = new AdvicePromptBuilder(options).Build(report, assets);

        Assert.True(prompt.WasTruncated);
        Assert.True(prompt.TotalChars <= options.MaxPromptChars, $"Expected TotalChars ({prompt.TotalChars}) <= {options.MaxPromptChars}");
        Assert.True(prompt.IncludedSessionsCount >= 1, "Assets must not starve inefficient sessions from the prompt");
        Assert.Contains("````markdown", prompt.UserPrompt); // 4-backtick outer fence protects inner ```csharp block
    }

    [Fact]
    public void ChatClientFactory_RejectsNonHttpSchemes()
    {
        Assert.Throws<InvalidOperationException>(() => AdvisorChatClientFactory.Create(new AdviceOptions
        {
            Provider = "OpenAICompatible",
            OpenAICompatible = new OpenAICompatibleOptions
            {
                Endpoint = "file:///etc/passwd",
                ApiKey = "sk-test",
                Model = "gpt-4.1-mini"
            }
        }));

        Assert.Throws<InvalidOperationException>(() => AdvisorChatClientFactory.Create(new AdviceOptions
        {
            Provider = "AzureOpenAI",
            AzureOpenAI = new AzureOpenAIOptions
            {
                Endpoint = "ftp://example.openai.azure.com/",
                ApiKey = "dummy-key",
                Deployment = "gpt-4.1-mini"
            }
        }));
    }

    [Fact]
    public async Task ImprovementAdvisorService_OmitsNullTemperature_AndReportsOmittedAssets()
    {
        var repoDir = Path.Combine(_tempDir, "omitted-assets-repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "s1"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "s2"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "copilot-instructions.md"), new string('A', 2000));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "skills", "s1", "SKILL.md"), new string('B', 2000));
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".github", "skills", "s2", "SKILL.md"), new string('C', 2000));

        var fakeClient = new FakeChatClient("## 1. エグゼクティブサマリー\nOK");
        var options = new AdviceOptions
        {
            Temperature = null,
            MaxInstructionsTotalChars = 600,
            MaxInstructionCharsPerFile = 500
        };
        var service = new ImprovementAdvisorService(fakeClient, options);
        var result = await service.GenerateAdviceAsync(BuildSampleReport(1), repoDir, "OpenAICompatible", "o3");

        Assert.Null(fakeClient.LastChatOptions?.Temperature);
        Assert.Equal(3, result.ScannedAssets.Count);
        Assert.True(result.PromptInfo.IncludedAssetsCount < 3);
        Assert.Contains("予算上限により抜粋省略", result.MarkdownReport);
    }

    [Fact]
    public async Task ProcessChatClient_HandlesNormalOutput_EarlyExitStderr_AndTimeout()
    {
        bool isWindows = OperatingSystem.IsWindows();
        string shell = isWindows ? "cmd.exe" : "/bin/sh";

        // 1. Echo stdin to stdout
        var echoClient = new ProcessChatClient(new CopilotCliProviderOptions
        {
            Executable = shell,
            Arguments = isWindows ? "/c more" : "-c \"cat\"",
            TimeoutSeconds = 10
        });
        var okResp = await echoClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hello-process-client")]);
        Assert.Contains("hello-process-client", okResp.Text);

        // 2. Exit immediately with non-zero exit code & stderr BEFORE reading large stdin (Broken Pipe resilience)
        var failClient = new ProcessChatClient(new CopilotCliProviderOptions
        {
            Executable = shell,
            Arguments = isWindows ? "/c echo real-cli-failure 1>&2 & exit /b 3" : "-c \"echo real-cli-failure >&2; exit 3\"",
            TimeoutSeconds = 10
        });
        var largePrompt = new string('X', 256_000);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failClient.GetResponseAsync([new ChatMessage(ChatRole.User, largePrompt)]));
        Assert.Contains("real-cli-failure", ex.Message);

        // 3. Process exceeds timeout -> killed and throws TimeoutException
        var slowClient = new ProcessChatClient(new CopilotCliProviderOptions
        {
            Executable = shell,
            Arguments = isWindows ? "/c ping -n 6 127.0.0.1 >nul" : "-c \"sleep 5\"",
            TimeoutSeconds = 1
        });
        await Assert.ThrowsAsync<TimeoutException>(() =>
            slowClient.GetResponseAsync([new ChatMessage(ChatRole.User, "wait")]));
    }

    [Fact]
    public void PromptBuilder_RedactsSecretsInAssetsAndSessions_AndIncludesLatencyAndClients()
    {
        var baseReport = BuildSampleReport(sessionCount: 1);
        var reportWithExtras = baseReport with
        {
            Overall = baseReport.Overall with { TotalChatDurationMs = 90_000, AvgChatLatencyMs = 300.0 },
            Models =
            [
                baseReport.Models[0] with { AvgLatencyMs = 450.0, P95LatencyMs = 1200 }
            ],
            Clients =
            [
                new ClientMetrics { SourceClient = "vscode-chat", SessionCount = 40, ChatTurns = 200, ToolCalls = 80, ToolErrors = 10, InputTokens = 700_000, OutputTokens = 30_000, CacheReadInputTokens = 350_000, WeightedCacheHitRatePct = 50.0 },
                new ClientMetrics { SourceClient = "copilot-cli", SessionCount = 20, ChatTurns = 100, ToolCalls = 40, ToolErrors = 14, InputTokens = 300_000, OutputTokens = 20_000, CacheReadInputTokens = 100_000, WeightedCacheHitRatePct = 33.33 }
            ]
        };

        var dummyGhToken = "ghp" + "_AccidentalAssetToken1234567890abcd";
        var leakyAsset = new CopilotAssetFile(
            ".github/copilot-instructions.md",
            "copilot-instructions",
            $"Do NOT leak {dummyGhToken} or https://acct.blob.core.windows.net/c?sig=AbCdEfGhIjKlMnOpQrStUvWxYz%3D",
            120);

        var prompt = new AdvicePromptBuilder(new AdviceOptions { RedactPromptSecrets = true })
            .Build(reportWithExtras, [leakyAsset]);

        Assert.DoesNotContain(dummyGhToken, prompt.UserPrompt);
        Assert.DoesNotContain("AbCdEfGhIjKlMnOpQrStUvWxYz%3D", prompt.UserPrompt);
        Assert.Contains("[REDACTED]", prompt.UserPrompt);
        Assert.Contains("avg_ms | p95_ms", prompt.UserPrompt);
        Assert.Contains("## クライアント別利用状況", prompt.UserPrompt);
        Assert.Contains("vscode-chat", prompt.UserPrompt);
        Assert.Contains("copilot-cli", prompt.UserPrompt);
    }

    [Fact]
    public async Task ImprovementAdvisorService_RetriesTransientErrors_FailsFastOnAuthError_AndEnforcesTimeout()
    {
        var repoDir = Path.Combine(_tempDir, "retry-repo");
        Directory.CreateDirectory(repoDir);
        var report = BuildSampleReport(1);

        // 1. Retries transient HttpRequestException + HTTP 429 ClientResultException and succeeds on attempt 3
        var warnings = new List<string>();
        var retryClient = new ScriptedChatClient([
            _ => throw new HttpRequestException("Service Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable),
            _ => throw new System.ClientModel.ClientResultException("Too Many Requests", new FakePipelineResponse(429)),
            _ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "## 1. エグゼクティブサマリー\nRecovered")))
        ]);
        var service = new ImprovementAdvisorService(
            retryClient,
            new AdviceOptions { MaxRetries = 3, RetryBaseDelayMs = 0, RequestTimeoutSeconds = 30 },
            onWarning: warnings.Add);

        var result = await service.GenerateAdviceAsync(report, repoDir, "OpenAICompatible", "gpt-4.1-mini");
        Assert.Equal(3, retryClient.CallCount);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("HTTP 503", warnings[0]);
        Assert.Contains("HTTP 429", warnings[1]);
        Assert.Contains("Recovered", result.MarkdownReport);

        // 2. Non-transient HTTP 401 ClientResultException fails fast on first attempt (no retry)
        var authFailClient = new ScriptedChatClient([
            _ => throw new System.ClientModel.ClientResultException("Unauthorized", new FakePipelineResponse(401))
        ]);
        var authService = new ImprovementAdvisorService(
            authFailClient,
            new AdviceOptions { MaxRetries = 3, RetryBaseDelayMs = 0, RequestTimeoutSeconds = 30 });
        await Assert.ThrowsAsync<System.ClientModel.ClientResultException>(() =>
            authService.GenerateAdviceAsync(report, repoDir, "OpenAICompatible", "gpt-4.1-mini"));
        Assert.Equal(1, authFailClient.CallCount);

        // 3. Per-attempt timeout throws TimeoutException when MaxRetries = 0
        var slowClient = new ScriptedChatClient([
            async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "too late"));
            }
        ]);
        var timeoutService = new ImprovementAdvisorService(
            slowClient,
            new AdviceOptions { MaxRetries = 0, RetryBaseDelayMs = 0, RequestTimeoutSeconds = 1 });
        await Assert.ThrowsAsync<TimeoutException>(() =>
            timeoutService.GenerateAdviceAsync(report, repoDir, "OpenAICompatible", "gpt-4.1-mini"));
        Assert.Equal(1, slowClient.CallCount);
    }

    [Fact]
    public async Task Advise_IsBackwardsCompatible_WithExampleAnalysisJson()
    {
        // Locate docs/examples/analysis.example.json from test output directory
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? examplePath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "examples", "analysis.example.json");
            if (File.Exists(candidate))
            {
                examplePath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(examplePath);

        var previewPath = Path.Combine(_tempDir, "compat-preview.md");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var rc = await CliRunner.RunAsync(
            ["advise", "--input", examplePath!, "--repo", _tempDir, "--out", previewPath, "--dry-run-prompt"],
            stdout, stderr, _tempDir);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(previewPath));
    }

    [Fact]
    public void AssetAnalyzer_DetectsBloat_JapaneseAndEnglishDuplication_StructureWarnings_AndDormantSkills()
    {
        var report = BuildSampleReport(sessionCount: 2) with
        {
            CrossSession = new CrossSessionSummary
            {
                HealthySessions = 50,
                FlaggedSessions = 10,
                FlaggedSessionRatioPct = 16.67,
                ObservedAssetSignals =
                [
                    new ObservedAssetSignal { Identifier = "build-fix", SignalKind = "skill_tool", InvocationCount = 5, SessionCount = 4, ErrorCount = 1 },
                    new ObservedAssetSignal { Identifier = "/review", SignalKind = "slash_command", InvocationCount = 3, SessionCount = 3, ErrorCount = 0 }
                ]
            }
        };

        var sharedJapaneseRule = "- 変更後は必ず dotnet test を実行し、全テスト成功を確認すること。";
        var sharedEnglishRule = "- Always register new services in ServiceCollectionExtensions.cs before running tests.";
        var bloatedMain = "# Main Copilot Instructions\n" +
                          sharedJapaneseRule + "\n" +
                          sharedEnglishRule + "\n" +
                          string.Join("\n", Enumerable.Range(1, 130).Select(i => $"- Detailed repository rule number {i} covering legacy constraints."));
        var agentsMd = "# Agent Guidelines\n" +
                       sharedJapaneseRule + "\n" +
                       sharedEnglishRule + "\n" +
                       "- Keep PRs small.\n";
        var broadInstructions = """
            ---
            applyTo: "**"
            ---
            # Global Rules
            - Follow naming conventions.
            """;
        var scopedInstructions = """
            ---
            applyTo: "**/*.cs"
            ---
            # C# Rules
            - Enable nullable reference types.
            """;
        var activeSkill = """
            ---
            name: build-fix
            description: |
              C# コンパイルエラーと DI 登録漏れを修正するための標準手順スキル。
            ---
            # Build Fix Skill
            1. Run dotnet build first.
            """;
        var dormantSkillNoDesc = """
            ---
            name: old-deploy
            ---
            # Old Deploy Skill
            1. Deploy to staging server.
            """;
        var dormantSkillWithDesc = """
            ---
            name: legacy-sql
            description: レガシー SQL ストアドプロシージャ移行時の検証手順を実行するスキル
            ---
            # Legacy SQL Skill
            1. Check schema diff.
            """;
        var activePrompt = "# Code Review Prompt\nReview diff carefully.";
        var dormantPrompt = "# Release Notes Prompt\nGenerate release notes.";

        var assets = new List<CopilotAssetFile>
        {
            new(".github/copilot-instructions.md", "copilot-instructions", bloatedMain, bloatedMain.Length),
            new("AGENTS.md", "agents-instructions", agentsMd, agentsMd.Length),
            new(".github/instructions/global-oops.instructions.md", "instructions", broadInstructions, broadInstructions.Length),
            new(".github/instructions/csharp.instructions.md", "instructions", scopedInstructions, scopedInstructions.Length),
            new(".github/skills/build-fix/SKILL.md", "skill", activeSkill, activeSkill.Length),
            new(".github/skills/old-deploy/SKILL.md", "skill", dormantSkillNoDesc, dormantSkillNoDesc.Length),
            new(".github/skills/legacy-sql/SKILL.md", "skill", dormantSkillWithDesc, dormantSkillWithDesc.Length),
            new(".github/prompts/review.prompt.md", "prompt-file", activePrompt, activePrompt.Length),
            new(".github/prompts/release-notes.prompt.md", "prompt-file", dormantPrompt, dormantPrompt.Length)
        };

        var diag = CopilotAssetAnalyzer.Analyze(assets, report, new AssetAuditOptions
        {
            AlwaysLoadedFileWarningChars = 4000,
            AlwaysLoadedFileWarningLines = 120,
            AlwaysLoadedTotalWarningChars = 5000
        });

        // Bloat: bloatedMain + combined always-loaded total
        Assert.True(diag.IsAlwaysLoadedTotalBloated);
        Assert.Contains(diag.BloatFindings, b => b.RelativePath == ".github/copilot-instructions.md");
        Assert.Contains(diag.BloatFindings, b => b.RelativePath == "(常時注入指示書 合計)");

        // Overlap: duplicated Japanese & English rules between copilot-instructions.md and AGENTS.md
        //          + overlapping applyTo between global-oops.instructions.md (**) and csharp.instructions.md (**/*.cs)
        Assert.Contains(diag.OverlapFindings, o =>
            o.OverlapKind == "duplicated_rules" &&
            o.FileA == ".github/copilot-instructions.md" &&
            o.FileB == "AGENTS.md" &&
            o.DuplicateCount >= 2);
        Assert.Contains(diag.OverlapFindings, o =>
            o.OverlapKind == "overlapping_apply_to" &&
            o.FileA == ".github/instructions/global-oops.instructions.md" &&
            o.FileB == ".github/instructions/csharp.instructions.md");

        // Structure warnings
        Assert.Contains(diag.StructureWarnings, w => w.WarningCode == "DUPLICATE_GLOBAL_INSTRUCTIONS");
        Assert.Contains(diag.StructureWarnings, w => w.WarningCode == "BROAD_APPLY_TO" && w.RelativePath.Contains("global-oops"));
        Assert.Contains(diag.StructureWarnings, w => w.WarningCode == "MISSING_SKILL_DESCRIPTION" && w.RelativePath.Contains("old-deploy"));

        // Active vs Dormant (Dead Skill) visibility!
        Assert.Contains(diag.ActiveOnDemandAssets, a => a.RelativePath == ".github/skills/build-fix/SKILL.md" && a.ObservedInvocations == 5);
        Assert.Contains(diag.ActiveOnDemandAssets, a => a.RelativePath == ".github/prompts/review.prompt.md" && a.ObservedInvocations == 3);

        Assert.Equal(3, diag.DormantAssets.Count);
        var deadNoDesc = Assert.Single(diag.DormantAssets, a => a.RelativePath == ".github/skills/old-deploy/SKILL.md");
        Assert.Contains("description", deadNoDesc.DormancyHint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(diag.DormantAssets, a => a.RelativePath == ".github/skills/legacy-sql/SKILL.md");
        Assert.Contains(diag.DormantAssets, a => a.RelativePath == ".github/prompts/release-notes.prompt.md");

        // Always-loaded & conditional_auto files must NEVER be misclassified as dormant!
        Assert.DoesNotContain(diag.DormantAssets, a => a.RelativePath == ".github/copilot-instructions.md");
        Assert.DoesNotContain(diag.DormantAssets, a => a.RelativePath == ".github/instructions/csharp.instructions.md");
    }

    [Fact]
    public void AssetAnalyzer_MarksOnDemandAssetsUnverified_WhenLegacyReportLacksCrossSessionSignals()
    {
        var legacyReport = BuildSampleReport(1); // CrossSession == null
        var skill = new CopilotAssetFile(".github/skills/deploy/SKILL.md", "skill", "---\nname: deploy\ndescription: Deploy app safely to staging\n---\n# Deploy", 80);

        var diag = CopilotAssetAnalyzer.Analyze([skill], legacyReport);
        Assert.False(diag.HasFullSessionTelemetrySignals);
        Assert.Empty(diag.DormantAssets);
        Assert.Equal("unverified", Assert.Single(diag.Assets).UsageStatus);
    }

    [Fact]
    public async Task ImprovementAdvisorService_TwoStageMode_CallsLlmTwice_PassesStage1ToStage2_SumsTokens_AndRespectsBudget()
    {
        var repoDir = Path.Combine(_tempDir, "two-stage-repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "build-fix"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "dead-skill"));

        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "copilot-instructions.md"),
            "# Main Rules\n- Always run dotnet test before committing changes.\n" + new string('X', 2500));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "skills", "build-fix", "SKILL.md"),
            "---\nname: build-fix\ndescription: Fix dotnet compile errors systematically\n---\n# Build Fix\nRun dotnet build.");
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "skills", "dead-skill", "SKILL.md"),
            "---\nname: dead-skill\n---\n# Dead Skill\nUnused workflow.");

        var current = BuildSampleReport(sessionCount: 2) with
        {
            CrossSession = new CrossSessionSummary
            {
                HealthySessions = 50,
                FlaggedSessions = 10,
                FlaggedSessionRatioPct = 16.67,
                RecurringToolErrors =
                [
                    new RecurringToolErrorCluster
                    {
                        ToolName = "run_in_terminal",
                        Category = "Built-in",
                        ErrorSignature = "error CS0246: Missing namespace",
                        OccurrenceCount = 6,
                        AffectedSessionCount = 5,
                        AffectedSessionRatioPct = 8.33,
                        ConsecutiveRetrySessionCount = 3,
                        SampleSessionIds = ["sess-1", "sess-2"]
                    }
                ],
                ObservedAssetSignals =
                [
                    new ObservedAssetSignal { Identifier = "build-fix", SignalKind = "skill_tool", InvocationCount = 4, SessionCount = 3 }
                ]
            }
        };

        var baseline = BuildSampleReport(sessionCount: 1) with
        {
            FromUtc = "2026-11-19T00:00:00.000Z",
            ToUtc = "2026-11-26T00:00:00.000Z",
            Overall = current.Overall with { WeightedCacheHitRatePct = 35.0 },
            CrossSession = new CrossSessionSummary
            {
                HealthySessions = 48,
                FlaggedSessions = 12,
                FlaggedSessionRatioPct = 20.0,
                RecurringToolErrors =
                [
                    new RecurringToolErrorCluster
                    {
                        ToolName = "run_in_terminal",
                        Category = "Built-in",
                        ErrorSignature = "error CS0246: Missing namespace",
                        OccurrenceCount = 3,
                        AffectedSessionCount = 2,
                        AffectedSessionRatioPct = 3.33
                    }
                ]
            }
        };

        var secretInStage1 = "ghp" + "_StageOneLeakedToken1234567890abcdef";
        var client = new RecordingMultiCallChatClient([
            ("## 1. 既存資産の健全性診断\nSTAGE1_CONSOLIDATION_PLAN_MARKER " + secretInStage1, 1000L, 400L),
            ("## 5. 再発ツールエラー根絶\nSTAGE2_REMEDIATION_PLAN_MARKER", 1500L, 600L)
        ]);

        var options = new AdviceOptions
        {
            Mode = "TwoStage",
            MaxPromptChars = 12_000,
            RedactPromptSecrets = true
        };

        var service = new ImprovementAdvisorService(client, options);
        var result = await service.GenerateAdviceAsync(
            current,
            repoDir,
            "OpenAICompatible",
            "gpt-4.1-mini",
            baseline,
            "baseline-prev.json");

        Assert.Equal(2, client.Calls.Count);
        Assert.Equal(ImprovementAdvisorService.ModeTwoStage, result.ExecutionMode);
        Assert.NotNull(result.Stage2PromptInfo);
        Assert.NotNull(result.AssetDiagnostics);
        Assert.NotNull(result.BaselineComparison);

        // Strict MaxPromptChars respected on BOTH stages
        Assert.True(result.PromptInfo.TotalChars <= options.MaxPromptChars);
        Assert.True(result.Stage2PromptInfo!.TotalChars <= options.MaxPromptChars);

        // Stage 1 focuses on existing asset audit & dormant skills (dead-skill)
        Assert.Contains("Stage 1", client.Calls[0].SystemPrompt);
        Assert.Contains("dead-skill", client.Calls[0].UserPrompt);
        Assert.Contains("Main Rules", client.Calls[0].UserPrompt);

        // Stage 2 receives Stage 1 summary (redacted!), persistent baseline errors, and inefficient sessions
        Assert.Contains("Stage 2", client.Calls[1].SystemPrompt);
        Assert.Contains("STAGE1_CONSOLIDATION_PLAN_MARKER", client.Calls[1].UserPrompt);
        Assert.DoesNotContain(secretInStage1, client.Calls[1].UserPrompt);
        Assert.Contains("[REDACTED]", client.Calls[1].UserPrompt);
        Assert.Contains("WORSENED", client.Calls[1].UserPrompt);
        Assert.Contains("sess-1", client.Calls[1].UserPrompt);

        // Aggregated token accounting across Stage 1 + Stage 2
        Assert.Equal(2500L, result.LlmInputTokens);
        Assert.Equal(1000L, result.LlmOutputTokens);
        Assert.Equal(1000L, result.Stage1LlmInputTokens);
        Assert.Equal(400L, result.Stage1LlmOutputTokens);
        Assert.Equal(1500L, result.Stage2LlmInputTokens);
        Assert.Equal(600L, result.Stage2LlmOutputTokens);

        // Unified final Markdown report contains metadata + Stage 1 + Stage 2
        Assert.Contains("2段階分析", result.MarkdownReport);
        Assert.Contains("Stage1: in=1,000/out=400, Stage2: in=1,500/out=600", result.MarkdownReport);
        Assert.Contains("死蔵候補 1 件", result.MarkdownReport);
        Assert.Contains("未解消再発エラー 1 件", result.MarkdownReport);
        Assert.Contains("STAGE1_CONSOLIDATION_PLAN_MARKER", result.MarkdownReport);
        Assert.Contains("STAGE2_REMEDIATION_PLAN_MARKER", result.MarkdownReport);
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

    private sealed class FakePipelineResponse(int status) : System.ClientModel.Primitives.PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => string.Empty;
        protected override System.ClientModel.Primitives.PipelineResponseHeaders HeadersCore { get; } = new EmptyHeaders();
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.Empty;
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => BinaryData.Empty;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(BinaryData.Empty);
        public override void Dispose() { }

        private sealed class EmptyHeaders : System.ClientModel.Primitives.PipelineResponseHeaders
        {
            public override bool TryGetValue(string name, out string? value) { value = null; return false; }
            public override bool TryGetValues(string name, out IEnumerable<string>? values) { values = null; return false; }
            public override IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, string>>().GetEnumerator();
        }
    }

    private sealed class ScriptedChatClient(IReadOnlyList<Func<CancellationToken, Task<ChatResponse>>> steps) : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var idx = Math.Min(CallCount, steps.Count - 1);
            CallCount++;
            return steps[idx](cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FakeChatClient(string replyText) : IChatClient
    {
        public int CallCount { get; private set; }
        public string LastUserPrompt { get; private set; } = string.Empty;
        public ChatOptions? LastChatOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastChatOptions = options;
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

    private sealed class RecordingMultiCallChatClient(IReadOnlyList<(string Reply, long InputTokens, long OutputTokens)> scriptedReplies) : IChatClient
    {
        public List<(string SystemPrompt, string UserPrompt)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var msgList = messages.ToList();
            var sys = msgList.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
            var usr = msgList.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
            var idx = Math.Min(Calls.Count, scriptedReplies.Count - 1);
            Calls.Add((sys, usr));

            var (reply, inTok, outTok) = scriptedReplies[idx];
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, reply))
            {
                ModelId = "fake-two-stage",
                Usage = new UsageDetails
                {
                    InputTokenCount = inTok,
                    OutputTokenCount = outTok,
                    TotalTokenCount = inTok + outTok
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
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
