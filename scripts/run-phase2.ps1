<#
.SYNOPSIS
    Runs the complete Phase 2 telemetry batch (ingest + optional auto-purge + analyze + stats)
    in a single script execution, with a single build step.

.DESCRIPTION
    Executes Phase 2 end-to-end without calling any Phase 3 LLM APIs:
      1. Build CopilotTelemetryAdvisor.Cli once (unless -NoBuild or -ExePath is specified).
      2. Run `weekly --skip-advise`:
         - Incrementally ingest OTel Collector JSONL (.jsonl / .jsonl.gz) into SQLite (idempotent).
         - Auto-purge records older than retention period (--purge-expired, enabled by default).
         - Aggregate chat-span metrics (excluding invoke_agent double counting), compute
           token-weighted cache hit rates, extract inefficient sessions, and write
           analysis-*.json + summary-*.md.
      3. Run `stats` to print updated SQLite database health and totals (unless -SkipStats).

    Compatible with Windows PowerShell 5.1 and PowerShell 7+.

.EXAMPLE
    # Default Phase 2 batch (last 7 days, auto-purge expired records, print DB stats)
    .\scripts\run-phase2.ps1

.EXAMPLE
    # Run against custom paths / window (e.g. testing with sample traces)
    .\scripts\run-phase2.ps1 -RawDir "$env:TEMP\cta-demo\raw" -DbPath "$env:TEMP\cta-demo\demo.db" -OutDir "$env:TEMP\cta-demo\out" -From "2026-12-01" -To "2026-12-03" -TopPercent 30

.EXAMPLE
    # Also run WAL cleanup + VACUUM and skip rebuilding when using a published executable
    .\scripts\run-phase2.ps1 -ExePath "C:\ProgramData\copilot-telemetry-advisor\bin\CopilotTelemetryAdvisor.Cli.exe" -Vacuum
