[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $projectRoot 'scripts\PortableRelease.ps1')
$publish = Join-Path $projectRoot 'artifacts\publish\win-x64'
$payload = Join-Path $projectRoot 'dist\win-x64'
$fixture = Join-Path $projectRoot ('artifacts\release-tests\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
$version = (Get-Item -LiteralPath (Join-Path $payload 'ForgeSweeper.exe')).VersionInfo.ProductVersion
$graph = Read-PortableInventory $publish $version

function Expect-Rejection([scriptblock]$Action, [string]$Message) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -notlike "*$Message*") { throw }
        return
    }
    throw "A release check accepted the fixture. Expected: $Message"
}

foreach ($runtime in 'Microsoft.NETCore.App.Runtime.win-x64','Microsoft.WindowsDesktop.App.Runtime.win-x64') {
    $entries = $graph.targets.PSObject.Properties[$graph.runtimeTarget.name].Value
    $name = "runtimepack.$runtime"
    $dependency = $entries.PSObject.Properties["ForgeSweeper/$version"].Value.dependencies.PSObject.Properties[$name]
    $original = $dependency.Value
    $dependency.Value = '10.0.11'
    $entries | Add-Member -NotePropertyName "$name/10.0.11" -NotePropertyValue ([pscustomobject]@{})
    $graph | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $fixture 'publish.deps.json')
    Expect-Rejection { Read-PortableInventory $fixture $version } "must bundle $runtime"
    $dependency.Value = $original
    $entries.PSObject.Properties.Remove("$name/10.0.11")
}

Assert-PortableBuild $payload $publish $version | Out-Null
Expect-Rejection { Assert-PortableBuild $payload $publish '0.0.1' } 'product or version differs'
$receipt = Get-Content -Raw -LiteralPath (Join-Path $publish 'publish-receipt.json') | ConvertFrom-Json
$receipt.executable = 'wrong'
$receipt | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixture 'publish-receipt.json')
Expect-Rejection { Assert-PortableBuild $payload $fixture $version } 'differs from the successful publish'

# Inject a partial compression failure after the package has passed its version and hash checks.
$oldZip = Join-Path $fixture "ForgeSweeper-$version-win-x64.zip"
[IO.File]::WriteAllText($oldZip, 'previous archive')
function Compress-Archive($Path, $DestinationPath, $CompressionLevel) {
    [IO.File]::WriteAllText($DestinationPath, 'incomplete ZIP')
    throw 'Simulated compression interruption'
}
Expect-Rejection { & (Join-Path $projectRoot 'scripts\package.ps1') -OutputDirectory $fixture } 'Simulated compression interruption'
if ([IO.File]::ReadAllText($oldZip) -ne 'previous archive' -or @(Get-ChildItem -LiteralPath $fixture -Force -Filter '.package-*.zip').Count) {
    throw 'A failed package operation damaged the previous archive or left a partial ZIP.'
}
Write-Host 'PASS both runtime servicing gates, stale version, changed publish hash, and interruption-safe packaging.'
