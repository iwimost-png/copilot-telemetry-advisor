<#
.SYNOPSIS
    Generates a private Root CA (ca.pem / ca.key) and a SAN-enabled server certificate
    (server.crt / server.key) for direct TLS termination on otelcol-contrib.exe.

.DESCRIPTION
    Uses only Windows built-in PowerShell + .NET cryptography classes (no OpenSSL required).
    Compatible with Windows PowerShell 5.1 (.NET Framework 4.7.2+) and PowerShell 7+.

    Safety guards:
      - Refuses to overwrite an existing Root CA unless -Force is explicitly specified.
      - Use -ServerOnly to issue or renew server.crt / server.key signed by the existing CA
        without changing ca.pem (clients do NOT need to re-import ca.pem).

.EXAMPLE
    # Generate a new Root CA + server certificate for a team server (DNS + IP in SAN)
    .\scripts\server\generate-certs.ps1 `
      -DnsNames "copilot-otel.internal","localhost" `
      -IpAddresses "192.168.1.50","127.0.0.1" `
      -OutDir "C:\ProgramData\copilot-telemetry-advisor\certs"

.EXAMPLE
    # Renew or re-issue ONLY the server certificate (e.g. adding a new DNS/IP SAN) using existing CA
    .\scripts\server\generate-certs.ps1 `
      -ServerOnly `
      -DnsNames "copilot-otel.internal","copilot-otel-02.internal","localhost" `
      -IpAddresses "192.168.1.50","127.0.0.1" `
      -OutDir "C:\ProgramData\copilot-telemetry-advisor\certs"

.EXAMPLE
    # Self-contained local HTTPS test certificate (stored in gitignored .\certs)
    .\scripts\server\generate-certs.ps1 -DnsNames "localhost" -IpAddresses "127.0.0.1"
#>
[CmdletBinding()]
param(
    [string[]]$DnsNames = @(),
    [string[]]$IpAddresses = @(),
    [string]$OutDir = "",
    [string]$CaCommonName = "Copilot Telemetry Advisor Local Root CA",
    [string]$ServerCommonName = "",
    [int]$CaValidityDays = 3650,
    [int]$ServerValidityDays = 825,
    [int]$CaKeySize = 4096,
    [int]$ServerKeySize = 2048,
    [switch]$ServerOnly,
    [switch]$Force,
    [switch]$RestrictKeyAcl
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Verify .NET Framework 4.7.2+ / .NET Core+ CertificateRequest availability
try {
    [void][System.Security.Cryptography.X509Certificates.CertificateRequest]
    [void][System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]
} catch {
    throw "System.Security.Cryptography.X509Certificates.CertificateRequest is not available. Ensure .NET Framework 4.7.2+ (Windows 10 1803+ / Server 2019+) or PowerShell 7+ is installed."
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RepoRoot "certs"
}

if ($CaValidityDays -lt 1) { throw "-CaValidityDays must be >= 1." }
if ($ServerValidityDays -lt 1) { throw "-ServerValidityDays must be >= 1." }
if ($CaKeySize -lt 2048) { throw "-CaKeySize must be >= 2048." }
if ($ServerKeySize -lt 2048) { throw "-ServerKeySize must be >= 2048." }

# Normalize and validate DNS names and IP addresses (also handles comma-separated single strings)
$normalizedDns = New-Object System.Collections.Generic.List[string]
$seenDns = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $DnsNames) {
    if ([string]::IsNullOrWhiteSpace($entry)) { continue }
    foreach ($part in ($entry -split ",")) {
        $d = $part.Trim()
        if ([string]::IsNullOrWhiteSpace($d)) { continue }
        if ($d -match "://|/|\s|:") {
            throw "Invalid DNS name '$d'. Specify a bare hostname (e.g. 'copilot-otel.internal') without scheme, port, or path."
        }
        if ($seenDns.Add($d)) {
            $normalizedDns.Add($d)
        }
    }
}

$normalizedIps = New-Object System.Collections.Generic.List[System.Net.IPAddress]
$seenIps = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $IpAddresses) {
    if ([string]::IsNullOrWhiteSpace($entry)) { continue }
    foreach ($part in ($entry -split ",")) {
        $rawIp = $part.Trim()
        if ([string]::IsNullOrWhiteSpace($rawIp)) { continue }
        $parsedIp = $null
        if (-not [System.Net.IPAddress]::TryParse($rawIp, [ref]$parsedIp)) {
            throw "Invalid IP address '$rawIp'."
        }
        $canonical = $parsedIp.ToString()
        if ($seenIps.Add($canonical)) {
            $normalizedIps.Add($parsedIp)
        }
    }
}

if ($normalizedDns.Count -eq 0 -and $normalizedIps.Count -eq 0) {
    throw "At least one -DnsNames or -IpAddresses entry is required so SAN (Subject Alternative Name) is populated. Example: .\scripts\server\generate-certs.ps1 -DnsNames 'copilot-otel.internal','localhost' -IpAddresses '192.168.1.50','127.0.0.1'"
}

if ([string]::IsNullOrWhiteSpace($ServerCommonName)) {
    if ($normalizedDns.Count -gt 0) {
        $ServerCommonName = $normalizedDns[0]
    } else {
        $ServerCommonName = $normalizedIps[0].ToString()
    }
}

# ==============================================================================
# Helper functions (Windows PowerShell 5.1 & PowerShell 7+ compatible)
# ==============================================================================

function Escape-X500Value {
    param([string]$Value)
    $v = $Value.Trim()
    if ([string]::IsNullOrWhiteSpace($v)) {
        throw "Certificate Common Name (CN) cannot be empty."
    }
    $v = $v.Replace("\", "\\").Replace(",", "\,").Replace("+", "\+").Replace('"', '\"').Replace("<", "\<").Replace(">", "\>").Replace(";", "\;")
    return $v
}

function New-RsaKey {
    param([int]$KeySize)
    if ($PSVersionTable.PSEdition -eq "Core") {
        return [System.Security.Cryptography.RSA]::Create($KeySize)
    } else {
        return (New-Object System.Security.Cryptography.RSACng($KeySize))
    }
}

function New-RsaFromParameters {
    param([System.Security.Cryptography.RSAParameters]$Parameters)
    $rsa = if ($PSVersionTable.PSEdition -eq "Core") {
        [System.Security.Cryptography.RSA]::Create()
    } else {
        New-Object System.Security.Cryptography.RSACng
    }
    $rsa.ImportParameters($Parameters)
    return $rsa
}

function New-PositiveSerialNumber {
    param([int]$ByteCount = 16)
    $bytes = New-Object byte[] $ByteCount
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    } finally {
        $rng.Dispose()
    }
    # Clear MSB to ensure positive ASN.1 INTEGER; ensure first byte is non-zero so DER encoding keeps full width
    $bytes[0] = $bytes[0] -band 0x7F
    if ($bytes[0] -eq 0) { $bytes[0] = 0x01 }
    return ,([byte[]]$bytes)
}

function ConvertTo-DerLength {
    param([int]$Length)
    if ($Length -lt 0) { throw "DER length cannot be negative." }
    if ($Length -lt 0x80) {
        return ,([byte[]]@([byte]$Length))
    }
    $octets = New-Object System.Collections.Generic.List[byte]
    $remaining = $Length
    while ($remaining -gt 0) {
        $octets.Insert(0, [byte]($remaining -band 0xFF))
        $remaining = [int]([Math]::Floor($remaining / 256))
    }
    $result = New-Object byte[] ($octets.Count + 1)
    $result[0] = [byte](0x80 -bor $octets.Count)
    for ($i = 0; $i -lt $octets.Count; $i++) {
        $result[$i + 1] = $octets[$i]
    }
    return ,([byte[]]$result)
}

function ConvertTo-DerTlv {
    param([byte]$Tag, [byte[]]$Value)
    $lenBytes = ConvertTo-DerLength -Length $Value.Length
    $ms = New-Object System.IO.MemoryStream
    try {
        $ms.WriteByte($Tag)
        $ms.Write($lenBytes, 0, $lenBytes.Length)
        if ($Value.Length -gt 0) {
            $ms.Write($Value, 0, $Value.Length)
        }
        return ,([byte[]]$ms.ToArray())
    } finally {
        $ms.Dispose()
    }
}

function ConvertTo-DerInteger {
    param([byte[]]$UnsignedBigEndian)
    if ($null -eq $UnsignedBigEndian -or $UnsignedBigEndian.Length -eq 0) {
        return ,(ConvertTo-DerTlv -Tag 0x02 -Value ([byte[]]@(0x00)))
    }
    $offset = 0
    while ($offset -lt ($UnsignedBigEndian.Length - 1) -and $UnsignedBigEndian[$offset] -eq 0x00) {
        $offset++
    }
    $len = $UnsignedBigEndian.Length - $offset
    $needsSignByte = ($UnsignedBigEndian[$offset] -ge 0x80)
    $payloadLen = if ($needsSignByte) { $len + 1 } else { $len }
    $payload = New-Object byte[] $payloadLen
    if ($needsSignByte) {
        $payload[0] = 0x00
        [Array]::Copy($UnsignedBigEndian, $offset, $payload, 1, $len)
    } else {
        [Array]::Copy($UnsignedBigEndian, $offset, $payload, 0, $len)
    }
    return ,(ConvertTo-DerTlv -Tag 0x02 -Value $payload)
}

function ConvertTo-Pem {
    param([string]$Label, [byte[]]$DerBytes)
    $b64 = [Convert]::ToBase64String($DerBytes)
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append("-----BEGIN $Label-----`n")
    for ($i = 0; $i -lt $b64.Length; $i += 64) {
        $chunkLen = [Math]::Min(64, $b64.Length - $i)
        [void]$sb.Append($b64.Substring($i, $chunkLen))
        [void]$sb.Append("`n")
    }
    [void]$sb.Append("-----END $Label-----`n")
    return $sb.ToString()
}

