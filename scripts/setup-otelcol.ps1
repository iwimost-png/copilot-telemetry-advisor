<#
.SYNOPSIS
    Downloads, verifies, and configures OpenTelemetry Collector Contrib (Windows amd64)
    without Docker/WSL2, validates otel-collector/config.yaml, and optionally registers
    or removes a native Windows Service.

.DESCRIPTION
    License compliance: otelcol-contrib is distributed under the Apache 2.0 License.
    This script is compatible with Windows PowerShell 5.1 and PowerShell 7+.

.EXAMPLE
    # Download binary and validate config (no admin required)
    .\scripts\setup-otelcol.ps1

.EXAMPLE
    # Download, validate, register & start native Windows Service (run as Administrator)
    .\scripts\setup-otelcol.ps1 -RegisterService

.EXAMPLE
    # Register Windows Service with a OneDrive-external data directory (recommended if repo is in OneDrive)
    .\scripts\setup-otelcol.ps1 -RegisterService -DataDir "C:\ProgramData\copilot-telemetry-advisor\raw"

.EXAMPLE
    # Stop and remove the Windows Service (run as Administrator)
    .\scripts\setup-otelcol.ps1 -UnregisterService
#>
[CmdletBinding()]
param(
    [string]$Version = "0.166.0",
    [string]$InstallDir = "",
    [string]$DataDir = "",
    [string]$ConfigPath = "",
    [string]$OverrideConfigPath = "",
    [string]$ListenEndpoint = "",
    [string]$TlsCertFile = "",
    [string]$TlsKeyFile = "",
    [ValidateSet("", "1.2", "1.3")]
    [string]$TlsMinVersion = "",
    [string]$ServiceName = "CopilotOtelCollector",
    [switch]$RegisterService,
    [switch]$NoStart,
    [switch]$UnregisterService,
    [switch]$ForceDownload
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
# Prevent Windows PowerShell 5.1 progress-bar bottleneck during large HTTP downloads
$ProgressPreference = "SilentlyContinue"

# Ensure TLS 1.2 and (where supported by OS/.NET) TLS 1.3 on Windows PowerShell 5.1
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
    # Ignore on platforms where SecurityProtocol is managed by OS
}
try {
    $tls13Flag = if ([Enum]::GetNames([Net.SecurityProtocolType]) -contains "Tls13") {
        [Net.SecurityProtocolType]::Tls13
    } else {
        [Net.SecurityProtocolType]12288
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor $tls13Flag
} catch {
    # OS / .NET runtime does not support TLS 1.3; TLS 1.2 remains active
}

function Invoke-FastDownload {
    param([string]$Uri, [string]$OutFile)

    $curlCmd = Get-Command "curl.exe" -ErrorAction SilentlyContinue
    if ($null -ne $curlCmd) {
        & $curlCmd.Source -fSL --retry 3 --retry-delay 2 -o $OutFile $Uri
        if ($LASTEXITCODE -ne 0) {
            throw "curl.exe failed to download $Uri (exit code $LASTEXITCODE)"
        }
    } else {
        Invoke-WebRequest -Uri $Uri -OutFile $OutFile -UseBasicParsing
    }
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $RepoRoot "tools\otelcol"
}
if ([string]::IsNullOrWhiteSpace($DataDir)) {
    $DataDir = Join-Path $RepoRoot "data\raw"
}
if ([string]::IsNullOrWhiteSpace($ConfigPath)) {
    $ConfigPath = Join-Path $RepoRoot "otel-collector\config.yaml"
}

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Remove-ExistingService {
    param([string]$Name)

    $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $svc) {
        return $false
    }

    if ($svc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        Write-Host "[Service] Stopping existing service '$Name'..."
        Stop-Service -Name $Name -Force -ErrorAction Stop
        $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
    }

    Write-Host "[Service] Deleting existing service '$Name'..."
    $deleteOut = & sc.exe delete $Name 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe delete failed (exit $LASTEXITCODE): $deleteOut"
    }

    # Wait for SCM to release the service entry
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        if ($null -eq (Get-Service -Name $Name -ErrorAction SilentlyContinue)) {
            return $true
        }
    }

    throw "Service '$Name' is still marked for deletion. Close Services MMC or wait a moment and retry."
}

