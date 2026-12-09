<#
.SYNOPSIS
    One-click server setup for Direct TLS 1.3 OTLP/HTTPS collection on Windows (no reverse proxy needed).

.DESCRIPTION
    Automates everything required to run Copilot Telemetry Advisor securely over an internal LAN:
      1. Generates (or reuses) a Private Root CA (`ca.pfx` / `ca.crt`) and issues a SAN server
         certificate (`server.crt` / `server.key`) covering hostname, FQDN, localhost, and active
         IPv4 addresses (pure Windows PowerShell/.NET, zero OpenSSL dependency). Or uses existing
         PEM certs if -ExistingCertPath / -ExistingKeyPath are supplied.
      2. Restricts private key NTFS permissions to SYSTEM and Administrators (when elevated).
      3. Runs `scripts/setup-otelcol.ps1` with `otel-collector/config.yaml` + `otel-collector/config.tls.yaml`
         (TLS 1.3 enforced by default; pass `-TlsMinVersion 1.2` for Windows 10 SChannel compatibility),
         validating the TLS config and registering/starting Windows Service `CopilotOtelCollector`.
      4. Configures a scoped Windows Firewall inbound rule on TCP port 4318 restricted to corporate
         private subnets (RFC1918 by default, or explicit -AllowedSubnets).
      5. Builds a ready-to-share `client-setup` bundle (`dist\client-setup\` by default) containing
         `install-client.bat`, `install-client.ps1`, `copilot-otel-ca.crt` (public cert only), and
         `client-config.json` so developers can configure their PC with 1 double-click.
      6. Runs `scripts/test-otlp.ps1` over HTTPS verifying TLS 1.3 negotiation + masking + JSONL write.

    Compatible with Windows PowerShell 5.1 and PowerShell 7+.

.EXAMPLE
    # 1-click TLS 1.3 setup (right-click -> Run as Administrator, or double-click setup-server-tls.bat)
    .\scripts\setup-server-tls.ps1

.EXAMPLE
    # Custom corporate FQDN and restricted subnet (TLS 1.3 enforced)
    .\scripts\setup-server-tls.ps1 -ServerHost "copilot-otel.corp.local" -AllowedSubnets "192.168.10.0/24,10.20.0.0/16"

.EXAMPLE
    # Enable TLS 1.2 compatibility fallback alongside TLS 1.3 (e.g., Windows 10 SChannel clients)
    .\scripts\setup-server-tls.ps1 -TlsMinVersion 1.2
#>
[CmdletBinding()]
param(
    [string]$ServerHost = "",
    [int]$Port = 4318,
    [string]$BindAddress = "0.0.0.0",
    [string[]]$AdditionalSanHosts = @(),
    [string[]]$AdditionalSanIps = @(),
    [string]$DataDir = "C:\ProgramData\copilot-telemetry-advisor\raw",
    [string]$CertDir = "C:\ProgramData\copilot-telemetry-advisor\certs",
    [string]$ClientBundleDir = "",
    [string]$AllowedSubnets = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16",
    [string]$ExistingCertPath = "",
    [string]$ExistingKeyPath = "",
    [string]$ExistingCaCertPath = "",
    [string]$FirewallRuleName = "",
    [string]$ServiceName = "CopilotOtelCollector",
    [string]$Version = "0.166.0",
    [string]$InstallDir = "",
    [ValidateSet("1.2", "1.3")]
    [string]$TlsMinVersion = "1.3",
    [ValidateSet(2048, 3072, 4096)]
    [int]$KeySize = 2048,
    [int]$CaValidYears = 5,
    [int]$ServerCertValidDays = 825,
    [switch]$RenewCa,
    [switch]$RenewServerCert,
    [switch]$SkipFirewall,
    [switch]$SkipVerify,
    [switch]$NoService,
    [switch]$PauseOnExit,
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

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

if (-not ("CopilotPemCertBuilder" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

public static class CopilotPemCertBuilder {
    private static byte[] EncodeLength(int length) {
        if (length < 0x80) return new byte[] { (byte)length };
        using (var ms = new MemoryStream()) {
            int tmp = length;
            while (tmp > 0) { ms.WriteByte((byte)(tmp & 0xFF)); tmp >>= 8; }
            byte[] arr = ms.ToArray();
            Array.Reverse(arr);
            byte[] res = new byte[1 + arr.Length];
            res[0] = (byte)(0x80 | arr.Length);
            Buffer.BlockCopy(arr, 0, res, 1, arr.Length);
            return res;
        }
    }

    private static byte[] EncodeInteger(byte[] value) {
        int start = 0;
        while (start < value.Length - 1 && value[start] == 0) start++;
        int len = value.Length - start;
        bool needZero = (value[start] & 0x80) != 0;
        byte[] lenBytes = EncodeLength(len + (needZero ? 1 : 0));
        using (var ms = new MemoryStream()) {
            ms.WriteByte(0x02);
            ms.Write(lenBytes, 0, lenBytes.Length);
            if (needZero) ms.WriteByte(0x00);
            ms.Write(value, start, len);
            return ms.ToArray();
        }
    }

    private static byte[] EncodeSequence(params byte[][] items) {
        using (var inner = new MemoryStream()) {
            foreach (var item in items) inner.Write(item, 0, item.Length);
            byte[] body = inner.ToArray();
            byte[] lenBytes = EncodeLength(body.Length);
            using (var ms = new MemoryStream()) {
                ms.WriteByte(0x30);
                ms.Write(lenBytes, 0, lenBytes.Length);
                ms.Write(body, 0, body.Length);
                return ms.ToArray();
            }
        }
    }

    public static string ToPem(string label, byte[] der) {
        string b64 = Convert.ToBase64String(der);
        var sb = new StringBuilder();
        sb.Append("-----BEGIN ").Append(label).Append("-----\n");
        for (int i = 0; i < b64.Length; i += 64) {
            sb.Append(b64, i, Math.Min(64, b64.Length - i)).Append('\n');
        }
        sb.Append("-----END ").Append(label).Append("-----\n");
        return sb.ToString();
    }

    public static byte[] ExportRsaPrivateKeyPkcs1(RSA rsa) {
        RSAParameters p = rsa.ExportParameters(true);
        return EncodeSequence(
            EncodeInteger(new byte[] { 0x00 }),
            EncodeInteger(p.Modulus),
            EncodeInteger(p.Exponent),
            EncodeInteger(p.D),
            EncodeInteger(p.P),
            EncodeInteger(p.Q),
            EncodeInteger(p.DP),
            EncodeInteger(p.DQ),
            EncodeInteger(p.InverseQ)
        );
    }

    private static byte[] CreateRandomSerial() {
        byte[] serial = new byte[16];
        using (var rng = RandomNumberGenerator.Create()) {
            rng.GetBytes(serial);
        }
        serial[0] &= 0x7F;
        if (serial[0] == 0) serial[0] = 0x01;
        return serial;
    }

    public static void CreateCa(string pfxPath, string crtPath, int validYears) {
        CreateCa(pfxPath, crtPath, validYears, 2048);
    }

    public static void CreateCa(string pfxPath, string crtPath, int validYears, int keySize) {
        using (var rsa = RSA.Create(keySize)) {
            var req = new CertificateRequest(
                "CN=Copilot Telemetry Advisor Internal CA",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

            var now = DateTimeOffset.UtcNow;
            using (var caCert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(validYears))) {
                byte[] pfxBytes = caCert.Export(X509ContentType.Pkcs12, string.Empty);
                File.WriteAllBytes(pfxPath, pfxBytes);
                File.WriteAllText(crtPath, ToPem("CERTIFICATE", caCert.RawData), new UTF8Encoding(false));
            }
        }
    }

    public static void CreateSanServerCert(
        string caPfxPath,
        string serverCrtPath,
        string serverKeyPath,
        string primaryCn,
        string[] dnsNames,
        string[] ipAddresses,
        int validDays) {
        CreateSanServerCert(caPfxPath, serverCrtPath, serverKeyPath, primaryCn, dnsNames, ipAddresses, validDays, 2048);
    }

    public static void CreateSanServerCert(
        string caPfxPath,
        string serverCrtPath,
        string serverKeyPath,
        string primaryCn,
        string[] dnsNames,
        string[] ipAddresses,
        int validDays,
        int keySize) {

        using (var caCert = new X509Certificate2(caPfxPath, string.Empty, X509KeyStorageFlags.Exportable))
        using (var srvKey = RSA.Create(keySize)) {
            var req = new CertificateRequest(
                "CN=" + primaryCn,
                srvKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            var eku = new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") };
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

            var san = new SubjectAlternativeNameBuilder();
            foreach (var d in dnsNames) {
                if (!string.IsNullOrWhiteSpace(d)) san.AddDnsName(d.Trim());
            }
            foreach (var ipStr in ipAddresses) {
                IPAddress ip;
                if (!string.IsNullOrWhiteSpace(ipStr) && IPAddress.TryParse(ipStr.Trim(), out ip)) {
                    san.AddIpAddress(ip);
                }
            }
            req.CertificateExtensions.Add(san.Build());

            var now = DateTimeOffset.UtcNow;
            DateTimeOffset notAfter = now.AddDays(validDays);
            if (notAfter > caCert.NotAfter.ToUniversalTime()) {
                notAfter = caCert.NotAfter.ToUniversalTime();
            }

            using (var srvCert = req.Create(caCert, now.AddDays(-1), notAfter, CreateRandomSerial())) {
                File.WriteAllText(serverCrtPath, ToPem("CERTIFICATE", srvCert.RawData), new UTF8Encoding(false));
                File.WriteAllText(serverKeyPath, ToPem("RSA PRIVATE KEY", ExportRsaPrivateKeyPkcs1(srvKey)), new UTF8Encoding(false));
            }
        }
    }

    private static int ReadDerLength(byte[] data, ref int pos) {
        if (pos >= data.Length) return -1;
        int first = data[pos++];
        if ((first & 0x80) == 0) return first;
        int numBytes = first & 0x7F;
        if (numBytes == 0 || numBytes > 4 || pos + numBytes > data.Length) return -1;
        int len = 0;
        for (int i = 0; i < numBytes; i++) {
            len = (len << 8) | data[pos++];
        }
        return len;
    }

    public static bool IsExistingServerCertValid(
        string serverCertPath,
        string caCertPath,
        string[] expectedDns,
        string[] expectedIps) {

        try {
            using (var srvCert = new X509Certificate2(serverCertPath)) {
                if (srvCert.NotAfter.ToUniversalTime() < DateTime.UtcNow.AddDays(30)) {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(caCertPath) && File.Exists(caCertPath)) {
                    using (var caCert = new X509Certificate2(caCertPath))
                    using (var chain = new X509Chain()) {
                        chain.ChainPolicy.ExtraStore.Add(caCert);
                        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        if (!chain.Build(srvCert)) return false;
                        foreach (var st in chain.ChainStatus) {
                            if ((st.Status & ~X509ChainStatusFlags.UntrustedRoot) != X509ChainStatusFlags.NoError) {
                                return false;
                            }
                        }
                        if (chain.ChainElements.Count == 0) return false;
                        var root = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
                        if (!string.Equals(root.Thumbprint, caCert.Thumbprint, StringComparison.OrdinalIgnoreCase)) {
                            return false;
                        }
                    }
                }

                var foundDns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var foundIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (X509Extension ext in srvCert.Extensions) {
                    if (ext.Oid != null && ext.Oid.Value == "2.5.29.17") {
                        byte[] raw = ext.RawData;
                        int pos = 0;
                        if (raw.Length < 2 || raw[pos++] != 0x30) return false;
                        int seqLen = ReadDerLength(raw, ref pos);
                        if (seqLen < 0 || pos + seqLen > raw.Length) return false;
                        int end = pos + seqLen;
                        while (pos < end) {
                            byte tag = raw[pos++];
                            int len = ReadDerLength(raw, ref pos);
                            if (len < 0 || pos + len > end) return false;
                            if (tag == 0x82) {
                                foundDns.Add(Encoding.ASCII.GetString(raw, pos, len));
                            } else if (tag == 0x87 && (len == 4 || len == 16)) {
                                byte[] ipBytes = new byte[len];
                                Buffer.BlockCopy(raw, pos, ipBytes, 0, len);
                                foundIps.Add(new IPAddress(ipBytes).ToString());
                            }
                            pos += len;
                        }
                    }
                }

                foreach (var d in expectedDns) {
                    if (!string.IsNullOrWhiteSpace(d) && !foundDns.Contains(d.Trim())) {
                        return false;
                    }
                }
                foreach (var ipStr in expectedIps) {
                    IPAddress ip;
                    if (!string.IsNullOrWhiteSpace(ipStr) && IPAddress.TryParse(ipStr.Trim(), out ip)) {
                        if (!foundIps.Contains(ip.ToString())) {
                            return false;
                        }
                    }
                }
                return true;
            }
        } catch {
            return false;
        }
    }
}
"@
}

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Protect-PrivateKeyAcl {
    param([string]$FilePath)

    if (-not (Test-Path -LiteralPath $FilePath)) { return }
    try {
        $acl = New-Object System.Security.AccessControl.FileSecurity
        $acl.SetAccessRuleProtection($true, $false)
        $systemSid = New-Object System.Security.Principal.SecurityIdentifier("S-1-5-18") # NT AUTHORITY\SYSTEM
        $adminSid = New-Object System.Security.Principal.SecurityIdentifier("S-1-5-32-544") # BUILTIN\Administrators
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($systemSid, "FullControl", "Allow")))
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, "FullControl", "Allow")))
        if (-not (Test-IsAdministrator)) {
            $me = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($me, "FullControl", "Allow")))
        }
        Set-Acl -LiteralPath $FilePath -AclObject $acl
    } catch {
        Write-Warning "Could not tighten ACL on '$FilePath': $($_.Exception.Message)"
    }
}

function Get-LocalLanIpv4Addresses {
    $ips = New-Object System.Collections.Generic.List[string]
    try {
        $addrs = [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
            Where-Object {
                $_.OperationalStatus -eq [System.Net.NetworkInformation.OperationalStatus]::Up -and
                $_.NetworkInterfaceType -ne [System.Net.NetworkInformation.NetworkInterfaceType]::Loopback
            } |
            ForEach-Object { $_.GetIPProperties().UnicastAddresses } |
            Where-Object { $_.Address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork } |
            ForEach-Object { $_.Address.ToString() }

        foreach ($ip in $addrs) {
            if ($ip -like "169.254.*") { continue } # Skip APIPA link-local
            if (-not $ips.Contains($ip)) { $ips.Add($ip) }
        }
    } catch {
        # Fallback cleanly if NIC enumeration fails
    }
    return $ips
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$BaseConfigPath = Join-Path (Join-Path $RepoRoot "otel-collector") "config.yaml"
$TlsOverlayPath = Join-Path (Join-Path $RepoRoot "otel-collector") "config.tls.yaml"
$SetupOtelScript = Join-Path $PSScriptRoot "setup-otelcol.ps1"
$TestOtlpScript = Join-Path $PSScriptRoot "test-otlp.ps1"
$ClientScriptDir = Join-Path $PSScriptRoot "client"

if ([string]::IsNullOrWhiteSpace($ClientBundleDir)) {
    $ClientBundleDir = Join-Path (Join-Path $RepoRoot "dist") "client-setup"
}
if ([string]::IsNullOrWhiteSpace($FirewallRuleName)) {
    $FirewallRuleName = "Copilot OTel Collector (Direct TLS $Port)"
}

$exitCode = 0
try {
    if (-not $NoService -and -not (Test-IsAdministrator)) {
        throw "Administrator privileges are required to register the Windows Service and configure Firewall rules. Right-click setup-server-tls.bat and choose 'Run as administrator', or run in an elevated PowerShell."
    }

    if ([string]::IsNullOrWhiteSpace($ServerHost)) {
        try {
            $ServerHost = [System.Net.Dns]::GetHostEntry($env:COMPUTERNAME).HostName
        } catch {
            $ServerHost = $env:COMPUTERNAME
        }
        if ([string]::IsNullOrWhiteSpace($ServerHost)) {
            $ServerHost = $env:COMPUTERNAME
        }
    }

    New-Item -ItemType Directory -Force -Path $CertDir | Out-Null
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
    New-Item -ItemType Directory -Force -Path $ClientBundleDir | Out-Null

    $ResolvedCertDir = (Resolve-Path -LiteralPath $CertDir).Path
    $ResolvedDataDir = (Resolve-Path -LiteralPath $DataDir).Path
    $ResolvedBundleDir = (Resolve-Path -LiteralPath $ClientBundleDir).Path

    $tlsPolicyLabel = if ($TlsMinVersion -eq "1.3") { "TLS 1.3 enforced (min=1.3, max=1.3)" } else { "TLS 1.3 preferred / TLS 1.2 compat (min=1.2, max=1.3)" }

    Write-Host "=== Copilot Telemetry Advisor: Server Direct TLS Setup ===" -ForegroundColor Cyan
    Write-Host "[Config] ServerHost   : $ServerHost"
    Write-Host "[Config] Listen       : ${BindAddress}:${Port}"
    Write-Host "[Config] TLS Policy   : $tlsPolicyLabel"
    Write-Host "[Config] DataDir      : $ResolvedDataDir"
    Write-Host "[Config] CertDir      : $ResolvedCertDir"
    Write-Host "[Config] ClientBundle : $ResolvedBundleDir"

    # 1. Prepare TLS certificates (Existing PEM vs auto-generated Internal CA + SAN server cert)
    $serverCrtPath = ""
    $serverKeyPath = ""
    $caCrtForClients = ""

    if (-not [string]::IsNullOrWhiteSpace($ExistingCertPath) -or -not [string]::IsNullOrWhiteSpace($ExistingKeyPath)) {
        if ([string]::IsNullOrWhiteSpace($ExistingCertPath) -or [string]::IsNullOrWhiteSpace($ExistingKeyPath)) {
            throw "Both -ExistingCertPath and -ExistingKeyPath must be provided together."
        }
        $serverCrtPath = (Resolve-Path -LiteralPath $ExistingCertPath).Path
        $serverKeyPath = (Resolve-Path -LiteralPath $ExistingKeyPath).Path
        if (-not [string]::IsNullOrWhiteSpace($ExistingCaCertPath)) {
            $caCrtForClients = (Resolve-Path -LiteralPath $ExistingCaCertPath).Path
        }
        Write-Host "[TLS] Using existing server certificate: $serverCrtPath" -ForegroundColor Green
    } else {
        $caPfxPath = Join-Path $ResolvedCertDir "ca.pfx"
        $caCrtPath = Join-Path $ResolvedCertDir "ca.crt"
        $serverCrtPath = Join-Path $ResolvedCertDir "server.crt"
        $serverKeyPath = Join-Path $ResolvedCertDir "server.key"

        $needNewCa = $RenewCa -or (-not (Test-Path -LiteralPath $caPfxPath)) -or (-not (Test-Path -LiteralPath $caCrtPath))
        if (-not $needNewCa) {
            try {
                $existingCa = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($caCrtPath)
                if ($existingCa.NotAfter -lt (Get-Date).AddDays(30)) {
                    Write-Host "[TLS] Existing CA expires within 30 days ($($existingCa.NotAfter)). Renewing..."
                    $needNewCa = $true
                }
                $existingCa.Dispose()
            } catch {
                $needNewCa = $true
            }
        }

        if ($needNewCa) {
            Write-Host "[TLS] Generating Internal Root CA (RSA $KeySize, $CaValidYears years)..."
            [CopilotPemCertBuilder]::CreateCa($caPfxPath, $caCrtPath, $CaValidYears, $KeySize)
            Protect-PrivateKeyAcl -FilePath $caPfxPath
            $RenewServerCert = $true
            Write-Host "[OK] Created Root CA: $caCrtPath" -ForegroundColor Green
        } else {
            Write-Host "[OK] Reusing existing Root CA: $caCrtPath" -ForegroundColor Green
        }

        # Collect DNS names and IPs for Server Certificate SANs
        $dnsSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
        $ipSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)

        $parsedIp = $null
        if ([System.Net.IPAddress]::TryParse($ServerHost, [ref]$parsedIp)) {
            [void]$ipSet.Add($parsedIp.ToString())
        } else {
            [void]$dnsSet.Add($ServerHost)
        }
        if (-not [string]::IsNullOrWhiteSpace($env:COMPUTERNAME)) {
            [void]$dnsSet.Add($env:COMPUTERNAME)
        }
        [void]$dnsSet.Add("localhost")
        [void]$ipSet.Add("127.0.0.1")
        [void]$ipSet.Add("::1")
        foreach ($ip in (Get-LocalLanIpv4Addresses)) {
            [void]$ipSet.Add($ip)
        }
        foreach ($h in $AdditionalSanHosts) {
            if (-not [string]::IsNullOrWhiteSpace($h)) { [void]$dnsSet.Add($h.Trim()) }
        }
        foreach ($ip in $AdditionalSanIps) {
            if (-not [string]::IsNullOrWhiteSpace($ip)) { [void]$ipSet.Add($ip.Trim()) }
        }

        $needNewServer = $RenewServerCert -or (-not (Test-Path -LiteralPath $serverCrtPath)) -or (-not (Test-Path -LiteralPath $serverKeyPath))
        if (-not $needNewServer) {
            if (-not [CopilotPemCertBuilder]::IsExistingServerCertValid($serverCrtPath, $caCrtPath, [string[]]@($dnsSet), [string[]]@($ipSet))) {
                Write-Host "[TLS] Existing server certificate is expiring, CA-mismatched, or missing requested SANs. Re-issuing..."
                $needNewServer = $true
            }
        }

        if ($needNewServer) {
            Write-Host "[TLS] Issuing SAN server certificate (RSA $KeySize | DNS: $($dnsSet -join ', ') | IP: $($ipSet -join ', '))..."
            [CopilotPemCertBuilder]::CreateSanServerCert(
                $caPfxPath,
                $serverCrtPath,
                $serverKeyPath,
                $ServerHost,
                [string[]]@($dnsSet),
                [string[]]@($ipSet),
                $ServerCertValidDays,
                $KeySize
            )
            Protect-PrivateKeyAcl -FilePath $serverKeyPath
            Write-Host "[OK] Created Server Cert: $serverCrtPath" -ForegroundColor Green
        } else {
            Write-Host "[OK] Reusing existing Server Cert: $serverCrtPath" -ForegroundColor Green
        }

        $caCrtForClients = $caCrtPath
    }

    # 2. Setup otelcol-contrib with Direct TLS overlay and Windows Service
    Write-Host ""
    Write-Host "[Collector] Configuring otelcol-contrib in Direct TLS mode ($tlsPolicyLabel)..."
    $otelSetupArgs = @{
        Version            = $Version
        DataDir            = $ResolvedDataDir
        ConfigPath         = $BaseConfigPath
        OverrideConfigPath = $TlsOverlayPath
        ListenEndpoint     = "${BindAddress}:${Port}"
        TlsCertFile        = $serverCrtPath
        TlsKeyFile         = $serverKeyPath
        TlsMinVersion      = $TlsMinVersion
        ServiceName        = $ServiceName
    }
    if (-not [string]::IsNullOrWhiteSpace($InstallDir)) {
        $otelSetupArgs["InstallDir"] = $InstallDir
    }
    if (-not $NoService) {
        $otelSetupArgs["RegisterService"] = $true
    }

    & $SetupOtelScript @otelSetupArgs
    if ($LASTEXITCODE -ne 0) {
        throw "setup-otelcol.ps1 failed with exit code $LASTEXITCODE."
    }

    # 3. Configure scoped Windows Firewall rule
    if (-not $SkipFirewall) {
        if (-not (Test-IsAdministrator)) {
            Write-Warning "Skipping Windows Firewall configuration because current PowerShell is not elevated."
        } else {
            $subnetList = @($AllowedSubnets.Split(",") | ForEach-Object { $_.Trim() } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
            if ($subnetList.Count -eq 0) {
                throw "AllowedSubnets cannot be empty when firewall rule creation is enabled."
            }

            $existingRule = Get-NetFirewallRule -DisplayName $FirewallRuleName -ErrorAction SilentlyContinue
            if ($null -ne $existingRule) {
                Remove-NetFirewallRule -DisplayName $FirewallRuleName -ErrorAction Stop
            }

            New-NetFirewallRule `
                -DisplayName $FirewallRuleName `
                -Direction Inbound `
                -Protocol TCP `
                -LocalPort $Port `
                -RemoteAddress $subnetList `
                -Action Allow `
                -Profile Domain,Private | Out-Null

            Write-Host "[OK] Firewall rule '$FirewallRuleName' allows TCP $Port from: $($subnetList -join ', ')" -ForegroundColor Green
        }
    }

    # 4. Generate 1-click Client Distribution Bundle (dist/client-setup)
    Write-Host ""
    Write-Host "[Bundle] Generating 1-click client installer package at $ResolvedBundleDir ..."
    $srcClientPs1 = Join-Path $ClientScriptDir "install-client.ps1"
    $srcClientBat = Join-Path $ClientScriptDir "install-client.bat"
    if (-not (Test-Path -LiteralPath $srcClientPs1) -or -not (Test-Path -LiteralPath $srcClientBat)) {
        throw "Client installer scripts missing in '$ClientScriptDir'."
    }

    Copy-Item -LiteralPath $srcClientPs1 -Destination (Join-Path $ResolvedBundleDir "install-client.ps1") -Force
    Copy-Item -LiteralPath $srcClientBat -Destination (Join-Path $ResolvedBundleDir "install-client.bat") -Force

    if (-not [string]::IsNullOrWhiteSpace($caCrtForClients) -and (Test-Path -LiteralPath $caCrtForClients)) {
        Copy-Item -LiteralPath $caCrtForClients -Destination (Join-Path $ResolvedBundleDir "copilot-otel-ca.crt") -Force
    }

    $endpointUrl = "https://${ServerHost}:${Port}"
    $clientCfgObj = [ordered]@{
        otlpEndpoint    = $endpointUrl
        tlsMinVersion   = $TlsMinVersion
        captureContent  = $true
        captureIdentity = $false
        generatedAtUtc  = [DateTimeOffset]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", [System.Globalization.CultureInfo]::InvariantCulture)
    }
    $clientCfgJson = $clientCfgObj | ConvertTo-Json
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText((Join-Path $ResolvedBundleDir "client-config.json"), $clientCfgJson + "`r`n", $utf8NoBom)
    Write-Host "[OK] Client setup bundle created (public CA + client-config.json -> $endpointUrl, tlsMinVersion=$TlsMinVersion)." -ForegroundColor Green

    # 5. Live HTTPS + Masking Verification
    if (-not $SkipVerify -and -not $NoService) {
        Write-Host ""
        Write-Host "[Verify] Running end-to-end TLS & masking verification via test-otlp.ps1..."

        $verifyHost = $ServerHost
        $parsedVerifyIp = $null
        if (-not [System.Net.IPAddress]::TryParse($ServerHost, [ref]$parsedVerifyIp)) {
            $dnsResolvable = $false
            try {
                $addrs = @([System.Net.Dns]::GetHostAddresses($ServerHost))
                if ($addrs.Count -gt 0) {
                    $dnsResolvable = $true
                }
            } catch {
                $dnsResolvable = $false
            }
            if (-not $dnsResolvable -and -not [string]::IsNullOrWhiteSpace($caCrtForClients)) {
                $fallbackHost = if ($BindAddress -ne "0.0.0.0" -and $BindAddress -ne "::" -and $BindAddress -ne "*") { $BindAddress } else { "127.0.0.1" }
                Write-Warning "ServerHost '$ServerHost' did not resolve in local DNS yet; verifying local Direct TLS listener via https://${fallbackHost}:${Port}/v1/traces instead."
                $verifyHost = $fallbackHost
            }
        }

        $testArgs = @{
            Endpoint    = "https://${verifyHost}:${Port}/v1/traces"
            OutputPath  = (Join-Path $ResolvedDataDir "traces.jsonl")
            ServiceName = $ServiceName
        }
        if (-not [string]::IsNullOrWhiteSpace($caCrtForClients)) {
            $testArgs["CaCertPath"] = $caCrtForClients
        }
        if ($TlsMinVersion -eq "1.3") {
            $testArgs["RequireTls13"] = $true
        }
        & $TestOtlpScript @testArgs
        if ($LASTEXITCODE -ne 0) {
            throw "test-otlp.ps1 verification failed with exit code $LASTEXITCODE."
        }
    }

    Write-Host ""
    Write-Host "=================================================================" -ForegroundColor Cyan
    Write-Host " Direct TLS Server Setup Complete!" -ForegroundColor Green
    Write-Host " OTLP HTTPS Endpoint : $endpointUrl" -ForegroundColor Green
    Write-Host " TLS Policy          : $tlsPolicyLabel" -ForegroundColor Green
    Write-Host " Client Bundle Folder: $ResolvedBundleDir" -ForegroundColor Cyan
    Write-Host ""
    Write-Host " How to onboard team members (1-Click):" -ForegroundColor Yellow
    Write-Host "   1. Share the folder '$ResolvedBundleDir' (Teams / ZIP / SMB)."
    Write-Host "   2. Developers double-click 'install-client.bat' and restart VS Code."
    Write-Host "=================================================================" -ForegroundColor Cyan
}
catch {
    $exitCode = 1
    Write-Error $_.Exception.Message
}
finally {
    if ($PauseOnExit -and -not $NoPause) {
        Write-Host ""
        Read-Host "Press Enter to exit (code=$exitCode)" | Out-Null
    }
}

exit $exitCode
