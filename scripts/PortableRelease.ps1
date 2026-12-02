# Release checks shared by the publisher, packager, SBOM and download page.
function Read-PortableInventory([string]$PublishDirectory, [string]$Version) {
    $graph = Get-Content -Raw -LiteralPath (Join-Path $PublishDirectory 'publish.deps.json') | ConvertFrom-Json
    $target = $graph.runtimeTarget.name
    if ($target -ne '.NETCoreApp,Version=v10.0/win-x64') { throw "Unexpected portable publish target: $target" }
    $entries = $graph.targets.PSObject.Properties[$target].Value
    $application = $entries.PSObject.Properties["ForgeSweeper/$Version"]
    if (!$application) { throw "The publish inventory does not contain ForgeSweeper $Version." }
    foreach ($runtime in 'Microsoft.NETCore.App.Runtime.win-x64', 'Microsoft.WindowsDesktop.App.Runtime.win-x64') {
        $name = "runtimepack.$runtime"
        $dependency = $application.Value.dependencies.PSObject.Properties[$name]
        if (!$dependency -or $dependency.Value -notmatch '^10\.0\.\d+$' -or
            [version]$dependency.Value -lt [version]'10.0.15' -or !$entries.PSObject.Properties["$name/$($dependency.Value)"]) {
            throw "Publish must bundle $runtime 10.0.15 or a later .NET 10 servicing patch. Use a serviced .NET 10 SDK."
        }
    }
    return $graph
}

function Assert-PortableBuild([string]$PayloadDirectory, [string]$PublishDirectory, [string]$Version) {
    $receipt = Get-Content -Raw -LiteralPath (Join-Path $PublishDirectory 'publish-receipt.json') | ConvertFrom-Json
    $exe = Get-Item -LiteralPath (Join-Path $PayloadDirectory 'ForgeSweeper.exe')
    if ($exe.VersionInfo.ProductName -ne 'ForgeSweeper' -or $exe.VersionInfo.ProductVersion -ne $Version) {
        throw "The executable product or version differs from ForgeSweeper $Version. Rebuild the portable app."
    }
    $winmd = Join-Path $PayloadDirectory 'Microsoft.Management.Deployment.winmd'
    if ((Get-FileHash -LiteralPath $exe.FullName).Hash -ne $receipt.executable -or
        (Get-FileHash -LiteralPath $winmd).Hash -ne $receipt.metadata -or
        (Get-FileHash -LiteralPath (Join-Path $PublishDirectory 'publish.deps.json')).Hash -ne $receipt.inventory) {
        throw 'The portable payload or inventory differs from the successful publish. Rebuild the portable app.'
    }
    return Read-PortableInventory $PublishDirectory $Version
}

function Assert-ArchiveContents([string]$ArchivePath, [hashtable]$ExpectedHashes) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $seen = @{}
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if (!$ExpectedHashes.ContainsKey($name) -or $seen.ContainsKey($name)) { throw "Unexpected ZIP entry: $name" }
            $stream = $entry.Open()
            try {
                if ((Get-FileHash -InputStream $stream).Hash -ne $ExpectedHashes[$name]) { throw "ZIP checksum failed for $name." }
            } finally { $stream.Dispose() }
            $seen[$name] = $true
        }
        if ($seen.Count -ne $ExpectedHashes.Count) { throw 'The ZIP is missing a required file.' }
    } finally { $archive.Dispose() }
}
