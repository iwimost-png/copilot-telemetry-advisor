using System.ClientModel;
using Azure.AI.OpenAI;
using CopilotTelemetryAdvisor.Core.Options;
using Microsoft.Extensions.AI;
using OpenAI;

namespace CopilotTelemetryAdvisor.Core.Advice;

public sealed record ResolvedChatClient(
    IChatClient Client,
    string ProviderName,
    string ModelName) : IDisposable
{
    public void Dispose() => Client.Dispose();
}

public static class AdvisorChatClientFactory
{
    public static ResolvedChatClient Create(AdviceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var provider = (options.Provider ?? "OpenAICompatible").Trim();

        if (provider.Equals("OpenAICompatible", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return CreateOpenAICompatible(options.OpenAICompatible);
        }

        if (provider.Equals("AzureOpenAI", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("Azure", StringComparison.OrdinalIgnoreCase))
        {
            return CreateAzureOpenAI(options.AzureOpenAI);
        }

        if (provider.Equals("CopilotCli", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("Cli", StringComparison.OrdinalIgnoreCase))
        {
            var cliClient = new ProcessChatClient(options.CopilotCli);
            return new ResolvedChatClient(cliClient, "CopilotCli", options.CopilotCli.Executable);
        }

        throw new ArgumentException(
            $"Unsupported LLM provider '{provider}'. Supported values: OpenAICompatible, AzureOpenAI, CopilotCli.");
    }

    private static ResolvedChatClient CreateOpenAICompatible(OpenAICompatibleOptions cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Endpoint))
            throw new InvalidOperationException("OpenAICompatible.Endpoint (or CTA_OPENAI_ENDPOINT) is required.");
        if (!Uri.TryCreate(cfg.Endpoint.Trim(), UriKind.Absolute, out var endpointUri) ||
            (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException($"Invalid OpenAICompatible.Endpoint URL (must use http or https): '{cfg.Endpoint}'.");
        if (string.IsNullOrWhiteSpace(cfg.Model))
            throw new InvalidOperationException("OpenAICompatible.Model (or CTA_OPENAI_MODEL) is required.");

        var apiKey = cfg.ApiKey?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(apiKey))
        {
            if (endpointUri.IsLoopback)
            {
                // Local servers (Ollama / LM Studio / vLLM) often accept any non-empty bearer string
                apiKey = "local-no-key";
            }
            else
            {
                throw new InvalidOperationException(
                    "OpenAICompatible.ApiKey (or CTA_OPENAI_API_KEY) is required for non-loopback endpoints.");
            }
        }

        var clientOptions = new OpenAIClientOptions { Endpoint = endpointUri };
        var openAiClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
        var chatClient = openAiClient.GetChatClient(cfg.Model.Trim()).AsIChatClient();

        return new ResolvedChatClient(chatClient, "OpenAICompatible", cfg.Model.Trim());
    }

    private static ResolvedChatClient CreateAzureOpenAI(AzureOpenAIOptions cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Endpoint))
            throw new InvalidOperationException("AzureOpenAI.Endpoint (or CTA_AZURE_OPENAI_ENDPOINT) is required.");
        if (!Uri.TryCreate(cfg.Endpoint.Trim(), UriKind.Absolute, out var endpointUri) ||
            (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException($"Invalid AzureOpenAI.Endpoint URL (must use http or https): '{cfg.Endpoint}'.");
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            throw new InvalidOperationException("AzureOpenAI.ApiKey (or CTA_AZURE_OPENAI_API_KEY) is required.");
        if (string.IsNullOrWhiteSpace(cfg.Deployment))
            throw new InvalidOperationException("AzureOpenAI.Deployment (or CTA_AZURE_OPENAI_DEPLOYMENT) is required.");

        var azureClient = new AzureOpenAIClient(endpointUri, new ApiKeyCredential(cfg.ApiKey.Trim()));
        var chatClient = azureClient.GetChatClient(cfg.Deployment.Trim()).AsIChatClient();

        return new ResolvedChatClient(chatClient, "AzureOpenAI", cfg.Deployment.Trim());
    }
}
