using System.Globalization;
using CopilotTelemetryAdvisor.Core.Options;
using Microsoft.Extensions.Configuration;

namespace CopilotTelemetryAdvisor.Cli;

public static class ConfigurationLoader
{
    public static AdvisorOptions Load(string? workingDir = null)
    {
        var cwd = workingDir ?? Directory.GetCurrentDirectory();
        var baseDir = AppContext.BaseDirectory;

        // Load optional .env file from current working directory (without overriding existing process env vars)
        var envVarsFromFile = LoadDotEnvFile(Path.Combine(cwd, ".env"));

        var builder = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(baseDir, "appsettings.json"), optional: true, reloadOnChange: false)
            .AddJsonFile(Path.Combine(cwd, "appsettings.json"), optional: true, reloadOnChange: false)
            .AddJsonFile(Path.Combine(cwd, "appsettings.Local.json"), optional: true, reloadOnChange: false)
            .AddEnvironmentVariables(prefix: "CTA__");

        var config = builder.Build();
        var options = new AdvisorOptions();
        config.Bind(options);

        // Apply flat CTA_* overrides (env takes precedence over .env file)
        var rawDir = GetEnvOrFile("CTA_RAW_DIR", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(rawDir))
        {
            options.Storage.RawDir = rawDir;
        }
        else
        {
            var otelOutputPath = GetEnvOrFile("COPILOT_OTEL_OUTPUT_PATH", envVarsFromFile);
            if (!string.IsNullOrWhiteSpace(otelOutputPath))
            {
                var parentDir = Path.GetDirectoryName(otelOutputPath);
                if (!string.IsNullOrWhiteSpace(parentDir))
                    options.Storage.RawDir = parentDir;
            }
        }

        var dbPath = GetEnvOrFile("CTA_DB_PATH", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(dbPath))
            options.Storage.DbPath = dbPath;

        var outputDir = GetEnvOrFile("CTA_OUTPUT_DIR", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(outputDir))
            options.Storage.OutputDir = outputDir;

        var retentionRaw = GetEnvOrFile("CTA_RETENTION_DAYS", envVarsFromFile);
        if (int.TryParse(retentionRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var retentionDays) && retentionDays > 0)
            options.Storage.RetentionDays = retentionDays;

        // Phase 3: LLM Advisor env / .env overrides
        var llmProvider = GetEnvOrFile("CTA_LLM_PROVIDER", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(llmProvider))
            options.Advice.Provider = llmProvider;

        var openAiEndpoint = GetEnvOrFile("CTA_OPENAI_ENDPOINT", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(openAiEndpoint))
            options.Advice.OpenAICompatible.Endpoint = openAiEndpoint;

        var openAiKey = GetEnvOrFile("CTA_OPENAI_API_KEY", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(openAiKey))
            options.Advice.OpenAICompatible.ApiKey = openAiKey;

        var openAiModel = GetEnvOrFile("CTA_OPENAI_MODEL", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(openAiModel))
            options.Advice.OpenAICompatible.Model = openAiModel;

        var azureEndpoint = GetEnvOrFile("CTA_AZURE_OPENAI_ENDPOINT", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(azureEndpoint))
            options.Advice.AzureOpenAI.Endpoint = azureEndpoint;

        var azureKey = GetEnvOrFile("CTA_AZURE_OPENAI_API_KEY", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(azureKey))
            options.Advice.AzureOpenAI.ApiKey = azureKey;

        var azureDeployment = GetEnvOrFile("CTA_AZURE_OPENAI_DEPLOYMENT", envVarsFromFile);
        if (!string.IsNullOrWhiteSpace(azureDeployment))
            options.Advice.AzureOpenAI.Deployment = azureDeployment;

        return options;
    }

    private static string? GetEnvOrFile(string key, Dictionary<string, string> fileValues)
    {
        var fromEnv = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return fromEnv.Trim();
        return fileValues.TryGetValue(key, out var fromFile) && !string.IsNullOrWhiteSpace(fromFile)
            ? fromFile.Trim()
            : null;
    }

    private static Dictionary<string, string> LoadDotEnvFile(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return map;

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0) continue;

            var key = line[..eqIdx].Trim();
            var value = line[(eqIdx + 1)..].Trim();
            if (value.Length >= 2 &&
                ((value.StartsWith('"') && value.EndsWith('"')) ||
                 (value.StartsWith('\'') && value.EndsWith('\''))))
            {
                value = value[1..^1];
            }

            map[key] = value;
        }

        return map;
    }
}
