using System.ClientModel;
using System.Globalization;
using System.Net.Http;
using System.Text;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Security;
using CopilotTelemetryAdvisor.Core.Storage;
using Microsoft.Extensions.AI;

namespace CopilotTelemetryAdvisor.Core.Advice;

public sealed record AdviceGenerationResult(
    string MarkdownReport,
    BuiltAdvicePrompt PromptInfo,
    IReadOnlyList<CopilotAssetFile> ScannedAssets,
    string ProviderName,
    string ModelName,
    long? LlmInputTokens,
    long? LlmOutputTokens,
    string ExecutionMode = "SingleStage",
    BuiltAdvicePrompt? Stage2PromptInfo = null,
    AssetDiagnosticsReport? AssetDiagnostics = null,
    BaselineComparison? BaselineComparison = null,
    long? Stage1LlmInputTokens = null,
    long? Stage1LlmOutputTokens = null,
    long? Stage2LlmInputTokens = null,
    long? Stage2LlmOutputTokens = null,
    RuleAttributionReport? RuleAttribution = null);

public sealed record PreparedAdviceExecution(
    string ExecutionMode,
    BuiltAdvicePrompt PrimaryPrompt,
    BuiltAdvicePrompt? Stage2PreviewPrompt,
    IReadOnlyList<CopilotAssetFile> Assets,
    AssetDiagnosticsReport AssetDiagnostics,
    BaselineComparison? BaselineComparison,
    RuleAttributionReport? RuleAttribution = null);

public sealed class ImprovementAdvisorService
{
    public const string ModeSingleStage = "SingleStage";
    public const string ModeTwoStage = "TwoStage";

    private readonly IChatClient? _chatClient;
    private readonly AdviceOptions _options;
    private readonly Action<string>? _onWarning;
    private readonly CopilotAssetScanner _scanner;
    private readonly AdvicePromptBuilder _promptBuilder;

    public ImprovementAdvisorService(
        IChatClient? chatClient,
        AdviceOptions? options = null,
        Action<string>? onWarning = null)
    {
        _chatClient = chatClient;
        _options = options ?? new AdviceOptions();
        _onWarning = onWarning;
        _scanner = new CopilotAssetScanner(_options);
        _promptBuilder = new AdvicePromptBuilder(_options);
    }

    public static string NormalizeMode(string? rawMode)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
            return ModeSingleStage;

