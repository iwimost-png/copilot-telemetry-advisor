using System.Text.RegularExpressions;

namespace CopilotTelemetryAdvisor.Core.Security;

/// <summary>
/// Defense-in-depth secret redactor mirroring otel-collector/config.yaml masking rules.
/// Ensures sensitive credentials are redacted before SQLite persistence and before sending
/// repository instruction/skill content or telemetry excerpts to external LLM endpoints.
/// </summary>
public static partial class SecretRedactor
{
    private const int MatchTimeoutMs = 250;

    public static string? Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var result = input;
        result = PemPrivateKeyRegex().Replace(result, "[REDACTED]");
        result = GitHubTokenRegex().Replace(result, "[REDACTED]");
        result = GitHubFineGrainedPatRegex().Replace(result, "[REDACTED]");
        result = SkApiKeyRegex().Replace(result, "[REDACTED]");
        result = AwsAccessKeyRegex().Replace(result, "[REDACTED]");
        result = GoogleApiKeyRegex().Replace(result, "[REDACTED]");
        result = SlackTokenRegex().Replace(result, "[REDACTED]");
        result = BearerAuthRegex().Replace(result, "Bearer [REDACTED]");
        result = BasicAuthRegex().Replace(result, "Basic [REDACTED]");
        result = UrlUserInfoRegex().Replace(result, "$1[REDACTED]$2");
        result = AzureSasSigRegex().Replace(result, "$1[REDACTED]");
        result = KeyValueDoubleQuotedRegex().Replace(result, "$1=\"[REDACTED]\"");
        result = KeyValueSingleQuotedRegex().Replace(result, "$1='[REDACTED]'");
        result = KeyValueUnquotedRegex().Replace(result, "$1=[REDACTED]");
        result = JsonSecretPairRegex().Replace(result, "$1[REDACTED]\"");
        result = EscapedJsonSecretPairRegex().Replace(result, "$1[REDACTED]\\\"");

        return result;
    }

    public static string RedactNonNull(string input) => Redact(input) ?? string.Empty;

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.None, MatchTimeoutMs)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9_]{16,}", RegexOptions.None, MatchTimeoutMs)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\bgithub_pat_[A-Za-z0-9_]{20,}", RegexOptions.None, MatchTimeoutMs)]
    private static partial Regex GitHubFineGrainedPatRegex();

    [GeneratedRegex(@"\bsk-(?:proj-|ant-[A-Za-z0-9_-]+-)?[A-Za-z0-9_-]{16,}", RegexOptions.None, MatchTimeoutMs)]
    private static partial Regex SkApiKeyRegex();

    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.None, MatchTimeoutMs)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{35}\b", RegexOptions.None, MatchTimeoutMs)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"\bxox[baprs]-[0-9A-Za-z-]{10,}", RegexOptions.None, MatchTimeoutMs)]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex BearerAuthRegex();

    [GeneratedRegex(@"\bBasic\s+[A-Za-z0-9+/=]{12,}", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex BasicAuthRegex();

    [GeneratedRegex(@"\b((?:https?|postgres(?:ql)?|mysql|mongodb(?:\+srv)?|redis|rediss|amqps?|mssql|sqlserver)://)[^:/\s@""']+:[^@/\s""']+(@)", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"([?&]sig=)[A-Za-z0-9%+/=_-]{16,}", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex AzureSasSigRegex();

    [GeneratedRegex(@"\b(AccountKey|SharedAccessKey|Password|Pwd|ClientSecret|ApiKey|api_key|access_token|secret_key|refresh_token)\s*=\s*""[^""\r\n]+""", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex KeyValueDoubleQuotedRegex();

    [GeneratedRegex(@"\b(AccountKey|SharedAccessKey|Password|Pwd|ClientSecret|ApiKey|api_key|access_token|secret_key|refresh_token)\s*=\s*'[^'\r\n]+'", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex KeyValueSingleQuotedRegex();

    [GeneratedRegex(@"\b(AccountKey|SharedAccessKey|Password|Pwd|ClientSecret|ApiKey|api_key|access_token|secret_key|refresh_token)\s*=\s*[^;\s""'&,}\]]+", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex KeyValueUnquotedRegex();

    [GeneratedRegex(@"(""(?:api_key|apikey|access_token|secret_key|client_secret|password|private_key)""\s*:\s*"")[^""]+""", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex JsonSecretPairRegex();

    [GeneratedRegex(@"(\\""(?:api_key|apikey|access_token|secret_key|client_secret|password|private_key)\\""\s*:\s*\\"")(?:[^""\\]|\\[^""])+\\""", RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex EscapedJsonSecretPairRegex();
}
