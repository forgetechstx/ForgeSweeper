[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'The desktop shortcut is available on Windows only.'
}
$projectRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$executablePath = [IO.Path]::GetFullPath((Join-Path $projectRoot 'dist\win-x64\ForgeSweeper.exe'))
if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw "Build the portable executable first: $executablePath"
}
$desktopPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
if ([string]::IsNullOrWhiteSpace($desktopPath) -or -not (Test-Path -LiteralPath $desktopPath -PathType Container)) {
    throw 'The current Windows account does not have an accessible desktop folder.'
}
$shortcutPath = Join-Path $desktopPath 'ForgeSweeper.lnk'
if ((Test-Path -LiteralPath $shortcutPath) -and -not (Test-Path -LiteralPath $shortcutPath -PathType Leaf)) {
    throw "An unrelated item already uses the shortcut path. It was left untouched: $shortcutPath"
}
$shell = New-Object -ComObject WScript.Shell
$shortcut = $null
try {
    if (Test-Path -LiteralPath $shortcutPath -PathType Leaf) {
        $existing = Get-Item -LiteralPath $shortcutPath -Force
        if (($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "The existing shortcut is a linked file and was left untouched: $shortcutPath"
        }
        $shortcut = $shell.CreateShortcut($shortcutPath)
        try { $existingTarget = [IO.Path]::GetFullPath([string]$shortcut.TargetPath) }
        catch { throw "The existing ForgeSweeper shortcut target could not be verified. It was left untouched: $shortcutPath" }
        if (-not [string]::Equals($existingTarget, $executablePath, [StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::IsNullOrWhiteSpace([string]$shortcut.Arguments)) {
            throw "ForgeSweeper.lnk points somewhere else or has custom arguments. It was left untouched: $shortcutPath"
        }
    }
    else { $shortcut = $shell.CreateShortcut($shortcutPath) }
    $shortcut.TargetPath = $executablePath
    $shortcut.Arguments = ''
    $shortcut.WorkingDirectory = [IO.Path]::GetDirectoryName($executablePath)
    $shortcut.IconLocation = $executablePath + ',0'
    $shortcut.Description = 'ForgeSweeper — ForgeSweeper portable cleaner'
    $shortcut.WindowStyle = 1
    $shortcut.Save()
    Write-Host "Desktop shortcut: $shortcutPath"
    Write-Host "Portable target: $executablePath"
}
finally {
    if ($null -ne $shortcut) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut) }
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
}
