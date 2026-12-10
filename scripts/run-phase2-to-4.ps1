<#
.SYNOPSIS
    Runs the complete Phase 2 -> Phase 3 -> Phase 4 telemetry pipeline in a single
    batch execution with a single build step.

.DESCRIPTION
    Executes Phases 2, 3, and 4 end-to-end:
      1. Build CopilotTelemetryAdvisor.Cli once (unless -NoBuild or -ExePath is specified).
      2. Phase 2 (`ingest` + optional `--purge-expired` + `analyze`):
         - Incrementally ingest OTel Collector JSONL (.jsonl / .jsonl.gz) into SQLite (idempotent).
         - Auto-purge records older than retention period (enabled by default; skip with -SkipPurge).
         - Aggregate chat-span metrics (excluding invoke_agent double counting), compute
           token-weighted cache hit rates, extract cross-session recurring errors / observed
           assets / inefficient sessions, compare against previous baseline (--baseline auto by
           default; disable with -NoBaseline), and write analysis-*.json + summary-*.md.
      3. Phase 3 (`advise`):
         - Scan target repository Copilot assets (.github/, SKILL.md, agents, prompts) for
           bloat, overlap, and dormant skills, and generate AI improvement advice (advice-*.md).
         - Supports -TwoStage (2-stage LLM audit -> remediation), -DryRunPrompt (no LLM API call),
           and -SkipAdvise (skip LLM generation).
      4. Phase 4A (`report` via `weekly --html-out`):
         - Generate a privacy-safe offline single-file HTML team report (team-report-*.html)
           embedding the newly generated AI advice Markdown (unless -SkipHtmlReport or -NoAdvice).
      5. DB Health (`stats`):
         - Print updated SQLite database size, WAL status, and totals (unless -SkipStats).
      6. Phase 4B (optional `-OpenHtml` / `-Serve`):
         - Optionally open the generated HTML report in the default browser (-OpenHtml).
         - Optionally start the local Read-Only ASP.NET Core Web UI (-Serve), with optional
           HTTPS TLS 1.3 via -WebTlsCert / -WebTlsKey (or -UseCollectorTlsCert).

    Compatible with Windows PowerShell 5.1 and PowerShell 7+.

.EXAMPLE
    # Standard Phase 2 -> 3 -> 4 end-to-end run (last 7 days, baseline auto, HTML report)
    .\scripts\run-phase2-to-4.bat

.EXAMPLE
    # Target a specific repository using 2-stage LLM advice (Asset Audit -> Telemetry Remediation)
    .\scripts\run-phase2-to-4.bat -RepoDir "C:\work\my-app" -TwoStage -OpenHtml

.EXAMPLE
    # Dry-run Phase 3 prompt preview (no LLM API key needed) + generate Phase 4 HTML report
    .\scripts\run-phase2-to-4.bat -RepoDir "C:\work\my-app" -DryRunPrompt -TwoStage

.EXAMPLE
    # Run Phase 2-4 batch and then launch Phase 4 Read-Only Web UI over HTTPS (TLS 1.3)
    .\scripts\run-phase2-to-4.ps1 -RepoDir "C:\work\my-app" -Serve -OpenBrowser -UseCollectorTlsCert

.EXAMPLE
    # Scheduled weekly run with published binary, VACUUM, and UTF-8 log file
    .\scripts\run-phase2-to-4.bat -ExePath "C:\ProgramData\copilot-telemetry-advisor\bin\CopilotTelemetryAdvisor.Cli.exe" -RepoDir "C:\work\my-app" -TwoStage -Vacuum -LogFile "C:\ProgramData\copilot-telemetry-advisor\logs\phase2-to-4.log"
