<#
.SYNOPSIS
    Sends a synthetic GitHub Copilot OTLP/HTTP trace containing dummy secrets and
    gen_ai.tool.definitions to the collector (HTTP or Direct TLS HTTPS) and verifies
    that otelcol-contrib masks all secrets to [REDACTED] and strips gen_ai.tool.definitions
    in the output JSONL.

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
    Automatically resolves the JSONL output path, OTLP endpoint, and CA certificate from:
      1. Explicit -OutputPath / -Endpoint / -CaCertPath parameters
      2. Process environment variables (COPILOT_OTEL_OUTPUT_PATH / COPILOT_OTEL_LISTEN_ENDPOINT / COPILOT_OTEL_TLS_CERT_FILE)
      3. Windows Service 'CopilotOtelCollector' registry Environment setting (if installed)
      4. Defaults: http://127.0.0.1:4318/v1/traces and <repo>\data\raw\traces.jsonl

.EXAMPLE
    .\scripts\test-otlp.ps1

.EXAMPLE
    .\scripts\test-otlp.ps1 -Endpoint "https://copilot-otel.corp.local:4318/v1/traces" -CaCertPath "C:\ProgramData\copilot-telemetry-advisor\certs\ca.crt"

.EXAMPLE
    .\scripts\test-otlp.ps1 -OutputPath "C:\ProgramData\copilot-telemetry-advisor\raw\traces.jsonl"
