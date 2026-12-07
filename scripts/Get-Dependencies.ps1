[CmdletBinding()]
param([switch] $Offline)

$ErrorActionPreference = 'Stop'
$version = '1.0.7'
$runtime = Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime'
$jarName = "bsl-language-server-$version-exec.jar"
$archiveName = "bsl-language-server-$version-docs.zip"
$jar = Join-Path $runtime $jarName
$archive = Join-Path $runtime $archiveName
$expectedHash = '9F62765EDD344D66456DA24C906EAF623A03C56E90E5AAFEE466200100909F64'
$docs = Join-Path $runtime 'rule-docs'
$expectedDocs = 187

function Invoke-BoundedProcess([string] $Executable, [string[]] $Arguments, [string] $LogPath,
    [int] $TimeoutSeconds, [string] $Operation) {
    $stdout = "$LogPath.stdout"
    $stderr = "$LogPath.stderr"
    $process = Start-Process -FilePath $Executable -ArgumentList $Arguments -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    try {
        # Keep the process handle alive so Windows PowerShell can read the exit code.
        $null = $process.Handle
        if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
            Stop-Process -InputObject $process -ErrorAction SilentlyContinue
            throw "$Operation timed out after $TimeoutSeconds seconds. Run the script again to retry."
        }
        if ($process.ExitCode -ne 0) {
            $details = Get-Content -LiteralPath $stderr -Raw
            throw "$Operation failed (exit $($process.ExitCode)). $details"
        }
        Get-Content -LiteralPath $stdout -Raw
    } finally {
        $process.Dispose()
    }
}

function Get-ReleaseFile([string] $Uri, [string] $Destination) {
    $curl = Get-Command curl.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$curl) { throw 'curl.exe is required to download dependencies. Use -Offline with a prepared cache.' }

    $name = Split-Path -Leaf $Destination
    Write-Host "Downloading $name..."
    $arguments = @(
        '--disable', '--fail', '--location', '--silent', '--show-error',
        '--connect-timeout', '15', '--max-time', '120',
        '--retry', '1', '--retry-connrefused', '--retry-max-time', '150',
        '--output', ('"' + $Destination + '"'), $Uri
    )
    Invoke-BoundedProcess $curl.Source $arguments $Destination 240 "Download of $name" | Out-Null
}

function Confirm-Jar([string] $Path) {
    $name = Split-Path -Leaf $Path
    Write-Host "Checking SHA-256 for $name..."
    $shell = (Get-Process -Id $PID).Path
    $literalPath = "'" + $Path.Replace("'", "''") + "'"
    $command = "`$ErrorActionPreference = 'Stop'; `$ProgressPreference = 'SilentlyContinue'; (Get-FileHash -LiteralPath $literalPath -Algorithm SHA256).Hash"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $arguments = @('-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded)
    $actual = Invoke-BoundedProcess $shell $arguments (Join-Path $staging "$jarName.hash") 180 "SHA-256 verification of $name"
    return $actual -and $actual.Trim() -eq $expectedHash
}

function Publish-File([string] $Incoming, [string] $Destination) {
    if ([IO.File]::Exists($Destination)) {
        [IO.File]::Replace($Incoming, $Destination, "$Incoming.previous")
    } else {
        [IO.File]::Move($Incoming, $Destination)
    }
}

function Expand-RuleDocs([string] $Path, [string] $Destination) {
    Write-Host "Checking and extracting $(Split-Path -Leaf $Path)..."
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entries = @($zip.Entries | Where-Object FullName -Match '^[^/]+/docs/diagnostics/[A-Za-z0-9]+\.md$')
        if ($entries.Count -ne $expectedDocs -or @($entries.Name | Sort-Object -Unique).Count -ne $expectedDocs) {
            throw [IO.InvalidDataException]::new("Expected $expectedDocs distinct rule descriptions.")
        }
        [IO.Directory]::CreateDirectory($Destination) | Out-Null
        foreach ($entry in $entries) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $Destination $entry.Name), $true)
        }
    } finally {
        $zip.Dispose()
    }
}

New-Item -ItemType Directory -Path $runtime -Force | Out-Null
$lockPath = Join-Path $runtime '.dependencies.lock'
try {
    $lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
} catch [IO.IOException] {
    throw "Cannot acquire the dependency preparation lock at $lockPath. Check for another running setup."
}

$staging = $null
try {
    $staging = (New-Item -ItemType Directory -Path (Join-Path $runtime ("deps-" + [guid]::NewGuid().ToString('N')))).FullName
    $jarReady = (Test-Path -LiteralPath $jar -PathType Leaf) -and (Confirm-Jar $jar)
    $docsReady = (Test-Path -LiteralPath $docs -PathType Container) -and
        @(Get-ChildItem -LiteralPath $docs -Filter '*.md' -File).Count -eq $expectedDocs
    if ($Offline -and !$jarReady) { throw "Offline preparation requires a verified $jarName in runtime." }

    if (!$jarReady) {
        $incomingJar = Join-Path $staging $jarName
        Get-ReleaseFile "https://github.com/1c-syntax/bsl-language-server/releases/download/v$version/$jarName" $incomingJar
        if (!(Confirm-Jar $incomingJar)) { throw 'The downloaded JAR has an unexpected SHA-256. The cache was not updated.' }
        Publish-File $incomingJar $jar
        Write-Host "Installed $jarName."
    }

    if (!$docsReady) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $incomingDocs = Join-Path $staging 'rule-docs'
        $archiveReady = $false
        if (Test-Path -LiteralPath $archive -PathType Leaf) {
            try {
                Expand-RuleDocs $archive $incomingDocs
                $archiveReady = $true
            } catch [IO.InvalidDataException] {
                if ($Offline) { throw "The cached $archiveName is invalid. Run online to refresh it." }
                Write-Warning "The cached $archiveName is invalid. Downloading a replacement."
            }
        }
        if (!$archiveReady) {
            if ($Offline) { throw "Offline preparation requires $archiveName or $expectedDocs extracted rule descriptions in runtime." }
            $incomingArchive = Join-Path $staging $archiveName
            Get-ReleaseFile "https://codeload.github.com/1c-syntax/bsl-language-server/zip/refs/tags/v$version" $incomingArchive
            Expand-RuleDocs $incomingArchive $incomingDocs
            Publish-File $incomingArchive $archive
        }

        $previousDocs = Join-Path $staging 'previous-rule-docs'
        if ([IO.Directory]::Exists($docs)) { [IO.Directory]::Move($docs, $previousDocs) }
        try {
            [IO.Directory]::Move($incomingDocs, $docs)
        } catch {
            if ([IO.Directory]::Exists($previousDocs) -and ![IO.Directory]::Exists($docs)) {
                [IO.Directory]::Move($previousDocs, $docs)
            }
            throw
        }
        Write-Host "Installed $expectedDocs rule descriptions."
    }
    "BSL Language Server $version and $expectedDocs Russian rule descriptions are available in runtime."
} finally {
    try {
        if ($staging) {
            foreach ($name in $jarName, $archiveName) {
                foreach ($suffix in '', '.stderr', '.stdout', '.hash.stderr', '.hash.stdout', '.previous') {
                    $file = Join-Path $staging ($name + $suffix)
                    if ([IO.File]::Exists($file)) {
                        Remove-Item -LiteralPath $file -Force -ErrorAction Continue
                    }
                }
            }
            if (!(Get-ChildItem -LiteralPath $staging -Force | Select-Object -First 1)) {
                [IO.Directory]::Delete($staging)
            }
        }
    } finally {
        $lock.Dispose()
    }
}