# Handle uninstall mode early
if ($UnregisterService) {
    if (-not (Test-IsAdministrator)) {
        throw "Administrator privileges are required to unregister Windows Service '$ServiceName'. Re-run in an elevated PowerShell."
    }

    if (Remove-ExistingService -Name $ServiceName) {
        Write-Host "[OK] Windows Service '$ServiceName' has been removed." -ForegroundColor Green
    } else {
        Write-Host "[INFO] Windows Service '$ServiceName' was not found." -ForegroundColor Yellow
    }
    exit 0
}

# Resolve and validate config file presence
if (-not (Test-Path -LiteralPath $ConfigPath)) {
    throw "Collector config file not found: $ConfigPath"
}
$ResolvedConfigPath = (Resolve-Path -LiteralPath $ConfigPath).Path

$ResolvedOverrideConfigPath = ""
if (-not [string]::IsNullOrWhiteSpace($OverrideConfigPath)) {
    if (-not (Test-Path -LiteralPath $OverrideConfigPath)) {
        throw "Collector override config file not found: $OverrideConfigPath"
    }
    $ResolvedOverrideConfigPath = (Resolve-Path -LiteralPath $OverrideConfigPath).Path
}

# Create required directories
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null

$ResolvedInstallDir = (Resolve-Path -LiteralPath $InstallDir).Path
$ResolvedDataDir = (Resolve-Path -LiteralPath $DataDir).Path
$OutputFile = Join-Path $ResolvedDataDir "traces.jsonl"
$OtelExe = Join-Path $ResolvedInstallDir "otelcol-contrib.exe"
$VersionMarker = Join-Path $ResolvedInstallDir ".version"

if ($RegisterService -and ($ResolvedDataDir -match "OneDrive")) {
    Write-Warning "DataDir is inside OneDrive ($ResolvedDataDir). For long-running Windows Service stability without sync locks, consider passing -DataDir 'C:\ProgramData\copilot-telemetry-advisor\raw'."
}

# Step 1: Download and verify otelcol-contrib.exe if missing or version changed
$needsDownload = $ForceDownload -or (-not (Test-Path -LiteralPath $OtelExe))
if (-not $needsDownload -and (Test-Path -LiteralPath $VersionMarker)) {
    $installedVer = (Get-Content -LiteralPath $VersionMarker -Raw).Trim()
    if ($installedVer -ne $Version) {
        Write-Host "[Download] Installed version ($installedVer) differs from target ($Version). Updating..."
        $needsDownload = $true
    }
}