#>
[CmdletBinding()]
param(
    # --- Phase 2: Ingest / Purge / Analyze ---
    [string]$RawDir = "",
    [string]$DbPath = "",
    [string]$OutDir = "",
    [int]$Days = 0,
    [string]$From = "",
    [string]$To = "",
    [double]$TopPercent = 0,
    [string]$Baseline = "auto",
    [switch]$NoBaseline,
    [int]$RetentionDays = 0,
    [switch]$SkipPurge,
    [switch]$Vacuum,
    [switch]$SkipStats,

    # --- Phase 3: AI Advice ---
    [string]$RepoDir = "",
    [string]$AdviceOut = "",
    [string]$Provider = "",
    [string]$Model = "",
    [switch]$TwoStage,
    [ValidateSet("", "SingleStage", "TwoStage")]
    [string]$AdviceMode = "",
    [int]$MaxPromptChars = 0,
    [switch]$DryRunPrompt,
    [switch]$SkipAdvise,

    # --- Phase 4A: Offline Team HTML Report ---
    [string]$HtmlOut = "",
    [switch]$SkipHtmlReport,
    [string]$AdvicePath = "",
    [switch]$NoAdvice,
    [switch]$OpenHtml,

    # --- Phase 4B: Local Read-Only Web UI (optional, supports HTTPS TLS 1.3) ---
    [switch]$Serve,
    [string]$ServeHost = "127.0.0.1",
    [int]$ServePort = 5000,
    [switch]$OpenBrowser,
    [string]$WebTlsCert = "",
    [string]$WebTlsKey = "",
    [ValidateSet("1.2", "1.3")]
    [string]$WebTlsMinVersion = "1.3",
    [switch]$UseCollectorTlsCert,

    # --- Build / Runtime / Logging ---
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$ExePath = "",
    [switch]$NoBuild,
    [string]$ServiceName = "CopilotOtelCollector",
    [string]$LogFile = "",
    [switch]$PauseOnExit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$CliProject = Join-Path (Join-Path $RepoRoot "src") (Join-Path "CopilotTelemetryAdvisor.Cli" "CopilotTelemetryAdvisor.Cli.csproj")

function Get-DotEnvMap {
    param([string]$RootDir)

    $map = @{}
    $dotEnvPath = Join-Path $RootDir ".env"
    if (-not (Test-Path -LiteralPath $dotEnvPath)) {
        return $map
    }

    foreach ($rawLine in (Get-Content -LiteralPath $dotEnvPath -Encoding UTF8)) {
        $line = $rawLine.Trim()
        if ([string]::IsNullOrEmpty($line) -or $line.StartsWith("#")) {
            continue
        }
        if ($line.StartsWith("export ", [System.StringComparison]::OrdinalIgnoreCase)) {
            $line = $line.Substring(7).TrimStart()
        }
        $eq = $line.IndexOf("=")
        if ($eq -le 0) {
            continue
        }
        $key = $line.Substring(0, $eq).Trim()
        $val = $line.Substring($eq + 1).Trim().Trim('"', "'")
        if (-not [string]::IsNullOrWhiteSpace($key)) {
            $map[$key] = $val
        }
    }

    return $map
}

function Get-ServiceEnvironmentMap {
    param([string]$SvcName)

    $map = @{}
    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$SvcName"
    if (-not (Test-Path -LiteralPath $regPath)) {
        return $map
    }

    try {
        $envValues = (Get-ItemProperty -LiteralPath $regPath -Name "Environment" -ErrorAction SilentlyContinue).Environment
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
        # Ignore registry access errors
    }

    return $map
}

function Resolve-ServiceRawDirFallback {
    param([string]$RootDir, [hashtable]$DotEnv, [hashtable]$SvcEnv)

    if (-not [string]::IsNullOrWhiteSpace($env:CTA_RAW_DIR) -or -not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_OUTPUT_PATH)) {
        return ""
    }
    foreach ($k in @("CTA_RAW_DIR", "COPILOT_OTEL_OUTPUT_PATH", "CTA__Storage__RawDir")) {
        foreach ($dk in $DotEnv.Keys) {
            if ($dk -ieq $k -and -not [string]::IsNullOrWhiteSpace($DotEnv[$dk])) {
                return ""
            }
        }
    }

    $defaultRawDir = Join-Path (Join-Path $RootDir "data") "raw"
    if (Test-Path -LiteralPath $defaultRawDir) {
        $existingFiles = @(Get-ChildItem -LiteralPath $defaultRawDir -File -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -like "*.jsonl" -or $_.Name -like "*.jsonl.gz"
        })
        if ($existingFiles.Count -gt 0) {
            return ""
        }
    }

    if ($SvcEnv.ContainsKey("COPILOT_OTEL_OUTPUT_PATH") -and -not [string]::IsNullOrWhiteSpace($SvcEnv["COPILOT_OTEL_OUTPUT_PATH"])) {
        $parent = Split-Path -Parent $SvcEnv["COPILOT_OTEL_OUTPUT_PATH"]
        if (-not [string]::IsNullOrWhiteSpace($parent) -and (Test-Path -LiteralPath $parent)) {
            return $parent
        }
    }

    return ""
}

