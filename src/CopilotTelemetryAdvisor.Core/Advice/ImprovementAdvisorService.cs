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
            Temperature = _options.Temperature,
            MaxOutputTokens = _options.MaxOutputTokens
        };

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
        var sb = new StringBuilder();
        var nowUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        sb.AppendLine("# GitHub Copilot AI 改善提案レポート");
        sb.AppendLine();
        sb.AppendLine("## レポートメタデータ");
        sb.AppendLine();
        sb.AppendLine($"- **生成日時 (UTC)**: `{nowUtc}`");
        sb.AppendLine($"- **分析対象期間 (UTC)**: `{report.FromUtc}` 〜 `{report.ToUtc}`");
        sb.AppendLine($"- **分析対象セッション**: 全 {report.Selection.AnalyzedSessions:N0} 件中、ルール抽出 {report.Selection.SelectedSessions:N0} 件（プロンプト投入 {prompt.IncludedSessionsCount:N0} 件）");
        sb.AppendLine($"- **全体加重キャッシュヒット率**: {report.Overall.WeightedCacheHitRatePct.ToString("F2", CultureInfo.InvariantCulture)}%（`chat` スパン総入力 {report.Overall.TotalInputTokens:N0} tokens）");
        sb.AppendLine($"- **使用 LLM**: `{providerName}` / `{modelName}`");
        if (llmInTokens.HasValue || llmOutTokens.HasValue)
        {
            sb.AppendLine($"- **分析 LLM 消費トークン**: input={llmInTokens?.ToString("N0") ?? "-"}, output={llmOutTokens?.ToString("N0") ?? "-"}");
        }
        else
        {
            sb.AppendLine($"- **投入プロンプト規模**: {prompt.TotalChars:N0} 文字（推定約 {prompt.EstimatedTokens:N0} tokens）");
        }
        sb.AppendLine($"- **参照した指示書 / Skill ファイル**: {(assets.Count == 0 ? "なし（未整備のため初回テンプレート提案モード）" : string.Join(", ", assets.Select(a => $"`{a.RelativePath}`")))}");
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