if ($needsDownload) {
    $archiveName = "otelcol-contrib_${Version}_windows_amd64.tar.gz"
    $baseUrl = "https://github.com/open-telemetry/opentelemetry-collector-releases/releases/download/v$Version"
    $archiveUrl = "$baseUrl/$archiveName"
    $shaUrl = "$baseUrl/$archiveName.sha256"

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("otelcol-setup-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

    try {
        $archivePath = Join-Path $tempDir $archiveName
        $shaPath = Join-Path $tempDir "$archiveName.sha256"

        Write-Host "[Download] Fetching $archiveUrl ..."
        Invoke-FastDownload -Uri $archiveUrl -OutFile $archivePath

        Write-Host "[Verify] Fetching SHA-256 checksum $shaUrl ..."
        Invoke-FastDownload -Uri $shaUrl -OutFile $shaPath

        $expectedHash = ((Get-Content -LiteralPath $shaPath -Raw).Trim() -split "\s+")[0].ToLowerInvariant()
        $actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()

        if ($actualHash -ne $expectedHash) {
            throw "SHA-256 checksum mismatch! Expected: $expectedHash, Actual: $actualHash"
        }
        Write-Host "[Verify] SHA-256 verified: $actualHash" -ForegroundColor Green

        # If updating while service is running, stop service first to unlock exe
        $runningSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($null -ne $runningSvc -and $runningSvc.Status -eq [System.ServiceProcess.ServiceControllerStatus]::Running) {
            if (-not (Test-IsAdministrator)) {
                throw "Service '$ServiceName' is running and locks otelcol-contrib.exe. Stop the service or run as Administrator."
            }
            Write-Host "[Service] Temporarily stopping '$ServiceName' before extracting binary..."
            Stop-Service -Name $ServiceName -Force
            $runningSvc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
        }

        Write-Host "[Extract] Extracting archive to $ResolvedInstallDir ..."
        & tar.exe -xzf $archivePath -C $ResolvedInstallDir
        if ($LASTEXITCODE -ne 0) {
            throw "tar.exe extraction failed with exit code $LASTEXITCODE"
        }

        if (-not (Test-Path -LiteralPath $OtelExe)) {
            throw "Extraction completed, but otelcol-contrib.exe was not found in $ResolvedInstallDir"
        }

        Set-Content -LiteralPath $VersionMarker -Value $Version -Encoding Ascii
    } finally {
        if (Test-Path -LiteralPath $tempDir) {
            Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
} else {
    Write-Host "[OK] Using existing binary: $OtelExe (version $Version)" -ForegroundColor Green
}

# Display installed version
$verOut = & $OtelExe --version 2>&1
Write-Host "[Version] $verOut"

# Step 2: Validate collector config with required environment variables set
$isTlsMode = (-not [string]::IsNullOrWhiteSpace($TlsCertFile)) -or (-not [string]::IsNullOrWhiteSpace($ResolvedOverrideConfigPath))
$effectiveTlsMinVersion = ""
$ResolvedTlsCompatOverlayPath = ""
if ($isTlsMode) {
    $effectiveTlsMinVersion = if (-not [string]::IsNullOrWhiteSpace($TlsMinVersion)) { $TlsMinVersion } else { "1.3" }
    if ($effectiveTlsMinVersion -eq "1.2") {
        $compatCandidate = Join-Path (Join-Path $RepoRoot "otel-collector") "config.tls12-compat.yaml"
        if (-not (Test-Path -LiteralPath $compatCandidate)) {
            throw "TLS 1.2 compatibility overlay not found: $compatCandidate"
        }
        $ResolvedTlsCompatOverlayPath = (Resolve-Path -LiteralPath $compatCandidate).Path
    }
}

Write-Host "[Validate] Validating config: $ResolvedConfigPath"
if (-not [string]::IsNullOrWhiteSpace($ResolvedOverrideConfigPath)) {
    Write-Host "[Validate] Override config  : $ResolvedOverrideConfigPath"
}
if (-not [string]::IsNullOrWhiteSpace($ResolvedTlsCompatOverlayPath)) {
    Write-Host "[Validate] TLS compat overlay: $ResolvedTlsCompatOverlayPath (TLS 1.2+ fallback enabled)"
} elseif ($isTlsMode) {
    Write-Host "[Validate] TLS policy       : TLS $effectiveTlsMinVersion enforced (max_version=1.3)"
}
Write-Host "[Validate] Target JSONL path: $OutputFile"

$serviceEnvEntries = New-Object System.Collections.Generic.List[string]
$serviceEnvEntries.Add("COPILOT_OTEL_OUTPUT_PATH=$OutputFile")

$tempEnvMap = [ordered]@{
    "COPILOT_OTEL_OUTPUT_PATH" = $OutputFile
}
if (-not [string]::IsNullOrWhiteSpace($ListenEndpoint)) {
    $tempEnvMap["COPILOT_OTEL_LISTEN_ENDPOINT"] = $ListenEndpoint
    $serviceEnvEntries.Add("COPILOT_OTEL_LISTEN_ENDPOINT=$ListenEndpoint")
}
if (-not [string]::IsNullOrWhiteSpace($TlsCertFile)) {
    $resolvedCert = (Resolve-Path -LiteralPath $TlsCertFile).Path
    $tempEnvMap["COPILOT_OTEL_TLS_CERT_FILE"] = $resolvedCert
    $serviceEnvEntries.Add("COPILOT_OTEL_TLS_CERT_FILE=$resolvedCert")
}
if (-not [string]::IsNullOrWhiteSpace($TlsKeyFile)) {
    $resolvedKey = (Resolve-Path -LiteralPath $TlsKeyFile).Path
    $tempEnvMap["COPILOT_OTEL_TLS_KEY_FILE"] = $resolvedKey
    $serviceEnvEntries.Add("COPILOT_OTEL_TLS_KEY_FILE=$resolvedKey")
}
if (-not [string]::IsNullOrWhiteSpace($effectiveTlsMinVersion)) {
    $tempEnvMap["COPILOT_OTEL_TLS_MIN_VERSION"] = $effectiveTlsMinVersion
    $serviceEnvEntries.Add("COPILOT_OTEL_TLS_MIN_VERSION=$effectiveTlsMinVersion")
}

$prevEnvSnapshot = @{}
try {
    foreach ($k in $tempEnvMap.Keys) {
        $prevEnvSnapshot[$k] = [Environment]::GetEnvironmentVariable($k, "Process")
        [Environment]::SetEnvironmentVariable($k, $tempEnvMap[$k], "Process")
    }

    $validateArgs = @("validate", "--config=$ResolvedConfigPath")
    if (-not [string]::IsNullOrWhiteSpace($ResolvedOverrideConfigPath)) {
        $validateArgs += "--config=$ResolvedOverrideConfigPath"
    }
    if (-not [string]::IsNullOrWhiteSpace($ResolvedTlsCompatOverlayPath)) {
        $validateArgs += "--config=$ResolvedTlsCompatOverlayPath"
    }

    & $OtelExe @validateArgs
    if ($LASTEXITCODE -ne 0) {
        throw "otelcol-contrib validate failed with exit code $LASTEXITCODE"
    }
} finally {
    foreach ($k in $prevEnvSnapshot.Keys) {
        [Environment]::SetEnvironmentVariable($k, $prevEnvSnapshot[$k], "Process")
    }
}
Write-Host "[OK] Configuration validation succeeded." -ForegroundColor Green

# Resolve probe host/port for listener verification
$probeHost = "127.0.0.1"
$probePort = 4318
if (-not [string]::IsNullOrWhiteSpace($ListenEndpoint)) {
    $epTrim = $ListenEndpoint.Trim()
    $lastColon = $epTrim.LastIndexOf(":")
    if ($lastColon -gt 0) {
        $rawHost = $epTrim.Substring(0, $lastColon).Trim("[", "]")
        $rawPort = 0
        if ([int]::TryParse($epTrim.Substring($lastColon + 1), [ref]$rawPort) -and $rawPort -gt 0) {
            $probePort = $rawPort
        }
        if (-not [string]::IsNullOrWhiteSpace($rawHost) -and $rawHost -ne "0.0.0.0" -and $rawHost -ne "::" -and $rawHost -ne "*") {
            $probeHost = $rawHost
        }
    }
}

# Step 3: Optionally register and start native Windows Service
if ($RegisterService) {
    if (-not (Test-IsAdministrator)) {
        Write-Host ""
        Write-Host "[ERROR] Administrator privileges are required for -RegisterService." -ForegroundColor Red
        Write-Host "Open an elevated PowerShell (Run as Administrator) and execute:" -ForegroundColor Yellow
        Write-Host "  Set-Location '$RepoRoot'" -ForegroundColor Cyan
        Write-Host "  .\scripts\setup-otelcol.ps1 -RegisterService -DataDir '$ResolvedDataDir'" -ForegroundColor Cyan
        exit 1
    }

    [void](Remove-ExistingService -Name $ServiceName)

    $binPath = "`"$OtelExe`" --config=`"$ResolvedConfigPath`""
    if (-not [string]::IsNullOrWhiteSpace($ResolvedOverrideConfigPath)) {
        $binPath += " --config=`"$ResolvedOverrideConfigPath`""
    }
    if (-not [string]::IsNullOrWhiteSpace($ResolvedTlsCompatOverlayPath)) {
        $binPath += " --config=`"$ResolvedTlsCompatOverlayPath`""
    }
    $displayEndpoint = if ([string]::IsNullOrWhiteSpace($ListenEndpoint)) { "127.0.0.1:4318" } else { $ListenEndpoint }
    Write-Host "[Service] Creating native Windows Service '$ServiceName'..."
    New-Service `
        -Name $ServiceName `
        -BinaryPathName $binPath `
        -DisplayName "GitHub Copilot OTel Collector" `
        -Description "Receives GitHub Copilot OTLP/HTTP traces on $displayEndpoint, masks secrets, strips gen_ai.tool.definitions, and writes rotating JSONL files." `
        -StartupType Automatic | Out-Null

    # Configure automatic restart on failure
    $failureOut = & sc.exe failure $ServiceName reset= 86400 actions= restart/15000/restart/30000/restart/60000 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Failed to configure service recovery actions via sc.exe failure (exit $LASTEXITCODE): $failureOut"
        $global:LASTEXITCODE = 0
    }

    # Inject service-scoped environment variables
    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    Set-ItemProperty -Path $regPath -Name "Environment" -Type MultiString -Value $serviceEnvEntries.ToArray()
    Write-Host "[Service] Injected service environment: $($serviceEnvEntries -join '; ')"

    if (-not $NoStart) {
        Write-Host "[Service] Starting '$ServiceName'..."
        Start-Service -Name $ServiceName

        $svc = Get-Service -Name $ServiceName
        $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(15))
        Write-Host "[OK] Service '$ServiceName' is Running." -ForegroundColor Green

        # Verify listener
        $listening = $false
        for ($i = 0; $i -lt 10; $i++) {
            $client = New-Object System.Net.Sockets.TcpClient
            try {
                $iar = $client.BeginConnect($probeHost, $probePort, $null, $null)
                if ($iar.AsyncWaitHandle.WaitOne(500, $false) -and $client.Connected) {
                    $listening = $true
                    break
                }
            } catch {
                # Retry until ready
            } finally {
                $client.Dispose()
            }
            Start-Sleep -Milliseconds 500
        }

        if ($listening) {
            Write-Host "[OK] OTLP endpoint is listening on ${probeHost}:${probePort} (config: $displayEndpoint)." -ForegroundColor Green
        } else {
            Write-Warning "Service is Running, but ${probeHost}:${probePort} did not answer within 5s. Check Windows Event Viewer (Application log)."
        }
    } else {
        Write-Host "[OK] Service '$ServiceName' registered (not started because -NoStart was specified)." -ForegroundColor Green
    }

    Write-Host ""
    Write-Host "Next step: run .\scripts\test-otlp.ps1 to verify OTLP ingestion and masking." -ForegroundColor Cyan
} else {
    Write-Host ""
    Write-Host "Setup & validation complete." -ForegroundColor Green
    Write-Host "To run in foreground:" -ForegroundColor Yellow
    Write-Host "  `$env:COPILOT_OTEL_OUTPUT_PATH = '$OutputFile'" -ForegroundColor Cyan
    if (-not [string]::IsNullOrWhiteSpace($ResolvedOverrideConfigPath)) {
        Write-Host "  `$env:COPILOT_OTEL_LISTEN_ENDPOINT = '$ListenEndpoint'" -ForegroundColor Cyan
        Write-Host "  `$env:COPILOT_OTEL_TLS_CERT_FILE = '$($tempEnvMap['COPILOT_OTEL_TLS_CERT_FILE'])'" -ForegroundColor Cyan
        Write-Host "  `$env:COPILOT_OTEL_TLS_KEY_FILE = '$($tempEnvMap['COPILOT_OTEL_TLS_KEY_FILE'])'" -ForegroundColor Cyan
        if (-not [string]::IsNullOrWhiteSpace($effectiveTlsMinVersion)) {
            Write-Host "  `$env:COPILOT_OTEL_TLS_MIN_VERSION = '$effectiveTlsMinVersion'" -ForegroundColor Cyan
        }
        $fgCmd = "  & '$OtelExe' --config='$ResolvedConfigPath' --config='$ResolvedOverrideConfigPath'"
        if (-not [string]::IsNullOrWhiteSpace($ResolvedTlsCompatOverlayPath)) {
            $fgCmd += " --config='$ResolvedTlsCompatOverlayPath'"
        }
        Write-Host $fgCmd -ForegroundColor Cyan
    } else {
        Write-Host "  & '$OtelExe' --config='$ResolvedConfigPath'" -ForegroundColor Cyan
    }
    Write-Host "To register & start as a Windows Service (Administrator PowerShell):" -ForegroundColor Yellow
    Write-Host "  .\scripts\setup-otelcol.ps1 -RegisterService" -ForegroundColor Cyan
}

exit 0
