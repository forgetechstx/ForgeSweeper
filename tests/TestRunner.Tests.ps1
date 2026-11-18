$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fixture = Join-Path $root ('artifacts\runner-tests\' + [Guid]::NewGuid().ToString('N'))
$fixtureScripts = Join-Path $fixture 'scripts'
New-Item -ItemType Directory -Path $fixtureScripts -Force | Out-Null
$runner = Join-Path $root 'scripts\test.ps1'
$copy = Join-Path $fixtureScripts 'test.ps1'
Copy-Item -LiteralPath $runner -Destination $copy
# A solution that names a harness which is not present must fail before dotnet runs.
$solutionXml = @'
<Solution>
  <Folder Name="/tests/">
    <Project Path="tests/ForgeSweeper.Missing.Tests/ForgeSweeper.Missing.Tests.csproj" />
  </Folder>
</Solution>
'@
Set-Content -LiteralPath (Join-Path $fixture 'OSCleaner.slnx') -Value $solutionXml -Encoding utf8
$script:invocations = 0
function dotnet { $script:invocations++; throw 'A harness ran before preflight finished.' }
$rejected = $false
try { & $copy }
catch { $rejected = $_.Exception.Message -like 'Required test harness missing:*' }
if (-not $rejected -or $script:invocations -ne 0) { throw 'Missing harness did not fail before test execution.' }
Write-Host 'PASS test runner rejects a missing required harness before invoking dotnet.'