#>
[CmdletBinding()]
param(
    [string]$Endpoint = "http://127.0.0.1:4318/v1/traces",
    [string]$OutputPath = "",
    [string]$CaCertPath = "",
    [string]$ServiceName = "CopilotOtelCollector",
    [int]$WaitSeconds = 8
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Ensure TLS 1.2 (and 1.3 where supported) on Windows PowerShell 5.1
try {
    $proto = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    if ([Enum]::GetNames([Net.SecurityProtocolType]) -contains "Tls13") {
        $proto = $proto -bor [Net.SecurityProtocolType]::Tls13
    }
    [Net.ServicePointManager]::SecurityProtocol = $proto
} catch {
    # Ignore on platforms where SecurityProtocol is managed by OS
}

if (-not ("CopilotOtlpTestHttpClient" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

public static class CopilotOtlpTestHttpClient {
    private static List<X509Certificate2> LoadCertificates(string caCertPath) {
        var certs = new List<X509Certificate2>();
        if (!File.Exists(caCertPath)) {
            throw new FileNotFoundException("CA certificate file not found.", caCertPath);
        }

        string text = File.ReadAllText(caCertPath, Encoding.UTF8);
        var matches = Regex.Matches(text, "-----BEGIN CERTIFICATE-----([\\s\\S]+?)-----END CERTIFICATE-----");
        if (matches.Count > 0) {
            foreach (Match m in matches) {
                string b64 = Regex.Replace(m.Groups[1].Value, "\\s+", "");
                byte[] der = Convert.FromBase64String(b64);
                certs.Add(new X509Certificate2(der));
            }
        } else {
            certs.Add(new X509Certificate2(caCertPath));
        }

        if (certs.Count == 0) {
            throw new FormatException("No X.509 certificates found in CA file: " + caCertPath);
        }
        return certs;
    }

    public static string PostOtlpJson(string endpointUrl, byte[] utf8Payload, string caCertPath) {
        var caCerts = new List<X509Certificate2>();
        try {
            bool isHttps = endpointUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (isHttps && !string.IsNullOrWhiteSpace(caCertPath)) {
                caCerts = LoadCertificates(caCertPath);
            }

            using (var handler = new HttpClientHandler()) {
                if (isHttps && caCerts.Count > 0) {
                    var allowedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in caCerts) {
                        if (!string.IsNullOrEmpty(c.Thumbprint)) {
                            allowedRoots.Add(c.Thumbprint);
                        }
                    }

                    handler.ServerCertificateCustomValidationCallback = (req, cert, chain, errs) => {
                        if (cert == null) return false;
                        if ((errs & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0) {
                            return false;
                        }
                        if (errs == SslPolicyErrors.None) {
                            return true;
                        }

                        using (var customChain = new X509Chain())
                        using (var serverCert = new X509Certificate2(cert)) {
                            foreach (var ca in caCerts) {
                                customChain.ChainPolicy.ExtraStore.Add(ca);
                            }
                            customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                            customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;

                            if (!customChain.Build(serverCert)) {
                                return false;
                            }

                            foreach (var st in customChain.ChainStatus) {
                                if ((st.Status & ~X509ChainStatusFlags.UntrustedRoot) != X509ChainStatusFlags.NoError) {
                                    return false;
                                }
                            }

                            if (customChain.ChainElements.Count == 0) {
                                return false;
                            }
                            var root = customChain.ChainElements[customChain.ChainElements.Count - 1].Certificate;
                            return !string.IsNullOrEmpty(root.Thumbprint) && allowedRoots.Contains(root.Thumbprint);
                        }
                    };
                }

                using (var client = new HttpClient(handler)) {
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var content = new ByteArrayContent(utf8Payload);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    content.Headers.ContentType.CharSet = "utf-8";

                    try {
                        var resp = client.PostAsync(endpointUrl, content).GetAwaiter().GetResult();
                        string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (!resp.IsSuccessStatusCode) {
                            throw new Exception("HTTP " + ((int)resp.StatusCode) + " " + resp.ReasonPhrase + ": " + body);
                        }
                        return body;
                    } catch (Exception ex) {
                        var msgs = new List<string>();
                        for (Exception cur = ex; cur != null; cur = cur.InnerException) {
                            if (!string.IsNullOrWhiteSpace(cur.Message) && !msgs.Contains(cur.Message)) {
                                msgs.Add(cur.Message);
                            }
                        }
                        throw new Exception(string.Join(" -> ", msgs));
                    }
                }
            }
        } finally {
            foreach (var c in caCerts) {
                c.Dispose();
            }
        }
    }
}
"@ -ReferencedAssemblies System.Net.Http
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

function Get-ServiceEnvironmentMap {
    param([string]$SvcName)

    $map = @{}
    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$SvcName"
    if (-not (Test-Path -LiteralPath $regPath)) {
        return $map
    }

    try {
        $envValues = (Get-ItemProperty -Path $regPath -Name "Environment" -ErrorAction SilentlyContinue).Environment
        if ($null -ne $envValues) {
            foreach ($entry in $envValues) {
                $eq = $entry.IndexOf("=")
                if ($eq -gt 0) {
                    $k = $entry.Substring(0, $eq).Trim()
                    $v = $entry.Substring($eq + 1).Trim()
                    $map[$k] = $v
                }
            }
        }
    } catch {
        # Ignore registry read errors
    }

    return $map
}

function Resolve-OutputFilePath {
    param([string]$ExplicitPath, [hashtable]$SvcEnv)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        return $ExplicitPath
    }
    if (-not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_OUTPUT_PATH)) {
        return $env:COPILOT_OTEL_OUTPUT_PATH
    }
    if ($SvcEnv.ContainsKey("COPILOT_OTEL_OUTPUT_PATH") -and -not [string]::IsNullOrWhiteSpace($SvcEnv["COPILOT_OTEL_OUTPUT_PATH"])) {
        return $SvcEnv["COPILOT_OTEL_OUTPUT_PATH"]
    }

    return (Join-Path $RepoRoot "data\raw\traces.jsonl")
}

function Resolve-TargetEndpointAndCa {
    param(
        [string]$ExplicitEndpoint,
        [bool]$EndpointWasBound,
        [string]$ExplicitCaCertPath,
        [hashtable]$SvcEnv
    )

    $tlsCertFile = if (-not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_TLS_CERT_FILE)) {
        $env:COPILOT_OTEL_TLS_CERT_FILE
    } elseif ($SvcEnv.ContainsKey("COPILOT_OTEL_TLS_CERT_FILE")) {
        $SvcEnv["COPILOT_OTEL_TLS_CERT_FILE"]
    } else {
        ""
    }

    $resolvedEndpoint = $ExplicitEndpoint
    if (-not $EndpointWasBound) {
        $listenEp = if (-not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_LISTEN_ENDPOINT)) {
            $env:COPILOT_OTEL_LISTEN_ENDPOINT
        } elseif ($SvcEnv.ContainsKey("COPILOT_OTEL_LISTEN_ENDPOINT")) {
            $SvcEnv["COPILOT_OTEL_LISTEN_ENDPOINT"]
        } else {
            ""
        }

        if (-not [string]::IsNullOrWhiteSpace($tlsCertFile) -or -not [string]::IsNullOrWhiteSpace($listenEp)) {
            $scheme = if (-not [string]::IsNullOrWhiteSpace($tlsCertFile)) { "https" } else { "http" }
            $targetHost = "127.0.0.1"
            $targetPort = 4318
            if (-not [string]::IsNullOrWhiteSpace($listenEp)) {
                $epTrim = $listenEp.Trim()
                $lastColon = $epTrim.LastIndexOf(":")
                if ($lastColon -gt 0) {
                    $rawHost = $epTrim.Substring(0, $lastColon).Trim("[", "]")
                    $rawPort = 0
                    if ([int]::TryParse($epTrim.Substring($lastColon + 1), [ref]$rawPort) -and $rawPort -gt 0) {
                        $targetPort = $rawPort
                    }
                    if (-not [string]::IsNullOrWhiteSpace($rawHost) -and $rawHost -ne "0.0.0.0" -and $rawHost -ne "::" -and $rawHost -ne "*") {
                        $targetHost = $rawHost
                    }
                }
            }
            $resolvedEndpoint = "${scheme}://${targetHost}:${targetPort}/v1/traces"
        }
    }

    $resolvedCa = $ExplicitCaCertPath
    if ([string]::IsNullOrWhiteSpace($resolvedCa) -and $resolvedEndpoint.StartsWith("https://", [System.StringComparison]::OrdinalIgnoreCase)) {
        if (-not [string]::IsNullOrWhiteSpace($tlsCertFile)) {
            $candidateCa = Join-Path (Split-Path -Parent $tlsCertFile) "ca.crt"
            if (Test-Path -LiteralPath $candidateCa) {
                $resolvedCa = $candidateCa
            }
        }
        if ([string]::IsNullOrWhiteSpace($resolvedCa)) {
            $bundleCa = Join-Path (Join-Path (Join-Path $RepoRoot "dist") "client-setup") "copilot-otel-ca.crt"
            if (Test-Path -LiteralPath $bundleCa) {
                $resolvedCa = $bundleCa
            }
        }
    }

    return [PSCustomObject]@{
        Endpoint   = $resolvedEndpoint
        CaCertPath = $resolvedCa
    }
}

