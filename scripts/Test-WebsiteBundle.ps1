[CmdletBinding()]
param([string]$SiteDirectory = '')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($SiteDirectory)) { $SiteDirectory = Join-Path $projectRoot 'dist\site' }
$site = [IO.Path]::GetFullPath($SiteDirectory)
if (-not (Test-Path -LiteralPath (Join-Path $site '.gitattributes') -PathType Leaf)) { throw 'Website must declare Git byte preservation.' }
if ((Get-Content -Raw -LiteralPath (Join-Path $site 'index.html')) -notmatch 'download="ForgeSweeper\.exe"') {
    throw 'The standalone download must use the executable name required for elevated workspaces.'
}
$fixture = Join-Path $projectRoot ('artifacts\website-git-test\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
# Exercise real checksummed text assets under Windows Git line-ending conversion.
$files = @('.gitattributes', 'README.txt', 'Unblock-Portable.ps1', 'privacy.html', 'SHA256SUMS.txt', 'index.html', 'release.json','LICENSE.txt','THIRD-PARTY-NOTICES.txt')
foreach ($name in $files) { Copy-Item -LiteralPath (Join-Path $site $name) -Destination (Join-Path $fixture $name) }
& git -C $fixture init --quiet
if ($LASTEXITCODE -ne 0) { throw 'Fixture Git initialization failed.' }
& git -C $fixture config core.autocrlf true
& git -C $fixture add .
if ($LASTEXITCODE -ne 0) { throw 'Fixture Git staging failed.' }
foreach ($name in $files) {
    $rawHash = & git -C $fixture hash-object --no-filters -- $name
    if ($LASTEXITCODE -ne 0) { throw "Could not hash $name" }
    $stagedHash = & git -C $fixture rev-parse ":$name"
    if ($LASTEXITCODE -ne 0 -or $rawHash -ne $stagedHash) { throw "Git changed website asset bytes: $name" }
}
Write-Host "PASS website Git staging preserves all $($files.Count) text assets with core.autocrlf=true."