function ConvertFrom-Pem {
    param([string]$PemText, [string]$ExpectedLabel)
    $beginMarker = "-----BEGIN $ExpectedLabel-----"
    $endMarker = "-----END $ExpectedLabel-----"
    $startIdx = $PemText.IndexOf($beginMarker, [System.StringComparison]::Ordinal)
    if ($startIdx -lt 0) { return $null }
    $contentStart = $startIdx + $beginMarker.Length
    $endIdx = $PemText.IndexOf($endMarker, $contentStart, [System.StringComparison]::Ordinal)
    if ($endIdx -lt 0) { throw "Malformed PEM block: missing '$endMarker'." }
    $b64 = ($PemText.Substring($contentStart, $endIdx - $contentStart) -replace "\s+", "")
    return ,([byte[]][Convert]::FromBase64String($b64))
}

function Export-RsaPrivateKeyPkcs8Pem {
    param([System.Security.Cryptography.RSA]$Rsa)
    $p = $Rsa.ExportParameters($true)

    # RFC 8017 RSAPrivateKey (PKCS#1)
    $pkcs1Body = New-Object System.IO.MemoryStream
    try {
        $parts = @(
            (ConvertTo-DerInteger -UnsignedBigEndian ([byte[]]@(0x00))),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.Modulus),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.Exponent),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.D),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.P),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.Q),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.DP),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.DQ),
            (ConvertTo-DerInteger -UnsignedBigEndian $p.InverseQ)
        )
        foreach ($part in $parts) {
            $pkcs1Body.Write($part, 0, $part.Length)
        }
        $pkcs1Seq = ConvertTo-DerTlv -Tag 0x30 -Value $pkcs1Body.ToArray()
    } finally {
        $pkcs1Body.Dispose()
    }

    # RFC 5208 PrivateKeyInfo (PKCS#8)
    $rsaAlgId = [byte[]]@(
        0x30, 0x0D,
        0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01, # OID 1.2.840.113549.1.1.1 (rsaEncryption)
        0x05, 0x00                                                        # NULL
    )
    $versionDer = [byte[]]@(0x02, 0x01, 0x00)
    $privKeyOctet = ConvertTo-DerTlv -Tag 0x04 -Value $pkcs1Seq

    $pkcs8Body = New-Object System.IO.MemoryStream
    try {
        $pkcs8Body.Write($versionDer, 0, $versionDer.Length)
        $pkcs8Body.Write($rsaAlgId, 0, $rsaAlgId.Length)
        $pkcs8Body.Write($privKeyOctet, 0, $privKeyOctet.Length)
        $pkcs8Der = ConvertTo-DerTlv -Tag 0x30 -Value $pkcs8Body.ToArray()
    } finally {
        $pkcs8Body.Dispose()
    }

    return (ConvertTo-Pem -Label "PRIVATE KEY" -DerBytes $pkcs8Der)
}

