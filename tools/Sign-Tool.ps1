<#
.SYNOPSIS
    Podpíše ServerUpdateManager.exe code-signing certifikátom z tohto PC.

.DESCRIPTION
    Spustite na PC, kde je podpisový certifikát (v úložisku CurrentUser\My alebo LocalMachine\My,
    aj na USB tokene, ak má nainštalovaný ovládač). Používa len vstavaný Windows PowerShell 5.1
    (Set-AuthenticodeSignature), netreba Windows SDK ani signtool.exe.

    Podpis je SHA256 s časovou pečiatkou, takže platí aj po expirácii certifikátu.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Sign-Tool.ps1

.EXAMPLE
    .\Sign-Tool.ps1 -Path D:\build\ServerUpdateManager.exe -Thumbprint 0123ABCD...
#>
[CmdletBinding()]
param(
    # Súbor na podpísanie. Predvolene ServerUpdateManager.exe vedľa tohto skriptu.
    [string]$Path = (Join-Path $PSScriptRoot 'ServerUpdateManager.exe'),

    # Odtlačok certifikátu. Bez neho skript ponúkne výber.
    [string]$Thumbprint,

    # RFC 3161 timestamp server.
    [string]$TimestampServer = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Path)) {
    throw "Súbor neexistuje: $Path"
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
    if (-not $cert) { throw "Platný code-signing certifikát s odtlačkom $Thumbprint sa nenašiel." }
}
elseif ($certs.Count -eq 0) {
    throw 'Na tomto PC sa nenašiel platný code-signing certifikát so súkromným kľúčom.'
}
elseif ($certs.Count -eq 1) {
    $cert = $certs[0]
}
else {
    Write-Host 'Nájdené code-signing certifikáty:'
    for ($i = 0; $i -lt $certs.Count; $i++) {
        $c = $certs[$i]
        Write-Host ("  [{0}] {1}  (platný do {2:d}, {3})" -f ($i + 1), $c.Subject, $c.NotAfter, $c.Thumbprint)
    }
    $choice = Read-Host 'Vyberte číslo certifikátu'
    $index = 0
    if (-not [int]::TryParse($choice, [ref]$index) -or $index -lt 1 -or $index -gt $certs.Count) {
        throw 'Neplatná voľba.'
    }
    $cert = $certs[$index - 1]
}

Write-Host "Podpisujem: $Path"
Write-Host "Certifikát: $($cert.Subject) ($($cert.Thumbprint))"

$result = Set-AuthenticodeSignature -FilePath $Path -Certificate $cert -HashAlgorithm SHA256 `
    -TimestampServer $TimestampServer -IncludeChain NotRoot

if ($result.Status -ne 'Valid') {
    throw "Podpis zlyhal: $($result.Status) – $($result.StatusMessage)"
}

$check = Get-AuthenticodeSignature -FilePath $Path
if ($check.Status -ne 'Valid') {
    throw "Overenie podpisu zlyhalo: $($check.Status) – $($check.StatusMessage)"
}

$hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
Write-Host ''
Write-Host 'Hotovo, podpis je platný.' -ForegroundColor Green
Write-Host "Podpísal:     $($check.SignerCertificate.Subject)"
Write-Host "Časová pečiatka: $($check.TimeStamperCertificate.Subject)"
Write-Host "SHA256:       $hash"