function Resolve-EffectiveOutputDir {
    param([string]$ExplicitOutDir, [string]$RootDir, [hashtable]$DotEnv)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitOutDir)) {
        return $ExplicitOutDir
    }
    if (-not [string]::IsNullOrWhiteSpace($env:CTA_OUTPUT_DIR)) {
        return $env:CTA_OUTPUT_DIR
    }
    if (-not [string]::IsNullOrWhiteSpace($env:CTA__Storage__OutputDir)) {
        return $env:CTA__Storage__OutputDir
    }
    foreach ($k in @("CTA_OUTPUT_DIR", "CTA__Storage__OutputDir")) {
        foreach ($dk in $DotEnv.Keys) {
            if ($dk -ieq $k -and -not [string]::IsNullOrWhiteSpace($DotEnv[$dk])) {
                return $DotEnv[$dk]
            }
        }
    }
    return (Join-Path $RootDir "output")
}

function Resolve-CollectorTlsCertPair {
    param([hashtable]$SvcEnv)

    $cert = if (-not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_TLS_CERT_FILE)) {
        $env:COPILOT_OTEL_TLS_CERT_FILE
    } elseif ($SvcEnv.ContainsKey("COPILOT_OTEL_TLS_CERT_FILE")) {
        $SvcEnv["COPILOT_OTEL_TLS_CERT_FILE"]
    } else {
        "C:\ProgramData\copilot-telemetry-advisor\certs\server.crt"
    }

    $key = if (-not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_TLS_KEY_FILE)) {
        $env:COPILOT_OTEL_TLS_KEY_FILE
    } elseif ($SvcEnv.ContainsKey("COPILOT_OTEL_TLS_KEY_FILE")) {
        $SvcEnv["COPILOT_OTEL_TLS_KEY_FILE"]
    } else {
        "C:\ProgramData\copilot-telemetry-advisor\certs\server.key"
    }

    if (-not (Test-Path -LiteralPath $cert) -or -not (Test-Path -LiteralPath $key)) {
        throw "Collector TLS certificate/key pair not found (cert='$cert', key='$key'). Run setup-server-tls.bat first or specify -WebTlsCert and -WebTlsKey explicitly."
    }

    return [PSCustomObject]@{
        CertPath = (Resolve-Path -LiteralPath $cert).Path
        KeyPath  = (Resolve-Path -LiteralPath $key).Path
    }
}

function Invoke-ExternalStep {
    param(
        [string]$StepName,
        [string]$Command,
        [string[]]$Arguments,
        [string]$OutLogFile
    )

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $writer = $null
    try {
        if (-not [string]::IsNullOrWhiteSpace($OutLogFile)) {
            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
            $writer = New-Object System.IO.StreamWriter($OutLogFile, $true, $utf8NoBom)
            & $Command @Arguments 2>&1 | ForEach-Object {
                $line = if ($_ -is [System.Management.Automation.ErrorRecord]) { $_.ToString() } else { "$_" }
                Write-Output $line
                $writer.WriteLine($line)
            }
        } else {
            & $Command @Arguments
        }
        $code = $LASTEXITCODE
    } finally {
        if ($null -ne $writer) {
            $writer.Dispose()
        }
        $ErrorActionPreference = $prevEap
    }

    if ($code -ne 0) {
        throw "$StepName failed with exit code $code."
    }
}

