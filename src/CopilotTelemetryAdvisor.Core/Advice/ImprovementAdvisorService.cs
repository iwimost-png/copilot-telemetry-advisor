using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using Microsoft.Extensions.AI;

namespace CopilotTelemetryAdvisor.Core.Advice;

public sealed record AdviceGenerationResult(
    string MarkdownReport,
    BuiltAdvicePrompt PromptInfo,
    IReadOnlyList<CopilotAssetFile> ScannedAssets,
    string ProviderName,
    string ModelName,
    long? LlmInputTokens,
    long? LlmOutputTokens);

public sealed class ImprovementAdvisorService
{
    private readonly IChatClient? _chatClient;
    private readonly AdviceOptions _options;
    private readonly CopilotAssetScanner _scanner;
    private readonly AdvicePromptBuilder _promptBuilder;

    public ImprovementAdvisorService(IChatClient? chatClient, AdviceOptions? options = null)
    {
        _chatClient = chatClient;
        _options = options ?? new AdviceOptions();
        _scanner = new CopilotAssetScanner(_options);
        _promptBuilder = new AdvicePromptBuilder(_options);
    }

    public async Task<(BuiltAdvicePrompt Prompt, IReadOnlyList<CopilotAssetFile> Assets)> PreparePromptAsync(
        AnalysisReport report,
        string repositoryDir,
        CancellationToken cancellationToken = default)
    {
        var assets = await _scanner.ScanAsync(repositoryDir, cancellationToken);
        var prompt = _promptBuilder.Build(report, assets);
        return (prompt, assets);
    }

    public async Task<AdviceGenerationResult> GenerateAdviceAsync(
        AnalysisReport report,
        string repositoryDir,
        string providerName,
        string modelName,
        CancellationToken cancellationToken = default)
    {
        if (_chatClient is null)
            throw new InvalidOperationException("IChatClient must be provided when generating advice.");

        var (prompt, assets) = await PreparePromptAsync(report, repositoryDir, cancellationToken);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, prompt.SystemPrompt),
            new(ChatRole.User, prompt.UserPrompt)
        };

        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = _options.MaxOutputTokens
        };
        if (_options.Temperature.HasValue)
        {
            chatOptions.Temperature = _options.Temperature.Value;
        }

        var response = await _chatClient.GetResponseAsync(messages, chatOptions, cancellationToken);
        var llmBody = (response.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(llmBody))
        {
            llmBody = "_LLM からの応答本文が空でした。設定およびエンドポイント状態を確認してください。_";
        }

        var llmIn = response.Usage?.InputTokenCount;
        var llmOut = response.Usage?.OutputTokenCount;
        var fullMarkdown = ComposeFinalMarkdownReport(report, assets, prompt, providerName, modelName, llmIn, llmOut, llmBody);

        return new AdviceGenerationResult(
            MarkdownReport: fullMarkdown,
            PromptInfo: prompt,
            ScannedAssets: assets,
            ProviderName: providerName,
            ModelName: modelName,
            LlmInputTokens: llmIn,
            LlmOutputTokens: llmOut);
    }

    private static string ComposeFinalMarkdownReport(
        AnalysisReport report,
        IReadOnlyList<CopilotAssetFile> assets,
        BuiltAdvicePrompt prompt,
        string providerName,
        string modelName,
        long? llmInTokens,
        long? llmOutTokens,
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
        sb.AppendLine(string.Create(inv, $"- **分析対象セッション**: 全 {report.Selection.AnalyzedSessions:N0} 件中、ルール抽出 {report.Selection.SelectedSessions:N0} 件（プロンプト投入 {prompt.IncludedSessionsCount:N0} 件）"));
        sb.AppendLine(string.Create(inv, $"- **全体加重キャッシュヒット率**: {report.Overall.WeightedCacheHitRatePct:F2}%（`chat` スパン総入力 {report.Overall.TotalInputTokens:N0} tokens）"));
        sb.AppendLine($"- **使用 LLM**: `{providerName}` / `{modelName}`");
        if (llmInTokens.HasValue || llmOutTokens.HasValue)
        {
            var inStr = llmInTokens.HasValue ? llmInTokens.Value.ToString("N0", inv) : "-";
            var outStr = llmOutTokens.HasValue ? llmOutTokens.Value.ToString("N0", inv) : "-";
            sb.AppendLine($"- **分析 LLM 消費トークン**: input={inStr}, output={outStr}");
        }
        else
        {
            sb.AppendLine(string.Create(inv, $"- **投入プロンプト規模**: {prompt.TotalChars:N0} 文字（推定約 {prompt.EstimatedTokens:N0} tokens）"));
        }

        string assetsSummary;
        if (assets.Count == 0)
        {
            assetsSummary = "なし（未整備のため初回テンプレート提案モード）";
        }
        else
        {
            var included = assets.Take(Math.Clamp(prompt.IncludedAssetsCount, 0, assets.Count)).ToList();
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

        if (prompt.WasTruncated)
        {
            sb.AppendLine("- **注記**: プロンプトサイズ予算上限により一部コンテンツを抜粋・省略しています（`Advice.MaxPromptChars` で調整可能）。");
        }
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(llmBody);

        return sb.ToString();
    }
}