function Read-DerElement {
    param([byte[]]$Data, [ref]$Offset)
    $pos = $Offset.Value
    if ($pos -ge $Data.Length) { throw "Unexpected end of ASN.1 DER data." }
    $tag = $Data[$pos]
    $pos++
    if ($pos -ge $Data.Length) { throw "Unexpected end of ASN.1 DER length." }
    $firstLen = $Data[$pos]
    $pos++
    $len = 0
    if (($firstLen -band 0x80) -eq 0) {
        $len = [int]$firstLen
    } else {
        $numOctets = [int]($firstLen -band 0x7F)
        if ($numOctets -eq 0 -or $numOctets -gt 4) {
            throw "Unsupported ASN.1 DER length encoding ($numOctets octets)."
        }
        if (($pos + $numOctets) -gt $Data.Length) {
            throw "Truncated ASN.1 DER length octets."
        }
        for ($i = 0; $i -lt $numOctets; $i++) {
            $len = ($len * 256) + [int]$Data[$pos]
            $pos++
        }
    }
    if (($pos + $len) -gt $Data.Length) {
        throw "Truncated ASN.1 DER value (expected $len bytes)."
    }
    $val = New-Object byte[] $len
    if ($len -gt 0) {
        [Array]::Copy($Data, $pos, $val, 0, $len)
    }
    $Offset.Value = $pos + $len
    return @{ Tag = $tag; Value = $val }
}