#>
[CmdletBinding()]
param(
    [string]$RawDir = "",
    [string]$DbPath = "",
    [string]$OutDir = "",
    [int]$Days = 0,
    [string]$From = "",
    [string]$To = "",
    [double]$TopPercent = 0,
    [string]$Baseline = "",
    [string]$RepoDir = "",
    [int]$RetentionDays = 0,
    [switch]$SkipPurge,
    [switch]$Vacuum,
    [switch]$SkipStats,
    [string]$HtmlOut = "",
    [string]$AdvicePath = "",
    [switch]$NoAdvice,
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

function Test-DotEnvDefinesRawDir {
    param([string]$RootDir)

    $dotEnvPath = Join-Path $RootDir ".env"
    if (-not (Test-Path -LiteralPath $dotEnvPath)) {
        return $false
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
        $val = $line.Substring($eq + 1).Trim()
        if (($key -ieq "CTA_RAW_DIR" -or $key -ieq "COPILOT_OTEL_OUTPUT_PATH" -or $key -ieq "CTA__Storage__RawDir") -and -not [string]::IsNullOrWhiteSpace($val)) {
            return $true
        }
    }

    return $false
}

function Resolve-ServiceRawDirFallback {
    param([string]$RootDir, [string]$SvcName)

    if (-not [string]::IsNullOrWhiteSpace($env:CTA_RAW_DIR) -or -not [string]::IsNullOrWhiteSpace($env:COPILOT_OTEL_OUTPUT_PATH)) {
        return ""
    }
    if (Test-DotEnvDefinesRawDir -RootDir $RootDir) {
        return ""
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

    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$SvcName"
    if (-not (Test-Path -LiteralPath $regPath)) {
        return ""
    }

    try {
        $envValues = (Get-ItemProperty -LiteralPath $regPath -Name "Environment" -ErrorAction SilentlyContinue).Environment
        if ($null -ne $envValues) {
            foreach ($entry in $envValues) {
                if ($entry -like "COPILOT_OTEL_OUTPUT_PATH=*") {
                    $outputFile = $entry.Substring("COPILOT_OTEL_OUTPUT_PATH=".Length).Trim()
                    if (-not [string]::IsNullOrWhiteSpace($outputFile)) {
                        $parent = Split-Path -Parent $outputFile
                        if (-not [string]::IsNullOrWhiteSpace($parent) -and (Test-Path -LiteralPath $parent)) {
                            return $parent
                        }
                    }
                }
            }
        }
    } catch {
        return ""
    }

    return ""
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
        $header = "=== Phase 2 Batch Started at $((Get-Date).ToString('yyyy-MM-dd HH:mm:ss zzz')) ==="
        Append-Utf8Line -FilePath $LogFile -Line $header -Overwrite $true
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

    $effectiveRawDir = $RawDir
    if ([string]::IsNullOrWhiteSpace($effectiveRawDir)) {
        $fallbackRawDir = Resolve-ServiceRawDirFallback -RootDir $RepoRoot -SvcName $ServiceName
        if (-not [string]::IsNullOrWhiteSpace($fallbackRawDir)) {
            $effectiveRawDir = $fallbackRawDir
            Write-InfoLine -Message "[INFO] Detected '$ServiceName' service output directory: $effectiveRawDir" -OutLogFile $LogFile
        }
    }

    if ([string]::IsNullOrWhiteSpace($ExePath) -and -not $NoBuild) {
        Write-InfoLine -Message "[Build] Building CopilotTelemetryAdvisor.Cli ($Configuration)..." -OutLogFile $LogFile
        $buildArgs = @("build", $CliProject, "-c", $Configuration, "--nologo", "-v", "minimal")
        Invoke-ExternalStep -StepName "dotnet build" -Command "dotnet" -Arguments $buildArgs -OutLogFile $LogFile
    }

    # Build Phase 2 pipeline arguments using built-in `weekly --skip-advise`
    $weeklyArgs = New-Object System.Collections.Generic.List[string]
    $weeklyArgs.Add("weekly")
    $weeklyArgs.Add("--skip-advise")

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
    if (-not [string]::IsNullOrWhiteSpace($Baseline)) {
        $weeklyArgs.Add("--baseline")
        $weeklyArgs.Add($Baseline)
    }
    if (-not [string]::IsNullOrWhiteSpace($RepoDir)) {
        $weeklyArgs.Add("--repo")
        $weeklyArgs.Add($RepoDir)
    }

    if (-not [string]::IsNullOrWhiteSpace($HtmlOut)) {
        $weeklyArgs.Add("--html-out")
        $weeklyArgs.Add($HtmlOut)
        if ($NoAdvice) {
            $weeklyArgs.Add("--no-advice")
        } elseif (-not [string]::IsNullOrWhiteSpace($AdvicePath)) {
            $weeklyArgs.Add("--advice")
            $weeklyArgs.Add($AdvicePath)
        }
    }

    Write-InfoLine -Message "[Phase 2 Batch] Running ingest -> purge -> analyze..." -OutLogFile $LogFile
    Invoke-CliStep -StepName "Phase 2 pipeline" -Executable $ExePath -ProjectFile $CliProject -ConfigName $Configuration -CliArgs $weeklyArgs.ToArray() -OutLogFile $LogFile

    if (-not $SkipStats) {
        $statsArgs = New-Object System.Collections.Generic.List[string]
        $statsArgs.Add("stats")
        if (-not [string]::IsNullOrWhiteSpace($DbPath)) {
            $statsArgs.Add("--db")
            $statsArgs.Add($DbPath)
        }

        Write-InfoLine -Message "" -OutLogFile $LogFile
        Write-InfoLine -Message "[Phase 2 Batch] Checking SQLite DB statistics..." -OutLogFile $LogFile
        Invoke-CliStep -StepName "stats command" -Executable $ExePath -ProjectFile $CliProject -ConfigName $Configuration -CliArgs $statsArgs.ToArray() -OutLogFile $LogFile
    }

    $sw.Stop()
    $elapsedSec = [Math]::Round($sw.Elapsed.TotalSeconds, 2)
    Write-InfoLine -Message "" -OutLogFile $LogFile
    Write-InfoLine -Message "[OK] Phase 2 batch completed in ${elapsedSec}s." -OutLogFile $LogFile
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
