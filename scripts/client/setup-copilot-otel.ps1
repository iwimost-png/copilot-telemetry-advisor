<#
.SYNOPSIS
    管理者権限不要で、チーム共有 OTel Collector (HTTPS) 向けの独自ルート CA 証明書を導入します。

.DESCRIPTION
    Windows PowerShell 5.1 および PowerShell 7+ 互換（管理者権限不要）。
    以下を自動的に実施します:
      1. 同フォルダの ca.pem を %USERPROFILE%\.copilot-otel\ca.pem へコピー
      2. ユーザー環境変数 OTEL_EXPORTER_OTLP_CERTIFICATE に配置先フルパスを設定
         （※ NODE_EXTRA_CA_CERTS は Copilot OTel では効かないため設定しません）
      3. Cert:\CurrentUser\Root へルート CA を登録（VS Code の http.systemCertificates 向け）
      4. 任意で -TestEndpoint 指定時に、証明書検証を有効にしたまま HTTPS 疎通確認を実施

    注意（HTTP 混在の罠）:
      OTEL_EXPORTER_OTLP_CERTIFICATE が設定された状態で送信先 URL を http:// に戻すと、
      Copilot 側の OTel 送信が無音で停止します。ローカル HTTP 検証へ戻す際は、
      必ず uninstall-copilot-otel.ps1 を先に実行してください。

.EXAMPLE
    .\setup-copilot-otel.ps1

.EXAMPLE
    .\setup-copilot-otel.ps1 -TestEndpoint "https://copilot-otel.internal:4318/v1/traces"
#>
[CmdletBinding()]
param(
    [string]$CaCertPath = "",
    [string]$InstallDir = "",
    [string]$TestEndpoint = "",
    [switch]$SkipCertStore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Ensure TLS 1.2 on Windows PowerShell 5.1
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
    # Managed by OS on newer runtimes
}

if ([string]::IsNullOrWhiteSpace($CaCertPath)) {
    $CaCertPath = Join-Path $PSScriptRoot "ca.pem"
}
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:USERPROFILE ".copilot-otel"
}

function Import-PemCertificateObject {
    param([string]$Path)
    $pemText = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    if ($pemText -match "PRIVATE\s+KEY") {
        throw "セキュリティエラー: '$Path' に秘密鍵が含まれています。配布用の公開 CA 証明書 (ca.pem) のみを指定してください。"
    }
    $beginMarker = "-----BEGIN CERTIFICATE-----"
    $endMarker = "-----END CERTIFICATE-----"
    $startIdx = $pemText.IndexOf($beginMarker, [System.StringComparison]::Ordinal)
    if ($startIdx -lt 0) {
        throw "無効な証明書ファイルです: '$Path' に '-----BEGIN CERTIFICATE-----' が見つかりません。"
    }
    $contentStart = $startIdx + $beginMarker.Length
    $endIdx = $pemText.IndexOf($endMarker, $contentStart, [System.StringComparison]::Ordinal)
    if ($endIdx -lt 0) {
        throw "無効な証明書ファイルです: '$Path' に '-----END CERTIFICATE-----' が見つかりません。"
    }
    $b64 = ($pemText.Substring($contentStart, $endIdx - $contentStart) -replace "\s+", "")
    $der = [Convert]::FromBase64String($b64)
    return (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$der))
}