function New-RandomHex {
    param([int]$ByteCount)
    $bytes = New-Object byte[] $ByteCount
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    } finally {
        $rng.Dispose()
    }
    return ([System.BitConverter]::ToString($bytes).Replace("-", "").ToLowerInvariant())
}

function Read-LinesShared {
    param([string]$Path)

    $lines = New-Object System.Collections.Generic.List[string]
    if (-not (Test-Path -LiteralPath $Path)) {
        return $lines
    }

    $fs = [System.IO.FileStream]::new(
        $Path,
        [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::Read,
        ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
    )
    try {
        $reader = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8)
        try {
            while ($null -ne ($line = $reader.ReadLine())) {
                if (-not [string]::IsNullOrWhiteSpace($line)) {
                    $lines.Add($line)
                }
            }
        } finally {
            $reader.Dispose()
        }
    } finally {
        $fs.Dispose()
    }

    return $lines
}

$svcEnv = Get-ServiceEnvironmentMap -SvcName $ServiceName
$ResolvedOutputPath = Resolve-OutputFilePath -ExplicitPath $OutputPath -SvcEnv $svcEnv
$targetInfo = Resolve-TargetEndpointAndCa `
    -ExplicitEndpoint $Endpoint `
    -EndpointWasBound ($PSBoundParameters.ContainsKey("Endpoint")) `
    -ExplicitCaCertPath $CaCertPath `
    -SvcEnv $svcEnv
