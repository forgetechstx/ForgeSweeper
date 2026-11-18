[CmdletBinding()]
param(
    [int]$TimeoutSeconds = 300,
    [switch]$KeepFiles
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent $PSScriptRoot
$sandbox = Join-Path $env:SystemRoot 'System32\WindowsSandbox.exe'
if (-not (Test-Path -LiteralPath $sandbox -PathType Leaf)) {
    throw 'Windows Sandbox is not available. Enable the "Windows Sandbox" optional feature on Windows 11 Pro/Enterprise, or use a disposable VM.'
}
$executable = Join-Path $projectRoot 'dist\win-x64\ForgeSweeper.exe'
$metadata = Join-Path $projectRoot 'dist\win-x64\Microsoft.Management.Deployment.winmd'
foreach ($required in @($executable, $metadata)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Run scripts\build.ps1 first; missing $required" }
}

$share = Join-Path $projectRoot ('artifacts\sandbox\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $share -Force | Out-Null
Copy-Item -LiteralPath $executable -Destination (Join-Path $share 'ForgeSweeper.exe')
Copy-Item -LiteralPath $metadata -Destination (Join-Path $share 'Microsoft.Management.Deployment.winmd')
$probe = @'
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSCommandPath
$report = Join-Path $root 'self-test.json'
$result = Start-Process -FilePath (Join-Path $root 'ForgeSweeper.exe') -ArgumentList @('--self-test', $report) -Wait -PassThru
Set-Content -LiteralPath (Join-Path $root 'done.txt') -Value ("exit=" + $result.ExitCode) -Encoding ascii
'@
Set-Content -LiteralPath (Join-Path $share 'probe.ps1') -Value $probe -Encoding utf8
$config = @"
<Configuration>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$share</HostFolder>
      <SandboxFolder>C:\ForgeSweeperTest</SandboxFolder>
      <ReadOnly>false</ReadOnly>
    </MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\ForgeSweeperTest\probe.ps1</Command>
  </LogonCommand>
</Configuration>
"@
$configPath = Join-Path $share 'sandbox.wsb'
Set-Content -LiteralPath $configPath -Value $config -Encoding utf8

Write-Host "Launching Windows Sandbox with the portable self-test. Close the sandbox when it finishes."
Start-Process -FilePath $sandbox -ArgumentList $configPath | Out-Null

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$done = Join-Path $share 'done.txt'
while ((Get-Date) -lt $deadline -and -not (Test-Path -LiteralPath $done)) { Start-Sleep -Seconds 2 }
if (-not (Test-Path -LiteralPath $done)) {
    throw "The sandbox self-test did not finish within $TimeoutSeconds seconds. Files remain in $share for inspection."
}
$exit = (Get-Content -LiteralPath $done -Raw).Trim()
$reportPath = Join-Path $share 'self-test.json'
if (Test-Path -LiteralPath $reportPath) {
    Get-Content -LiteralPath $reportPath -Raw | Write-Host
}
else {
    Write-Warning 'The sandbox did not produce a self-test report.'
}
if (-not $KeepFiles) {
    $kept = Join-Path $projectRoot ('artifacts\sandbox\self-test-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.json')
    if (Test-Path -LiteralPath $reportPath) { Copy-Item -LiteralPath $reportPath -Destination $kept }
    Remove-Item -LiteralPath $share -Recurse -Force
    if (Test-Path -LiteralPath $kept) { Write-Host "Report kept at $kept" }
}
if ($exit -ne 'exit=0') { throw "The sandbox self-test failed ($exit)." }
Write-Host 'Windows Sandbox self-test passed.'
