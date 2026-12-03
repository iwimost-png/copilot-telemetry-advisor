<#
.SYNOPSIS
    チームメンバーへ配布するクライアント導入パッケージ（フォルダおよび ZIP）を自動生成します。

.DESCRIPTION
    Windows PowerShell 5.1 および PowerShell 7+ 互換。
    配布物には以下の許可リストファイルのみを含め、秘密鍵 (*.key, *.pfx 等) の混入を
    ステージング前・後および ZIP 生成後の多段チェックで確実に防止します。
      - ca.pem                      (公開ルート CA 証明書のみ)
      - setup-copilot-otel.ps1      (管理者権限不要の導入スクリプト)
      - setup-copilot-otel.cmd      (ダブルクリック用ランチャー)
      - uninstall-copilot-otel.ps1  (管理者権限不要の解除スクリプト)
      - uninstall-copilot-otel.cmd  (ダブルクリック用ランチャー)
      - vscode-settings.example.json (チーム共有サーバー URL 埋め込み済み設定例)
      - README.md                   (クライアント向け簡易導入手順書)

.EXAMPLE
    .\scripts\server\build-client-bundle.ps1 `
      -ServerUrl "https://copilot-otel.internal:4318" `
      -CaCertPath "C:\ProgramData\copilot-telemetry-advisor\certs\ca.pem"

.EXAMPLE
    # ローカル検証用の配布パッケージ生成（既定 .\certs\ca.pem -> .\dist\copilot-otel-client(.zip)）
    .\scripts\server\build-client-bundle.ps1 -ServerUrl "https://localhost:4318"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ServerUrl,
    [string]$CaCertPath = "",
    [string]$OutDir = "",
    [string]$ZipPath = "",
    [switch]$NoZip,
    [switch]$SkipTestOnDoubleClick
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$ClientScriptsDir = Join-Path (Join-Path $RepoRoot "scripts") "client"

if ([string]::IsNullOrWhiteSpace($CaCertPath)) {
    $CaCertPath = Join-Path (Join-Path $RepoRoot "certs") "ca.pem"
}
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path (Join-Path $RepoRoot "dist") "copilot-otel-client"
}

# 1. Validate and normalize ServerUrl (must be HTTPS and free of shell metacharacters)
$rawUrl = $ServerUrl.Trim()
if ($rawUrl -match '["%&|<>^!`\s]') {
    throw "-ServerUrl contains unsafe or whitespace characters: '$rawUrl'"
}
$parsedUri = $null
if (-not [System.Uri]::TryCreate($rawUrl, [System.UriKind]::Absolute, [ref]$parsedUri)) {
    throw "Invalid -ServerUrl: '$rawUrl'. Example: https://copilot-otel.internal:4318"
}
if ($parsedUri.Scheme -ine "https") {
    throw "-ServerUrl must use https:// (got '$rawUrl'). Team shared collection requires TLS."
}

$baseUrl = $rawUrl.TrimEnd("/")
if ($baseUrl -match "(?i)/v1/traces$") {
    $baseUrl = $baseUrl.Substring(0, $baseUrl.Length - "/v1/traces".Length)
}
$tracesUrl = "$baseUrl/v1/traces"

# 2. Pre-flight security check on CA certificate (MUST be public certificate only, NEVER a private key)
if (-not (Test-Path -LiteralPath $CaCertPath)) {
    throw "CA certificate not found: $CaCertPath`nRun .\scripts\server\generate-certs.ps1 first."
}
$ResolvedCaCertPath = (Resolve-Path -LiteralPath $CaCertPath).Path
$forbiddenExts = @(".key", ".pfx", ".p12", ".jks", ".kdbx", ".env")
$caExt = [System.IO.Path]::GetExtension($ResolvedCaCertPath).ToLowerInvariant()
if ($forbiddenExts -contains $caExt) {
    throw "SECURITY ABORT: Refusing to bundle forbidden secret file extension '$caExt' ($ResolvedCaCertPath)."
}