$Endpoint = $targetInfo.Endpoint
$CaCertPath = $targetInfo.CaCertPath
if (-not [string]::IsNullOrWhiteSpace($CaCertPath)) {
    if (-not (Test-Path -LiteralPath $CaCertPath)) {
        throw "CA certificate file not found: $CaCertPath"
    }
    $CaCertPath = (Resolve-Path -LiteralPath $CaCertPath).Path
}

Write-Host "[Config] OTLP Endpoint : $Endpoint"
if (-not [string]::IsNullOrWhiteSpace($CaCertPath) -and $Endpoint.StartsWith("https://", [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Host "[Config] CA Certificate: $CaCertPath"
}
Write-Host "[Config] JSONL Output  : $ResolvedOutputPath"

# Build unique trace & span identifiers
$traceId = New-RandomHex -ByteCount 16
$agentSpanId = New-RandomHex -ByteCount 8
$chatSpanId = New-RandomHex -ByteCount 8
$toolSpanId = New-RandomHex -ByteCount 8
$sessionId = "test-session-" + $traceId.Substring(0, 12)

$unixEpoch = [DateTimeOffset]::new(1970, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
$nowNs = ([DateTimeOffset]::UtcNow - $unixEpoch).Ticks * 100
$agentStartNs = ($nowNs - 3000000000).ToString()
$chatStartNs  = ($nowNs - 2500000000).ToString()
$chatEndNs    = ($nowNs - 1200000000).ToString()
$toolStartNs  = ($nowNs - 1100000000).ToString()
$toolEndNs    = ($nowNs - 400000000).ToString()
$agentEndNs   = $nowNs.ToString()

# Dummy secrets (strictly synthetic, non-functional values)
$dummyGhp        = "ghp_DummyTestToken1234567890abcdef1234"
$dummyFinePat    = "github_pat_11DUMMY000000000000000_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"
$dummyOpenAiKey  = "sk-proj-DummyOpenAiKey1234567890abcdef1234"
$dummyBearerJwt  = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.dummyPayloadForTest.dummySignature123"
$dummyAwsKey     = "AKIAIOSFODNN7DUMMY99"
$dummyPassword       = "SuperSecretDummyPass123!"
$dummyQuotedPassword = "QuotedDummySecret456!"
$dummyUrlPassword    = "UrlDummySecret789!"
$dummyStatusPassword = "StatusMsgDummyPass999!"
$dummyEventGhp       = "ghp_EventLevelDummyToken9876543210fedcba"
$dummyStatusKey      = "sk-ant-api03-DummyStatusErrorKey1234567890abcd"
$benignControl       = "task-implementation-guide-v2"
$japaneseSample      = ([char]0x65E5).ToString() + ([char]0x672C).ToString() + ([char]0x8A9E).ToString() + ([char]0x30C6).ToString() + ([char]0x30B9).ToString() + ([char]0x30C8).ToString()

$chatPromptPayload = ConvertTo-Json -InputObject @(
    @{
        role = "user"
        content = "Check auth ($japaneseSample) for $benignControl with $dummyGhp, $dummyFinePat, $dummyOpenAiKey, Authorization: Bearer $dummyBearerJwt, AWS=$dummyAwsKey, Password=$dummyPassword, ApiKey=`"$dummyQuotedPassword`", postgres://appuser:${dummyUrlPassword}@db.local:5432/app"
    }
) -Compress

$toolDefsPayload = ConvertTo-Json -InputObject @(
    @{
        type = "function"
        name = "run_in_terminal"
        description = "Large tool schema that MUST be stripped by OTel Collector"
        parameters = @{ type = "object"; properties = @{ command = @{ type = "string" } } }
    }
) -Compress -Depth 5

$otlpPayload = @{
    resourceSpans = @(
        @{
            resource = @{
                attributes = @(
                    @{ key = "service.name"; value = @{ stringValue = "github.copilot.chat" } }
                    @{ key = "service.version"; value = @{ stringValue = "0.0.0-test" } }
                )
            }
            scopeSpans = @(
                @{
                    scope = @{ name = "copilot-telemetry-advisor-test" }
                    spans = @(
                        # 1. Parent span: invoke_agent (intentionally carries rolled-up token attrs to model real Copilot spans)
                        @{
                            traceId = $traceId
                            spanId = $agentSpanId
                            name = "invoke_agent"
                            kind = 1
                            startTimeUnixNano = $agentStartNs
                            endTimeUnixNano = $agentEndNs
                            attributes = @(
                                @{ key = "gen_ai.operation.name"; value = @{ stringValue = "invoke_agent" } }
                                @{ key = "gen_ai.conversation.id"; value = @{ stringValue = $sessionId } }
                                @{ key = "gen_ai.usage.input_tokens"; value = @{ intValue = "12000" } }
                                @{ key = "gen_ai.usage.output_tokens"; value = @{ intValue = "350" } }
                                @{ key = "gen_ai.tool.definitions"; value = @{ stringValue = $toolDefsPayload } }
                            )
                            status = @{ code = 1 }
                        }
                        # 2. Child span: chat (metrics source of truth)
                        @{
                            traceId = $traceId
                            spanId = $chatSpanId
                            parentSpanId = $agentSpanId
                            name = "chat claude-sonnet-4"
                            kind = 3
                            startTimeUnixNano = $chatStartNs
                            endTimeUnixNano = $chatEndNs
                            attributes = @(
                                @{ key = "gen_ai.operation.name"; value = @{ stringValue = "chat" } }
                                @{ key = "gen_ai.conversation.id"; value = @{ stringValue = $sessionId } }
                                @{ key = "gen_ai.provider.name"; value = @{ stringValue = "github_copilot" } }
                                @{ key = "gen_ai.request.model"; value = @{ stringValue = "claude-sonnet-4" } }
                                @{ key = "gen_ai.response.model"; value = @{ stringValue = "claude-sonnet-4" } }
                                @{ key = "gen_ai.usage.input_tokens"; value = @{ intValue = "12000" } }
                                @{ key = "gen_ai.usage.output_tokens"; value = @{ intValue = "350" } }
                                @{ key = "gen_ai.usage.cache_read.input_tokens"; value = @{ intValue = "9600" } }
                                @{ key = "gen_ai.tool.definitions"; value = @{ stringValue = $toolDefsPayload } }
                                @{ key = "gen_ai.input.messages"; value = @{ stringValue = $chatPromptPayload } }
                                @{ key = "gen_ai.output.messages"; value = @{ stringValue = '[{"role":"assistant","content":"Done"}]' } }
                            )
                            events = @(
                                @{
                                    timeUnixNano = $chatStartNs
                                    name = "gen_ai.content.prompt"
                                    attributes = @(
                                        @{ key = "gen_ai.prompt"; value = @{ stringValue = "Event payload containing $dummyEventGhp" } }
                                        @{ key = "gen_ai.tool.definitions"; value = @{ stringValue = $toolDefsPayload } }
                                    )
                                }
                            )
                            status = @{ code = 1 }
                        }
                        # 3. Child span: execute_tool with secret in arguments and error status.message
                        @{
                            traceId = $traceId
                            spanId = $toolSpanId
                            parentSpanId = $agentSpanId
                            name = "execute_tool run_in_terminal"
                            kind = 1
                            startTimeUnixNano = $toolStartNs
                            endTimeUnixNano = $toolEndNs
                            attributes = @(
                                @{ key = "gen_ai.operation.name"; value = @{ stringValue = "execute_tool" } }
                                @{ key = "gen_ai.conversation.id"; value = @{ stringValue = $sessionId } }
                                @{ key = "gen_ai.tool.name"; value = @{ stringValue = "run_in_terminal" } }
                                @{ key = "gen_ai.tool.call.id"; value = @{ stringValue = "call_test_001" } }
                                @{ key = "gen_ai.tool.call.arguments"; value = @{ stringValue = "{`"command`":`"curl -H 'Authorization: Bearer $dummyBearerJwt' https://example.local`"}" } }
                            )
                            status = @{
                                code = 2
                                message = "Command failed while using key $dummyStatusKey and Password=$dummyStatusPassword"
                            }
                        }
                    )
                }
            )
        }
    )
}