        var trimmed = rawMode.Trim();
        if (trimmed.Equals("SingleStage", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("single", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("1", StringComparison.OrdinalIgnoreCase))
        {
            return ModeSingleStage;
        }

        if (trimmed.Equals("TwoStage", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("two-stage", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("two", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("2", StringComparison.OrdinalIgnoreCase))
        {
            return ModeTwoStage;
        }

        throw new ArgumentException(
            $"Unsupported Advice.Mode '{rawMode}'. Supported values: SingleStage, TwoStage.");
    }

    public async Task<(BuiltAdvicePrompt Prompt, IReadOnlyList<CopilotAssetFile> Assets)> PreparePromptAsync(
        AnalysisReport report,
        string repositoryDir,
        CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareExecutionAsync(
            report,
            repositoryDir,
            baselineReport: null,
            baselineSource: null,
            precomputedRuleAttribution: null,
            fullSessions: null,
            cancellationToken);
        return (prepared.PrimaryPrompt, prepared.Assets);
    }

    public async Task<PreparedAdviceExecution> PrepareExecutionAsync(
        AnalysisReport report,
        string repositoryDir,
        AnalysisReport? baselineReport = null,
        string? baselineSource = null,
        RuleAttributionReport? precomputedRuleAttribution = null,
        IReadOnlyList<SessionAnalysisData>? fullSessions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);

        var mode = NormalizeMode(_options.Mode);
        var assets = await _scanner.ScanAsync(repositoryDir, cancellationToken);
        var diagnostics = CopilotAssetAnalyzer.Analyze(assets, report, _options.AssetAudit);
        var baselineComparison = ResolveBaselineComparison(report, baselineReport, baselineSource);
        var ruleAttribution = ResolveRuleAttribution(report, assets, repositoryDir, precomputedRuleAttribution, fullSessions);

        if (mode == ModeTwoStage)
        {
            var stage1Prompt = _promptBuilder.BuildStage1AssetAudit(report, assets, diagnostics, baselineComparison, ruleAttribution);
            const string stage1Placeholder =
                "_（ドライランプレビュー: 本実行時はここに Stage 1「既存資産の整理・棚卸し」の LLM 出力が差し込まれます）_";
            var stage2Preview = _promptBuilder.BuildStage2IssueRemediation(
                report,
                assets,
                stage1Placeholder,
                diagnostics,
                baselineComparison,
                ruleAttribution);

            return new PreparedAdviceExecution(
                ExecutionMode: ModeTwoStage,
                PrimaryPrompt: stage1Prompt,
                Stage2PreviewPrompt: stage2Preview,
                Assets: assets,
                AssetDiagnostics: diagnostics,
                BaselineComparison: baselineComparison,
                RuleAttribution: ruleAttribution);
        }

        var singlePrompt = _promptBuilder.BuildSingleStage(report, assets, diagnostics, baselineComparison, ruleAttribution);
        return new PreparedAdviceExecution(
            ExecutionMode: ModeSingleStage,
            PrimaryPrompt: singlePrompt,
            Stage2PreviewPrompt: null,
            Assets: assets,
            AssetDiagnostics: diagnostics,
            BaselineComparison: baselineComparison,
            RuleAttribution: ruleAttribution);
    }

    public Task<AdviceGenerationResult> GenerateAdviceAsync(
        AnalysisReport report,
        string repositoryDir,
        string providerName,
        string modelName,
        CancellationToken cancellationToken = default) =>
        GenerateAdviceAsync(
            report,
            repositoryDir,
            providerName,
            modelName,
            baselineReport: null,
            baselineSource: null,
            precomputedRuleAttribution: null,
            fullSessions: null,
            cancellationToken);

    public async Task<AdviceGenerationResult> GenerateAdviceAsync(
        AnalysisReport report,
        string repositoryDir,
        string providerName,
        string modelName,
        AnalysisReport? baselineReport,
        string? baselineSource = null,
        RuleAttributionReport? precomputedRuleAttribution = null,
        IReadOnlyList<SessionAnalysisData>? fullSessions = null,
        CancellationToken cancellationToken = default)
    {
        if (_chatClient is null)
            throw new InvalidOperationException("IChatClient must be provided when generating advice.");

        var mode = NormalizeMode(_options.Mode);
        var assets = await _scanner.ScanAsync(repositoryDir, cancellationToken);
        var diagnostics = CopilotAssetAnalyzer.Analyze(assets, report, _options.AssetAudit);
        var baselineComparison = ResolveBaselineComparison(report, baselineReport, baselineSource);
        var ruleAttribution = ResolveRuleAttribution(report, assets, repositoryDir, precomputedRuleAttribution, fullSessions);

        var chatOptions = BuildChatOptions();

        if (mode == ModeTwoStage)
        {
            // Stage 1: Asset Audit & Consolidation
            var stage1Prompt = _promptBuilder.BuildStage1AssetAudit(report, assets, diagnostics, baselineComparison, ruleAttribution);
            var stage1Resp = await GetResponseWithRetryAsync(
                [
                    new(ChatRole.System, stage1Prompt.SystemPrompt),
                    new(ChatRole.User, stage1Prompt.UserPrompt)
                ],
                chatOptions,
                cancellationToken);

            var stage1Body = (stage1Resp.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(stage1Body))
            {
                stage1Body = "_Stage 1（資産整理）の LLM 応答本文が空でした。設定およびエンドポイント状態を確認してください。_";
            }

            // Stage 2: Telemetry Issue Remediation (anchored on Stage 1 output)
            var stage2Prompt = _promptBuilder.BuildStage2IssueRemediation(
                report,
                assets,
                stage1Body,
                diagnostics,
                baselineComparison,
                ruleAttribution);
            var stage2Resp = await GetResponseWithRetryAsync(
                [
                    new(ChatRole.System, stage2Prompt.SystemPrompt),
                    new(ChatRole.User, stage2Prompt.UserPrompt)
                ],
                chatOptions,
                cancellationToken);

            var stage2Body = (stage2Resp.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(stage2Body))
            {
                stage2Body = "_Stage 2（課題対策）の LLM 応答本文が空でした。設定およびエンドポイント状態を確認してください。_";
            }

            long? s1In = stage1Resp.Usage?.InputTokenCount;
            long? s1Out = stage1Resp.Usage?.OutputTokenCount;
            long? s2In = stage2Resp.Usage?.InputTokenCount;
            long? s2Out = stage2Resp.Usage?.OutputTokenCount;
            long? totalIn = SumNullable(s1In, s2In);
            long? totalOut = SumNullable(s1Out, s2Out);

            var combinedBody = stage1Body + "\n\n---\n\n" + stage2Body;
            var fullMarkdown = ComposeFinalMarkdownReport(
                report,
                assets,
                diagnostics,
                baselineComparison,
                ruleAttribution,
                ModeTwoStage,
                stage1Prompt,
                stage2Prompt,
                providerName,
                modelName,
                totalIn,
                totalOut,
                s1In,
                s1Out,
                s2In,
                s2Out,
                combinedBody);

            return new AdviceGenerationResult(
                MarkdownReport: fullMarkdown,
                PromptInfo: stage1Prompt,
                ScannedAssets: assets,
                ProviderName: providerName,
                ModelName: modelName,
                LlmInputTokens: totalIn,
                LlmOutputTokens: totalOut,
                ExecutionMode: ModeTwoStage,
                Stage2PromptInfo: stage2Prompt,
                AssetDiagnostics: diagnostics,
                BaselineComparison: baselineComparison,
                Stage1LlmInputTokens: s1In,
                Stage1LlmOutputTokens: s1Out,
                Stage2LlmInputTokens: s2In,
                Stage2LlmOutputTokens: s2Out,
                RuleAttribution: ruleAttribution);
        }

        // SingleStage (1 LLM call)
        var prompt = _promptBuilder.BuildSingleStage(report, assets, diagnostics, baselineComparison, ruleAttribution);
        var response = await GetResponseWithRetryAsync(
            [
                new(ChatRole.System, prompt.SystemPrompt),
                new(ChatRole.User, prompt.UserPrompt)
            ],
            chatOptions,
            cancellationToken);

        var llmBody = (response.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(llmBody))
        {
            llmBody = "_LLM からの応答本文が空でした。設定およびエンドポイント状態を確認してください。_";
        }

        var llmIn = response.Usage?.InputTokenCount;
        var llmOut = response.Usage?.OutputTokenCount;
        var reportMarkdown = ComposeFinalMarkdownReport(
            report,
            assets,
            diagnostics,
            baselineComparison,
            ruleAttribution,
            ModeSingleStage,
            prompt,
            stage2Prompt: null,
            providerName,
            modelName,
            llmIn,
            llmOut,
            stage1In: null,
            stage1Out: null,
            stage2In: null,
            stage2Out: null,
            llmBody);

        return new AdviceGenerationResult(
            MarkdownReport: reportMarkdown,
            PromptInfo: prompt,
            ScannedAssets: assets,
            ProviderName: providerName,
            ModelName: modelName,
            LlmInputTokens: llmIn,
            LlmOutputTokens: llmOut,
            ExecutionMode: ModeSingleStage,
            Stage2PromptInfo: null,
            AssetDiagnostics: diagnostics,
            BaselineComparison: baselineComparison,
            RuleAttribution: ruleAttribution);
    }

    private ChatOptions BuildChatOptions()
    {
        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = _options.MaxOutputTokens
        };
        if (_options.Temperature.HasValue)
        {
            chatOptions.Temperature = _options.Temperature.Value;
        }
        return chatOptions;
    }

    private static BaselineComparison? ResolveBaselineComparison(
        AnalysisReport report,
        AnalysisReport? baselineReport,
        string? baselineSource)
    {
        if (baselineReport is not null)
        {
            return BaselineComparator.Compare(report, baselineReport, baselineSource);
        }
        return report.BaselineComparison;
    }

    private RuleAttributionReport? ResolveRuleAttribution(
        AnalysisReport report,
        IReadOnlyList<CopilotAssetFile> assets,
        string repositoryDir,
        RuleAttributionReport? precomputed,
        IReadOnlyList<SessionAnalysisData>? fullSessions)
    {
        if (assets.Count == 0)
            return null;

        if (precomputed is not null)
            return precomputed;

        var repoLabel = string.IsNullOrWhiteSpace(repositoryDir)
            ? null
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryDir)));

