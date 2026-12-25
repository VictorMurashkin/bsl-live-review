[CmdletBinding()]
param([Parameter(Mandatory)][string] $MsiPath)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
$msi = Get-Item -LiteralPath $MsiPath
if ($msi.PSIsContainer -or $msi.Name -cne "BslLiveReview-$version-windows-x64.msi") {
    throw "Select the BSL Live Review $version release MSI."
}
$checksum = (Get-Content -LiteralPath ($msi.FullName + '.sha256') -Raw).Trim()
if ($checksum -notmatch '^([0-9a-fA-F]{64})[ \t]+\*?([^\r\n]+)$' -or $Matches[2] -cne $msi.Name -or
    (Get-FileHash -LiteralPath $msi.FullName).Hash -ne $Matches[1]) {
    throw 'MSI does not match its checksum file.'
}
foreach ($source in 'BslLiveReview-third-party-sources.zip', 'OpenJDK25U-jdk-sources_25.0.5.1_2.tar.gz') {
    if (!(Test-Path -LiteralPath (Join-Path $msi.DirectoryName $source) -PathType Leaf)) {
        throw "Keep the companion source archive next to the release MSI: $source"
    }
}

$name = "BslLiveReview-$version-portable-windows-x64.zip"
$zipPath = Join-Path $msi.DirectoryName $name
if ((Test-Path -LiteralPath $zipPath) -or (Test-Path -LiteralPath "$zipPath.sha256")) {
    throw "Portable release already exists: $zipPath"
}

$runtime = Join-Path $root 'runtime'
$run = Join-Path $runtime ('portable-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$layout = Join-Path $run 'layout'
$log = Join-Path $run 'admin-extraction.log'
$arguments = '/a "{0}" TARGETDIR="{1}" /qn /norestart /l*v "{2}"' -f $msi.FullName, $layout, $log
$installer = Join-Path $env:WINDIR 'System32\msiexec.exe'
$process = Start-Process -FilePath $installer -ArgumentList $arguments -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(180000)) { throw "Administrative extraction is still running. Log: $log" }
if ($process.ExitCode -ne 0) { throw "Administrative extraction failed ($($process.ExitCode)). Log: $log" }

$launchers = @(Get-ChildItem -LiteralPath $layout -Recurse -File -Filter 'BslLiveReview.exe')
if ($launchers.Count -ne 1) { throw "Expected one application in the extracted MSI. Log: $log" }
$payload = $launchers[0].Directory.FullName
foreach ($file in 'bsl-language-server-1.0.7-exec.jar', 'java\bin\java.exe', 'LIBRARIES.csv',
        'SOURCES.csv', 'INSTALL.md', 'PORTABLE.md', 'USER-GUIDE.md',
        'images\remarks.png', 'images\module-history.png', 'images\module-comparison.png', 'images\query-view.png',
        'images\metrics.png', 'images\duplicates.png', 'images\temp-tables.png', 'rule-docs\Typo.md', 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt') {
    $item = Get-Item -LiteralPath (Join-Path $payload $file)
    if ($item.PSIsContainer -or !$item.Length) { throw "Expected a nonempty packaged file: $file" }
}
$files = @(Get-ChildItem -LiteralPath $payload -Recurse -File)
if ($files.Extension -match '^\.(bat|cmd|ps1|py|msi)$') {
    throw 'Unexpected script or installer in the portable payload.'
}

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$pendingZip = Join-Path $run $name
$archive = [IO.Compression.ZipFile]::Open($pendingZip, [IO.Compression.ZipArchiveMode]::Create)
try {
    $directory = "BSL Live Review $version"
    foreach ($file in ($files | Sort-Object FullName)) {
        $relative = $file.FullName.Substring($payload.Length + 1).Replace('\', '/')
        if ($relative -in 'WIX-DTF-MS-RL.txt') { continue }
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, "$directory/$relative")
    }
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
        $archive, (Join-Path $payload 'PORTABLE.md'), "$directory/README.md")
} finally { $archive.Dispose() }

$hash = (Get-FileHash -LiteralPath $pendingZip).Hash
[IO.File]::Copy($pendingZip, $zipPath, $false)
Set-Content -LiteralPath "$zipPath.sha256" -Encoding ascii -Value "$hash  $name"
& (Join-Path $PSScriptRoot 'Remove-BuildStage.ps1') -Parent $runtime -Stage $run -Prefix 'portable'
Get-Item -LiteralPath $zipPath, "$zipPath.sha256"