$jsonBody = $otlpPayload | ConvertTo-Json -Depth 15 -Compress
$utf8Bytes = [System.Text.Encoding]::UTF8.GetBytes($jsonBody)

Write-Host "[Send] Sending synthetic OTLP trace (traceId=$traceId) to $Endpoint ..."
try {
    $null = [CopilotOtlpTestHttpClient]::PostOtlpJson($Endpoint, $utf8Bytes, $CaCertPath)
    Write-Host "[Send] HTTP POST succeeded." -ForegroundColor Green
} catch {
    Write-Host "[FAIL] Failed to send OTLP trace to $Endpoint." -ForegroundColor Red
    Write-Host "       Ensure otelcol-contrib is running (Windows Service 'CopilotOtelCollector' or foreground)." -ForegroundColor Yellow
    if ($Endpoint.StartsWith("https://", [System.StringComparison]::OrdinalIgnoreCase)) {
        Write-Host "       For Direct TLS, also verify server certificate SAN, Windows Firewall, and -CaCertPath." -ForegroundColor Yellow
    }
    Write-Host "       Error: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

# Wait for batch + file exporter flush
Write-Host "[Wait] Waiting up to ${WaitSeconds}s for traceId to appear in $ResolvedOutputPath ..."
$matchedLines = New-Object System.Collections.Generic.List[string]
$spans = @()
$deadline = (Get-Date).AddSeconds($WaitSeconds)

while ((Get-Date) -lt $deadline) {
    $matchedLines.Clear()
    $candidateSpans = @()
    $allLines = Read-LinesShared -Path $ResolvedOutputPath
    foreach ($line in $allLines) {
        if ($line.IndexOf($traceId, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $matchedLines.Add($line)
            try {
                $parsedLine = $line | ConvertFrom-Json
                foreach ($rs in $parsedLine.resourceSpans) {
                    foreach ($ss in $rs.scopeSpans) {
                        foreach ($sp in $ss.spans) {
                            if ($sp.traceId -ieq $traceId) {
                                $candidateSpans += $sp
                            }
                        }
                    }
                }
            } catch {
                # Ignore partial line during flush; retry on next poll
            }
        }
    }
    $spans = $candidateSpans
    if ($spans.Count -ge 3) {
        break
    }
    Start-Sleep -Milliseconds 500
}

$failures = New-Object System.Collections.Generic.List[string]

function Assert-Condition {
    param([bool]$Condition, [string]$Label)
    if ($Condition) {
        Write-Host "  [PASS] $Label" -ForegroundColor Green
    } else {
        Write-Host "  [FAIL] $Label" -ForegroundColor Red
        $failures.Add($Label)
    }
}

Write-Host ""
Write-Host "=== Verification Results ==="

Assert-Condition ($matchedLines.Count -gt 0) "Trace ($traceId) written to JSONL ($ResolvedOutputPath)"

if ($matchedLines.Count -gt 0) {
    $combined = ($matchedLines -join "`n")

    # 1. No raw secrets anywhere in JSONL
    $forbiddenSecrets = @(
        @{ Name = "GitHub classic PAT (ghp_)"; Value = $dummyGhp }
        @{ Name = "GitHub fine-grained PAT (github_pat_)"; Value = $dummyFinePat }
        @{ Name = "OpenAI API key (sk-proj-)"; Value = $dummyOpenAiKey }
        @{ Name = "Bearer JWT token"; Value = $dummyBearerJwt }
        @{ Name = "AWS Access Key ID (AKIA...)"; Value = $dummyAwsKey }
        @{ Name = "Connection string password"; Value = $dummyPassword }
        @{ Name = "Quoted secret value (ApiKey=...)"; Value = $dummyQuotedPassword }
        @{ Name = "URL credential password"; Value = $dummyUrlPassword }
        @{ Name = "SpanEvent secret (ghp_)"; Value = $dummyEventGhp }
        @{ Name = "Span status.message secret (sk-ant-)"; Value = $dummyStatusKey }
        @{ Name = "Span status.message password"; Value = $dummyStatusPassword }
    )

    foreach ($secret in $forbiddenSecrets) {
        $notFound = ($combined.IndexOf($secret.Value, [System.StringComparison]::Ordinal) -lt 0)
        Assert-Condition $notFound "Raw secret absent: $($secret.Name)"
    }

    # 2. [REDACTED] present in attributes, events, and status message
    Assert-Condition ($spans.Count -eq 3) "All 3 spans (invoke_agent, chat, execute_tool) captured"

    $chatSpan = $spans | Where-Object { $_.spanId -eq $chatSpanId } | Select-Object -First 1
    $toolSpan = $spans | Where-Object { $_.spanId -eq $toolSpanId } | Select-Object -First 1

    function Get-AttrStringOrInt {
        param($Attributes, [string]$Key, [string]$PropName)
        if ($null -eq $Attributes) { return $null }
        $attr = $Attributes | Where-Object { $_.key -eq $Key } | Select-Object -First 1
        if ($null -eq $attr -or $null -eq $attr.value) { return $null }
        if ($attr.value.PSObject.Properties.Name -contains $PropName) {
            return $attr.value.$PropName
        }
        return $null
    }

    $chatInputAttr = if ($null -ne $chatSpan) { Get-AttrStringOrInt $chatSpan.attributes "gen_ai.input.messages" "stringValue" } else { $null }
    $eventPromptAttr = if ($null -ne $chatSpan -and $chatSpan.PSObject.Properties.Name -contains "events" -and $null -ne $chatSpan.events -and $chatSpan.events.Count -gt 0) {
        Get-AttrStringOrInt $chatSpan.events[0].attributes "gen_ai.prompt" "stringValue"
    } else {
        $null
    }
    $toolStatusMsg = if ($null -ne $toolSpan -and $null -ne $toolSpan.status -and $toolSpan.status.PSObject.Properties.Name -contains "message") { $toolSpan.status.message } else { $null }

    Assert-Condition ($null -ne $chatInputAttr -and $chatInputAttr.Contains("[REDACTED]")) "Span attribute contains [REDACTED]"
    Assert-Condition ($null -ne $eventPromptAttr -and $eventPromptAttr.Contains("[REDACTED]")) "SpanEvent attribute contains [REDACTED]"
    Assert-Condition ($null -ne $toolStatusMsg -and $toolStatusMsg.Contains("[REDACTED]")) "Span status.message contains [REDACTED]"

    # 3. gen_ai.tool.definitions completely removed
    Assert-Condition ($combined.IndexOf("gen_ai.tool.definitions", [System.StringComparison]::Ordinal) -lt 0) "Attribute 'gen_ai.tool.definitions' stripped from all spans and events"

    # 4. No false-positive masking on benign control string and Japanese UTF-8 preserved
    Assert-Condition ($null -ne $chatInputAttr -and $chatInputAttr.Contains($benignControl)) "Benign string '$benignControl' preserved (no sk- false positive)"
    Assert-Condition ($null -ne $chatInputAttr -and $chatInputAttr.Contains($japaneseSample)) "Japanese UTF-8 content preserved cleanly"

    # 5. Token usage metrics preserved for Phase 2 aggregation
    $inputTok = if ($null -ne $chatSpan) { Get-AttrStringOrInt $chatSpan.attributes "gen_ai.usage.input_tokens" "intValue" } else { $null }
    $cacheReadTok = if ($null -ne $chatSpan) { Get-AttrStringOrInt $chatSpan.attributes "gen_ai.usage.cache_read.input_tokens" "intValue" } else { $null }
    $opName = if ($null -ne $chatSpan) { Get-AttrStringOrInt $chatSpan.attributes "gen_ai.operation.name" "stringValue" } else { $null }

    Assert-Condition ($opName -eq "chat" -and "$inputTok" -eq "12000" -and "$cacheReadTok" -eq "9600") "Chat span metrics preserved (operation=chat, input=12000, cache_read=9600)"
}

Write-Host ""
if ($failures.Count -eq 0) {
    Write-Host "[SUCCESS] All Phase 1 OTLP ingestion and masking checks passed!" -ForegroundColor Green
    exit 0
} else {
    Write-Host "[FAILURE] $($failures.Count) check(s) failed." -ForegroundColor Red
    exit 1
}
