<#
.SYNOPSIS
    Sends a synthetic GitHub Copilot OTLP/HTTP or OTLP/HTTPS trace containing dummy secrets and
    gen_ai.tool.definitions and verifies that otelcol-contrib masks all secrets to [REDACTED]
    and strips gen_ai.tool.definitions in the output JSONL.

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
    Never disables TLS certificate validation (-SkipCertificateCheck / curl -k are never used).
    For HTTPS endpoints:
      - Without -CaCertPath: verifies the server certificate against the Windows OS trust store
        (e.g. Cert:\CurrentUser\Root after running scripts\client\setup-copilot-otel.ps1).
      - With -CaCertPath: verifies the server certificate strictly against the given ca.pem via
        curl.exe --cacert (useful for self-contained verification on the server itself).
    Automatically resolves the JSONL output path from:
      1. -OutputPath parameter (if explicitly provided)
      2. $env:COPILOT_OTEL_OUTPUT_PATH
      3. Windows Service 'CopilotOtelCollector' registry Environment setting (if installed)
      4. Default <repo>\data\raw\traces.jsonl

.EXAMPLE
    # Local HTTP test
    .\scripts\test-otlp.ps1

.EXAMPLE
    # Server-local self-contained HTTPS test (strict verification against ca.pem)
    .\scripts\test-otlp.ps1 -Endpoint "https://localhost:4318/v1/traces" -CaCertPath ".\certs\ca.pem"

.EXAMPLE
    # Client PC remote HTTPS test (uses Cert:\CurrentUser\Root, skips local JSONL check)
    .\scripts\test-otlp.ps1 -Endpoint "https://copilot-otel.internal:4318/v1/traces" -SkipOutputCheck
#>
[CmdletBinding()]
param(
    [string]$Endpoint = "http://127.0.0.1:4318/v1/traces",
    [string]$OutputPath = "",
    [string]$ServiceName = "CopilotOtelCollector",
    [int]$WaitSeconds = 8,
    [string]$CaCertPath = "",
    [switch]$SkipOutputCheck
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Ensure TLS 1.2 on Windows PowerShell 5.1
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
    # Managed by OS on newer runtimes
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

function Resolve-OutputFilePath {
    param([string]$ExplicitPath, [string]$SvcName)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        return $ExplicitPath
    }
    if (-not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_OUTPUT_PATH)) {
        return $env:COPILOT_OTEL_OUTPUT_PATH
    }

    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$SvcName"
    if (Test-Path -LiteralPath $regPath) {
        try {
            $envValues = (Get-ItemProperty -Path $regPath -Name "Environment" -ErrorAction SilentlyContinue).Environment
            if ($null -ne $envValues) {
                foreach ($entry in $envValues) {
                    if ($entry -like "COPILOT_OTEL_OUTPUT_PATH=*") {
                        return $entry.Substring("COPILOT_OTEL_OUTPUT_PATH=".Length)
                    }
                }
            }
        } catch {
            # Fall back to default path
        }
    }

    return (Join-Path $RepoRoot "data\raw\traces.jsonl")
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

$isHttps = ($Endpoint -match "(?i)^https://")
$ResolvedCaCertPath = ""
if (-not [string]::IsNullOrWhiteSpace($CaCertPath)) {
    if (-not $isHttps) {
        Write-Warning "-CaCertPath was specified for a non-HTTPS endpoint ($Endpoint); ignoring -CaCertPath."
    } else {
        if (-not (Test-Path -LiteralPath $CaCertPath)) {
            throw "CA certificate file not found: $CaCertPath"
        }
        $ResolvedCaCertPath = (Resolve-Path -LiteralPath $CaCertPath).Path
        $caHead = Get-Content -LiteralPath $ResolvedCaCertPath -Raw -Encoding UTF8
        if ($caHead -match "-----BEGIN[^-\r\n]*PRIVATE\s+KEY-----") {
            throw "Refusing to use private key as -CaCertPath: $ResolvedCaCertPath"
        }
        if ($caHead.IndexOf("-----BEGIN CERTIFICATE-----", [System.StringComparison]::Ordinal) -lt 0) {
            throw "Invalid PEM CA certificate at -CaCertPath: $ResolvedCaCertPath"
        }
    }
}

$ResolvedOutputPath = Resolve-OutputFilePath -ExplicitPath $OutputPath -SvcName $ServiceName
Write-Host "[Config] OTLP Endpoint : $Endpoint"
if ($isHttps) {
    if (-not [string]::IsNullOrWhiteSpace($ResolvedCaCertPath)) {
        Write-Host "[Config] TLS Verify    : Strict PEM CA ($ResolvedCaCertPath)"
    } else {
        Write-Host "[Config] TLS Verify    : Strict OS Certificate Store (Cert:\CurrentUser\Root / LocalMachine\Root)"
    }
}
if ($SkipOutputCheck) {
    Write-Host "[Config] JSONL Output  : (skipped via -SkipOutputCheck)"
} else {
    Write-Host "[Config] JSONL Output  : $ResolvedOutputPath"
}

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
$dummyAzureSasSig    = "DummyAzureSasSig1234567890abcdef%2B%3D"
$dummyStatusPassword = "StatusMsgDummyPass999!"
$dummyEventGhp       = "ghp_EventLevelDummyToken9876543210fedcba"
$dummyStatusKey      = "sk-ant-api03-DummyStatusErrorKey1234567890abcd"
$benignControl       = "task-implementation-guide-v2"
$japaneseSample      = ([char]0x65E5).ToString() + ([char]0x672C).ToString() + ([char]0x8A9E).ToString() + ([char]0x30C6).ToString() + ([char]0x30B9).ToString() + ([char]0x30C8).ToString()