$caPemContent = Get-Content -LiteralPath $ResolvedCaCertPath -Raw -Encoding UTF8
$privateKeyHeaderPattern = "-----BEGIN[^-\r\n]*PRIVATE\s+KEY-----"
if ($caPemContent -match $privateKeyHeaderPattern) {
    throw "SECURITY ABORT: '$ResolvedCaCertPath' contains a PRIVATE KEY block! Only public ca.pem may be distributed."
}
if ($caPemContent.IndexOf("-----BEGIN CERTIFICATE-----", [System.StringComparison]::Ordinal) -lt 0) {
    throw "Invalid CA certificate '$ResolvedCaCertPath': missing '-----BEGIN CERTIFICATE-----' header."
}

# Parse X.509 metadata for bundle README
$beginMarker = "-----BEGIN CERTIFICATE-----"
$endMarker = "-----END CERTIFICATE-----"
$sIdx = $caPemContent.IndexOf($beginMarker, [System.StringComparison]::Ordinal) + $beginMarker.Length
$eIdx = $caPemContent.IndexOf($endMarker, $sIdx, [System.StringComparison]::Ordinal)
if ($eIdx -lt 0) {
    throw "Malformed PEM certificate in '$ResolvedCaCertPath': missing '$endMarker'."
}
$caDer = [Convert]::FromBase64String(($caPemContent.Substring($sIdx, $eIdx - $sIdx) -replace "\s+", ""))
$caCertObj = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$caDer)
try {
    $caSubject = $caCertObj.Subject
    $caThumbprint = $caCertObj.Thumbprint
    $caNotAfterUtc = $caCertObj.NotAfter.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ssZ")
} finally {
    $caCertObj.Dispose()
}

# Verify required source client scripts exist
$srcSetupPs1 = Join-Path $ClientScriptsDir "setup-copilot-otel.ps1"
$srcUninstallPs1 = Join-Path $ClientScriptsDir "uninstall-copilot-otel.ps1"
$srcUninstallCmd = Join-Path $ClientScriptsDir "uninstall-copilot-otel.cmd"
foreach ($req in @($srcSetupPs1, $srcUninstallPs1, $srcUninstallCmd)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Required client script not found: $req"
    }
}