function ConvertFrom-DerUnsignedInteger {
    param([byte[]]$RawBytes, [int]$FixedLength = 0)
    $offset = 0
    while ($offset -lt ($RawBytes.Length - 1) -and $RawBytes[$offset] -eq 0x00) {
        $offset++
    }
    $len = $RawBytes.Length - $offset
    if ($FixedLength -gt 0) {
        if ($len -gt $FixedLength) {
            throw "ASN.1 RSA integer length ($len) exceeds expected fixed width ($FixedLength)."
        }
        $out = New-Object byte[] $FixedLength
        [Array]::Copy($RawBytes, $offset, $out, $FixedLength - $len, $len)
        return ,([byte[]]$out)
    }
    $trimmed = New-Object byte[] $len
    [Array]::Copy($RawBytes, $offset, $trimmed, 0, $len)
    return ,([byte[]]$trimmed)
}

function Import-RsaPrivateKeyFromPemFile {
    param([string]$Path)
    $pemText = Get-Content -LiteralPath $Path -Raw -Encoding UTF8

    $pkcs1Der = $null
    $pkcs8Der = ConvertFrom-Pem -PemText $pemText -ExpectedLabel "PRIVATE KEY"
    if ($null -ne $pkcs8Der) {
        $o = 0
        $outer = Read-DerElement -Data $pkcs8Der -Offset ([ref]$o)
        if ($outer.Tag -ne 0x30) { throw "Invalid PKCS#8 PRIVATE KEY: expected SEQUENCE." }
        $innerOffset = 0
        $ver = Read-DerElement -Data $outer.Value -Offset ([ref]$innerOffset)
        $alg = Read-DerElement -Data $outer.Value -Offset ([ref]$innerOffset)
        $oct = Read-DerElement -Data $outer.Value -Offset ([ref]$innerOffset)
        if ($ver.Tag -ne 0x02 -or $alg.Tag -ne 0x30 -or $oct.Tag -ne 0x04) {
            throw "Invalid PKCS#8 PRIVATE KEY structure."
        }
        $pkcs1Der = $oct.Value
    } else {
        $pkcs1Der = ConvertFrom-Pem -PemText $pemText -ExpectedLabel "RSA PRIVATE KEY"
        if ($null -eq $pkcs1Der) {
            throw "Unsupported or invalid private key PEM in '$Path'. Expected 'BEGIN PRIVATE KEY' (PKCS#8) or 'BEGIN RSA PRIVATE KEY' (PKCS#1)."
        }
    }

    $p1Off = 0
    $seq = Read-DerElement -Data $pkcs1Der -Offset ([ref]$p1Off)
    if ($seq.Tag -ne 0x30) { throw "Invalid PKCS#1 RSAPrivateKey: expected SEQUENCE." }

    $fOff = 0
    $fields = New-Object System.Collections.Generic.List[byte[]]
    for ($i = 0; $i -lt 9; $i++) {
        $el = Read-DerElement -Data $seq.Value -Offset ([ref]$fOff)
        if ($el.Tag -ne 0x02) { throw "Invalid PKCS#1 RSAPrivateKey: expected INTEGER at field $i." }
        $fields.Add([byte[]]$el.Value)
    }

    $modulus = ConvertFrom-DerUnsignedInteger -RawBytes $fields[1] -FixedLength 0
    $keyBytes = $modulus.Length
    if (($keyBytes % 2) -ne 0) {
        $keyBytes++
        $modulus = ConvertFrom-DerUnsignedInteger -RawBytes $fields[1] -FixedLength $keyBytes
    }
    $halfBytes = [int]($keyBytes / 2)

    $rsaParams = New-Object System.Security.Cryptography.RSAParameters
    $rsaParams.Modulus  = $modulus
    $rsaParams.Exponent = ConvertFrom-DerUnsignedInteger -RawBytes $fields[2] -FixedLength 0
    $rsaParams.D        = ConvertFrom-DerUnsignedInteger -RawBytes $fields[3] -FixedLength $keyBytes
    $rsaParams.P        = ConvertFrom-DerUnsignedInteger -RawBytes $fields[4] -FixedLength $halfBytes
    $rsaParams.Q        = ConvertFrom-DerUnsignedInteger -RawBytes $fields[5] -FixedLength $halfBytes
    $rsaParams.DP       = ConvertFrom-DerUnsignedInteger -RawBytes $fields[6] -FixedLength $halfBytes
    $rsaParams.DQ       = ConvertFrom-DerUnsignedInteger -RawBytes $fields[7] -FixedLength $halfBytes
    $rsaParams.InverseQ = ConvertFrom-DerUnsignedInteger -RawBytes $fields[8] -FixedLength $halfBytes

    return (New-RsaFromParameters -Parameters $rsaParams)
}

