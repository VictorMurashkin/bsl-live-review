#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('bsl-release-' + [guid]::NewGuid().ToString('N'))
$runtime = Join-Path $root 'runtime'
$script = Join-Path $root 'scripts\Publish-Release.ps1'
$state = @{ draft = $false; corrupt = $false; assetList = @(); calls = @() }
# All external commands are local doubles. Never contact GitHub from this test.
function git {
    $global:LASTEXITCODE = 0
    if ($args -contains 'rev-parse') { 'test-sha' }
}
function gh {
    $global:LASTEXITCODE = 0
    $state.calls += $args[1]
    switch ($args[1]) {
        'create' { $state.draft = $true }
        'edit' { $state.draft = $false }
        'view' {
            $assets = $state.assetList | ForEach-Object {
                $digest = 'sha256:' + (Get-FileHash -LiteralPath $_.FullName).Hash
                if ($state.corrupt) { $digest = 'invalid' }
                @{ name = $_.Name; size = $_.Length; digest = $digest; state = 'uploaded' }
            }
            @{ tagName = 'v0.1.0-alpha.3'; isDraft = $state.draft; isPrerelease = $true
               publishedAt = '2026-01-01'; assets = $assets } | ConvertTo-Json -Depth 4
        }
        default { if ($args[0] -eq 'api') { 'test-sha' } else { throw 'Unexpected command' } }
    }
}
try {
    New-Item -ItemType Directory -Path $runtime, (Split-Path $script -Parent) | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\scripts\Publish-Release.ps1') -Destination $script
    Set-Content -LiteralPath (Join-Path $root 'VERSION') -Value '0.1.0-alpha.3'
    foreach ($i in 1..4) {
        $dir = New-Item -ItemType Directory -Path (Join-Path $runtime "release-alpha$i")
        foreach ($suffix in 'windows-x64.msi','portable-windows-x64.zip') {
            $name = "BslLiveReview-0.1.0-alpha.$i-$suffix"
            $path = Join-Path $dir.FullName $name
            Set-Content -LiteralPath $path -Value 'test'
            Set-Content -LiteralPath "$path.sha256" -Value "$((Get-FileHash $path).Hash)  $name"
        }
        foreach ($name in 'BslLiveReview-third-party-sources.zip','OpenJDK25U-jdk-sources_25.0.5.1_2.tar.gz') {
            Set-Content -LiteralPath (Join-Path $dir.FullName $name) -Value 'test'
        }
    }
    Set-Content -LiteralPath "$runtime\release-alpha2\extra.txt" -Value 'keep'
    $state.assetList = Get-ChildItem "$runtime\release-alpha3"
    foreach ($reason in 'draft','corrupt') {
        $state[$reason] = $true
        $blocked = $false
        try { & $script -Mode CleanupOnly } catch { $blocked = $true }
        if (!$blocked -or @(Get-ChildItem "$runtime\release-alpha1").Count -ne 6) { throw "Unsafe cleanup: $reason" }
        $state[$reason] = $false
    }
    $state.calls = @()
    & $script -Mode Publish
    if (($state.calls -join ',') -ne 'repos/VictorMurashkin/bsl-live-review/commits/main,create,view,edit,view') { throw 'Wrong publication order' }
    & $script -Mode CleanupOnly
    if ((Test-Path "$runtime\release-alpha1") -or @(Get-ChildItem "$runtime\release-alpha2").Count -ne 7 -or
        @(Get-ChildItem "$runtime\release-alpha3").Count -ne 6 -or @(Get-ChildItem "$runtime\release-alpha4").Count -ne 6) {
        throw 'Wrong cleanup targets'
    }
    Write-Host 'Release cleanup tests passed.'
} finally {
    if ((Split-Path $root -Leaf) -cmatch '^bsl-release-[0-9a-f]{32}$' -and
        (Split-Path $root -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        Remove-Item -LiteralPath $root -Recurse
    }
}
