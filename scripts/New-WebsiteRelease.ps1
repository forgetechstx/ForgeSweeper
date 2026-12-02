[CmdletBinding()]
param(
    [string]$OutputDirectory = '',
    [string]$BaseUrl = '',
    [string]$RepositoryUrl = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PortableRelease.ps1')

$projectRoot = Split-Path -Parent $PSScriptRoot
[xml]$project = Get-Content -LiteralPath (Join-Path $projectRoot 'src\OSCleaner.App\OSCleaner.App.csproj')
$version = [string]$project.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) { throw 'The app project does not declare a version.' }

$releaseRoot = Join-Path $projectRoot 'dist\win-x64'
$executable = Join-Path $releaseRoot 'ForgeSweeper.exe'
$metadata = Join-Path $releaseRoot 'Microsoft.Management.Deployment.winmd'
$zip = Join-Path $projectRoot "dist\ForgeSweeper-$version-win-x64.zip"
foreach ($required in @($executable, $metadata, $zip)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Run scripts\build.ps1 and scripts\package.ps1 first; missing $required"
    }
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $projectRoot 'dist\site'
}
$site = [IO.Path]::GetFullPath($OutputDirectory)
$distRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot 'dist'))
if (-not $site.StartsWith($distRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to write the website bundle outside dist: $site"
}
if (Test-Path -LiteralPath $site) { Remove-Item -LiteralPath $site -Recurse -Force }
New-Item -ItemType Directory -Path $site -Force | Out-Null
# Preserve the exact CI bytes, including checksummed text assets, when publishing through Git.
[IO.File]::WriteAllText((Join-Path $site '.gitattributes'), '* -text' + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))

$zipName = "ForgeSweeper-$version-win-x64.zip"
$exeName = "ForgeSweeper-$version.exe"
$unblockName = 'Unblock-Portable.ps1'
$readmeName = 'README.txt'
$sumsName = 'SHA256SUMS.txt'
$privacyName = 'privacy.html'
Copy-Item -LiteralPath $zip -Destination (Join-Path $site $zipName)
Copy-Item -LiteralPath $executable -Destination (Join-Path $site $exeName)
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Unblock-Portable.ps1') -Destination (Join-Path $site $unblockName)

