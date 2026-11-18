[CmdletBinding()]
param(
    [string]$Subject = 'CN=ForgeSweeper Development Test',
    [int]$Days = 30,
    [string]$OutPfx = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Get-Command New-SelfSignedCertificate -ErrorAction SilentlyContinue)) {
    throw 'New-SelfSignedCertificate is not available on this Windows version.'
}

$projectRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutPfx)) {
    $OutPfx = Join-Path $projectRoot 'artifacts\signing\dev-cert.pfx'
}
New-Item -ItemType Directory -Path (Split-Path -Parent $OutPfx) -Force | Out-Null

$certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject $Subject `
    -KeyUsage DigitalSignature -KeyExportPolicy Exportable -CertStoreLocation Cert:\CurrentUser\My `
    -NotAfter (Get-Date).AddDays($Days)
$passwordText = [Guid]::NewGuid().ToString('N')
$password = ConvertTo-SecureString $passwordText -AsPlainText -Force
Export-PfxCertificate -Cert $certificate -FilePath $OutPfx -Password $password | Out-Null

Write-Host 'Development signing certificate created. It is NOT trusted by other machines.'
Write-Host "Thumbprint: $($certificate.Thumbprint)"
Write-Host "PFX: $OutPfx"
Write-Host "PFX password: $passwordText"
Write-Host ''
Write-Host 'Sign a local test build:'
Write-Host "  `$env:OSCLEANER_SIGN_PFX_PATH = '$OutPfx'"
Write-Host "  `$env:OSCLEANER_SIGN_PFX_PASSWORD = '$passwordText'"
Write-Host '  .\scripts\build.ps1 -AllowUntrustedSignature'
Write-Host ''
Write-Host 'Remove it after testing:'
Write-Host "  Remove-Item Cert:\CurrentUser\My\$($certificate.Thumbprint)"
Write-Host "  Remove-Item '$OutPfx'"