function Normalize-TracesEndpoint {
    param([string]$RawUrl)
    $u = $RawUrl.Trim()
    if ([string]::IsNullOrWhiteSpace($u)) { return "" }
    if ($u -match "^http://") {
        throw "-TestEndpoint には https:// URL を指定してください（指定値: '$u'）。OTEL_EXPORTER_OTLP_CERTIFICATE 設定中は http:// 送信できません。"
    }
    if ($u -notmatch "^https://") {
        throw "-TestEndpoint は https:// で始まる URL を指定してください（指定値: '$u'）。"
    }
    $trimmed = $u.TrimEnd("/")
    if ($trimmed -notmatch "/v1/traces$") {
        return "$trimmed/v1/traces"
    }
    return $trimmed
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " Copilot Telemetry Advisor - クライアント TLS 証明書セットアップ" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

# 1. Validate source ca.pem
if (-not (Test-Path -LiteralPath $CaCertPath)) {
    throw "ルート CA 証明書が見つかりません: $CaCertPath`n配布フォルダ内の ca.pem と同じ場所から実行してください。"
}
$ResolvedSourceCert = (Resolve-Path -LiteralPath $CaCertPath).Path
$certObj = Import-PemCertificateObject -Path $ResolvedSourceCert
try {
    $thumbprint = $certObj.Thumbprint
    $subject = $certObj.Subject
    $notAfterUtc = $certObj.NotAfter.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ssZ")
} finally {
    $certObj.Dispose()
}

Write-Host "[対象 CA 証明書]"
Write-Host "  ファイル    : $ResolvedSourceCert"
Write-Host "  Subject     : $subject"
Write-Host "  Thumbprint  : $thumbprint"
Write-Host "  有効期限    : $notAfterUtc"
Write-Host ""

# 2. Copy ca.pem to %USERPROFILE%\.copilot-otel\ca.pem
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$ResolvedInstallDir = (Resolve-Path -LiteralPath $InstallDir).Path
$DestCertPath = Join-Path $ResolvedInstallDir "ca.pem"

if (-not [string]::Equals($ResolvedSourceCert, $DestCertPath, [System.StringComparison]::OrdinalIgnoreCase)) {
    Copy-Item -LiteralPath $ResolvedSourceCert -Destination $DestCertPath -Force
    Write-Host "[1/3] CA 証明書を配置しました: $DestCertPath" -ForegroundColor Green
} else {
    Write-Host "[1/3] CA 証明書は既に配置先と同一です: $DestCertPath" -ForegroundColor Green
}

# 3. Set User environment variable OTEL_EXPORTER_OTLP_CERTIFICATE (NOT NODE_EXTRA_CA_CERTS)
[Environment]::SetEnvironmentVariable("OTEL_EXPORTER_OTLP_CERTIFICATE", $DestCertPath, "User")
$env:OTEL_EXPORTER_OTLP_CERTIFICATE = $DestCertPath
Write-Host "[2/3] ユーザー環境変数を設定しました:" -ForegroundColor Green
Write-Host "      OTEL_EXPORTER_OTLP_CERTIFICATE = $DestCertPath"

# 4. Import into CurrentUser\Root (no Administrator privileges required)
if (-not $SkipCertStore) {
    $existingCert = Get-ChildItem -Path "Cert:\CurrentUser\Root" -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -ieq $thumbprint } |
        Select-Object -First 1

    if ($null -ne $existingCert) {
        Write-Host "[3/3] 信頼済みルート証明機関 (Cert:\CurrentUser\Root) に既に登録済みです（スキップ）。" -ForegroundColor Green
    } else {
        Write-Host "[3/3] 信頼済みルート証明機関 (Cert:\CurrentUser\Root) へ登録します..." -ForegroundColor Yellow
        Write-Host "      ※ Windows のセキュリティ警告ダイアログが表示された場合は「はい」を選択してください。" -ForegroundColor Yellow

        $importCmd = Get-Command "Import-Certificate" -ErrorAction SilentlyContinue
        if ($null -ne $importCmd) {
            Import-Certificate -FilePath $DestCertPath -CertStoreLocation "Cert:\CurrentUser\Root" | Out-Null
        } else {
            $storeCert = Import-PemCertificateObject -Path $DestCertPath
            $store = New-Object System.Security.Cryptography.X509Certificates.X509Store(
                [System.Security.Cryptography.X509Certificates.StoreName]::Root,
                [System.Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser
            )
            try {
                $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
                $store.Add($storeCert)
            } finally {
                $store.Close()
                $storeCert.Dispose()
            }
        }
        Write-Host "[3/3] Cert:\CurrentUser\Root への登録が完了しました。" -ForegroundColor Green
    }
} else {
    Write-Host "[3/3] -SkipCertStore 指定のため Cert:\CurrentUser\Root 登録をスキップしました。" -ForegroundColor Yellow
}

# 5. Optional strict HTTPS connectivity verification (NO certificate validation bypass)
if (-not [string]::IsNullOrWhiteSpace($TestEndpoint)) {
    $normalizedEndpoint = Normalize-TracesEndpoint -RawUrl $TestEndpoint
    Write-Host ""
    Write-Host "[疎通テスト] $normalizedEndpoint へ正規 TLS 検証付きで接続確認します..." -ForegroundColor Cyan

    $emptyPayloadBytes = [System.Text.Encoding]::UTF8.GetBytes('{"resourceSpans":[]}')
    $osTestOk = $false
    $pemTestOk = $false

    # 5a. Verify via Windows CurrentUser\Root trust store (Invoke-RestMethod, strict validation)
    if (-not $SkipCertStore) {
        try {
            $null = Invoke-RestMethod `
                -Uri $normalizedEndpoint `
                -Method Post `
                -Body $emptyPayloadBytes `
                -ContentType "application/json; charset=utf-8" `
                -TimeoutSec 10
            $osTestOk = $true
            Write-Host "  [PASS] Windows 証明書ストア経由の HTTPS 疎通成功（証明書エラーなし）" -ForegroundColor Green
        } catch {
            Write-Host "  [FAIL] Windows 証明書ストア経由の HTTPS 疎通に失敗しました: $_" -ForegroundColor Red
        }
    }

    # 5b. Independently verify PEM file directly via curl.exe --cacert (mirrors OTEL_EXPORTER_OTLP_CERTIFICATE)
    $curlCmd = Get-Command "curl.exe" -ErrorAction SilentlyContinue
    if ($null -ne $curlCmd) {
        $tmpPayload = Join-Path ([System.IO.Path]::GetTempPath()) ("cta-probe-" + [Guid]::NewGuid().ToString("N") + ".json")
        $tmpResp = Join-Path ([System.IO.Path]::GetTempPath()) ("cta-resp-" + [Guid]::NewGuid().ToString("N") + ".txt")
        try {
            [System.IO.File]::WriteAllBytes($tmpPayload, $emptyPayloadBytes)
            $curlStatus = & $curlCmd.Source -sS --max-time 10 --cacert $DestCertPath `
                -X POST -H "Content-Type: application/json" `
                --data-binary "@$tmpPayload" `
                -o $tmpResp -w "%{http_code}" $normalizedEndpoint 2>&1
            $curlCode = ("$curlStatus").Trim()
            if ($LASTEXITCODE -eq 0 -and $curlCode -match "^2\d\d$") {
                $pemTestOk = $true
                Write-Host "  [PASS] ca.pem (--cacert) 直接検証での HTTPS 疎通成功 (HTTP $curlCode)" -ForegroundColor Green
            } else {
                Write-Host "  [FAIL] ca.pem (--cacert) 直接検証での HTTPS 疎通に失敗しました (exit=$LASTEXITCODE): $curlCode" -ForegroundColor Red
            }
        } finally {
            Remove-Item -LiteralPath $tmpPayload -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $tmpResp -Force -ErrorAction SilentlyContinue
        }
    }

    if ((-not $SkipCertStore -and -not $osTestOk) -or ($null -ne $curlCmd -and -not $pemTestOk)) {
        Write-Host ""
        Write-Host "[確認ポイント]" -ForegroundColor Yellow
        Write-Host "  1. サーバー側で otelcol-contrib.exe (config.tls.yaml) が起動しているか"
        Write-Host "  2. サーバー側 Windows ファイアウォールで TCP 4318 が社内サブネットから許可されているか"
        Write-Host "  3. 接続先ホスト名／IP がサーバー証明書の SAN (Subject Alternative Name) に含まれているか"
        Write-Host "  4. 登録ダイアログで「キャンセル」を押していないか"
        exit 1
    }
}

Write-Host ""
Write-Host "============================================================" -ForegroundColor Green
Write-Host " セットアップが完了しました" -ForegroundColor Green
Write-Host "============================================================" -ForegroundColor Green
Write-Host ""
Write-Host "[次の必須手順]" -ForegroundColor Yellow
Write-Host "  1. VS Code の設定 (settings.json) にチーム共有用 https:// エンドポイントを設定してください"
Write-Host "     （同梱の vscode-settings.example.json を参照）"
Write-Host "  2. VS Code を完全に終了（すべてのウィンドウを閉じる）してから再起動してください。" -ForegroundColor Yellow
Write-Host "     ※ コマンドパレットの 'Reload Window' だけでは新しい環境変数が反映されません！" -ForegroundColor Red
Write-Host ""
Write-Host "[重要注意：ローカル http:// 環境へ戻す場合]" -ForegroundColor Magenta
Write-Host "  OTEL_EXPORTER_OTLP_CERTIFICATE が設定された状態で送信先 URL が http:// のままだと、"
Write-Host "  Copilot 側の OTel 送信が無音で停止します。"
Write-Host "  ローカル検証（http://127.0.0.1:4318）へ戻す場合は、必ず先に"
Write-Host "  uninstall-copilot-otel.ps1（または uninstall-copilot-otel.cmd）を実行してください。"
Write-Host ""
