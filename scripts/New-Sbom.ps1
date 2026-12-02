[CmdletBinding()]
param(
    [string]$OutputPath = ''
)

Set-StrictMode -Off
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PortableRelease.ps1')

$projectRoot = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $projectRoot 'OSCleaner.slnx'
if (-not (Test-Path -LiteralPath $solution -PathType Leaf)) { throw "The solution is missing: $solution" }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'The .NET 10 SDK is required.' }

[xml]$project = Get-Content -LiteralPath (Join-Path $projectRoot 'src\OSCleaner.App\OSCleaner.App.csproj')
$version = [string]$project.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) { throw 'The app project does not declare a version.' }
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $projectRoot "dist\ForgeSweeper-$version-sbom.cdx.json"
}
New-Item -ItemType Directory -Path (Split-Path -Parent $OutputPath) -Force | Out-Null

$staging = Join-Path $projectRoot 'artifacts\publish\win-x64'
$graph = Assert-PortableBuild (Join-Path $projectRoot 'dist\win-x64') $staging $version
$target = $graph.runtimeTarget.name
$entries = $graph.targets.PSObject.Properties[$target].Value
$exe = Join-Path $projectRoot 'dist\win-x64\ForgeSweeper.exe'
$hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
$components = foreach ($entry in $entries.PSObject.Properties) {
    $kind = $graph.libraries.PSObject.Properties[$entry.Name].Value.type
    if ($kind -eq 'project') { continue }
    $name, $resolved = $entry.Name.Split('/')
    $name = $name -replace '^runtimepack\.', ''
    [ordered]@{ type = 'library'; name = $name; version = $resolved; purl = "pkg:nuget/$name@$resolved" }
}

$bom = [ordered]@{
    bomFormat = 'CycloneDX'
    specVersion = '1.5'
    version = 1
    metadata = [ordered]@{
        timestamp = (Get-Date).ToUniversalTime().ToString('o')
        tools = @([ordered]@{ vendor = 'ForgeSweeper'; name = 'New-Sbom.ps1'; version = '1' })
        component = [ordered]@{ type = 'application'; name = 'ForgeSweeper'; version = $version; hashes = @(@{ alg = 'SHA-256'; content = $hash.ToLowerInvariant() }) }
    }
    components = @($components | Sort-Object { $_.name })
}
$bom | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding utf8
Write-Host "SBOM: $OutputPath"
Write-Host "Components: $($components.Count)"