function Get-Hash([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function Get-Mib([string]$path) { '{0:N1} MiB' -f ((Get-Item -LiteralPath $path).Length / 1MB) }

Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination (Join-Path $site 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $site 'THIRD-PARTY-NOTICES.txt')
$zipHash = Get-Hash (Join-Path $site $zipName)
$exeHash = Get-Hash (Join-Path $site $exeName)
$publishDirectory = Join-Path $projectRoot 'artifacts\publish\win-x64'
Assert-PortableBuild $releaseRoot $publishDirectory $version | Out-Null
$expectedZipHash = Get-Content -LiteralPath (Join-Path $publishDirectory 'release-archive.sha256')
if ($zipHash -ne $expectedZipHash -or $exeHash -ne (Get-Hash $executable)) {
    throw 'Website downloads differ from the verified portable release.'
}
$signature = Get-AuthenticodeSignature -FilePath $executable
$signed = $signature.Status -eq 'Valid'
$publisher = if ($signed) { $signature.SignerCertificate.Subject } else { '' }

$readme = @"
ForgeSweeper $version - Windows x64 portable build

Recommended download:
  $zipName
  Contains ForgeSweeper.exe, Microsoft.Management.Deployment.winmd, README.txt,
  Unblock-Portable.ps1, LICENSE, THIRD-PARTY-NOTICES.md and SHA256SUMS.txt.

Single executable:
  $exeName
  ForgeSweeper restores the small WinGet metadata file beside itself.

Verify:
  Get-FileHash .\$zipName -Algorithm SHA256
  $zipHash

If Windows shows "Windows protected your PC" or an "Open File - Security
Warning", the file carries the Mark of the Web. Either:
  1. Right-click ForgeSweeper.exe -> Properties -> Unblock, then run it again.
  2. Run: powershell -NoProfile -ExecutionPolicy Bypass -File Unblock-Portable.ps1
  3. Choose More info -> Run anyway in the SmartScreen dialog.

This build is $(if ($signed) { "signed by $publisher." } else { 'not signed with a trusted certificate; SmartScreen may warn until reputation is established.' })
"@
[IO.File]::WriteAllText((Join-Path $site $readmeName), $readme, [Text.UTF8Encoding]::new($false))

$repositoryHtml = if ([string]::IsNullOrWhiteSpace($RepositoryUrl)) {
    'the project maintainer'
}
else {
    '<a href="' + [Net.WebUtility]::HtmlEncode($RepositoryUrl) + '">the project issue tracker</a>'
}
$privacy = @"
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>ForgeSweeper privacy policy</title>
<style>
body{margin:0;background:#f4f7f3;color:#172b2a;font:16px/1.6 "Segoe UI",system-ui,sans-serif}
main{max-width:760px;margin:0 auto;padding:48px 22px 80px}h1{font-size:2rem;margin:0 0 6px}h2{font-size:1.15rem;margin:30px 0 8px}
p,li{color:#2c403c}code{font-family:Consolas,monospace}
footer{margin-top:40px;padding-top:16px;border-top:1px solid #dbe5df;color:#5f736e;font-size:.9rem}
a{color:#087f65}
</style>
</head>
<body><main>
<h1>ForgeSweeper privacy policy</h1>
<p>ForgeSweeper is a local, portable Windows application. It does not create accounts, collect telemetry, run analytics or advertising, or send usage data to the project.</p>
<h2>Data stored on your PC</h2>
<p>ForgeSweeper's own persistent settings and records are stored in the <code>Data</code> folder beside the executable: preferences and exclusions, activity history, operation reports, cookie keep lists and driver recovery exports. These stay on the PC unless you export or share them; ForgeSweeper does not upload them.</p>
<h2>Network access</h2>
<p>ForgeSweeper adds no project telemetry service. Driver update checks use the Windows Update Agent and its configured source; software update checks use the installed Windows Package Manager and its configured source. Both are started explicitly by you and are subject to Microsoft's and the package source's own privacy terms. Requested maintenance modifies selected data in its normal locations; Windows components and installers can write their own caches and logs. See the <a href="https://www.microsoft.com/en-us/privacy/privacystatement">Microsoft Privacy Statement</a>.</p>
<h2>Reports</h2>
<p>Reports can contain local paths, device details and Windows command output. They never contain cookie values or browsing URLs. They are written beside the application and are only shared if you export them.</p>
<h2>This website</h2>
<p>This download page is static. It uses no cookies, analytics, third-party scripts or remote fonts. GitHub hosts the source, issue tracker and this download website and may keep standard access logs. See the <a href="https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement">GitHub Privacy Statement</a>.</p>
<h2>Contact</h2>
<p>Questions or deletion requests: $repositoryHtml.</p>
<footer>ForgeSweeper $version &middot; <a href="index.html">Download page</a></footer>
</main></body></html>
"@
[IO.File]::WriteAllText((Join-Path $site $privacyName), $privacy, [Text.UTF8Encoding]::new($false))
# GitHub Pages should serve the static files as-is.
Set-Content -LiteralPath (Join-Path $site '.nojekyll') -Value '' -Encoding ascii

$sums = @(
    foreach ($notice in 'LICENSE.txt','THIRD-PARTY-NOTICES.txt') {
        '{0}  {1}' -f (Get-Hash (Join-Path $site $notice)), $notice
    }
    "$zipHash  $zipName"
    "$exeHash  $exeName"
    (('{0}  {1}' -f (Get-Hash (Join-Path $site $unblockName)), $unblockName))
    (('{0}  {1}' -f (Get-Hash (Join-Path $site $readmeName)), $readmeName))
    (('{0}  {1}' -f (Get-Hash (Join-Path $site $privacyName)), $privacyName))
) -join "`r`n"
[IO.File]::WriteAllText((Join-Path $site $sumsName), $sums + "`r`n", [Text.UTF8Encoding]::new($false))

if (-not [string]::IsNullOrWhiteSpace($BaseUrl) -and -not $BaseUrl.EndsWith('/')) { $BaseUrl += '/' }
$link = { param($name) if ([string]::IsNullOrWhiteSpace($BaseUrl)) { $name } else { $BaseUrl + $name } }
$zipUrl = & $link $zipName
$exeUrl = & $link $exeName
$sumsUrl = & $link $sumsName
$unblockUrl = & $link $unblockName
$privacyUrl = & $link $privacyName
$publisherHtml = [Net.WebUtility]::HtmlEncode($publisher)
$signatureBlock = if ($signed) {
    "<p class=`"ok`">Authenticode-signed by <strong>$publisherHtml</strong>. Keep the signature and timestamp intact when re-hosting.</p>"
}
else {
    "<p class=`"warn`"><strong>This build is not signed with a trusted certificate.</strong> Windows SmartScreen may show a warning until the publisher establishes reputation. Follow the steps below, or review the source and release information before deciding whether to run it.</p>"
}
$released = (Get-Date).ToString('yyyy-MM-dd')

$html = @'
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>ForgeSweeper by forgetechstx - portable Windows cleaner {{VERSION}}</title>
<meta name="description" content="ForgeSweeper {{VERSION}} is a portable, review-first Windows cleaner for temporary files, caches, browser privacy data and system maintenance. Download the Windows x64 build, verify its SHA-256, and review manual changes before applying them.">
<meta property="og:title" content="ForgeSweeper {{VERSION}} - portable Windows cleaner">
<meta property="og:description" content="A portable, review-first Windows cleaner. Download, verify the SHA-256, and review manual changes before applying them.">
<style>
:root{color-scheme:light dark;--ink:#172b2a;--muted:#5f736e;--accent:#087f65;--line:#dbe5df;--card:#fff;--bg:#f4f7f3}
@media(prefers-color-scheme:dark){:root{--ink:#e7f0ec;--muted:#a9bcb5;--line:#2c3c38;--card:#16211f;--bg:#0f1715}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--ink);font:16px/1.55 "Segoe UI",system-ui,sans-serif}
main{max-width:760px;margin:0 auto;padding:56px 22px 80px}
h1{font-size:2.2rem;margin:0 0 6px}h2{font-size:1.2rem;margin:34px 0 8px}
.lede{color:var(--muted);margin:0 0 28px}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:24px;margin:18px 0}
a.button{display:inline-block;background:var(--accent);color:#fff;text-decoration:none;font-weight:600;padding:14px 22px;border-radius:9px;margin:6px 10px 6px 0}
a.button.secondary{background:transparent;color:var(--accent);border:1px solid var(--accent)}
code,pre{font-family:Consolas,ui-monospace,monospace;font-size:.9em}
pre{background:var(--bg);border:1px solid var(--line);border-radius:8px;padding:12px;overflow:auto}
.ok{color:var(--accent)}.warn{color:#9a5b00}.small{font-size:.9rem;color:var(--muted)}
ul,ol{padding-left:1.3rem}li{margin:6px 0}
footer{color:var(--muted);font-size:.9rem;margin-top:42px;border-top:1px solid var(--line);padding-top:18px}
</style>
</head>
<body>
<main>
<h1>ForgeSweeper {{VERSION}}</h1>
<p>By Forge Technologies / <a href="https://github.com/forgetechstx">forgetechstx</a> · <a href="https://github.com/forgetechstx/ForgeSweeper">Public source</a></p>
<p class="lede">A portable Windows cleaner for temp files, caches, browser privacy data, Recycle Bin contents, Windows diagnostics, drivers and app updates. No installer, account, service or telemetry.</p>

<div class="card">
<p>Released {{RELEASED}} &middot; Windows 10 2004+ / Windows 11, x64 &middot; {{ZIPSIZE}}</p>
<p><a class="button" href="{{ZIPURL}}">Download for Windows x64 (.zip)</a>
<a class="button secondary" download="ForgeSweeper.exe" href="{{EXEURL}}">Single executable</a></p>
<p><a href="{{SUMSURL}}">SHA-256 checksums</a> &middot; <a href="{{UNBLOCKURL}}">Unblock helper</a> &middot; <a href="{{PRIVACYURL}}">Privacy policy</a></p>
<p class="small">Signing status: no SignPath Foundation approval or signature has been obtained for this release. See the code signing policy below.</p>
</div>

<h2>Verify your download</h2>
<p>Compare the SHA-256 of the file you received with this value:</p>
<pre>{{ZIPHASH}}  {{ZIPNAME}}</pre>
<p>In PowerShell:</p>
<pre>Get-FileHash .\{{ZIPNAME}} -Algorithm SHA256</pre>

<h2>If Windows shows a SmartScreen warning</h2>
{{SIGNATUREBLOCK}}
<ol>
<li>Right-click <code>ForgeSweeper.exe</code> &rarr; <strong>Properties</strong> &rarr; <strong>Unblock</strong>, then run it again.</li>
<li>Or run <code>powershell -NoProfile -ExecutionPolicy Bypass -File Unblock-Portable.ps1</code> in the extracted folder.</li>
<li>Or choose <strong>More info</strong> &rarr; <strong>Run anyway</strong> in the SmartScreen dialog.</li>
</ol>
<p>Running from a USB drive or a local folder that never received the file over the internet avoids the Mark of the Web.</p>

<h2>What you get</h2>
<p>Maintenance Overview brings cleanup, local drive space, software and driver check results, and Windows restart indicators together in one read-only view.</p>
<ul>
<li><code>{{ZIPNAME}}</code> &mdash; portable build with the executable, WinGet metadata, checksums and unblock helper.</li>
<li><code>{{EXENAME}}</code> &mdash; save as <code>ForgeSweeper.exe</code> for administrator workspaces and self-tests. It restores the small WinGet metadata file beside itself when needed.</li>
</ul>
<p>Preferences, reports and driver recovery exports live in a <code>Data</code> folder beside the executable. Keep that folder with the app to retain them.</p>

<p><a href="LICENSE.txt">Project license</a> &middot; <a href="THIRD-PARTY-NOTICES.txt">Third-party notices</a></p>

<h2>Requirements and notes</h2>
<ul>
<li>Windows 10 version 2004 or newer, or Windows 11, on x64. No separate .NET installation is required.</li>
<li>Windows diagnostics, repairs, driver changes and some cleanup operations may request administrator access.</li>
<li>Ordinary deletion is not secure erasure. Review every plan before applying it.</li>
<li>The portable executable self-extracts bundled .NET/native libraries under the Windows temporary directory; this is normal .NET single-file behavior.</li>
</ul>

<footer>
<p>ForgeSweeper {{VERSION}} &middot; <a href="{{SUMSURL}}">SHA256SUMS.txt</a> &middot; <a href="{{PRIVACYURL}}">Privacy policy</a> &middot; Verify release notes and checksums before running any download from a mirror.</p>
<h2 id="code-signing-policy">Code signing policy</h2>
<p>Maintainer: <a href="https://github.com/forgetechstx">forgetechstx</a> (Forge Technologies). Author, reviewer and release-signing approver: forgetechstx. Releases require manual approval.</p>
<p>A free SignPath Foundation application has been submitted. Approval and signing are pending; this page does not claim an existing signing sponsorship.</p>
<p>Proposed arrangement if accepted: free code signing provided by <a href="https://about.signpath.io/">SignPath.io</a>, certificate by <a href="https://signpath.org/">SignPath Foundation</a>. The certificate publisher would be SignPath Foundation.</p>
<p>Check the actual Authenticode signature and <a href="{{PRIVACYURL}}">privacy policy</a>. Windows Update and WinGet communicate externally only when their operations are explicitly requested; Microsoft manages their services and telemetry.</p>
</footer>
</main>
</body>
</html>
'@

$html = $html.Replace('{{VERSION}}', $version).Replace('{{RELEASED}}', $released)
$html = $html.Replace('{{ZIPSIZE}}', (Get-Mib (Join-Path $site $zipName)))
$html = $html.Replace('{{ZIPNAME}}', $zipName).Replace('{{EXENAME}}', $exeName)
$html = $html.Replace('{{ZIPURL}}', $zipUrl).Replace('{{EXEURL}}', $exeUrl)
$html = $html.Replace('{{SUMSURL}}', $sumsUrl).Replace('{{UNBLOCKURL}}', $unblockUrl)
$html = $html.Replace('{{ZIPHASH}}', $zipHash).Replace('{{SIGNATUREBLOCK}}', $signatureBlock)
$html = $html.Replace('{{PRIVACYURL}}', $privacyUrl)
[IO.File]::WriteAllText((Join-Path $site 'index.html'), $html, [Text.UTF8Encoding]::new($false))

$release = [ordered]@{
    version = $version
    releasedUtc = (Get-Date).ToUniversalTime().ToString('o')
    signed = $signed
    signatureStatus = $signature.Status.ToString()
    publisher = $publisher
    files = @(
        foreach ($notice in 'LICENSE.txt','THIRD-PARTY-NOTICES.txt') {
            [ordered]@{ name = $notice; size = (Get-Item (Join-Path $site $notice)).Length; sha256 = (Get-Hash (Join-Path $site $notice)) }
        }
        [ordered]@{ name = $zipName; size = (Get-Item (Join-Path $site $zipName)).Length; sha256 = $zipHash }
        [ordered]@{ name = $exeName; size = (Get-Item (Join-Path $site $exeName)).Length; sha256 = $exeHash }
        [ordered]@{ name = $unblockName; size = (Get-Item (Join-Path $site $unblockName)).Length; sha256 = (Get-Hash (Join-Path $site $unblockName)) }
        [ordered]@{ name = $readmeName; size = (Get-Item (Join-Path $site $readmeName)).Length; sha256 = (Get-Hash (Join-Path $site $readmeName)) }
        [ordered]@{ name = $privacyName; size = (Get-Item (Join-Path $site $privacyName)).Length; sha256 = (Get-Hash (Join-Path $site $privacyName)) }
    )
}
$release | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $site 'release.json') -Encoding utf8
# Re-write without a BOM so the JSON is consumable by strict parsers.
[IO.File]::WriteAllText((Join-Path $site 'release.json'), ($release | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))

Write-Host "Website bundle: $site"
Get-ChildItem -LiteralPath $site -File | Sort-Object Name | ForEach-Object { Write-Host ("  {0}  {1:N1} KiB" -f $_.Name, ($_.Length / 1KB)) }
Write-Host "Download page: $(Join-Path $site 'index.html')"
Write-Host "Signed: $signed"
Write-Host "ZIP SHA256: $zipHash"
