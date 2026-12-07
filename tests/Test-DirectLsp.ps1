param(
    [Parameter(Mandatory)][string] $PlatformBin,
    [string] $JavaPath,
    [string] $RuntimeDirectory,
    [string] $PackageDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$runtime = if ($RuntimeDirectory) { (Resolve-Path -LiteralPath $RuntimeDirectory).Path } else { Join-Path $root 'runtime' }
$probe = Join-Path $runtime 'LspClientProbe.exe'
if (-not (Test-Path -LiteralPath $probe)) { throw 'Run scripts\Build.ps1 -Probes first.' }
$bin = (Resolve-Path -LiteralPath $PlatformBin).Path
if (-not (Test-Path -LiteralPath (Join-Path $bin 'shcntx_ru.hbk'))) {
    throw 'Select the installed Configurator bin directory with platform help.'
}

$run = Join-Path $runtime ('lsp-' + [IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $run | Out-Null
$serverRuntime = $runtime
if ($PackageDirectory) {
    $package = (Resolve-Path -LiteralPath $PackageDirectory).Path
    $libraryDirectory = Join-Path $package 'lib'
    $catalog = @(Import-Csv -LiteralPath (Join-Path $package 'LIBRARIES.csv'))
    $libraries = @(Get-ChildItem -LiteralPath $libraryDirectory -File -Filter '*.jar')
    if ($catalog.Count -eq 0 -or $libraries.Count -ne $catalog.Count -or
        (Compare-Object ($libraries.Name | Sort-Object) ($catalog.JAR | Sort-Object) -CaseSensitive)) {
        throw 'Packaged library names do not match LIBRARIES.csv.'
    }
    $serverRuntime = Join-Path $run 'package'
    New-Item -ItemType Directory -Path $serverRuntime | Out-Null
    Copy-Item -LiteralPath (Join-Path $package 'bsl-language-server-1.0.7-exec.jar'),
        (Join-Path $package 'rule-docs'), $libraryDirectory -Destination $serverRuntime -Recurse
    foreach ($entry in $catalog) {
        $jar = Join-Path (Join-Path $serverRuntime 'lib') $entry.JAR
        if ((Get-FileHash -LiteralPath $jar -Algorithm SHA256).Hash -ne $entry.SHA256) {
            throw "Packaged library SHA-256 differs for $($entry.JAR)."
        }
    }
    $bundledJava = Join-Path $package 'java\bin\java.exe'
    if (!$JavaPath -and (Test-Path -LiteralPath $bundledJava -PathType Leaf)) { $JavaPath = $bundledJava }
    Write-Host "Verified packaged layout: $($catalog.Count) libraries."
}
if (-not $JavaPath) {
    $JavaPath = (Get-Command java.exe -CommandType Application | Select-Object -First 1).Source
}

$profile = Join-Path $run 'configuration.json'
@{ v8platform = @{ enabled = $true; binPath = $bin }; diagnostics = @{ parameters = @{ Typo = $true } } } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $profile -Encoding utf8
$before = Join-Path $run 'before.bsl'
$after = Join-Path $run 'after.bsl'
$source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'fixtures\Module.bsl'))
$source = $source.Replace('Сообщить(Проба);', 'Сообщить("Выполнин расчот");')
[IO.File]::WriteAllText($before, $source)
[IO.File]::WriteAllText($after, $source + [char]10 + 'Проверка();' + [char]10)

& $probe $JavaPath $serverRuntime $profile $before $after
if ($LASTEXITCODE -ne 0) { throw "Direct LSP test failed ($LASTEXITCODE)." }

foreach ($language in 'ru', 'en') {
    $profile = Join-Path $run ("warmup-" + $language + ".json")
    @{ language = $language; v8platform = @{ enabled = $true; binPath = $bin }; diagnostics = @{ parameters = @{ Typo = $true } } } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $profile -Encoding utf8
    & $probe $JavaPath $serverRuntime $profile $before $after $bin $language
    if ($LASTEXITCODE -ne 0) { throw "LSP warmup test failed for $language ($LASTEXITCODE)." }
}
