[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$SigningCertificateThumbprint = $env:OSCLEANER_SIGN_CERT_SHA1,
    [string]$SigningPfxPath = $env:OSCLEANER_SIGN_PFX_PATH,
    [string]$SigningPfxPassword = $env:OSCLEANER_SIGN_PFX_PASSWORD,
    [switch]$AllowUntrustedSignature
)

. (Join-Path $PSScriptRoot 'PortableRelease.ps1')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Build ForgeSweeper on Windows with the .NET 10 SDK.'
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET 10 SDK is required to build. The published app does not require a separate .NET installation.'
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $projectRoot 'src\OSCleaner.App\OSCleaner.App.csproj'
# Publish into a clean staging folder. The release folder must contain only the
# portable executable and its WinGet metadata, never the maintainer's Data folder.
$stagingPath = Join-Path $projectRoot 'artifacts\publish\win-x64'
$releasePath = Join-Path $projectRoot 'dist\win-x64'

if (Test-Path -LiteralPath $stagingPath) {
    Remove-Item -LiteralPath $stagingPath -Recurse -Force
}

$publishArguments = @(
    'publish', $projectPath,
    '--configuration', $Configuration,
    '--runtime', 'win-x64',
    '--self-contained', 'true',
    '--output', $stagingPath,
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:PublishTrimmed=false',
    '-p:DebugType=None',
    '-p:DebugSymbols=false'
)
& dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "Publish failed with exit code $LASTEXITCODE."
}

$stagedExecutable = Join-Path $stagingPath 'ForgeSweeper.exe'
$stagedMetadata = Join-Path $stagingPath 'Microsoft.Management.Deployment.winmd'
foreach ($required in @($stagedExecutable, $stagedMetadata)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Publish did not produce the expected portable file: $required"
    }
}

[xml]$project = Get-Content -LiteralPath $projectPath
$version = [string]$project.Project.PropertyGroup.Version

# Query the same restored package property used by the WinMD Content and EmbeddedResource items.
$windowsProject = Join-Path $projectRoot 'src\OSCleaner.Windows\OSCleaner.Windows.csproj'
$packageRoot = & dotnet msbuild $windowsProject "-p:Configuration=$Configuration" -p:PublishSingleFile=true -getProperty:PkgMicrosoft_WindowsPackageManager_ComInterop
if ($LASTEXITCODE -ne 0 -or !$packageRoot) { throw 'Unable to resolve the published WinGet metadata package.' }
$packageMetadata = Join-Path $packageRoot 'lib\uap10.0\Microsoft.Management.Deployment.winmd'
$metadataHash = (Get-FileHash -LiteralPath $packageMetadata).Hash
if ((Get-FileHash -LiteralPath $stagedMetadata).Hash -ne $metadataHash) {
    throw 'The published WinGet metadata differs from the exact restored package.'
}

$certificate = $null
if ($SigningPfxPath) {
    if (-not (Test-Path -LiteralPath $SigningPfxPath -PathType Leaf)) {
        throw "The signing certificate file does not exist: $SigningPfxPath"
    }
    if (-not $SigningPfxPassword) {
        throw 'Set OSCLEANER_SIGN_PFX_PASSWORD (or -SigningPfxPassword) for the PFX certificate.'
    }
    $certificate = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(
        $SigningPfxPath, $SigningPfxPassword,
        [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
}
elseif ($SigningCertificateThumbprint) {
    $certificate = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -eq $SigningCertificateThumbprint } |
        Sort-Object { $_.NotAfter } -Descending | Select-Object -First 1
    if (-not $certificate) {
        throw "No code-signing certificate with thumbprint $SigningCertificateThumbprint was found in CurrentUser or LocalMachine."
    }
}
if ($certificate -and -not $certificate.HasPrivateKey) {
    throw 'The selected signing certificate does not include a private key.'
}
if ($certificate) {
    $signArguments = @{ FilePath = $stagedExecutable; Certificate = $certificate }
    if (-not $AllowUntrustedSignature) {
        # Timestamping needs network access; a local development test can omit it.
        $signArguments.TimestampServer = 'http://timestamp.digicert.com'
    }
    $signature = Set-AuthenticodeSignature @signArguments
    $trusted = $signature.Status -eq 'Valid'
    $untrustedButPresent = $AllowUntrustedSignature -and $signature.Status -in @('UnknownError', 'NotTrusted')
    if (-not $trusted -and -not $untrustedButPresent) {
        throw "Signing produced status $($signature.Status): $($signature.StatusMessage)"
    }
    $verification = Get-AuthenticodeSignature -FilePath $stagedExecutable
    Write-Host "Signature: $($verification.Status) ($($certificate.Subject))"
}
else {
    Write-Warning 'The portable executable is unsigned. Set OSCLEANER_SIGN_CERT_SHA1 (or OSCLEANER_SIGN_PFX_PATH) to sign release builds; the app warns before elevating an unsigned copy.'
}

$checksum = Get-FileHash -LiteralPath $stagedExecutable
$receipt = [ordered]@{
    executable = $checksum.Hash
    inventory = (Get-FileHash -LiteralPath (Join-Path $stagingPath 'publish.deps.json')).Hash
    metadata = $metadataHash
}
$receipt | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stagingPath 'publish-receipt.json') -Encoding ascii
Assert-PortableBuild $stagingPath $stagingPath $version | Out-Null
New-Item -ItemType Directory -Path $releasePath -Force | Out-Null
Copy-Item -LiteralPath $stagedExecutable -Destination (Join-Path $releasePath 'ForgeSweeper.exe') -Force
Copy-Item -LiteralPath $stagedMetadata -Destination (Join-Path $releasePath 'Microsoft.Management.Deployment.winmd') -Force
$executable = Get-Item -LiteralPath (Join-Path $releasePath 'ForgeSweeper.exe')
if (Test-Path -LiteralPath (Join-Path $releasePath 'Data')) {
    Write-Warning 'dist\win-x64 contains a live Data folder from local use. Do not distribute this folder; use scripts\package.ps1 to create the release archive.'
}
Write-Host "Portable executable: $($executable.FullName)"
Write-Host "Portable WinGet metadata: $(Join-Path $releasePath 'Microsoft.Management.Deployment.winmd')"
Write-Host ('Size: {0:N1} MiB' -f ($executable.Length / 1MB))
Write-Host "SHA256: $($checksum.Hash)"
