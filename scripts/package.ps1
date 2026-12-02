[CmdletBinding()]
param(
    [string]$OutputDirectory = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PortableRelease.ps1')

$projectRoot = Split-Path -Parent $PSScriptRoot
$releasePath = Join-Path $projectRoot 'dist\win-x64'
$executable = Join-Path $releasePath 'ForgeSweeper.exe'
$metadata = Join-Path $releasePath 'Microsoft.Management.Deployment.winmd'

foreach ($required in @($executable, $metadata)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Run scripts\build.ps1 first; missing $required"
    }
}

[xml]$project = Get-Content -LiteralPath (Join-Path $projectRoot 'src\OSCleaner.App\OSCleaner.App.csproj')
$version = [string]$project.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) { throw 'The app project does not declare a version.' }
$archiveName = "ForgeSweeper-$version-win-x64.zip"
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $outputDirectory = Join-Path $projectRoot 'dist'
}
elseif (-not (Test-Path -LiteralPath $OutputDirectory -PathType Container)) {
    throw "The output directory does not exist: $OutputDirectory"
}
$archivePath = Join-Path $outputDirectory $archiveName
$publishDirectory = Join-Path $projectRoot 'artifacts\publish\win-x64'
$temporaryArchive = Join-Path $outputDirectory ('.package-' + [Guid]::NewGuid().ToString('N') + '.zip')

$staging = Join-Path $projectRoot ('artifacts\package\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging -Force | Out-Null
try {
    Copy-Item -LiteralPath $executable -Destination (Join-Path $staging 'ForgeSweeper.exe')
    Copy-Item -LiteralPath $metadata -Destination (Join-Path $staging 'Microsoft.Management.Deployment.winmd')
    Assert-PortableBuild $staging $publishDirectory $version | Out-Null
    Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Unblock-Portable.ps1') -Destination (Join-Path $staging 'Unblock-Portable.ps1')
    foreach ($notice in 'LICENSE', 'THIRD-PARTY-NOTICES.md') {
        Copy-Item -LiteralPath (Join-Path $projectRoot $notice) -Destination $staging
    }
    $readme = @"
ForgeSweeper $version - portable Windows build

If Windows shows "Windows protected your PC" or an "Open File - Security
Warning" when starting ForgeSweeper.exe, the file carries the Mark of the Web
because it was downloaded. This build is not signed by a certificate with
SmartScreen reputation.

Options:
  1. Right-click ForgeSweeper.exe -> Properties -> Unblock, then run it again.
  2. Or run: powershell -NoProfile -ExecutionPolicy Bypass -File Unblock-Portable.ps1
  3. In the SmartScreen dialog, choose More info -> Run anyway.

Running from a USB drive or a local folder that did not receive the file over
the internet avoids the Mark of the Web.

For distribution, sign the executable with a trusted code-signing service or
CA-issued certificate and keep the timestamp. Signing, including EV signing,
does not guarantee removal of SmartScreen warnings for new releases. Installing a self-signed
certificate on a machine does not remove SmartScreen's reputation check.

See README.md in the source checkout for details.
"@
    Set-Content -LiteralPath (Join-Path $staging 'README.txt') -Value $readme -Encoding utf8
    $hashes = @{}
    $lines = foreach ($file in Get-ChildItem -LiteralPath $staging -File | Sort-Object Name) {
        $hashes[$file.Name] = (Get-FileHash -LiteralPath $file.FullName).Hash
        '{0}  {1}' -f $hashes[$file.Name], $file.Name
    }
    # The manifest itself is not hashed.
    Set-Content -LiteralPath (Join-Path $staging 'SHA256SUMS.txt') -Value $lines -Encoding ascii
    if (Test-Path -LiteralPath (Join-Path $staging 'Data')) {
        throw 'The release archive may not contain a Data folder.'
    }
    $hashes['SHA256SUMS.txt'] = (Get-FileHash -LiteralPath (Join-Path $staging 'SHA256SUMS.txt')).Hash
    Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $temporaryArchive -CompressionLevel Optimal
    Assert-ArchiveContents $temporaryArchive $hashes
    $archiveHash = (Get-FileHash -LiteralPath $temporaryArchive).Hash
    if ([IO.File]::Exists($archivePath)) {
        [IO.File]::Replace($temporaryArchive, $archivePath, [NullString]::Value)
    } else {
        [IO.File]::Move($temporaryArchive, $archivePath)
    }
    $archiveHash | Set-Content -LiteralPath (Join-Path $publishDirectory 'release-archive.sha256') -Encoding ascii
    Write-Host "Release archive: $archivePath"
    Write-Host "Size: $((Get-Item -LiteralPath $archivePath).Length) bytes"
    Write-Host "SHA256: $archiveHash"
}
finally {
    if (Test-Path -LiteralPath $temporaryArchive) { Remove-Item -LiteralPath $temporaryArchive -Force }
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
