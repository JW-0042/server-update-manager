<#
.SYNOPSIS
    Signs ServerUpdateManager.exe with a code-signing certificate on this PC.

.DESCRIPTION
    Run it on the PC that holds the signing certificate (in the CurrentUser\My or LocalMachine\My store,
    a USB token works too if its driver is installed). It uses only the built-in Windows PowerShell 5.1
    (Set-AuthenticodeSignature), so neither the Windows SDK nor signtool.exe is needed.

    The signature is SHA256 with a timestamp, so it stays valid after the certificate expires.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Sign-Tool.ps1

.EXAMPLE
    .\Sign-Tool.ps1 -Path D:\build\ServerUpdateManager.exe -Thumbprint 0123ABCD...
#>
[CmdletBinding()]
param(
    # File to sign. Defaults to ServerUpdateManager.exe next to this script.
    [string]$Path = (Join-Path $PSScriptRoot 'ServerUpdateManager.exe'),

    # Certificate thumbprint. Without it the script lets you choose.
    [string]$Thumbprint,

    # RFC 3161 timestamp server.
    [string]$TimestampServer = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Path)) {
    throw "File not found: $Path"
}
$Path = (Resolve-Path -LiteralPath $Path).Path

$now = Get-Date
$certs = @(
    Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert
    Get-ChildItem Cert:\LocalMachine\My -CodeSigningCert -ErrorAction SilentlyContinue
) | Where-Object { $_.HasPrivateKey -and $_.NotAfter -gt $now -and $_.NotBefore -lt $now } |
    Sort-Object Thumbprint -Unique

if ($Thumbprint) {
    $cert = $certs | Where-Object { $_.Thumbprint -eq ($Thumbprint -replace '\s', '').ToUpperInvariant() }
    if (-not $cert) { throw "No valid code-signing certificate with thumbprint $Thumbprint was found." }
}
elseif ($certs.Count -eq 0) {
    throw 'No valid code-signing certificate with a private key was found on this PC.'
}
elseif ($certs.Count -eq 1) {
    $cert = $certs[0]
}
else {
    Write-Host 'Code-signing certificates found:'
    for ($i = 0; $i -lt $certs.Count; $i++) {
        $c = $certs[$i]
        Write-Host ("  [{0}] {1}  (valid until {2:d}, {3})" -f ($i + 1), $c.Subject, $c.NotAfter, $c.Thumbprint)
    }
    $choice = Read-Host 'Enter the number of the certificate'
    $index = 0
    if (-not [int]::TryParse($choice, [ref]$index) -or $index -lt 1 -or $index -gt $certs.Count) {
        throw 'Invalid choice.'
    }
    $cert = $certs[$index - 1]
}

Write-Host "Signing:     $Path"
Write-Host "Certificate: $($cert.Subject) ($($cert.Thumbprint))"

$result = Set-AuthenticodeSignature -FilePath $Path -Certificate $cert -HashAlgorithm SHA256 `
    -TimestampServer $TimestampServer -IncludeChain NotRoot

if ($result.Status -ne 'Valid') {
    throw "Signing failed: $($result.Status) - $($result.StatusMessage)"
}

$check = Get-AuthenticodeSignature -FilePath $Path
if ($check.Status -ne 'Valid') {
    throw "Signature check failed: $($check.Status) - $($check.StatusMessage)"
}

$hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
Write-Host ''
Write-Host 'Done, the signature is valid.' -ForegroundColor Green
Write-Host "Signed by:   $($check.SignerCertificate.Subject)"
Write-Host "Timestamp:   $($check.TimeStamperCertificate.Subject)"
Write-Host "SHA256:      $hash"
