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

.EXAMPLE
    # Validate & register Windows Service in team-shared HTTPS (TLS) mode (run as Administrator)
    .\scripts\setup-otelcol.ps1 -UseTls -RegisterService `
      -DataDir "C:\ProgramData\copilot-telemetry-advisor\raw" `
      -CertFile "C:\ProgramData\copilot-telemetry-advisor\certs\server.crt" `
      -KeyFile "C:\ProgramData\copilot-telemetry-advisor\certs\server.key"
#>
[CmdletBinding()]
param(
    [string]$Version = "0.166.0",
    [string]$InstallDir = "",
    [string]$DataDir = "",
    [string]$ConfigPath = "",
    [string]$ServiceName = "CopilotOtelCollector",
    [switch]$UseTls,
    [string]$CertFile = "",
    [string]$KeyFile = "",
    [int]$Port = 4318,
    [switch]$RegisterService,
    [switch]$NoStart,
    [switch]$UnregisterService,
    [switch]$ForceDownload
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
# Prevent Windows PowerShell 5.1 progress-bar bottleneck during large HTTP downloads
$ProgressPreference = "SilentlyContinue"

# Ensure TLS 1.2 on Windows PowerShell 5.1
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
    # Ignore on platforms where SecurityProtocol is managed by OS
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
    if ($UseTls) {
        $ConfigPath = Join-Path $RepoRoot "otel-collector\config.tls.yaml"
    } else {
        $ConfigPath = Join-Path $RepoRoot "otel-collector\config.yaml"
    }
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

# Detect TLS mode (either -UseTls / explicit cert/key flags or config referencing COPILOT_OTEL_TLS_CERT_FILE)
$configRawText = Get-Content -LiteralPath $ResolvedConfigPath -Raw -Encoding UTF8
$isTlsMode = $UseTls -or (-not [string]::IsNullOrWhiteSpace($CertFile)) -or (-not [string]::IsNullOrWhiteSpace($KeyFile)) -or ($configRawText -match "COPILOT_OTEL_TLS_CERT_FILE")

$ResolvedCertFile = ""
$ResolvedKeyFile = ""
if ($isTlsMode) {
    if ([string]::IsNullOrWhiteSpace($CertFile)) {
        $CertFile = Join-Path (Join-Path $RepoRoot "certs") "server.crt"
    }
    if ([string]::IsNullOrWhiteSpace($KeyFile)) {
        $KeyFile = Join-Path (Join-Path $RepoRoot "certs") "server.key"
    }
    if (-not (Test-Path -LiteralPath $CertFile)) {
        throw "TLS server certificate not found: $CertFile`nGenerate certificates first with .\scripts\server\generate-certs.ps1"
    }
    if (-not (Test-Path -LiteralPath $KeyFile)) {
        throw "TLS server private key not found: $KeyFile`nGenerate certificates first with .\scripts\server\generate-certs.ps1"
    }
    $ResolvedCertFile = (Resolve-Path -LiteralPath $CertFile).Path
    $ResolvedKeyFile = (Resolve-Path -LiteralPath $KeyFile).Path
}

# Step 2: Validate collector config with required environment variables set
Write-Host "[Validate] Validating config: $ResolvedConfigPath"
Write-Host "[Validate] Target JSONL path: $OutputFile"
if ($isTlsMode) {
    Write-Host "[Validate] TLS Cert File    : $ResolvedCertFile"
    Write-Host "[Validate] TLS Key File     : $ResolvedKeyFile"
}

$prevOutputEnv = $env:COPILOT_OTEL_OUTPUT_PATH
$prevCertEnv   = $env:COPILOT_OTEL_TLS_CERT_FILE
$prevKeyEnv    = $env:COPILOT_OTEL_TLS_KEY_FILE
try {
    $env:COPILOT_OTEL_OUTPUT_PATH = $OutputFile
    if ($isTlsMode) {
        $env:COPILOT_OTEL_TLS_CERT_FILE = $ResolvedCertFile
        $env:COPILOT_OTEL_TLS_KEY_FILE  = $ResolvedKeyFile
    }
    & $OtelExe validate "--config=$ResolvedConfigPath"
    if ($LASTEXITCODE -ne 0) {
        throw "otelcol-contrib validate failed with exit code $LASTEXITCODE"
    }
} finally {
    if ($null -eq $prevOutputEnv) {
        Remove-Item Env:COPILOT_OTEL_OUTPUT_PATH -ErrorAction SilentlyContinue
    } else {
        $env:COPILOT_OTEL_OUTPUT_PATH = $prevOutputEnv
    }
    if ($null -eq $prevCertEnv) {
        Remove-Item Env:COPILOT_OTEL_TLS_CERT_FILE -ErrorAction SilentlyContinue
    } else {
        $env:COPILOT_OTEL_TLS_CERT_FILE = $prevCertEnv
    }
    if ($null -eq $prevKeyEnv) {
        Remove-Item Env:COPILOT_OTEL_TLS_KEY_FILE -ErrorAction SilentlyContinue
    } else {
        $env:COPILOT_OTEL_TLS_KEY_FILE = $prevKeyEnv
    }
}
Write-Host "[OK] Configuration validation succeeded." -ForegroundColor Green