function Import-X509CertificateFromPemFile {
    param([string]$Path)
    $pemText = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    $der = ConvertFrom-Pem -PemText $pemText -ExpectedLabel "CERTIFICATE"
    if ($null -eq $der) {
        throw "Invalid PEM certificate file '$Path': missing 'BEGIN CERTIFICATE' block."
    }
    return (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$der))
}

function ConvertFrom-HexString {
    param([string]$Hex)
    $clean = ($Hex -replace "[^0-9A-Fa-f]", "")
    if (($clean.Length % 2) -ne 0) { throw "Invalid hex string length." }
    $len = [int]($clean.Length / 2)
    $bytes = New-Object byte[] $len
    for ($i = 0; $i -lt $len; $i++) {
        $bytes[$i] = [Convert]::ToByte($clean.Substring($i * 2, 2), 16)
    }
    return ,([byte[]]$bytes)
}

function New-AuthorityKeyIdentifierExtension {
    param([System.Security.Cryptography.X509Certificates.X509Certificate2]$IssuerCert)
    foreach ($ext in $IssuerCert.Extensions) {
        if ($ext.Oid.Value -eq "2.5.29.14") {
            $skiExt = New-Object System.Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension($ext, $ext.Critical)
            if (-not [string]::IsNullOrWhiteSpace($skiExt.SubjectKeyIdentifier)) {
                $skiBytes = ConvertFrom-HexString -Hex $skiExt.SubjectKeyIdentifier
                # RFC 5280 AuthorityKeyIdentifier ::= SEQUENCE { keyIdentifier [0] IMPLICIT KeyIdentifier }
                $keyIdTagged = ConvertTo-DerTlv -Tag 0x80 -Value $skiBytes
                $akiSeq = ConvertTo-DerTlv -Tag 0x30 -Value $keyIdTagged
                return (New-Object System.Security.Cryptography.X509Certificates.X509Extension("2.5.29.35", $akiSeq, $false))
            }
        }
    }
    return $null
}

function Write-Utf8NoBom {
    param([string]$Path, [string]$Content)
    $enc = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $enc)
}

