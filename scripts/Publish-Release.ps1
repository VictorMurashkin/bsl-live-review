#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Publish', 'CleanupOnly')][string] $Mode)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$repo = 'VictorMurashkin/bsl-live-review'
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
if ($version -cnotmatch '^(\d+\.\d+\.\d+)(?:-alpha\.([1-9]\d{0,2}))?$') { throw 'Invalid VERSION' }
$prefix = $Matches[1] + '-alpha.'
$preview = [bool]$Matches[2]
$number = if ($preview) { [int]$Matches[2] } else { 1000 }
$folder = if ($preview) { "release-alpha$number" } else { "release-$version" }
$tag = "v$version"
$runtime = Get-Item -LiteralPath (Join-Path $root 'runtime')
$current = Get-Item -LiteralPath (Join-Path $runtime.FullName $folder)
foreach ($dir in $runtime, $current) {
    if (!$dir.PSIsContainer -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unsafe path: $dir" }
}

function Get-PackageNames([string] $release) {
    $msi = "BslLiveReview-$release-windows-x64.msi"
    $zip = "BslLiveReview-$release-portable-windows-x64.zip"
    $msi, "$msi.sha256", $zip, "$zip.sha256", 'BslLiveReview-third-party-sources.zip', 'OpenJDK25U-jdk-sources_25.0.5.1_2.tar.gz'
}

function Get-PackageFiles($directory, [string] $release) {
    $names = @(Get-PackageNames $release)
    $files = @(Get-ChildItem -LiteralPath $directory.FullName -Force)
    if ($files.Count -ne $names.Count) { return }
    foreach ($file in $files) {
        if ($file.PSIsContainer -or $file.LinkType -or !$file.Length -or $file.Name -cnotin $names) { return }
    }
    $files
}

$files = @(Get-PackageFiles $current $version)
if ($files.Count -ne 6) { throw "Unexpected release contents: $current" }
$hashes = @{}
foreach ($file in $files) { $hashes[$file.Name] = (Get-FileHash -LiteralPath $file.FullName).Hash }
foreach ($file in $files | Where-Object Extension -eq '.sha256') {
    $name = $file.BaseName
    if ((Get-Content -LiteralPath $file.FullName -Raw).Trim() -ne "$($hashes[$name])  $name") {
        throw "Checksum mismatch: $name"
    }
}

function Assert-Release([bool] $draft) {
    $json = gh release view $tag --repo $repo --json tagName,isDraft,isPrerelease,assets,publishedAt
    if ($LASTEXITCODE) { throw "Cannot verify $tag" }
    $release = $json | ConvertFrom-Json
    if ($release.tagName -cne $tag -or $release.isDraft -ne $draft -or ($release.isPrerelease -ne $preview) -or
        (!$draft -and !$release.publishedAt) -or $release.assets.Count -ne 6) { throw "Unexpected release state: $tag" }
    foreach ($file in $files) {
        $asset = @($release.assets | Where-Object name -CEQ $file.Name)
        if ($asset.Count -ne 1 -or $asset[0].state -ne 'uploaded' -or $asset[0].size -ne $file.Length -or
            $asset[0].digest -ne "sha256:$($hashes[$file.Name])") { throw "Unverified asset: $file" }
    }
}

if ($Mode -eq 'Publish') {
    $status = git -C $root status --porcelain
    if ($LASTEXITCODE -or $status) { throw 'Commit changes first.' }
    $sha = git -C $root rev-parse HEAD
    if ($LASTEXITCODE -or !$sha) { throw 'Cannot read HEAD' }
    $main = gh api "repos/$repo/commits/main" --jq .sha
    if ($LASTEXITCODE -or $main -ne $sha) { throw 'HEAD must match GitHub main.' }
    $paths = $files.FullName
    [string[]]$flags = if ($preview) { '--prerelease' } else { '--prerelease=false' }
    gh release create $tag --repo $repo --draft @flags --target $sha --title "BSL Live Review $version" --notes-file (Join-Path $root 'docs\RELEASE-NOTES.md') @paths
    if ($LASTEXITCODE) { throw 'Draft creation failed.' }
    Assert-Release $true
    gh release edit $tag --repo $repo --draft=false @flags
    if ($LASTEXITCODE) { throw 'Publication failed.' }
}

Assert-Release $false
Write-Host "Verified published $tag and all six files."
foreach ($dir in Get-ChildItem -LiteralPath $runtime.FullName -Directory) {
    if ($dir.Name -cnotmatch '^release-alpha([1-9]\d{0,2})$' -or $dir.LinkType) { continue }
    $old = [int]$Matches[1]
    if ($old -ge $number -or $dir.FullName -cne (Join-Path $runtime.FullName "release-alpha$old")) { continue }
    $previous = @(Get-PackageFiles $dir "$prefix$old")
    if ($previous.Count -ne 6) { Write-Warning "Skipped unexpected contents: $dir"; continue }
    foreach ($file in $previous) { Remove-Item -LiteralPath $file.FullName }
    [IO.Directory]::Delete($dir.FullName, $false)
    Write-Host "Removed local $($dir.Name)"
}