$chatPromptPayload = ConvertTo-Json -InputObject @(
    @{
        role = "user"
        content = "Check auth ($japaneseSample) for $benignControl with $dummyGhp, $dummyFinePat, $dummyOpenAiKey, Authorization: Bearer $dummyBearerJwt, AWS=$dummyAwsKey, Password=$dummyPassword, ApiKey=`"$dummyQuotedPassword`", postgres://appuser:${dummyUrlPassword}@db.local:5432/app, https://acct.blob.core.windows.net/c/b?sv=2022-11-02&sig=${dummyAzureSasSig}&se=2026-12-31"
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
    if ($isHttps -and (-not [string]::IsNullOrWhiteSpace($ResolvedCaCertPath))) {
        # Strict TLS handshake & SAN verification against explicit ca.pem (never uses -k / --insecure)
        $curlCmd = Get-Command "curl.exe" -ErrorAction SilentlyContinue
        if ($null -eq $curlCmd) {
            throw "curl.exe was not found. Import '$ResolvedCaCertPath' into Cert:\CurrentUser\Root (via scripts\client\setup-copilot-otel.ps1) and re-run without -CaCertPath."
        }
        $tmpPayload = Join-Path ([System.IO.Path]::GetTempPath()) ("cta-otlp-" + [Guid]::NewGuid().ToString("N") + ".json")
        $tmpResp = Join-Path ([System.IO.Path]::GetTempPath()) ("cta-resp-" + [Guid]::NewGuid().ToString("N") + ".txt")
        try {
            [System.IO.File]::WriteAllBytes($tmpPayload, $utf8Bytes)
            $curlOut = & $curlCmd.Source -sS --max-time 10 --cacert $ResolvedCaCertPath `
                -X POST -H "Content-Type: application/json; charset=utf-8" `
                --data-binary "@$tmpPayload" `
                -o $tmpResp -w "%{http_code}" $Endpoint 2>&1
            $httpCode = ("$curlOut").Trim()
            if ($LASTEXITCODE -ne 0 -or ($httpCode -notmatch "^2\d\d$")) {
                $respBody = if (Test-Path -LiteralPath $tmpResp) { (Get-Content -LiteralPath $tmpResp -Raw -ErrorAction SilentlyContinue) } else { "" }
                throw "curl.exe HTTPS POST failed (exit=$LASTEXITCODE, status=$httpCode): $respBody"
            }
            Write-Host "[Send] HTTPS POST succeeded with strict CA verification (HTTP $httpCode)." -ForegroundColor Green
        } finally {
            Remove-Item -LiteralPath $tmpPayload -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $tmpResp -Force -ErrorAction SilentlyContinue
        }
    } else {
        # Uses Windows OS certificate store for HTTPS (strict TLS validation; never uses -SkipCertificateCheck)
        $null = Invoke-RestMethod `
            -Uri $Endpoint `
            -Method Post `
            -Body $utf8Bytes `
            -ContentType "application/json; charset=utf-8" `
            -TimeoutSec 10
        if ($isHttps) {
            Write-Host "[Send] HTTPS POST succeeded with strict OS certificate validation." -ForegroundColor Green
        } else {
            Write-Host "[Send] HTTP POST succeeded." -ForegroundColor Green
        }
    }
} catch {
    Write-Host "[FAIL] Failed to send OTLP trace to $Endpoint." -ForegroundColor Red
    Write-Host "       Ensure otelcol-contrib is running (Windows Service 'CopilotOtelCollector' or foreground)." -ForegroundColor Yellow
    if ($isHttps) {
        Write-Host "       For HTTPS: confirm the server certificate SAN includes the target host/IP and the CA is trusted." -ForegroundColor Yellow
    }
    Write-Host "       Error: $_" -ForegroundColor Red
    exit 1
}

if ($SkipOutputCheck) {
    Write-Host ""
    Write-Host "[SUCCESS] OTLP transmission passed (traceId=$traceId). Local JSONL verification skipped (-SkipOutputCheck)." -ForegroundColor Green
    Write-Host "          To verify masking on the server, inspect traces.jsonl for traceId '$traceId'." -ForegroundColor Cyan
    exit 0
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
        @{ Name = "Azure SAS signature (sig=...)"; Value = $dummyAzureSasSig }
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