function Invoke-CliStep {
    param(
        [string]$StepName,
        [string]$Executable,
        [string]$ProjectFile,
        [string]$ConfigName,
        [string[]]$CliArgs,
        [string]$OutLogFile
    )

    if (-not [string]::IsNullOrWhiteSpace($Executable)) {
        Invoke-ExternalStep -StepName $StepName -Command $Executable -Arguments $CliArgs -OutLogFile $OutLogFile
    } else {
        $dotnetArgs = @("run", "--no-build", "-c", $ConfigName, "--project", $ProjectFile, "--") + $CliArgs
        Invoke-ExternalStep -StepName $StepName -Command "dotnet" -Arguments $dotnetArgs -OutLogFile $OutLogFile
    }
}

function Append-Utf8Line {
    param([string]$FilePath, [string]$Line, [bool]$Overwrite = $false)

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $writer = New-Object System.IO.StreamWriter($FilePath, (-not $Overwrite), $utf8NoBom)
    try {
        $writer.WriteLine($Line)
    } finally {
        $writer.Dispose()
    }
}

function Write-InfoLine {
    param([string]$Message, [string]$OutLogFile)

    Write-Output $Message
    if (-not [string]::IsNullOrWhiteSpace($OutLogFile)) {
        Append-Utf8Line -FilePath $OutLogFile -Line $Message
    }
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$exitCode = 0

Push-Location -LiteralPath $RepoRoot
try {
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        $logParent = Split-Path -Parent $LogFile
        if (-not [string]::IsNullOrWhiteSpace($logParent)) {
            New-Item -ItemType Directory -Force -Path $logParent | Out-Null
        }
        $header = "=== Phase 2-4 Batch Started at $((Get-Date).ToString('yyyy-MM-dd HH:mm:ss zzz')) ==="
        Append-Utf8Line -FilePath $LogFile -Line $header -Overwrite $true
    }

    # --- Up-front parameter validation ---
    if ($NoBaseline -and $PSBoundParameters.ContainsKey("Baseline") -and -not [string]::IsNullOrWhiteSpace($Baseline)) {
        throw "Cannot specify both -NoBaseline and -Baseline."
    }
    if ($TwoStage -and $AdviceMode -eq "SingleStage") {
        throw "Cannot specify -TwoStage together with -AdviceMode SingleStage."
    }
    if ($SkipHtmlReport -and -not [string]::IsNullOrWhiteSpace($HtmlOut)) {
        throw "Cannot specify both -SkipHtmlReport and -HtmlOut."
    }
    if ($SkipHtmlReport -and $OpenHtml) {
        throw "Cannot specify both -SkipHtmlReport and -OpenHtml."
    }
    if ($NoAdvice -and -not [string]::IsNullOrWhiteSpace($AdvicePath)) {
        throw "Cannot specify both -NoAdvice and -AdvicePath."
    }
    $hasWebCert = -not [string]::IsNullOrWhiteSpace($WebTlsCert)
    $hasWebKey = -not [string]::IsNullOrWhiteSpace($WebTlsKey)
    if ($hasWebCert -ne $hasWebKey) {
        throw "Both -WebTlsCert and -WebTlsKey must be specified together to enable HTTPS on Web UI."
    }
    if ($UseCollectorTlsCert -and ($hasWebCert -or $hasWebKey)) {
        throw "Cannot specify -UseCollectorTlsCert together with -WebTlsCert / -WebTlsKey."
    }
    if ($ServePort -lt 1 -or $ServePort -gt 65535) {
        throw "-ServePort must be an integer between 1 and 65535."
    }

    if (-not [string]::IsNullOrWhiteSpace($ExePath)) {
        if (-not (Test-Path -LiteralPath $ExePath)) {
            throw "Executable not found at -ExePath '$ExePath'."
        }
    } else {
        if (-not (Test-Path -LiteralPath $CliProject)) {
            throw "CLI project file not found at '$CliProject'."
        }
        $dotnetCmd = Get-Command "dotnet" -ErrorAction SilentlyContinue
        if ($null -eq $dotnetCmd) {
            throw "'dotnet' command was not found in PATH. Install .NET 10 SDK or specify -ExePath."
        }
    }

    if ($SkipPurge -and $Vacuum) {
        Write-Warning "-Vacuum is ignored because -SkipPurge was specified."
    }
    if ($SkipPurge -and $RetentionDays -gt 0) {
        Write-Warning "-RetentionDays is ignored because -SkipPurge was specified."
    }
    if ($SkipAdvise -and $DryRunPrompt) {
        Write-Warning "-DryRunPrompt is ignored because -SkipAdvise was specified."
    }

    $dotEnvMap = Get-DotEnvMap -RootDir $RepoRoot
    $svcEnvMap = Get-ServiceEnvironmentMap -SvcName $ServiceName

    $effectiveRawDir = $RawDir
    if ([string]::IsNullOrWhiteSpace($effectiveRawDir)) {
        $fallbackRawDir = Resolve-ServiceRawDirFallback -RootDir $RepoRoot -DotEnv $dotEnvMap -SvcEnv $svcEnvMap
        if (-not [string]::IsNullOrWhiteSpace($fallbackRawDir)) {
            $effectiveRawDir = $fallbackRawDir
            Write-InfoLine -Message "[INFO] Detected '$ServiceName' service output directory: $effectiveRawDir" -OutLogFile $LogFile
        }
    }

    $effectiveOutDir = Resolve-EffectiveOutputDir -ExplicitOutDir $OutDir -RootDir $RepoRoot -DotEnv $dotEnvMap
    $effectiveHtmlOut = ""
    if (-not $SkipHtmlReport) {
        if (-not [string]::IsNullOrWhiteSpace($HtmlOut)) {
            $effectiveHtmlOut = $HtmlOut
        } else {
            $reportStamp = [DateTimeOffset]::UtcNow.ToString("yyyyMMdd-HHmmss", [System.Globalization.CultureInfo]::InvariantCulture)
            $effectiveHtmlOut = Join-Path $effectiveOutDir "team-report-$reportStamp.html"
        }
    }

    $effectiveWebTlsCert = $WebTlsCert
    $effectiveWebTlsKey = $WebTlsKey
    if ($Serve -and $UseCollectorTlsCert) {
        $pair = Resolve-CollectorTlsCertPair -SvcEnv $svcEnvMap
        $effectiveWebTlsCert = $pair.CertPath
        $effectiveWebTlsKey = $pair.KeyPath
    }

    # --- Build once ---
    if ([string]::IsNullOrWhiteSpace($ExePath) -and -not $NoBuild) {
        Write-InfoLine -Message "[Build] Building CopilotTelemetryAdvisor.Cli ($Configuration)..." -OutLogFile $LogFile
        $buildArgs = @("build", $CliProject, "-c", $Configuration, "--nologo", "-v", "minimal")
        Invoke-ExternalStep -StepName "dotnet build" -Command "dotnet" -Arguments $buildArgs -OutLogFile $LogFile
    }

    # --- Phase 2 -> Phase 3 -> Phase 4A via built-in `weekly` command ---
    $weeklyArgs = New-Object System.Collections.Generic.List[string]
    $weeklyArgs.Add("weekly")

    if (-not [string]::IsNullOrWhiteSpace($effectiveRawDir)) {
        $weeklyArgs.Add("--raw-dir")
        $weeklyArgs.Add($effectiveRawDir)
    }
    if (-not [string]::IsNullOrWhiteSpace($DbPath)) {
        $weeklyArgs.Add("--db")
        $weeklyArgs.Add($DbPath)
    }
    if (-not [string]::IsNullOrWhiteSpace($OutDir)) {
        $weeklyArgs.Add("--out-dir")
        $weeklyArgs.Add($OutDir)
    }

    if (-not $SkipPurge) {
        $weeklyArgs.Add("--purge-expired")
        if ($RetentionDays -gt 0) {
            $weeklyArgs.Add("--retention-days")
            $weeklyArgs.Add($RetentionDays.ToString([System.Globalization.CultureInfo]::InvariantCulture))
        }
        if ($Vacuum) {
            $weeklyArgs.Add("--vacuum")
        }
    }

    if ($Days -gt 0) {
        $weeklyArgs.Add("--days")
        $weeklyArgs.Add($Days.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    }
    if (-not [string]::IsNullOrWhiteSpace($From)) {
        $weeklyArgs.Add("--from")
        $weeklyArgs.Add($From)
    }
    if (-not [string]::IsNullOrWhiteSpace($To)) {
        $weeklyArgs.Add("--to")
        $weeklyArgs.Add($To)
    }
    if ($TopPercent -gt 0) {
        $weeklyArgs.Add("--top-percent")
        $weeklyArgs.Add($TopPercent.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    }
    if (-not $NoBaseline -and -not [string]::IsNullOrWhiteSpace($Baseline)) {
        $weeklyArgs.Add("--baseline")
        $weeklyArgs.Add($Baseline)
    }

    if (-not [string]::IsNullOrWhiteSpace($RepoDir)) {
        $weeklyArgs.Add("--repo")
        $weeklyArgs.Add($RepoDir)
    }

    # Phase 3 options
    if ($SkipAdvise) {
        $weeklyArgs.Add("--skip-advise")
    } else {
        if (-not [string]::IsNullOrWhiteSpace($AdviceOut)) {
            $weeklyArgs.Add("--out")
            $weeklyArgs.Add($AdviceOut)
        }
        if (-not [string]::IsNullOrWhiteSpace($Provider)) {
            $weeklyArgs.Add("--provider")
            $weeklyArgs.Add($Provider)
        }
        if (-not [string]::IsNullOrWhiteSpace($Model)) {
            $weeklyArgs.Add("--model")
            $weeklyArgs.Add($Model)
        }
        if ($TwoStage) {
            $weeklyArgs.Add("--two-stage")
        }
        if (-not [string]::IsNullOrWhiteSpace($AdviceMode)) {
            $weeklyArgs.Add("--advice-mode")
            $weeklyArgs.Add($AdviceMode)
        }
        if ($MaxPromptChars -gt 0) {
            $weeklyArgs.Add("--max-prompt-chars")
            $weeklyArgs.Add($MaxPromptChars.ToString([System.Globalization.CultureInfo]::InvariantCulture))
        }
        if ($DryRunPrompt) {
            $weeklyArgs.Add("--dry-run-prompt")
        }
    }

    # Phase 4A HTML report options
    if (-not $SkipHtmlReport -and -not [string]::IsNullOrWhiteSpace($effectiveHtmlOut)) {
        $weeklyArgs.Add("--html-out")
        $weeklyArgs.Add($effectiveHtmlOut)
        if ($NoAdvice) {
            $weeklyArgs.Add("--no-advice")
        } elseif (-not [string]::IsNullOrWhiteSpace($AdvicePath)) {
            $weeklyArgs.Add("--advice")
            $weeklyArgs.Add($AdvicePath)
        }
    }

    $p3Label = if ($SkipAdvise) { "advise(skipped)" } elseif ($DryRunPrompt) { "advise(dry-run)" } elseif ($TwoStage -or $AdviceMode -eq "TwoStage") { "advise(2-stage)" } else { "advise" }
    $p4Label = if ($SkipHtmlReport) { "html-report(skipped)" } else { "html-report" }
    Write-InfoLine -Message "[Phase 2-4 Batch] Running ingest -> purge -> analyze -> $p3Label -> $p4Label..." -OutLogFile $LogFile
    Invoke-CliStep -StepName "Phase 2-4 pipeline" -Executable $ExePath -ProjectFile $CliProject -ConfigName $Configuration -CliArgs $weeklyArgs.ToArray() -OutLogFile $LogFile

    # --- DB Stats ---
    if (-not $SkipStats) {
        $statsArgs = New-Object System.Collections.Generic.List[string]
        $statsArgs.Add("stats")
        if (-not [string]::IsNullOrWhiteSpace($DbPath)) {
            $statsArgs.Add("--db")
            $statsArgs.Add($DbPath)
        }

        Write-InfoLine -Message "" -OutLogFile $LogFile
        Write-InfoLine -Message "[Phase 2-4 Batch] Checking SQLite DB statistics..." -OutLogFile $LogFile
        Invoke-CliStep -StepName "stats command" -Executable $ExePath -ProjectFile $CliProject -ConfigName $Configuration -CliArgs $statsArgs.ToArray() -OutLogFile $LogFile
    }

    $sw.Stop()
    $elapsedSec = [Math]::Round($sw.Elapsed.TotalSeconds, 2)
    Write-InfoLine -Message "" -OutLogFile $LogFile
    Write-InfoLine -Message "[OK] Phase 2-4 batch completed in ${elapsedSec}s." -OutLogFile $LogFile
    if (-not $SkipHtmlReport -and -not [string]::IsNullOrWhiteSpace($effectiveHtmlOut)) {
        $resolvedHtml = if (Test-Path -LiteralPath $effectiveHtmlOut) { (Resolve-Path -LiteralPath $effectiveHtmlOut).Path } else { $effectiveHtmlOut }
        Write-InfoLine -Message "[Output] Team HTML Report: $resolvedHtml" -OutLogFile $LogFile
        if ($OpenHtml -and (Test-Path -LiteralPath $resolvedHtml)) {
            Write-InfoLine -Message "[Phase 4A] Opening Team HTML Report in default browser..." -OutLogFile $LogFile
            Start-Process -FilePath $resolvedHtml
        }
    }

    # --- Phase 4B: Optional Local Read-Only Web UI ---
    if ($Serve) {
        $serveArgs = New-Object System.Collections.Generic.List[string]
        $serveArgs.Add("serve")
        if (-not [string]::IsNullOrWhiteSpace($DbPath)) {
            $serveArgs.Add("--db")
            $serveArgs.Add($DbPath)
        }
        if (-not [string]::IsNullOrWhiteSpace($OutDir)) {
            $serveArgs.Add("--reports-dir")
            $serveArgs.Add($OutDir)
        }
        if (-not [string]::IsNullOrWhiteSpace($RepoDir)) {
            $serveArgs.Add("--repo")
            $serveArgs.Add($RepoDir)
        }
        $serveArgs.Add("--host")
        $serveArgs.Add($ServeHost)
        $serveArgs.Add("--port")
        $serveArgs.Add($ServePort.ToString([System.Globalization.CultureInfo]::InvariantCulture))
        if ($OpenBrowser) {
            $serveArgs.Add("--open")
        }
        if (-not [string]::IsNullOrWhiteSpace($effectiveWebTlsCert)) {
            $serveArgs.Add("--tls-cert")
            $serveArgs.Add($effectiveWebTlsCert)
            $serveArgs.Add("--tls-key")
            $serveArgs.Add($effectiveWebTlsKey)
            $serveArgs.Add("--tls-min-version")
            $serveArgs.Add($WebTlsMinVersion)
        }

        Write-InfoLine -Message "" -OutLogFile $LogFile
        $protoInfo = if (-not [string]::IsNullOrWhiteSpace($effectiveWebTlsCert)) { "HTTPS (TLS $WebTlsMinVersion+)" } else { "HTTP" }
        Write-InfoLine -Message "[Phase 4B] Starting Read-Only Web UI ($protoInfo on ${ServeHost}:${ServePort})..." -OutLogFile $LogFile
        Invoke-CliStep -StepName "serve command" -Executable $ExePath -ProjectFile $CliProject -ConfigName $Configuration -CliArgs $serveArgs.ToArray() -OutLogFile $LogFile
    }
}
catch {
    $exitCode = if ($LASTEXITCODE -gt 0) { $LASTEXITCODE } else { 1 }
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        try {
            Append-Utf8Line -FilePath $LogFile -Line "[ERROR] $($_.Exception.Message)"
        } catch {
            # Ignore secondary log write failures
        }
    }
    Write-Error $_.Exception.Message
}
finally {
    Pop-Location
    if ($PauseOnExit) {
        Write-Host ""
        Read-Host "Press Enter to exit (code=$exitCode)" | Out-Null
    }
}

exit $exitCode
