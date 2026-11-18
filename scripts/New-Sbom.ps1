[CmdletBinding()]
param(
    [string]$OutputPath = ''
)

Set-StrictMode -Off
$ErrorActionPreference = 'Stop'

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

$raw = dotnet list $solution package --include-transitive --format json | Out-String
if ($LASTEXITCODE -ne 0) { throw "dotnet list package failed with exit code $LASTEXITCODE." }
$listing = $raw | ConvertFrom-Json
$components = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($proj in @($listing.projects)) {
    foreach ($framework in @($proj.frameworks)) {
        $packages = @()
        foreach ($propertyName in @('topLevelPackages', 'transitivePackages')) {
            $member = $framework.PSObject.Properties[$propertyName]
            if ($null -ne $member -and $null -ne $member.Value) { $packages += @($member.Value) }
        }
        foreach ($package in $packages) {
            if (-not $package -or [string]::IsNullOrWhiteSpace($package.id)) { continue }
            $name = [string]$package.id
            $resolved = [string]$package.resolvedVersion
            if ([string]::IsNullOrWhiteSpace($resolved)) { continue }
            $key = "$name@$resolved"
            if ($components.ContainsKey($key)) { continue }
            $components[$key] = [ordered]@{
                type = 'library'
                name = $name
                version = $resolved
                purl = "pkg:nuget/$name@$resolved"
            }
        }
    }
}

$bom = [ordered]@{
    bomFormat = 'CycloneDX'
    specVersion = '1.5'
    version = 1
    metadata = [ordered]@{
        timestamp = (Get-Date).ToUniversalTime().ToString('o')
        tools = @([ordered]@{ vendor = 'ForgeSweeper'; name = 'New-Sbom.ps1'; version = '1' })
        component = [ordered]@{ type = 'application'; name = 'ForgeSweeper'; version = $version }
    }
    components = @($components.Values | Sort-Object { $_.name })
}
$bom | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding utf8
Write-Host "SBOM: $OutputPath"
Write-Host "Components: $($components.Count)"