        if (fullSessions is not null)
        {
            return RuleAttributionAnalyzer.Analyze(assets, fullSessions, repoLabel, _options.AssetAudit);
        }

        if (report.RuleAttribution is { TotalRules: > 0 } embedded &&
            AssetsMatchEmbeddedAttribution(assets, embedded))
        {
            return embedded;
        }

        return RuleAttributionAnalyzer.AnalyzeFromReportFallback(assets, report, repoLabel, _options.AssetAudit);
    }

    private static bool AssetsMatchEmbeddedAttribution(
        IReadOnlyList<CopilotAssetFile> scannedAssets,
        RuleAttributionReport embedded)
    {
        if (embedded.Assets.Count == 0)
            return false;

        var scannedSet = scannedAssets
            .Select(a => a.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var embeddedSet = embedded.Assets
            .Select(a => a.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return scannedSet.SetEquals(embeddedSet);
    }

    private static long? SumNullable(long? a, long? b) =>
        a.HasValue || b.HasValue ? (a ?? 0) + (b ?? 0) : null;

    private async Task<ChatResponse> GetResponseWithRetryAsync(
        IList<ChatMessage> messages,
        ChatOptions chatOptions,
        CancellationToken cancellationToken)
    {
        int maxRetries = Math.Clamp(_options.MaxRetries, 0, 10);
        int maxAttempts = maxRetries + 1;
        int timeoutSeconds = _options.RequestTimeoutSeconds;
        int baseDelayMs = Math.Max(0, _options.RetryBaseDelayMs);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var attemptCts = timeoutSeconds > 0
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (attemptCts is not null)
            {
                attemptCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            }

            var attemptCt = attemptCts?.Token ?? cancellationToken;

            try
            {
                return await _chatClient!.GetResponseAsync(messages, chatOptions, attemptCt);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && attemptCts is { IsCancellationRequested: true })
            {
                if (attempt >= maxRetries)
                {
                    throw new TimeoutException(
                        $"LLM request timed out after {timeoutSeconds}s (attempts={attempt + 1}).",
                        ex);
                }

                await DelayBeforeRetryAsync(attempt, maxAttempts, baseDelayMs, retryAfterMs: null, $"timeout after {timeoutSeconds}s", cancellationToken);
            }
            catch (Exception ex) when (attempt < maxRetries && TryClassifyTransientError(ex, cancellationToken, out var reason, out var retryAfterMs))
            {
                await DelayBeforeRetryAsync(attempt, maxAttempts, baseDelayMs, retryAfterMs, reason, cancellationToken);
            }
        }

        // Unreachable because the final attempt either returns or throws without being caught for retry.
        throw new InvalidOperationException("LLM request retry loop terminated unexpectedly.");
    }

    private async Task DelayBeforeRetryAsync(
        int attempt,
        int maxAttempts,
        int baseDelayMs,
        int? retryAfterMs,
        string reason,
        CancellationToken cancellationToken)
    {
        int delayMs = 0;
        if (baseDelayMs > 0)
        {
            long expMs = (long)baseDelayMs * (1L << Math.Min(attempt, 6));
            int jitterMs = Random.Shared.Next(0, Math.Max(1, Math.Min(500, baseDelayMs / 2 + 1)));
            long computed = Math.Min(30_000L, expMs + jitterMs);
            if (retryAfterMs.HasValue)
            {
                computed = Math.Clamp(retryAfterMs.Value, baseDelayMs, 30_000);
            }
            delayMs = (int)computed;
        }

        _onWarning?.Invoke(
            $"LLM request transient error (attempt {attempt + 1}/{maxAttempts}: {reason}). Retrying in {delayMs}ms...");

        if (delayMs > 0)
        {
            await Task.Delay(delayMs, cancellationToken);
        }
    }

    internal static bool TryClassifyTransientError(
        Exception ex,
        CancellationToken callerToken,
        out string reason,
        out int? retryAfterMs)
    {
        reason = string.Empty;
        retryAfterMs = null;

        if (callerToken.IsCancellationRequested)
            return false;

        if (ex is ClientResultException cre)
        {
            if (IsTransientHttpStatus(cre.Status))
            {
                reason = $"HTTP {cre.Status}";
                retryAfterMs = TryParseRetryAfterMs(cre);
                return true;
            }

            if (cre.Status == 0 && cre.InnerException is not null)
            {
                return TryClassifyTransientError(cre.InnerException, callerToken, out reason, out retryAfterMs);
            }

            return false;
        }

        if (ex is HttpRequestException hre)
        {
            if (hre.StatusCode.HasValue)
            {
                int code = (int)hre.StatusCode.Value;
                if (!IsTransientHttpStatus(code))
                    return false;
                reason = $"HTTP {code}";
                return true;
            }

            reason = $"network error ({hre.Message})";
            return true;
        }

        if (ex is TimeoutException)
        {
            reason = "timeout";
            return true;
        }

        if (ex is IOException)
        {
            reason = $"I/O error ({ex.Message})";
            return true;
        }

        if (ex is TaskCanceledException && !callerToken.IsCancellationRequested)
        {
            reason = "request timed out";
            return true;
        }

        return false;
    }

    private static bool IsTransientHttpStatus(int statusCode) =>
        statusCode == 408 || statusCode == 429 || (statusCode >= 500 && statusCode <= 599);

    private static int? TryParseRetryAfterMs(ClientResultException ex)
    {
        try
        {
            var raw = ex.GetRawResponse();
            if (raw is null || !raw.Headers.TryGetValue("Retry-After", out var value) || string.IsNullOrWhiteSpace(value))
                return null;

            if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            {
                return (int)Math.Min(30_000L, (long)seconds * 1000L);
            }

            if (DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var targetUtc))
            {
                var deltaMs = (long)(targetUtc - DateTimeOffset.UtcNow).TotalMilliseconds;
                if (deltaMs > 0)
                    return (int)Math.Min(30_000L, deltaMs);
            }
        }
        catch
        {
            // Ignore malformed Retry-After headers
        }

        return null;
    }

    private static string ComposeFinalMarkdownReport(
        AnalysisReport report,
        IReadOnlyList<CopilotAssetFile> assets,
        AssetDiagnosticsReport diagnostics,
        BaselineComparison? baseline,
        RuleAttributionReport? ruleAttribution,
        string executionMode,
        BuiltAdvicePrompt primaryPrompt,
        BuiltAdvicePrompt? stage2Prompt,
        string providerName,
        string modelName,
        long? llmInTokens,
        long? llmOutTokens,
        long? stage1In,
        long? stage1Out,
        long? stage2In,
        long? stage2Out,
        string llmBody)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        var nowUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", inv);

        sb.AppendLine("# GitHub Copilot AI 改善提案レポート");
        sb.AppendLine();
        sb.AppendLine("## レポートメタデータ");
        sb.AppendLine();
        sb.AppendLine($"- **生成日時 (UTC)**: `{nowUtc}`");
        sb.AppendLine($"- **分析対象期間 (UTC)**: `{report.FromUtc}` 〜 `{report.ToUtc}`");
        var modeDisplay = executionMode == ModeTwoStage
            ? "2段階分析 (`TwoStage`: Stage 1 資産整理 → Stage 2 課題対策)"
            : "1段階分析 (`SingleStage`)";
        sb.AppendLine($"- **分析モード**: {modeDisplay}");

        int sessionsInPrompt = stage2Prompt?.IncludedSessionsCount ?? primaryPrompt.IncludedSessionsCount;
        sb.AppendLine(string.Create(inv, $"- **分析対象セッション**: 全 {report.Selection.AnalyzedSessions:N0} 件中、ルール抽出 {report.Selection.SelectedSessions:N0} 件（プロンプト投入 {sessionsInPrompt:N0} 件）"));
        sb.AppendLine(string.Create(inv, $"- **全体加重キャッシュヒット率**: {report.Overall.WeightedCacheHitRatePct:F2}%（`chat` スパン総入力 {report.Overall.TotalInputTokens:N0} tokens）"));

        if (baseline is not null)
        {
            var d = baseline.Overall;
            int persistentErrCount = baseline.RecurringToolErrors.Count(e => e.Status is "worsened" or "persistent");
            sb.AppendLine(string.Create(inv,
                $"- **ベースライン比較**: `{baseline.BaselineFromUtc}` 〜 `{baseline.BaselineToUtc}`（キャッシュ率 {(d.WeightedCacheHitRateDeltaPt > 0 ? "+" : "")}{d.WeightedCacheHitRateDeltaPt:F2}pt / ツールエラー率 {(d.ToolErrorRateDeltaPt > 0 ? "+" : "")}{d.ToolErrorRateDeltaPt:F2}pt / 未解消再発エラー {persistentErrCount} 件）"));
        }

        sb.AppendLine($"- **使用 LLM**: `{providerName}` / `{modelName}`");
        if (llmInTokens.HasValue || llmOutTokens.HasValue)
        {
            var inStr = llmInTokens.HasValue ? llmInTokens.Value.ToString("N0", inv) : "-";
            var outStr = llmOutTokens.HasValue ? llmOutTokens.Value.ToString("N0", inv) : "-";
            if (executionMode == ModeTwoStage)
            {
                var s1InStr = stage1In.HasValue ? stage1In.Value.ToString("N0", inv) : "-";
                var s1OutStr = stage1Out.HasValue ? stage1Out.Value.ToString("N0", inv) : "-";
                var s2InStr = stage2In.HasValue ? stage2In.Value.ToString("N0", inv) : "-";
                var s2OutStr = stage2Out.HasValue ? stage2Out.Value.ToString("N0", inv) : "-";
                sb.AppendLine($"- **分析 LLM 消費トークン**: 合計 input={inStr}, output={outStr}（Stage1: in={s1InStr}/out={s1OutStr}, Stage2: in={s2InStr}/out={s2OutStr}）");
            }
            else
            {
                sb.AppendLine($"- **分析 LLM 消費トークン**: input={inStr}, output={outStr}");
            }
        }
        else if (stage2Prompt is not null)
        {
            sb.AppendLine(string.Create(inv,
                $"- **投入プロンプト規模**: Stage1={primaryPrompt.TotalChars:N0} 文字 (約 {primaryPrompt.EstimatedTokens:N0} tok) / Stage2={stage2Prompt.TotalChars:N0} 文字 (約 {stage2Prompt.EstimatedTokens:N0} tok)"));
        }
        else
        {
            sb.AppendLine(string.Create(inv, $"- **投入プロンプト規模**: {primaryPrompt.TotalChars:N0} 文字（推定約 {primaryPrompt.EstimatedTokens:N0} tokens）"));
        }

        string assetsSummary;
        if (assets.Count == 0)
        {
            assetsSummary = "なし（未整備のため初回テンプレート提案モード）";
        }
        else
        {
            var included = assets.Take(Math.Clamp(primaryPrompt.IncludedAssetsCount, 0, assets.Count)).ToList();
            var omittedCount = assets.Count - included.Count;
            assetsSummary = included.Count > 0
                ? string.Join(", ", included.Select(a => $"`{a.RelativePath}`"))
                : "なし（予算上限により抜粋省略）";
            if (omittedCount > 0)
            {
                assetsSummary += $"（他 {omittedCount} 件は予算上限により抜粋省略）";
            }
        }
        sb.AppendLine($"- **参照した指示書 / Skill ファイル**: {assetsSummary}");

        if (assets.Count > 0)
        {
            sb.AppendLine(string.Create(inv,
                $"- **資産静的診断サマリー**: 常時注入 {diagnostics.AlwaysLoadedAssetCount} 件 ({diagnostics.AlwaysLoadedTotalChars:N0} 文字 / 推定 {diagnostics.EstimatedAlwaysLoadedTokens:N0} tok), 肥大警告 {diagnostics.BloatFindings.Count} 件, 重複候補 {diagnostics.OverlapFindings.Count} 件, 死蔵候補 {diagnostics.DormantAssets.Count} 件, 構造不備 {diagnostics.StructureWarnings.Count} 件"));
        }

        if (ruleAttribution is { TotalRules: > 0 } ra)
        {
            var covLabel = ra.CoverageMode == "full_sessions" ? "全セッション照合" : "抜粋フォールバック";
            sb.AppendLine(string.Create(inv,
                $"- **指示書 行別効き目（決定論集計）**: 全 {ra.TotalRules} ルール（効いた={ra.FollowedRules}, 違反={ra.ViolatedRules}, 混在={ra.MixedRules}, 未観測={ra.UnobservedRules}, 抽象方針={ra.SemanticOnlyRules} / {covLabel}・{ra.AnalyzedSessions:N0} セッション）"));
        }

        if (primaryPrompt.WasTruncated || (stage2Prompt?.WasTruncated ?? false))
        {
            sb.AppendLine("- **注記**: プロンプトサイズ予算上限により一部コンテンツを抜粋・省略しています（`Advice.MaxPromptChars` で調整可能）。");
        }
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(llmBody);

        if (ruleAttribution is { TotalRules: > 0 } appendixRa)
        {
            AppendRuleAttributionAppendix(sb, appendixRa, inv);
        }

        return sb.ToString();
    }

    private static void AppendRuleAttributionAppendix(StringBuilder sb, RuleAttributionReport ra, CultureInfo inv)
    {
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine("## 参考: 指示書・Skill 行別効き目（決定論的テレメトリ照合サマリー）");
        sb.AppendLine();
        var covNote = ra.CoverageMode == "full_sessions"
            ? $"全 {ra.AnalyzedSessions:N0} セッションのツール呼出・応答ログに対する決定論的照合結果です。"
            : $"分析 JSON 内の抽出セッション（{ra.AnalyzedSessions:N0} 件）に基づくフォールバック照合結果です（`analyze --repo` または `advise --db` 併用で全セッション照合が可能）。";
        sb.AppendLine(string.Create(inv,
            $"{covNote} 全 **{ra.TotalRules}** ルール行の内訳: 効いた **{ra.FollowedRules}** / 違反 **{ra.ViolatedRules}** / 混在 **{ra.MixedRules}** / 未観測 **{ra.UnobservedRules}** / 抽象方針(LLM意味判定) **{ra.SemanticOnlyRules}**。"));
        sb.AppendLine();

        if (ra.Assets.Count > 0)
        {
            sb.AppendLine("### ファイル別サマリー");
            sb.AppendLine();
            sb.AppendLine("| ファイル | 種別 | 総ルール | 効いた | 違反 | 混在 | 未観測 | 抽象方針 |");
            sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var a in ra.Assets)
            {
                sb.AppendLine(string.Create(inv,
                    $"| `{TextSafety.EscapeMarkdownTableCell(a.RelativePath)}` | {TextSafety.EscapeMarkdownTableCell(a.AssetKind)} | {a.TotalRules} | {a.FollowedCount} | {a.ViolatedCount} | {a.MixedCount} | {a.UnobservedCount} | {a.SemanticOnlyCount} |"));
            }
            sb.AppendLine();
        }

        var highlighted = ra.Rules
            .OrderBy(r => r.Status switch
            {
                "violated" => 0,
                "mixed" => 1,
                "followed" => 2,
                "semantic_only" => 3,
                _ => 4
            })
            .ThenByDescending(r => r.ViolatedHits)
            .ThenByDescending(r => r.FollowedHits)
            .ThenBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.LineNumber)
            .Take(30)
            .ToList();

        if (highlighted.Count > 0)
        {
            sb.AppendLine("### 主要ルール行の機械照合結果（上位 30 行）");
            sb.AppendLine();
            sb.AppendLine("| 箇所 | 極性 | 判定 | 遵守 / 違反 | セッション数 | ルール抜粋 |");
            sb.AppendLine("| --- | --- | --- | ---: | ---: | --- |");
            foreach (var r in highlighted)
            {
                var statusLabel = r.Status switch
                {
                    "followed" => "効いた",
                    "violated" => "違反",
                    "mixed" => "混在",
                    "unobserved" => "未観測",
                    "semantic_only" => "抽象(LLM)",
                    _ => r.Status
                };
                var preview = TextSafety.EscapeMarkdownTableCell(TextSafety.Truncate(r.RawLine, 90) ?? r.RawLine);
                sb.AppendLine(string.Create(inv,
                    $"| `{TextSafety.EscapeMarkdownTableCell(r.RelativePath)}:L{r.LineNumber}` | {TextSafety.EscapeMarkdownTableCell(r.Polarity)} | {statusLabel} | {r.FollowedHits} / {r.ViolatedHits} | {r.MatchedSessionCount} | {preview} |"));
            }
        }
    }
}
