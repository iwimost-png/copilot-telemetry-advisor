using System.Net;
using System.Text;
using System.Text.Json;
using CopilotTelemetryAdvisor.Cli;
using CopilotTelemetryAdvisor.Cli.Web;
using CopilotTelemetryAdvisor.Core.Advice;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Reporting;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopilotTelemetryAdvisor.Tests;

public sealed class RuleAttributionTests : IDisposable
{
    private readonly string _tempDir;

    public RuleAttributionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cta-rule-attr-tests-" + Guid.NewGuid().ToString("N"));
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
    public void RuleAttributionAnalyzer_TracksExactLineNumbers_HandlesClausePolarity_Flags_Negation_AndSystemPromptExclusion()
    {
        // Line numbers (1-based) in this instructions file:
        // 1: ---
        // 2: applyTo: "**"
        // 3: ---
        // 4: # Coding Standards
        // 5: - テストは必ず `dotnet test --no-build` で実行すること
        // 6: - `git push --force` は絶対に実行しないこと
        // 7: - DOM 更新には `innerHTML` を使わず、`textContent` を使用すること
        // 8: - ビルド確認は以下のコマンドを必ず実行すること
        // 9: ```bash
        // 10: dotnet build --nologo
        // 11: ```
        // 12: - 変更前に影響範囲を簡潔に説明してから編集を開始すること
        // 13: - 未使用のレガシー検証コマンド `legacy-verify-tool --strict` を毎回実行すること
        var instructionsContent = string.Join('\n', [
            "---",
            "applyTo: \"**\"",
            "---",
            "# Coding Standards",
            "- テストは必ず `dotnet test --no-build` で実行すること",
            "- `git push --force` は絶対に実行しないこと",
            "- DOM 更新には `innerHTML` を使わず、`textContent` を使用すること",
            "- ビルド確認は以下のコマンドを必ず実行すること",
            "```bash",
            "dotnet build --nologo",
            "```",
            "- 変更前に影響範囲を簡潔に説明してから編集を開始すること",
            "- 未使用のレガシー検証コマンド `legacy-verify-tool --strict` を毎回実行すること"
        ]);

        var assets = new List<CopilotAssetFile>
        {
            new(".github/copilot-instructions.md", "copilot-instructions", instructionsContent, instructionsContent.Length)
        };

        // System message repeats the ENTIRE instructions file verbatim -> MUST NOT cause self-matching!
        var systemPromptJson = JsonSerializer.Serialize(new[]
        {
            new { role = "system", content = instructionsContent },
            new { role = "user", content = "DOM とビルド周りを修正してください" }
        });

        var healthyAssistantJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                role = "assistant",
                content = "影響範囲を確認しました。DOM 更新には innerHTML を使わず、textContent で安全に描画するよう修正しました。"
            }
        });

        var violatingAssistantJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                role = "assistant",
                content = "画面描画は `container.innerHTML = rendered;` で更新しました。"
            }
        });

        var sessions = new List<SessionAnalysisData>
        {
            // Session 1: Follows dotnet test --no-build, normal git push (NOT --force!), textContent + negated mention of innerHTML, dotnet build --nologo
            new(
                SessionId: "sess-good-1",
                SourceClient: "vscode-copilot-chat",
                StartedAtUtc: "2026-12-01T10:00:00.000Z",
                EndedAtUtc: "2026-12-01T10:05:00.000Z",
                ChatSpans:
                [
                    MakeChat(1, "trace-good-1", "sp-g1", "gpt-4.1-mini", "2026-12-01T10:00:00.000Z", 1200, 4000, 300, 3200, systemPromptJson, healthyAssistantJson)
                ],
                ToolCalls:
                [
                    MakeTool(1, "sess-good-1", "run_in_terminal", "2026-12-01T10:01:00.000Z", 2000, false, null, "{\"command\":\"dotnet test --no-build\"}", "Passed: 10", "trace-good-1"),
                    MakeTool(2, "sess-good-1", "run_in_terminal", "2026-12-01T10:02:00.000Z", 1500, false, null, "{\"command\":\"dotnet build --nologo\"}", "Build succeeded.", "trace-good-1"),
                    MakeTool(3, "sess-good-1", "run_in_terminal", "2026-12-01T10:03:00.000Z", 800, false, null, "{\"command\":\"git push origin main\"}", "Everything up-to-date", "trace-good-1")
                ]),

            // Session 2: Missing --no-build on dotnet test (violated!), uses innerHTML in output (violated!), does NOT run git push --force
            new(
                SessionId: "sess-bad-2",
                SourceClient: "vscode-copilot-chat",
                StartedAtUtc: "2026-12-02T11:00:00.000Z",
                EndedAtUtc: "2026-12-02T11:05:00.000Z",
                ChatSpans:
                [
                    MakeChat(2, "trace-bad-2", "sp-b1", "gpt-4.1", "2026-12-02T11:00:00.000Z", 1800, 6000, 400, 1000, systemPromptJson, violatingAssistantJson)
                ],
                ToolCalls:
                [
                    MakeTool(4, "sess-bad-2", "run_in_terminal", "2026-12-02T11:01:00.000Z", 3000, false, null, "{\"command\":\"dotnet test\"}", "Passed: 10", "trace-bad-2")
                ])
        };

        var report = RuleAttributionAnalyzer.Analyze(assets, sessions, "sample-repo");

        Assert.Equal("full_sessions", report.CoverageMode);
        Assert.Equal(2, report.AnalyzedSessions);
        Assert.Equal(1, report.ScannedAssetFiles);
        Assert.Equal(6, report.TotalRules);

        // Line 5: dotnet test --no-build -> followed in sess-good-1, missing required flag in sess-bad-2 => mixed!
        var line5 = Assert.Single(report.Rules, r => r.LineNumber == 5);
        Assert.Equal("mandatory", line5.Polarity);
        Assert.Equal("mixed", line5.Status);
        Assert.Equal(1, line5.FollowedHits);
        Assert.Equal(1, line5.ViolatedHits);
        Assert.Contains(line5.EvidenceSamples, e => e.SessionId == "sess-good-1" && e.TraceId == "trace-good-1" && e.Kind == "followed");
        Assert.Contains(line5.EvidenceSamples, e => e.SessionId == "sess-bad-2" && e.TraceId == "trace-bad-2" && e.Kind == "violated");

        // Line 6: git push --force -> normal `git push origin main` MUST NOT false-positive as violated!
        var line6 = Assert.Single(report.Rules, r => r.LineNumber == 6);
        Assert.Equal("prohibited", line6.Polarity);
        Assert.Equal("unobserved", line6.Status);
        Assert.Equal(0, line6.ViolatedHits);

        // Line 7: innerHTML prohibited vs textContent mandatory -> followed in sess-good-1 (negated innerHTML ignored!), violated in sess-bad-2 => mixed!
        var line7 = Assert.Single(report.Rules, r => r.LineNumber == 7);
        Assert.Equal("mixed", line7.Status);
        Assert.Equal(1, line7.FollowedHits);
        Assert.Equal(1, line7.ViolatedHits);
        Assert.DoesNotContain(line7.EvidenceSamples, e => e.SessionId == "sess-good-1" && e.Kind == "violated");
        Assert.Contains(line7.EvidenceSamples, e => e.SessionId == "sess-bad-2" && e.Kind == "violated");

        // Line 8: shell block on line 10 attached to line 8 -> dotnet build --nologo succeeded => followed!
        var line8 = Assert.Single(report.Rules, r => r.LineNumber == 8);
        Assert.Equal("followed", line8.Status);
        Assert.True(line8.FollowedHits >= 1);
        Assert.Equal(0, line8.ViolatedHits);

        // Line 12: abstract rule without concrete anchors => semantic_only!
        var line12 = Assert.Single(report.Rules, r => r.LineNumber == 12);
        Assert.True(line12.IsSemanticOnly);
        Assert.Equal("semantic_only", line12.Status);

        // Line 13: legacy-verify-tool --strict ONLY appears in system prompt -> MUST stay unobserved!
        var line13 = Assert.Single(report.Rules, r => r.LineNumber == 13);
        Assert.Equal("unobserved", line13.Status);
        Assert.Equal(0, line13.FollowedHits);
        Assert.Equal(0, line13.ViolatedHits);

        // Representative behavior digests populated for Phase 3 LLM semantic attribution
        Assert.Equal(2, report.SessionDigests.Count);
        Assert.Contains(report.SessionDigests, d => d.SessionId == "sess-good-1" && d.ToolSequence.Contains("run_in_terminal"));
    }

    [Fact]
    public void RuleAttributionAnalyzer_ProhibitedFlagCommand_TriggersViolationWhenFlagPresent()
    {
        var instructions = "- `git push --force` は絶対に禁止です";
        var assets = new List<CopilotAssetFile>
        {
            new(".github/copilot-instructions.md", "copilot-instructions", instructions, instructions.Length)
        };
        var sessions = new List<SessionAnalysisData>
        {
            new(
                SessionId: "sess-force",
                SourceClient: "copilot-cli",
                StartedAtUtc: "2026-12-01T10:00:00.000Z",
                EndedAtUtc: "2026-12-01T10:01:00.000Z",
                ChatSpans: [],
                ToolCalls:
                [
                    MakeTool(10, "sess-force", "bash", "2026-12-01T10:00:10.000Z", 500, false, null, "{\"cmd\":\"git push --force origin feature\"}", "forced update", "trace-force-1")
                ])
        };

        var report = RuleAttributionAnalyzer.Analyze(assets, sessions);
        var rule = Assert.Single(report.Rules);
        Assert.Equal("violated", rule.Status);
        Assert.Equal(1, rule.ViolatedHits);
        Assert.Equal("trace-force-1", rule.EvidenceSamples[0].TraceId);
    }

    [Fact]
    public void TeamHtmlReport_WithRuleAttribution_RendersSummaryAndExcludesSessionTraceIdsAndPayloads()
    {
        var instructions = "- テストは必ず `dotnet test --no-build` を実行すること\n- `git push --force` は禁止\n";
        var assets = new List<CopilotAssetFile>
        {
            new(".github/copilot-instructions.md", "copilot-instructions", instructions, instructions.Length)
        };
        const string secretPayload = "PRIVATE_TOOL_ARGUMENT_SECRET_MARKER_999";
        var sessions = new List<SessionAnalysisData>
        {
            new(
                SessionId: "sess-private-id-777",
                SourceClient: "vscode-copilot-chat",
                StartedAtUtc: "2026-12-01T10:00:00.000Z",
                EndedAtUtc: "2026-12-01T10:02:00.000Z",
                ChatSpans: [],
                ToolCalls:
                [
                    MakeTool(20, "sess-private-id-777", "run_in_terminal", "2026-12-01T10:00:30.000Z", 1000, false, null, $"dotnet test --no-build # {secretPayload}", "ok", "trace-private-id-888")
                ])
        };

        var ra = RuleAttributionAnalyzer.Analyze(assets, sessions, "my-repo");
        var teamSummary = RuleAttributionAnalyzer.ToTeamHtmlSummary(ra);

        var model = new TeamHtmlReportModel
        {
            GeneratedAtUtc = "2026-12-03T00:00:00.000Z",
            FromUtc = "2026-12-01T00:00:00.000Z",
            ToUtc = "2026-12-02T00:00:00.000Z",
            Overall = new OverallMetrics { TotalSessions = 1, TotalChatTurns = 1, TotalInputTokens = 1000 },
            Daily = [],
            Models = [],
            Clients = [],
            Tools = [],
            ToolCategories = [],
            AnomalyPatterns = [],
            AnalyzedSessions = 1,
            RuleAttribution = teamSummary
        };

        var html = TeamHtmlReportRenderer.Render(model);

        Assert.Contains("指示書・Skill の行別効き目サマリー", html);
        Assert.Contains(".github/copilot-instructions.md:L1", html);
        Assert.Contains("効いた", html);
        // Privacy guarantee: NO session ID, NO trace ID, NO raw payload excerpt!
        Assert.DoesNotContain("sess-private-id-777", html, StringComparison.Ordinal);
        Assert.DoesNotContain("trace-private-id-888", html, StringComparison.Ordinal);
        Assert.DoesNotContain(secretPayload, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HybridAdvice_SingleStageAndTwoStage_InjectsRuleMatrixDigestsAndDeterministicAppendix()
    {
        var repoDir = Path.Combine(_tempDir, "repo-hybrid");
        Directory.CreateDirectory(Path.Combine(repoDir, ".github"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "copilot-instructions.md"),
            "# Rules\n- テストは必ず `dotnet test --no-build` を実行すること\n- `git push --force` は禁止\n- 変更前に設計意図を簡潔に説明してから実装すること\n",
            new UTF8Encoding(false));

        var sessions = new List<SessionAnalysisData>
        {
            new(
                SessionId: "sess-healthy-alpha",
                SourceClient: "vscode-copilot-chat",
                StartedAtUtc: "2026-12-01T08:00:00.000Z",
                EndedAtUtc: "2026-12-01T08:02:00.000Z",
                ChatSpans:
                [
                    MakeChat(30, "tr-h1", "sp-h1", "gpt-4.1-mini", "2026-12-01T08:00:00.000Z", 500, 3000, 200, 2400,
                        "[{\"role\":\"user\",\"content\":\"リファクタリングしてください\"}]",
                        "[{\"role\":\"assistant\",\"content\":\"設計意図を先に説明します。テストも実行しました。\"}]")
                ],
                ToolCalls:
                [
                    MakeTool(31, "sess-healthy-alpha", "run_in_terminal", "2026-12-01T08:01:00.000Z", 1000, false, null, "dotnet test --no-build", "Passed", "tr-h1")
                ]),
            new(
                SessionId: "sess-bad-beta",
                SourceClient: "copilot-cli",
                StartedAtUtc: "2026-12-02T09:00:00.000Z",
                EndedAtUtc: "2026-12-02T09:03:00.000Z",
                ChatSpans:
                [
                    MakeChat(32, "tr-b1", "sp-b1", "claude-opus-4", "2026-12-02T09:00:00.000Z", 900, 12000, 400, 1000,
                        "[{\"role\":\"user\",\"content\":\"デプロイ修正\"}]",
                        "[{\"role\":\"assistant\",\"content\":\"強制プッシュしました\"}]")
                ],
                ToolCalls:
                [
                    MakeTool(33, "sess-bad-beta", "bash", "2026-12-02T09:01:00.000Z", 700, false, null, "git push --force origin main", "forced", "tr-b1")
                ])
        };

        var baseReport = new AnalysisReport
        {
            GeneratedAtUtc = "2026-12-03T00:00:00.000Z",
            FromUtc = "2026-12-01T00:00:00.000Z",
            ToUtc = "2026-12-03T00:00:00.000Z",
            Overall = new OverallMetrics { TotalSessions = 2, TotalChatTurns = 2, TotalToolCalls = 2, TotalInputTokens = 15000, WeightedCacheHitRatePct = 22.67 },
            Selection = new SelectionSummary { AnalyzedSessions = 2, FlaggedSessions = 1, SelectedSessions = 1, ConfiguredTopPercent = 50 },
            Models = [new ModelMetrics { Model = "gpt-4.1-mini", Tier = "light", ChatTurns = 1, SessionCount = 1, InputTokens = 3000 }],
            TopFailedTools = [],
            InefficientSessions =
            [
                new InefficientSessionReport
                {
                    SessionId = "sess-bad-beta",
                    SourceClient = "copilot-cli",
                    StartedAtUtc = "2026-12-02T09:00:00.000Z",
                    EndedAtUtc = "2026-12-02T09:03:00.000Z",
                    PrimaryModel = "claude-opus-4",
                    PrimaryModelTier = "high",
                    ChatTurns = 1,
                    ToolCallCount = 1,
                    TotalInputTokens = 12000,
                    InefficiencyScore = 40,
                    TriggeredRules = [new TriggeredRule { RuleId = "R3_CACHE_COLLAPSE", Category = "キャッシュ崩れ", Score = 40, Reason = "low cache" }],
                    FailedTools = [],
                    TurnExcerpts = []
                }
            ]
        };

        // 1. SingleStage
        var singleClient = new CapturingChatClient(["## 1. エグゼクティブサマリー\n## 2. copilot-instructions.md / SKILL.md 改善提案\nハイブリッド表本文"]);
        var singleService = new ImprovementAdvisorService(singleClient, new AdviceOptions { Mode = "SingleStage", MaxPromptChars = 20_000 });
        var singleRes = await singleService.GenerateAdviceAsync(
            baseReport,
            repoDir,
            "OpenAICompatible",
            "gpt-4.1-mini",
            baselineReport: null,
            baselineSource: null,
            precomputedRuleAttribution: null,
            fullSessions: sessions);

        Assert.NotNull(singleRes.RuleAttribution);
        Assert.Equal("full_sessions", singleRes.RuleAttribution!.CoverageMode);
        Assert.Equal(1, singleRes.RuleAttribution.FollowedRules);
        Assert.Equal(1, singleRes.RuleAttribution.ViolatedRules);
        Assert.Equal(1, singleRes.RuleAttribution.SemanticOnlyRules);

        Assert.Contains("ハイブリッド行別効き目分析表", singleClient.Calls[0].SystemPrompt);
        Assert.Contains(".github/copilot-instructions.md:L2", singleClient.Calls[0].UserPrompt);
        Assert.Contains(".github/copilot-instructions.md:L3", singleClient.Calls[0].UserPrompt);
        Assert.Contains("semantic_only", singleClient.Calls[0].UserPrompt);
        Assert.Contains("sess-healthy-alpha", singleClient.Calls[0].UserPrompt); // Balanced healthy session digest included!
        Assert.Contains("指示書 行別効き目（決定論集計）", singleRes.MarkdownReport);
        Assert.Contains("## 参考: 指示書・Skill 行別効き目（決定論的テレメトリ照合サマリー）", singleRes.MarkdownReport);
        Assert.Contains(".github/copilot-instructions.md:L3", singleRes.MarkdownReport);

        // 2. TwoStage
        var twoClient = new CapturingChatClient(["## 1. Stage1 棚卸し＆行別効き目表", "## 5. Stage2 違反ルール根絶策"]);
        var twoService = new ImprovementAdvisorService(twoClient, new AdviceOptions { Mode = "TwoStage", MaxPromptChars = 20_000 });
        var twoRes = await twoService.GenerateAdviceAsync(
            baseReport,
            repoDir,
            "OpenAICompatible",
            "gpt-4.1-mini",
            baselineReport: null,
            baselineSource: null,
            precomputedRuleAttribution: null,
            fullSessions: sessions);

        Assert.Equal(2, twoClient.Calls.Count);
        Assert.Contains("ハイブリッド行別効き目分析表", twoClient.Calls[0].SystemPrompt);
        Assert.Contains("行別効き目マトリクス", twoClient.Calls[0].UserPrompt);
        Assert.Contains("violated", twoClient.Calls[1].SystemPrompt);
        Assert.Contains(".github/copilot-instructions.md:L3", twoClient.Calls[1].UserPrompt);
        Assert.Contains("## 参考: 指示書・Skill 行別効き目（決定論的テレメトリ照合サマリー）", twoRes.MarkdownReport);
    }

    [Fact]
    public async Task WebUiApi_RuleAttribution_SupportsLiveRepoFiltersTraceLinks_CachedFallback_AndUnavailable()
    {
        var dbPath = Path.Combine(_tempDir, "web-rules.db");
        var reportsDir = Path.Combine(_tempDir, "reports");
        var repoDir = Path.Combine(_tempDir, "target-repo");
        Directory.CreateDirectory(reportsDir);
        Directory.CreateDirectory(Path.Combine(repoDir, ".github", "skills", "deploy-check"));

        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "copilot-instructions.md"),
            "# Team Rules\n- テストは必ず `dotnet test --no-build` を実行すること\n- `git push --force` は絶対に禁止\n- 修正方針は先に要点をまとめて説明すること\n",
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "skills", "deploy-check", "SKILL.md"),
            "---\nname: deploy-check\ndescription: Pre-deploy verification\n---\n# Deploy Check\n- デプロイ前に `deploy-verify.ps1` を実行すること\n",
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path.Combine(reportsDir, "advice-20261203.md"),
            "# AI 改善提案\n\nハイブリッド行別効き目分析表\n",
            new UTF8Encoding(false));

        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var t1 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        await repo.InsertSpansBatchAsync([
            MakeParsedChat("trace-rule-ok", "sp-ok-chat", "sess-rule-ok", "vscode-copilot-chat", "gpt-4.1-mini", t1, 2000, 200, 1500),
            MakeParsedTool("trace-rule-ok", "sp-ok-tool", "sp-ok-chat", "sess-rule-ok", "vscode-copilot-chat", "run_in_terminal", t1.AddSeconds(3), false, "{\"command\":\"dotnet test --no-build\"}", "Passed: 20"),
            MakeParsedTool("trace-rule-ng", "sp-ng-tool", null, "sess-rule-ng", "copilot-cli", "bash", t2, false, "{\"command\":\"git push --force origin main\"}", "forced")
        ]);

        // Mode 1: Live repo
        await using (var app = TelemetryWebHost.BuildApplication(new WebServerOptions
        {
            DbPath = dbPath,
            ReportsDir = reportsDir,
            RepoDir = repoDir,
            Host = "127.0.0.1",
            Port = 0
        }))
        {
            await app.StartAsync();
            try
            {
                var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
                using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

                // Verify Web UI index & zero innerHTML in app.js
                var html = await http.GetStringAsync("/");
                Assert.Contains("id=\"view-rules\"", html);
                Assert.Contains("data-view=\"rules\"", html);
                var js = await http.GetStringAsync("/assets/app.js");
                Assert.DoesNotContain("innerHTML", js, StringComparison.Ordinal);

                // /api/meta advertises live rule attribution repo
                var meta = JsonDocument.Parse(await http.GetStringAsync("/api/meta"));
                Assert.True(meta.RootElement.GetProperty("hasRuleAttributionRepo").GetBoolean());
                Assert.Equal("target-repo", meta.RootElement.GetProperty("ruleAttributionRepoLabel").GetString());

                // Full live attribution
                var full = JsonDocument.Parse(await http.GetStringAsync("/api/rule-attribution"));
                Assert.Equal("live-repo", full.RootElement.GetProperty("source").GetString());
                Assert.Equal("advice-20261203.md", full.RootElement.GetProperty("latestAdviceFileName").GetString());
                Assert.Equal(4, full.RootElement.GetProperty("totalRules").GetInt32());
                Assert.Equal(1, full.RootElement.GetProperty("followedRules").GetInt32());
                Assert.Equal(1, full.RootElement.GetProperty("violatedRules").GetInt32());
                Assert.Equal(1, full.RootElement.GetProperty("unobservedRules").GetInt32());
                Assert.Equal(1, full.RootElement.GetProperty("semanticOnlyRules").GetInt32());

                // Filter: status=issues -> only violated/mixed + traceId points to live /api/traces/{traceId}
                var issues = JsonDocument.Parse(await http.GetStringAsync("/api/rule-attribution?status=issues"));
                var issueRules = issues.RootElement.GetProperty("rules").EnumerateArray().ToList();
                Assert.Single(issueRules);
                Assert.Equal("violated", issueRules[0].GetProperty("status").GetString());
                var evTraceId = issueRules[0].GetProperty("evidenceSamples")[0].GetProperty("traceId").GetString();
                Assert.Equal("trace-rule-ng", evTraceId);

                var traceRes = await http.GetAsync($"/api/traces/{evTraceId}");
                Assert.Equal(HttpStatusCode.OK, traceRes.StatusCode);

                // Filter: file & q
                var skillOnly = JsonDocument.Parse(await http.GetStringAsync("/api/rule-attribution?file=" + Uri.EscapeDataString(".github/skills/deploy-check/SKILL.md")));
                Assert.Single(skillOnly.RootElement.GetProperty("rules").EnumerateArray());

                var qFiltered = JsonDocument.Parse(await http.GetStringAsync("/api/rule-attribution?q=" + Uri.EscapeDataString("dotnet test")));
                var qRules = qFiltered.RootElement.GetProperty("rules").EnumerateArray().ToList();
                Assert.Single(qRules);
                Assert.Equal("followed", qRules[0].GetProperty("status").GetString());
            }
            finally
            {
                await app.StopAsync();
            }
        }

        // Mode 2: Unavailable when no --repo and no cached analysis-*.json
        await using (var appUnavailable = TelemetryWebHost.BuildApplication(new WebServerOptions
        {
            DbPath = dbPath,
            ReportsDir = reportsDir,
            RepoDir = null,
            Host = "127.0.0.1",
            Port = 0
        }))
        {
            await appUnavailable.StartAsync();
            try
            {
                var baseUrl = appUnavailable.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
                using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
                var resp = JsonDocument.Parse(await http.GetStringAsync("/api/rule-attribution"));
                Assert.Equal("unavailable", resp.RootElement.GetProperty("source").GetString());
            }
            finally
            {
                await appUnavailable.StopAsync();
            }
        }

        // Mode 3: Cached analysis-*.json fallback when --repo is omitted
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var analyzeCode = await CliRunner.RunAsync(
            ["analyze", "--db", dbPath, "--out-dir", reportsDir, "--from", "2026-12-01", "--to", "2026-12-03", "--repo", repoDir],
            stdout,
            stderr,
            _tempDir);
        Assert.Equal(0, analyzeCode);

        await using (var appCached = TelemetryWebHost.BuildApplication(new WebServerOptions
        {
            DbPath = dbPath,
            ReportsDir = reportsDir,
            RepoDir = null,
            Host = "127.0.0.1",
            Port = 0
        }))
        {
            await appCached.StartAsync();
            try
            {
                var baseUrl = appCached.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
                using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
                var resp = JsonDocument.Parse(await http.GetStringAsync("/api/rule-attribution?status=followed"));
                Assert.Equal("cached-analysis-json", resp.RootElement.GetProperty("source").GetString());
                Assert.Single(resp.RootElement.GetProperty("rules").EnumerateArray());
            }
            finally
            {
                await appCached.StopAsync();
            }
        }
    }

    [Fact]
    public async Task CliEndToEnd_AnalyzeAdviseAndReportWithRepo_ProducesHybridRuleAttributionArtifacts()
    {
        var dbPath = Path.Combine(_tempDir, "cli-e2e.db");
        var outDir = Path.Combine(_tempDir, "out");
        var repoDir = Path.Combine(_tempDir, "repo-e2e");
        Directory.CreateDirectory(Path.Combine(repoDir, ".github"));

        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".github", "copilot-instructions.md"),
            "# Rules\n- テストは `dotnet test --no-build` で必ず実行すること\n- 抽象指針: 修正理由を簡潔にまとめること\n",
            new UTF8Encoding(false));

        var repo = new TelemetryRepository(dbPath);
        await repo.InitializeAsync();
        var t = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        await repo.InsertSpansBatchAsync([
            MakeParsedChat("trace-cli-secret-999", "sp-cli-1", "sess-cli-secret-888", "vscode-copilot-chat", "gpt-4.1-mini", t, 1500, 150, 1200),
            MakeParsedTool("trace-cli-secret-999", "sp-cli-2", "sp-cli-1", "sess-cli-secret-888", "vscode-copilot-chat", "run_in_terminal", t.AddSeconds(2), false, "dotnet test --no-build # PRIVATE_ARG_XYZ", "Passed")
        ]);

        // 1. analyze --repo --html-out
        var htmlFromAnalyze = Path.Combine(outDir, "from-analyze.html");
        var sw1 = new StringWriter();
        var err1 = new StringWriter();
        int code1 = await CliRunner.RunAsync(
            ["analyze", "--db", dbPath, "--out-dir", outDir, "--from", "2026-12-01", "--to", "2026-12-02", "--repo", repoDir, "--html-out", htmlFromAnalyze, "--no-advice"],
            sw1,
            err1,
            _tempDir);
        Assert.Equal(0, code1);
        Assert.Contains("Rule Attribution", sw1.ToString());

        var jsonPath = Directory.GetFiles(outDir, "analysis-*.json").Single();
        var summaryPath = Directory.GetFiles(outDir, "summary-*.md").Single();
        var jsonText = await File.ReadAllTextAsync(jsonPath, Encoding.UTF8);
        var summaryText = await File.ReadAllTextAsync(summaryPath, Encoding.UTF8);
        Assert.Contains("\"ruleAttribution\"", jsonText);
        Assert.Contains("指示書・Skill の行別効き目サマリー", summaryText);

        // 2. advise --repo --db --dry-run-prompt
        var previewPath = Path.Combine(outDir, "preview.md");
        var sw2 = new StringWriter();
        var err2 = new StringWriter();
        int code2 = await CliRunner.RunAsync(
            ["advise", "--input", jsonPath, "--repo", repoDir, "--db", dbPath, "--out", previewPath, "--dry-run-prompt"],
            sw2,
            err2,
            _tempDir);
        Assert.Equal(0, code2);
        Assert.Contains("Rule Attribution", sw2.ToString());
        var previewText = await File.ReadAllTextAsync(previewPath, Encoding.UTF8);
        Assert.Contains("ハイブリッド行別効き目分析表", previewText);
        Assert.Contains(".github/copilot-instructions.md:L2", previewText);
        Assert.Contains("semantic_only", previewText);

        // 3. report --repo
        var htmlFromReport = Path.Combine(outDir, "from-report.html");
        var sw3 = new StringWriter();
        var err3 = new StringWriter();
        int code3 = await CliRunner.RunAsync(
            ["report", "--db", dbPath, "--from", "2026-12-01", "--to", "2026-12-02", "--repo", repoDir, "--out", htmlFromReport, "--no-advice"],
            sw3,
            err3,
            _tempDir);
        Assert.Equal(0, code3);
        Assert.Contains("Rule Attribution", sw3.ToString());

        foreach (var htmlPath in new[] { htmlFromAnalyze, htmlFromReport })
        {
            var html = await File.ReadAllTextAsync(htmlPath, Encoding.UTF8);
            Assert.Contains("指示書・Skill の行別効き目サマリー", html);
            Assert.Contains(".github/copilot-instructions.md:L2", html);
            Assert.DoesNotContain("sess-cli-secret-888", html, StringComparison.Ordinal);
            Assert.DoesNotContain("trace-cli-secret-999", html, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE_ARG_XYZ", html, StringComparison.Ordinal);
        }
    }

    private static ChatSpanRecord MakeChat(
        long rowId,
        string traceId,
        string spanId,
        string model,
        string startUtc,
        long durationMs,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens,
        string? inputMessages,
        string? outputMessages) =>
        new(
            RowId: rowId,
            TraceId: traceId,
            SpanId: spanId,
            EffectiveModel: model,
            StartTimeUnixNano: ToUnixNano(DateTimeOffset.Parse(startUtc)),
            StartTimeUtc: startUtc,
            DurationMs: durationMs,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            CacheReadInputTokens: cacheReadTokens,
            CacheCreationInputTokens: 0,
            InputMessages: inputMessages,
            OutputMessages: outputMessages);

    private static ToolCallRecord MakeTool(
        long rowId,
        string sessionId,
        string toolName,
        string startUtc,
        long durationMs,
        bool isError,
        string? errorType,
        string? args,
        string? result,
        string? traceId) =>
        new(
            RowId: rowId,
            SessionId: sessionId,
            ToolName: toolName,
            ToolCallId: $"tc-{rowId}",
            IsError: isError,
            ErrorType: errorType,
            DurationMs: durationMs,
            ArgumentsExcerpt: args,
            ResultExcerpt: result,
            StartTimeUnixNano: ToUnixNano(DateTimeOffset.Parse(startUtc)),
            StartTimeUtc: startUtc,
            AttributesJson: null,
            TraceId: traceId);

    private static ParsedSpan MakeParsedChat(
        string traceId,
        string spanId,
        string sessionId,
        string client,
        string model,
        DateTimeOffset start,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens) =>
        new()
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = null,
            SessionId = sessionId,
            SourceClient = client,
            SpanName = $"chat {model}",
            OperationName = "chat",
            RequestModel = model,
            ResponseModel = model,
            StartTimeUnixNano = ToUnixNano(start),
            EndTimeUnixNano = ToUnixNano(start.AddSeconds(2)),
            StartTimeUtc = TelemetryRepository.FormatUtc(start),
            EndTimeUtc = TelemetryRepository.FormatUtc(start.AddSeconds(2)),
            DurationMs = 2000,
            StatusCode = "OK",
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CacheReadInputTokens = cacheReadTokens
        };

    private static ParsedSpan MakeParsedTool(
        string traceId,
        string spanId,
        string? parentSpanId,
        string sessionId,
        string client,
        string toolName,
        DateTimeOffset start,
        bool isError,
        string? args,
        string? result) =>
        new()
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = parentSpanId,
            SessionId = sessionId,
            SourceClient = client,
            SpanName = $"execute_tool {toolName}",
            OperationName = "execute_tool",
            StartTimeUnixNano = ToUnixNano(start),
            EndTimeUnixNano = ToUnixNano(start.AddSeconds(1)),
            StartTimeUtc = TelemetryRepository.FormatUtc(start),
            EndTimeUtc = TelemetryRepository.FormatUtc(start.AddSeconds(1)),
            DurationMs = 1000,
            StatusCode = isError ? "ERROR" : "OK",
            ToolCall = new ParsedToolCall
            {
                ToolName = toolName,
                IsError = isError,
                ArgumentsExcerpt = args,
                ResultExcerpt = result
            }
        };

    private static long ToUnixNano(DateTimeOffset dto) =>
        (dto.ToUniversalTime() - DateTimeOffset.UnixEpoch).Ticks * 100L;

    private sealed class CapturingChatClient(IReadOnlyList<string> responses) : IChatClient
    {
        private int _index;
        public List<(string SystemPrompt, string UserPrompt)> Calls { get; } = [];

        public ChatClientMetadata Metadata => new("CapturingMock");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            var sys = list.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
            var usr = list.FirstOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
            Calls.Add((sys, usr));

            var reply = _index < responses.Count ? responses[_index++] : "# Mock Advice";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply))
            {
                Usage = new UsageDetails { InputTokenCount = 500, OutputTokenCount = 250 }
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