function Set-RestrictedKeyPermissions {
    param([string]$KeyPath, [bool]$AllowSystemRead)
    $icacls = Get-Command "icacls.exe" -ErrorAction SilentlyContinue
    if ($null -eq $icacls) {
        Write-Warning "icacls.exe not found; skipping NTFS ACL restriction for '$KeyPath'."
        return
    }
    $currentUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $icaclsArgs = @($KeyPath, "/inheritance:r", "/grant:r", "${currentUser}:(F)", "*S-1-5-32-544:(F)")
    if ($AllowSystemRead) {
        # LocalSystem needs read access to server.key when running otelcol-contrib as a Windows Service
        $icaclsArgs += "*S-1-5-18:(R)"
    }
    $out = & $icacls.Source @icaclsArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Failed to restrict NTFS ACL on '$KeyPath' (exit $LASTEXITCODE): $out"
    } else {
        Write-Host "[ACL] Restricted NTFS permissions on $KeyPath" -ForegroundColor Green
    }
}

# ==============================================================================
# Main execution & safety guards
# ==============================================================================

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$ResolvedOutDir = (Resolve-Path -LiteralPath $OutDir).Path

$caCertPath     = Join-Path $ResolvedOutDir "ca.pem"
$caKeyPath      = Join-Path $ResolvedOutDir "ca.key"
$serverCertPath = Join-Path $ResolvedOutDir "server.crt"
$serverKeyPath  = Join-Path $ResolvedOutDir "server.key"

$caExists = (Test-Path -LiteralPath $caCertPath) -or (Test-Path -LiteralPath $caKeyPath)
$serverExists = (Test-Path -LiteralPath $serverCertPath) -or (Test-Path -LiteralPath $serverKeyPath)

if ($ServerOnly) {
    if (-not (Test-Path -LiteralPath $caCertPath) -or -not (Test-Path -LiteralPath $caKeyPath)) {
        throw "-ServerOnly requires existing CA files '$caCertPath' and '$caKeyPath'. Generate a CA first without -ServerOnly."
    }
} else {
    if ($caExists -and (-not $Force)) {
        Write-Host "[ABORT] Existing Root CA detected in '$ResolvedOutDir':" -ForegroundColor Red
        if (Test-Path -LiteralPath $caCertPath) { Write-Host "  - $caCertPath" -ForegroundColor Yellow }
        if (Test-Path -LiteralPath $caKeyPath)  { Write-Host "  - $caKeyPath" -ForegroundColor Yellow }
        Write-Host ""
        Write-Host "To avoid invalidating client trust stores, the existing CA was NOT overwritten." -ForegroundColor Yellow
        Write-Host "  * To re-issue ONLY server.crt / server.key using this CA (recommended): add -ServerOnly" -ForegroundColor Cyan
        Write-Host "  * To regenerate a brand-new Root CA (requires redistributing ca.pem):    add -Force" -ForegroundColor Cyan
        exit 1
    }
    if ($serverExists -and (-not $Force)) {
        throw "Existing server certificate/key found in '$ResolvedOutDir'. Pass -Force to overwrite or -ServerOnly to re-issue using an existing CA."
    }
}

$nowUtc = [DateTimeOffset]::UtcNow
# Backdate NotBefore slightly (5 minutes) to tolerate minor clock skew across team PCs
$notBefore = $nowUtc.AddMinutes(-5)

$caCert = $null
$caRsa = $null
$serverCert = $null
$serverRsa = $null