# 3. Prepare clean staging directory
if (Test-Path -LiteralPath $OutDir) {
    Remove-Item -LiteralPath $OutDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$ResolvedOutDir = (Resolve-Path -LiteralPath $OutDir).Path

if ([string]::IsNullOrWhiteSpace($ZipPath)) {
    $ZipPath = "$ResolvedOutDir.zip"
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$asciiEnc  = New-Object System.Text.ASCIIEncoding

try {
    # Copy public CA cert & client scripts
    Copy-Item -LiteralPath $ResolvedCaCertPath -Destination (Join-Path $ResolvedOutDir "ca.pem") -Force
    Copy-Item -LiteralPath $srcSetupPs1 -Destination (Join-Path $ResolvedOutDir "setup-copilot-otel.ps1") -Force
    Copy-Item -LiteralPath $srcUninstallPs1 -Destination (Join-Path $ResolvedOutDir "uninstall-copilot-otel.ps1") -Force
    Copy-Item -LiteralPath $srcUninstallCmd -Destination (Join-Path $ResolvedOutDir "uninstall-copilot-otel.cmd") -Force

    # Generate double-click setup launcher (pre-wired with -TestEndpoint unless -SkipTestOnDoubleClick)
    $setupCmdArgs = if ($SkipTestOnDoubleClick) {
        '%*'
    } else {
        "-TestEndpoint `"$tracesUrl`" %*"
    }
    $setupCmdBody = @(
        "@echo off",
        "setlocal",
        "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"%~dp0setup-copilot-otel.ps1`" $setupCmdArgs",
        'set "EXIT_CODE=%ERRORLEVEL%"',
        "echo.",
        'if not "%EXIT_CODE%"=="0" (',
        '    echo [ERROR] Setup exited with code %EXIT_CODE%. Review the messages above.',
        ")",
        "pause",
        "exit /b %EXIT_CODE%"
    ) -join "`r`n"
    [System.IO.File]::WriteAllText((Join-Path $ResolvedOutDir "setup-copilot-otel.cmd"), ($setupCmdBody + "`r`n"), $asciiEnc)

    # Generate team-specific vscode-settings.example.json
    $vsSettingsJson = @"
{
  "http.systemCertificates": true,
  "github.copilot.chat.otel.enabled": true,
  "github.copilot.chat.otel.exporterType": "otlp-http",
  "github.copilot.chat.otel.otlpEndpoint": "$baseUrl",
  "github.copilot.chat.otel.captureContent": true,
  "github.copilot.chat.otel.captureIdentity": false
}
"@
    [System.IO.File]::WriteAllText((Join-Path $ResolvedOutDir "vscode-settings.example.json"), ($vsSettingsJson + "`n"), $utf8NoBom)

    # Generate concise Japanese client README.md
    $clientReadme = @"
# GitHub Copilot テレメトリ クライアント導入手順（HTTPS / 独自 CA）

このフォルダは、チーム共有 OTel Collector（``$baseUrl``）へ安全に HTTPS 接続するための配布パッケージです。**管理者権限は不要**です。

## 同梱ファイル
- ``ca.pem`` — チーム独自ルート CA の公開証明書（秘密鍵は含まれません）
  - Subject: ``$caSubject``
  - Thumbprint: ``$caThumbprint``
  - 有効期限 (UTC): ``$caNotAfterUtc``
- ``setup-copilot-otel.cmd`` / ``setup-copilot-otel.ps1`` — 1 クリック導入スクリプト
- ``uninstall-copilot-otel.cmd`` / ``uninstall-copilot-otel.ps1`` — 解除スクリプト
- ``vscode-settings.example.json`` — VS Code 設定テンプレート

## 導入手順（所要時間：約 1 分）

1. この ZIP を任意のローカルフォルダへ展開します。
2. **``setup-copilot-otel.cmd`` をダブルクリック**します（PowerShell から ``.\setup-copilot-otel.ps1 -TestEndpoint "$tracesUrl"`` を直接実行しても同様です）。
   - Windows の「ルート証明書のインストール」確認ダイアログが表示されたら **「はい」** を選択してください。
   - 自動的に以下が設定され、サーバーへの HTTPS 疎通確認まで実施されます：
     - ``%USERPROFILE%\.copilot-otel\ca.pem`` への配置
     - ユーザー環境変数 ``OTEL_EXPORTER_OTLP_CERTIFICATE`` の設定
     - ``Cert:\CurrentUser\Root`` へのルート CA 登録
3. VS Code のユーザー設定（``settings.json``）を開き、同梱の ``vscode-settings.example.json`` の項目を追加します。
4. **VS Code を完全に終了（全ウィンドウを閉じる）してから再起動**します。
   - ※ コマンドパレットの「Reload Window」だけでは新しいユーザー環境変数が反映されません。

## Copilot CLI も併用する場合（任意）

PowerShell セッションまたはユーザー環境変数に以下を設定します（``OTEL_EXPORTER_OTLP_CERTIFICATE`` は手順 2 で設定済みです）：

``````powershell
`$env:COPILOT_OTEL_ENABLED = "true"
`$env:OTEL_EXPORTER_OTLP_ENDPOINT = "$baseUrl"
`$env:OTEL_EXPORTER_OTLP_PROTOCOL = "http/protobuf"
`$env:OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT = "true"
`$env:COPILOT_OTEL_CAPTURE_CONTENT = "true"
``````

## 解除手順・ローカル HTTP 検証へ戻す際の重要な注意

> **重要（HTTP 混在の罠）**:  
> ユーザー環境変数 ``OTEL_EXPORTER_OTLP_CERTIFICATE`` が残った状態で送信先 URL を ``http://127.0.0.1:4318`` に変更すると、Copilot の OTel 送信が**エラーを出さずに無音で停止**します。

ローカル HTTP 検証環境へ戻す場合、またはチーム利用を終了する場合は、必ず以下の順で解除してください：
1. **``uninstall-copilot-otel.cmd`` をダブルクリック**（または ``.\uninstall-copilot-otel.ps1`` を実行）。
2. VS Code の ``settings.json`` を更新し、**VS Code を完全終了→再起動**する。
"@
    [System.IO.File]::WriteAllText((Join-Path $ResolvedOutDir "README.md"), ($clientReadme + "`n"), $utf8NoBom)

    # 4. Strict post-staging security & allowlist audit (MUST contain zero private keys or unexpected files)
    $allowedFiles = @(
        "ca.pem",
        "setup-copilot-otel.ps1",
        "setup-copilot-otel.cmd",
        "uninstall-copilot-otel.ps1",
        "uninstall-copilot-otel.cmd",
        "vscode-settings.example.json",
        "README.md"
    )

    $stagedItems = @(Get-ChildItem -LiteralPath $ResolvedOutDir -Recurse -Force)
    foreach ($item in $stagedItems) {
        if ($item.PSIsContainer) {
            throw "SECURITY ABORT: Unexpected subdirectory found in client bundle: $($item.FullName)"
        }
        $ext = $item.Extension.ToLowerInvariant()
        if ($forbiddenExts -contains $ext) {
            throw "SECURITY ABORT: Forbidden secret file extension '$ext' found in client bundle: $($item.Name)"
        }
        if ($allowedFiles -notcontains $item.Name) {
            throw "SECURITY ABORT: Non-allowlisted file found in client bundle: $($item.Name)"
        }
        $rawText = Get-Content -LiteralPath $item.FullName -Raw -Encoding UTF8
        if ($rawText -match $privateKeyHeaderPattern) {
            throw "SECURITY ABORT: Private key material detected inside staged file '$($item.Name)'!"
        }
    }
    Write-Host "[Audit] Staged directory passed allowlist & secret-leakage checks ($($stagedItems.Count) files)." -ForegroundColor Green

    # 5. Create ZIP archive and audit its entries independently
    if (-not $NoZip) {
        $zipParent = Split-Path -Parent $ZipPath
        if (-not [string]::IsNullOrWhiteSpace($zipParent)) {
            New-Item -ItemType Directory -Force -Path $zipParent | Out-Null
        }
        if (Test-Path -LiteralPath $ZipPath) {
            Remove-Item -LiteralPath $ZipPath -Force
        }

        Compress-Archive -Path (Join-Path $ResolvedOutDir "*") -DestinationPath $ZipPath -Force

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zipArchive = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
        try {
            if ($zipArchive.Entries.Count -ne $allowedFiles.Count) {
                throw "SECURITY ABORT: ZIP entry count ($($zipArchive.Entries.Count)) does not match expected allowlist count ($($allowedFiles.Count))."
            }
            foreach ($entry in $zipArchive.Entries) {
                $entryExt = [System.IO.Path]::GetExtension($entry.Name).ToLowerInvariant()
                if ($forbiddenExts -contains $entryExt) {
                    throw "SECURITY ABORT: Forbidden extension '$entryExt' detected inside ZIP: $($entry.FullName)"
                }
                if ($allowedFiles -notcontains $entry.FullName) {
                    throw "SECURITY ABORT: Unexpected entry detected inside ZIP: $($entry.FullName)"
                }
                $sr = New-Object System.IO.StreamReader($entry.Open(), [System.Text.Encoding]::UTF8)
                try {
                    $entryContent = $sr.ReadToEnd()
                    if ($entryContent -match $privateKeyHeaderPattern) {
                        throw "SECURITY ABORT: Private key material detected inside ZIP entry '$($entry.FullName)'!"
                    }
                } finally {
                    $sr.Dispose()
                }
            }
        } finally {
            $zipArchive.Dispose()
        }
        Write-Host "[Audit] ZIP archive passed allowlist & secret-leakage checks: $ZipPath" -ForegroundColor Green
    }

    Write-Host ""
    Write-Host "=== Client Distribution Bundle Ready ===" -ForegroundColor Green
    Write-Host "Server Endpoint  : $baseUrl"
    Write-Host "Included CA      : $caSubject ($caThumbprint)"
    Write-Host "Bundle Folder    : $ResolvedOutDir"
    if (-not $NoZip) {
        Write-Host "Bundle ZIP       : $ZipPath"
    }
    Write-Host "Security Check   : PASSED (0 private keys / 0 non-allowlisted files)" -ForegroundColor Green
} catch {
    # Clean up potentially unsafe partial artifacts on failure
    if (Test-Path -LiteralPath $ResolvedOutDir) {
        Remove-Item -LiteralPath $ResolvedOutDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (-not $NoZip -and (Test-Path -LiteralPath $ZipPath)) {
        Remove-Item -LiteralPath $ZipPath -Force -ErrorAction SilentlyContinue
    }
    throw
}
