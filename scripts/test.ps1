[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET 10 SDK is required to run the test harnesses.'
}

$projectRoot = Split-Path -Parent $PSScriptRoot
# Derive the harness list from the solution so a new harness cannot be silently skipped.
$solutionPath = Join-Path $projectRoot 'OSCleaner.slnx'
if (-not (Test-Path -LiteralPath $solutionPath -PathType Leaf)) {
    throw "The solution file is missing: $solutionPath"
}
[xml]$solution = Get-Content -LiteralPath $solutionPath
$harnesses = @($solution.Solution.Folder | ForEach-Object { $_.Project } |
    Where-Object { $_.Path -like 'tests/*' -and $_.Path -notlike '*.ProcessFixture.csproj' } |
    ForEach-Object { $_.Path -replace '/', '\' })
if ($harnesses.Count -eq 0) {
    throw 'The solution lists no test harness projects.'
}
foreach ($relativePath in $harnesses) {
    if (-not (Test-Path -LiteralPath (Join-Path $projectRoot $relativePath) -PathType Leaf)) {
        throw "Required test harness missing: $relativePath"
    }
}
$executed = 0
$skipped = 0
& (Join-Path $projectRoot 'tests\TestRunner.Tests.ps1')
foreach ($relativePath in $harnesses) {
    Write-Host "Running $relativePath"
    & dotnet run --project (Join-Path $projectRoot $relativePath) --configuration $Configuration
    $exitCode = $LASTEXITCODE
    if ($exitCode -eq 2) {
        # A harness may report a legitimate platform skip with exit code 2.
        Write-Host "SKIPPED $relativePath (platform does not support this harness)."
        $skipped++
        continue
    }
    if ($exitCode -ne 0) {
        throw "$relativePath failed with exit code $exitCode."
    }
    $executed++
}
if ($executed -eq 0) {
    throw 'No test harnesses were executed.'
}
Write-Host "Passed $executed test harnesses; $skipped skipped."