try {
    # Step 1: Load or generate Root CA
    if ($ServerOnly) {
        Write-Host "[CA] Loading existing Root CA from $caCertPath ..."
        $caCert = Import-X509CertificateFromPemFile -Path $caCertPath
        $caRsa  = Import-RsaPrivateKeyFromPemFile -Path $caKeyPath
        Write-Host "[CA] Loaded existing CA: $($caCert.Subject) (Thumbprint: $($caCert.Thumbprint), Expires: $($caCert.NotAfter.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ssZ')))" -ForegroundColor Green
    } else {
        Write-Host "[CA] Generating $CaKeySize-bit RSA Root CA ($CaCommonName)..."
        $caRsa = New-RsaKey -KeySize $CaKeySize
        $caSubject = "CN=$(Escape-X500Value -Value $CaCommonName)"
        $caReq = New-Object System.Security.Cryptography.X509Certificates.CertificateRequest(
            $caSubject,
            $caRsa,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pkcs1
        )
        $caReq.CertificateExtensions.Add(
            (New-Object System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($true, $true, 0, $true))
        )
        $caReq.CertificateExtensions.Add(
            (New-Object System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
                ([System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign -bor [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::CrlSign),
                $true
            ))
        )
        $caReq.CertificateExtensions.Add(
            (New-Object System.Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension($caReq.PublicKey, $false))
        )

        $caNotAfter = $nowUtc.AddDays($CaValidityDays)
        $caCert = $caReq.CreateSelfSigned($notBefore, $caNotAfter)

        $caCertPem = ConvertTo-Pem -Label "CERTIFICATE" -DerBytes $caCert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert)
        $caKeyPem  = Export-RsaPrivateKeyPkcs8Pem -Rsa $caRsa

        Write-Utf8NoBom -Path $caCertPath -Content $caCertPem
        Write-Utf8NoBom -Path $caKeyPath -Content $caKeyPem
        Write-Host "[CA] Generated Root CA: $caCertPath" -ForegroundColor Green
        Write-Host "[CA] Generated CA Key : $caKeyPath (KEEP PRIVATE - NEVER DISTRIBUTE)" -ForegroundColor Yellow

        if ($RestrictKeyAcl) {
            Set-RestrictedKeyPermissions -KeyPath $caKeyPath -AllowSystemRead $false
        }
    }

    # Step 2: Generate SAN-enabled Server Certificate signed by Root CA
    $serverNotAfter = $nowUtc.AddDays($ServerValidityDays)
    $caExpiryUtc = [DateTimeOffset]::new($caCert.NotAfter.ToUniversalTime())
    if ($serverNotAfter -gt $caExpiryUtc) {
        Write-Warning "Requested server certificate expiry ($($serverNotAfter.ToString('yyyy-MM-dd'))) exceeds CA expiry ($($caExpiryUtc.ToString('yyyy-MM-dd'))). Clamping server expiry to CA expiry."
        $serverNotAfter = $caExpiryUtc
    }
    if ($serverNotAfter -le $nowUtc) {
        throw "Existing Root CA is already expired ($($caExpiryUtc.ToString('yyyy-MM-dd HH:mm:ssZ'))). Regenerate CA with -Force."
    }

    Write-Host "[Server] Generating $ServerKeySize-bit RSA Server Certificate (CN=$ServerCommonName)..."
    $serverRsa = New-RsaKey -KeySize $ServerKeySize
    $serverSubject = "CN=$(Escape-X500Value -Value $ServerCommonName)"
    $serverReq = New-Object System.Security.Cryptography.X509Certificates.CertificateRequest(
        $serverSubject,
        $serverRsa,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1
    )

    # End-entity (non-CA) Basic Constraints
    $serverReq.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($false, $false, 0, $true))
    )
    # Key Usage: DigitalSignature + KeyEncipherment (TLS server)
    $serverReq.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            ([System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature -bor [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyEncipherment),
            $true
        ))
    )
    # Enhanced Key Usage: Server Authentication (1.3.6.1.5.5.7.3.1)
    $ekuOids = New-Object System.Security.Cryptography.OidCollection
    [void]$ekuOids.Add((New-Object System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1", "Server Authentication")))
    $serverReq.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension($ekuOids, $false))
    )
    # Subject Key Identifier
    $serverReq.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension($serverReq.PublicKey, $false))
    )
    # Authority Key Identifier (links server cert to Root CA SKI)
    $akiExt = New-AuthorityKeyIdentifierExtension -IssuerCert $caCert
    if ($null -ne $akiExt) {
        $serverReq.CertificateExtensions.Add($akiExt)
    }

    # Subject Alternative Name (SAN) - mandatory for modern TLS clients (Go, Node/Electron, .NET)
    $sanBuilder = New-Object System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder
    foreach ($dns in $normalizedDns) {
        $sanBuilder.AddDnsName($dns)
    }
    foreach ($ip in $normalizedIps) {
        $sanBuilder.AddIpAddress($ip)
    }
    $serverReq.CertificateExtensions.Add($sanBuilder.Build($false))

    # Sign using X509SignatureGenerator (works cleanly on both .NET Framework 4.7.2+ and .NET 8+)
    $sigGen = [System.Security.Cryptography.X509Certificates.X509SignatureGenerator]::CreateForRSA(
        $caRsa,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1
    )
    $serial = New-PositiveSerialNumber -ByteCount 16
    $serverCert = $serverReq.Create($caCert.SubjectName, $sigGen, $notBefore, $serverNotAfter, $serial)

    $serverCertPem = ConvertTo-Pem -Label "CERTIFICATE" -DerBytes $serverCert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert)
    $serverKeyPem  = Export-RsaPrivateKeyPkcs8Pem -Rsa $serverRsa

    Write-Utf8NoBom -Path $serverCertPath -Content $serverCertPem
    Write-Utf8NoBom -Path $serverKeyPath -Content $serverKeyPem

    if ($RestrictKeyAcl) {
        Set-RestrictedKeyPermissions -KeyPath $serverKeyPath -AllowSystemRead $true
    }

    # Step 3: Self-verify generated server cert against Root CA using X509Chain
    $chain = New-Object System.Security.Cryptography.X509Certificates.X509Chain
    try {
        $chain.ChainPolicy.RevocationMode = [System.Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
        $chain.ChainPolicy.VerificationFlags = [System.Security.Cryptography.X509Certificates.X509VerificationFlags]::AllowUnknownCertificateAuthority
        [void]$chain.ChainPolicy.ExtraStore.Add($caCert)
        $chainOk = $chain.Build($serverCert)
        $rootMatches = ($chain.ChainElements.Count -ge 2) -and ($chain.ChainElements[$chain.ChainElements.Count - 1].Certificate.Thumbprint -eq $caCert.Thumbprint)
        if (-not $chainOk -or -not $rootMatches) {
            $statusList = ($chain.ChainStatus | ForEach-Object { "$($_.Status): $($_.StatusInformation)" }) -join "; "
            throw "Self-verification of generated certificate chain failed: $statusList"
        }
    } finally {
        $chain.Dispose()
    }

    Write-Host ""
    Write-Host "=== Certificate Generation Complete ===" -ForegroundColor Green
    Write-Host "Output Directory  : $ResolvedOutDir"
    Write-Host "Root CA (Public)  : $caCertPath"
    Write-Host "  Subject         : $($caCert.Subject)"
    Write-Host "  Thumbprint      : $($caCert.Thumbprint)"
    Write-Host "  Valid Until UTC : $($caCert.NotAfter.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ssZ'))"
    Write-Host "Root CA (Private) : $caKeyPath  [SERVER ONLY - NEVER DISTRIBUTE]" -ForegroundColor Yellow
    Write-Host "Server Cert       : $serverCertPath"
    Write-Host "  Subject         : $($serverCert.Subject)"
    Write-Host "  Thumbprint      : $($serverCert.Thumbprint)"
    Write-Host "  Valid Until UTC : $($serverCert.NotAfter.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ssZ'))"
    Write-Host "  SAN DNS Names   : $(if ($normalizedDns.Count -gt 0) { $normalizedDns -join ', ' } else { '(none)' })"
    Write-Host "  SAN IP Addresses: $(if ($normalizedIps.Count -gt 0) { ($normalizedIps | ForEach-Object { $_.ToString() }) -join ', ' } else { '(none)' })"
    Write-Host "Server Key        : $serverKeyPath  [SERVER ONLY - NEVER DISTRIBUTE]" -ForegroundColor Yellow
    Write-Host "[Verify] X.509 certificate chain self-check passed." -ForegroundColor Green

    if (-not $RestrictKeyAcl) {
        Write-Host ""
        Write-Host "[Security Tip] Restrict NTFS permissions on private keys (or re-run with -RestrictKeyAcl):" -ForegroundColor Cyan
        Write-Host "  icacls `"$caKeyPath`" /inheritance:r /grant:r `"*S-1-5-32-544:(F)`""
        Write-Host "  icacls `"$serverKeyPath`" /inheritance:r /grant:r `"*S-1-5-32-544:(F)`" `"*S-1-5-18:(R)`""
    }
} finally {
    if ($null -ne $serverCert) { $serverCert.Dispose() }
    if ($null -ne $serverRsa)  { $serverRsa.Dispose() }
    if ($null -ne $caCert)     { $caCert.Dispose() }
    if ($null -ne $caRsa)      { $caRsa.Dispose() }
}
