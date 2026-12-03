<#
.SYNOPSIS
    クライアント PC からチーム共有 OTel Collector (HTTPS) 向けの証明書・環境変数設定を安全に解除します。

.DESCRIPTION
    Windows PowerShell 5.1 および PowerShell 7+ 互換（管理者権限不要）。
    以下を安全に実施します:
      1. ユーザー環境変数 OTEL_EXPORTER_OTLP_CERTIFICATE を削除
      2. Cert:\CurrentUser\Root から該当ルート CA 証明書（サムプリント一致のみ）を削除
      3. %USERPROFILE%\.copilot-otel\ca.pem（および空ディレクトリ）を削除

    ローカル HTTP 検証環境（http://127.0.0.1:4318）へ戻す場合は、
    HTTP 混在による無音送信停止を防ぐため、必ず本スクリプトを実行後に VS Code を完全再起動してください。

.EXAMPLE
    .\uninstall-copilot-otel.ps1

.EXAMPLE
    # 既に ca.pem を手動削除済みの場合にサムプリントを明示してルートストアからも削除する
    .\uninstall-copilot-otel.ps1 -Thumbprint "0123456789ABCDEF..."
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "",
    [string]$CaCertPath = "",
    [string]$Thumbprint = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:USERPROFILE ".copilot-otel"
}

$InstalledCertPath = Join-Path $InstallDir "ca.pem"

function Get-PemThumbprint {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try {
        $pemText = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
        $beginMarker = "-----BEGIN CERTIFICATE-----"
        $endMarker = "-----END CERTIFICATE-----"
        $startIdx = $pemText.IndexOf($beginMarker, [System.StringComparison]::Ordinal)
        if ($startIdx -lt 0) { return $null }
        $contentStart = $startIdx + $beginMarker.Length
        $endIdx = $pemText.IndexOf($endMarker, $contentStart, [System.StringComparison]::Ordinal)
        if ($endIdx -lt 0) { return $null }
        $b64 = ($pemText.Substring($contentStart, $endIdx - $contentStart) -replace "\s+", "")
        $der = [Convert]::FromBase64String($b64)
        $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$der)
        try {
            return $cert.Thumbprint
        } finally {
            $cert.Dispose()
        }
    } catch {
        return $null
    }
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " Copilot Telemetry Advisor - クライアント TLS 証明書アンインストール" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

# Identify target certificate thumbprint BEFORE deleting ca.pem
$targetThumbprint = ""
if (-not [string]::IsNullOrWhiteSpace($Thumbprint)) {
    $targetThumbprint = ($Thumbprint -replace "\s+", "").ToUpperInvariant()
}
if ([string]::IsNullOrWhiteSpace($targetThumbprint)) {
    $tp = Get-PemThumbprint -Path $InstalledCertPath
    if (-not [string]::IsNullOrWhiteSpace($tp)) { $targetThumbprint = $tp }
}
if ([string]::IsNullOrWhiteSpace($targetThumbprint) -and (-not [string]::IsNullOrWhiteSpace($CaCertPath))) {
    $tp = Get-PemThumbprint -Path $CaCertPath
    if (-not [string]::IsNullOrWhiteSpace($tp)) { $targetThumbprint = $tp }
}
if ([string]::IsNullOrWhiteSpace($targetThumbprint)) {
    $siblingCert = Join-Path $PSScriptRoot "ca.pem"
    $tp = Get-PemThumbprint -Path $siblingCert
    if (-not [string]::IsNullOrWhiteSpace($tp)) { $targetThumbprint = $tp }
}

# 1. Remove User environment variable OTEL_EXPORTER_OTLP_CERTIFICATE
$currentUserEnv = [Environment]::GetEnvironmentVariable("OTEL_EXPORTER_OTLP_CERTIFICATE", "User")
if (-not [string]::IsNullOrWhiteSpace($currentUserEnv)) {
    [Environment]::SetEnvironmentVariable("OTEL_EXPORTER_OTLP_CERTIFICATE", $null, "User")
    Write-Host "[1/3] ユーザー環境変数 OTEL_EXPORTER_OTLP_CERTIFICATE を削除しました（旧値: $currentUserEnv）。" -ForegroundColor Green
} else {
    Write-Host "[1/3] ユーザー環境変数 OTEL_EXPORTER_OTLP_CERTIFICATE は未設定でした。" -ForegroundColor Gray
}
Remove-Item Env:OTEL_EXPORTER_OTLP_CERTIFICATE -ErrorAction SilentlyContinue

# 2. Remove ONLY the matching CA certificate from Cert:\CurrentUser\Root
if (-not [string]::IsNullOrWhiteSpace($targetThumbprint)) {
    $matchedCerts = @(Get-ChildItem -Path "Cert:\CurrentUser\Root" -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -ieq $targetThumbprint })
    if ($matchedCerts.Count -gt 0) {
        foreach ($c in $matchedCerts) {
            Write-Host "[2/3] Cert:\CurrentUser\Root から証明書を削除します: $($c.Subject) ($($c.Thumbprint))" -ForegroundColor Yellow
            Remove-Item -LiteralPath $c.PSPath -Force
        }
        Write-Host "[2/3] 該当 CA 証明書を Cert:\CurrentUser\Root から削除しました。" -ForegroundColor Green
    } else {
        Write-Host "[2/3] 該当 CA 証明書 ($targetThumbprint) は Cert:\CurrentUser\Root に見つかりませんでした。" -ForegroundColor Gray
    }
} else {
    Write-Warning "[2/3] 対象 ca.pem が見つからないためサムプリントを特定できず、Cert:\CurrentUser\Root の自動削除をスキップしました。"
    Write-Host "      手動確認コマンド: Get-ChildItem Cert:\CurrentUser\Root | Where-Object { `$_.Subject -like '*Copilot Telemetry Advisor*' }" -ForegroundColor Yellow
}

# 3. Remove %USERPROFILE%\.copilot-otel\ca.pem (and directory if empty)
if (Test-Path -LiteralPath $InstalledCertPath) {
    Remove-Item -LiteralPath $InstalledCertPath -Force
    Write-Host "[3/3] 配置済み証明書ファイルを削除しました: $InstalledCertPath" -ForegroundColor Green
} else {
    Write-Host "[3/3] 配置済み証明書ファイルは既に存在しませんでした: $InstalledCertPath" -ForegroundColor Gray
}

if (Test-Path -LiteralPath $InstallDir) {
    $remainingItems = @(Get-ChildItem -LiteralPath $InstallDir -Force -ErrorAction SilentlyContinue)
    if ($remainingItems.Count -eq 0) {
        Remove-Item -LiteralPath $InstallDir -Force
        Write-Host "      空ディレクトリも削除しました: $InstallDir" -ForegroundColor Gray
    }
}

Write-Host ""
Write-Host "============================================================" -ForegroundColor Green
Write-Host " アンインストールが完了しました" -ForegroundColor Green
Write-Host "============================================================" -ForegroundColor Green
Write-Host ""
Write-Host "[次の手順]" -ForegroundColor Yellow
Write-Host "  1. VS Code を完全に終了してから再起動してください（環境変数の削除を反映するため）。"
Write-Host "  2. ローカル HTTP 検証に戻す場合は、VS Code の settings.json で"
Write-Host "     `"github.copilot.chat.otel.otlpEndpoint`": `"http://127.0.0.1:4318`" に変更してください。"
Write-Host ""
