[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $MsiPath,
    [Parameter(Mandatory)][string] $PlatformBin,
    [string] $JavaPath,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$msi = Get-Item -LiteralPath $MsiPath
if ($msi.PSIsContainer -or $msi.Extension -ne '.msi') { throw 'Select an MSI file.' }
$checksum = (Get-Content -LiteralPath ($msi.FullName + '.sha256') -Raw).Trim()
if ($checksum -notmatch '^([a-fA-F0-9]{64})[ \t]+\*?([^\r\n]+)$' -or $Matches[2] -ne $msi.Name) {
    throw 'The checksum file must name the supplied MSI.'
}
$expectedHash = $Matches[1]
if ((Get-FileHash -LiteralPath $msi.FullName -Algorithm SHA256).Hash -ne $expectedHash) {
    throw 'MSI SHA-256 does not match its checksum file.'
}
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msi.FullName, 0)
$view = $database.OpenView("SELECT Value FROM Property WHERE Property = 'ProductVersion'")
$view.Execute()
$productVersion = $view.Fetch().StringData(1)
$view.Close()

$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
if ($productVersion -cne $version) { throw "MSI version $productVersion differs from VERSION ($version)." }
$bin = (Resolve-Path -LiteralPath $PlatformBin).Path
if (!(Test-Path -LiteralPath (Join-Path $bin 'shcntx_ru.hbk') -PathType Leaf)) {
    throw 'Select the installed Configurator bin directory with platform help.'
}

$output = if ($OutputDirectory) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory) }
    else { Join-Path $root 'runtime' }
$run = Join-Path $output ('msi-' + [IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $run | Out-Null
$layout = Join-Path $run 'layout'
$log = Join-Path $run 'admin-extraction.log'
$arguments = '/a "{0}" TARGETDIR="{1}" /qn /norestart /l*v "{2}"' -f $msi.FullName, $layout, $log
$process = Start-Process -FilePath (Join-Path $env:WINDIR 'System32\msiexec.exe') -ArgumentList $arguments -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(180000)) { throw "Administrative extraction is still running. Log: $log" }
if ($process.ExitCode -ne 0) { throw "Administrative extraction failed ($($process.ExitCode)). Log: $log" }

$files = @(Get-ChildItem -LiteralPath $layout -Recurse -File)
$launchers = @($files | Where-Object Name -EQ 'BslLiveReview.exe')
if ($launchers.Count -ne 1 -or $launchers[0].Directory.Name -cne 'BSL Live Review') {
    throw "Expected BslLiveReview.exe as the only application launcher in the extracted MSI. Log: $log"
}
if ($files.Extension -match '^\.(bat|cmd|ps1|py)$') { throw "Unexpected script in the extracted MSI. Log: $log" }
if ($launchers[0].VersionInfo.ProductVersion -cne $version) { throw 'EXE version differs from VERSION.' }
$package = $launchers[0].Directory.FullName
foreach ($file in 'LIBRARIES.csv', 'SOURCES.csv', 'INSTALL.md', 'PORTABLE.md', 'USER-GUIDE.md',
        'images\remarks.png', 'images\module-history.png', 'images\module-comparison.png', 'images\query-view.png',
        'images\metrics.png', 'images\duplicates.png', 'images\temp-tables.png', 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt', 'java\bin\java.exe') {
    $item = Get-Item -LiteralPath (Join-Path $package $file)
    if ($item.PSIsContainer -or !$item.Length) { throw "Expected a nonempty packaged file: $file" }
}
if ((Get-FileHash -LiteralPath (Join-Path $package 'LICENSE.txt')).Hash -ne
    (Get-FileHash -LiteralPath (Join-Path $root 'LICENSE')).Hash) {
    throw 'The packaged project license differs from LICENSE in the checkout.'
}

$probe = Join-Path $run 'probe'
& (Join-Path $root 'scripts\Build.ps1') -Probes -RuntimeDirectory $probe
$probeOptions = @{ PlatformBin = $bin; RuntimeDirectory = $probe; PackageDirectory = $package }
if ($JavaPath) { $probeOptions.JavaPath = (Resolve-Path -LiteralPath $JavaPath).Path }
$previousCache = $env:APP_CACHE_FULLPATH
try {
    $env:APP_CACHE_FULLPATH = Join-Path $run 'word-cache'
    & (Join-Path $PSScriptRoot 'Test-DirectLsp.ps1') @probeOptions *>&1 |
        Tee-Object -FilePath (Join-Path $run 'direct-lsp.log')
} finally {
    $env:APP_CACHE_FULLPATH = $previousCache
}
Write-Host "MSI verification passed. Logs: $run"