# Step 3: Optionally register and start native Windows Service
if ($RegisterService) {
    if (-not (Test-IsAdministrator)) {
        Write-Host ""
        Write-Host "[ERROR] Administrator privileges are required for -RegisterService." -ForegroundColor Red
        Write-Host "Open an elevated PowerShell (Run as Administrator) and execute:" -ForegroundColor Yellow
        Write-Host "  Set-Location '$RepoRoot'" -ForegroundColor Cyan
        if ($isTlsMode) {
            Write-Host "  .\scripts\setup-otelcol.ps1 -UseTls -RegisterService -DataDir '$ResolvedDataDir' -CertFile '$ResolvedCertFile' -KeyFile '$ResolvedKeyFile'" -ForegroundColor Cyan
        } else {
            Write-Host "  .\scripts\setup-otelcol.ps1 -RegisterService -DataDir '$ResolvedDataDir'" -ForegroundColor Cyan
        }
        exit 1
    }

    [void](Remove-ExistingService -Name $ServiceName)

    $binPath = "`"$OtelExe`" --config=`"$ResolvedConfigPath`""
    $svcDescription = if ($isTlsMode) {
        "Receives team-shared GitHub Copilot OTLP/HTTPS traces over TLS (port $Port), masks secrets, strips gen_ai.tool.definitions, and writes rotating JSONL files."
    } else {
        "Receives local GitHub Copilot OTLP/HTTP traces on 127.0.0.1:$Port, masks secrets, strips gen_ai.tool.definitions, and writes rotating JSONL files."
    }

    Write-Host "[Service] Creating native Windows Service '$ServiceName'..."
    New-Service `
        -Name $ServiceName `
        -BinaryPathName $binPath `
        -DisplayName "GitHub Copilot OTel Collector" `
        -Description $svcDescription `
        -StartupType Automatic | Out-Null

    # Configure automatic restart on failure
    $failureOut = & sc.exe failure $ServiceName reset= 86400 actions= restart/15000/restart/30000/restart/60000 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Failed to configure service recovery actions via sc.exe failure (exit $LASTEXITCODE): $failureOut"
    }

    # Inject service-scoped environment variables
    $serviceEnvEntries = @("COPILOT_OTEL_OUTPUT_PATH=$OutputFile")
    if ($isTlsMode) {
        $serviceEnvEntries += "COPILOT_OTEL_TLS_CERT_FILE=$ResolvedCertFile"
        $serviceEnvEntries += "COPILOT_OTEL_TLS_KEY_FILE=$ResolvedKeyFile"
    }
    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    Set-ItemProperty -Path $regPath -Name "Environment" -Type MultiString -Value $serviceEnvEntries
    foreach ($entry in $serviceEnvEntries) {
        Write-Host "[Service] Injected service environment: $entry"
    }

    if (-not $NoStart) {
        Write-Host "[Service] Starting '$ServiceName'..."
        Start-Service -Name $ServiceName

        $svc = Get-Service -Name $ServiceName
        $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(15))
        Write-Host "[OK] Service '$ServiceName' is Running." -ForegroundColor Green

        # Verify TCP listener on configured port
        $listening = $false
        for ($i = 0; $i -lt 10; $i++) {
            $client = New-Object System.Net.Sockets.TcpClient
            try {
                $iar = $client.BeginConnect("127.0.0.1", $Port, $null, $null)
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
            if ($isTlsMode) {
                Write-Host "[OK] OTLP/HTTPS endpoint is listening on port $Port (TLS enabled)." -ForegroundColor Green
            } else {
                Write-Host "[OK] OTLP/HTTP endpoint is listening on 127.0.0.1:$Port." -ForegroundColor Green
            }
        } else {
            Write-Warning "Service is Running, but port $Port did not answer within 5s. Check Windows Event Viewer (Application log)."
        }
    } else {
        Write-Host "[OK] Service '$ServiceName' registered (not started because -NoStart was specified)." -ForegroundColor Green
    }

    Write-Host ""
    if ($isTlsMode) {
        $caCandidate = Join-Path (Split-Path -Parent $ResolvedCertFile) "ca.pem"
        Write-Host "Next step: verify HTTPS ingestion & masking (strict TLS verification):" -ForegroundColor Cyan
        Write-Host "  .\scripts\test-otlp.ps1 -Endpoint 'https://localhost:$Port/v1/traces' -CaCertPath '$caCandidate' -OutputPath '$OutputFile'" -ForegroundColor Cyan
    } else {
        Write-Host "Next step: run .\scripts\test-otlp.ps1 to verify OTLP ingestion and masking." -ForegroundColor Cyan
    }
} else {
    Write-Host ""
    Write-Host "Setup & validation complete." -ForegroundColor Green
    Write-Host "To run in foreground:" -ForegroundColor Yellow
    Write-Host "  `$env:COPILOT_OTEL_OUTPUT_PATH = '$OutputFile'" -ForegroundColor Cyan
    if ($isTlsMode) {
        Write-Host "  `$env:COPILOT_OTEL_TLS_CERT_FILE = '$ResolvedCertFile'" -ForegroundColor Cyan
        Write-Host "  `$env:COPILOT_OTEL_TLS_KEY_FILE = '$ResolvedKeyFile'" -ForegroundColor Cyan
    }
    Write-Host "  & '$OtelExe' --config='$ResolvedConfigPath'" -ForegroundColor Cyan
    Write-Host "To register & start as a Windows Service (Administrator PowerShell):" -ForegroundColor Yellow
    if ($isTlsMode) {
        Write-Host "  .\scripts\setup-otelcol.ps1 -UseTls -RegisterService -DataDir '$ResolvedDataDir' -CertFile '$ResolvedCertFile' -KeyFile '$ResolvedKeyFile'" -ForegroundColor Cyan
    } else {
        Write-Host "  .\scripts\setup-otelcol.ps1 -RegisterService" -ForegroundColor Cyan
    }
}
