[CmdletBinding()]
param(
    [string]$Path = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Path)) {
    # Default to the folder this script was extracted into.
    $Path = $PSScriptRoot
}
if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
    throw "Folder not found: $Path"
}

$unblocked = 0
Get-ChildItem -LiteralPath $Path -File -Recurse | ForEach-Object {
    $zone = Get-Item -LiteralPath $_.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue
    if ($null -ne $zone) {
        Unblock-File -LiteralPath $_.FullName
        $unblocked++
        Write-Host "Unblocked $($_.Name)"
    }
}
Write-Host "Unblocked $unblocked file(s) in $Path."
Write-Host 'SmartScreen may still warn about an unsigned executable. Signing with a trusted code-signing certificate is the durable fix.'
