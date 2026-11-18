[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$RepositoryUrl,
    [string]$CustomDomain = '',
    [string]$CommitName = 'OSCleaner',
    [string]$CommitEmail = 'oscleaner@localhost'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent $PSScriptRoot
$site = Join-Path $projectRoot 'dist\site'
if (-not (Test-Path -LiteralPath (Join-Path $site 'index.html') -PathType Leaf)) {
    throw 'Run scripts\New-WebsiteRelease.ps1 first; dist\site\index.html is missing.'
}
if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw 'Git is required.' }

$working = Join-Path $env:TEMP ('oscleaner-pages-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $working -Force | Out-Null
try {
    Get-ChildItem -LiteralPath $site -File | Copy-Item -Destination $working
    # GitHub Pages otherwise runs Jekyll; the site is static HTML.
    Set-Content -LiteralPath (Join-Path $working '.nojekyll') -Value '' -Encoding ascii
    if (-not [string]::IsNullOrWhiteSpace($CustomDomain)) {
        Set-Content -LiteralPath (Join-Path $working 'CNAME') -Value $CustomDomain -Encoding ascii
    }
    & git -C $working init --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git init failed.' }
    & git -C $working -c "user.name=$CommitName" -c "user.email=$CommitEmail" add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $working -c "user.name=$CommitName" -c "user.email=$CommitEmail" commit --quiet -m "Publish OSCleaner site"
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
    & git -C $working remote add origin $RepositoryUrl
    if ($LASTEXITCODE -ne 0) { throw 'git remote add failed.' }
    & git -C $working push --force origin HEAD:gh-pages
    if ($LASTEXITCODE -ne 0) { throw 'git push failed. Create the public repository first and sign in to GitHub.' }
    Write-Host 'Published dist\site to the gh-pages branch.'
    Write-Host 'Enable GitHub Pages: repository Settings -> Pages -> Deploy from a branch -> gh-pages -> / (root).'
    Write-Host 'The site URL is shown there; it is usually https://<user>.github.io/<repo>/.'
}
finally {
    if (Test-Path -LiteralPath $working) { Remove-Item -LiteralPath $working -Recurse -Force }
}
