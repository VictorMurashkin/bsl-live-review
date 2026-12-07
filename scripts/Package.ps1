[CmdletBinding()]
param(
    [string] $OutputDirectory,
    [string] $DependencyDirectory,
    [string] $WixPath = 'wix.exe',
    [string] $JavaDependencyDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$runtime = Join-Path $root 'runtime'
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
if ($version -notmatch '^(\d+)\.(\d+)\.(\d+)-alpha\.(\d+)$' -or
    [int]$Matches[4] -lt 1 -or [int]$Matches[4] -gt 999) { throw 'Invalid alpha version in VERSION.' }
$msiVersion = '{0}.{1}.{2}' -f $Matches[1], $Matches[2], ([int]$Matches[3] * 1000 + [int]$Matches[4])
$output = if ($OutputDirectory) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory) }
    else { Join-Path $runtime 'packages' }
$dependencies = if ($DependencyDirectory) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DependencyDirectory) }
    else { $runtime }
$name = "BslLiveReview-$version-windows-x64.msi"
$javaDependencies = if ($JavaDependencyDirectory) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($JavaDependencyDirectory) }
    else { $dependencies }
$javaBinary = Join-Path $javaDependencies 'OpenJDK25U-jre_x64_windows_hotspot_25.0.5.1_2.zip'
$javaSourceName = 'OpenJDK25U-jdk-sources_25.0.5.1_2.tar.gz'
$javaSource = Join-Path $javaDependencies $javaSourceName
$javaBinarySha = '3260A1B9899F30AC80D737DAAFC053042C525249F52D066101FBF81D78D73F25'
$javaSourceSha = '3FB4AF3A690F6C0F47462F3F813A8F09DC4A237F0C6AB462A764F15BC15313A7'
$applicationJar = 'bsl-language-server-1.0.7-exec.jar'
$applicationSha = 'BAD882C71B316506F578A6956EAB86962AC0B7064F4485467F238885C2E59677'
$layout = Join-Path $dependencies 'bsl-language-server-1.0.7-preview.1-spring-layout.zip'
$serverSourceName = 'bsl-language-server-1.0.7-preview.1-source.zip'
$sourceName = 'BslLiveReview-third-party-sources.zip'
$source = Join-Path $dependencies $sourceName
$sourceSha = '6500C871FCF0CA5FA8F1557A72BC57D97A8950EB6E5841B0CDEA3AEEA2639DBF'
foreach ($path in $layout, $source, $javaBinary, $javaSource) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Missing dependency: $path. Prepare the BSL LS and Temurin dependencies described in docs/BUILD.md."
    }
}
if ((Get-FileHash -LiteralPath $source).Hash -ne $sourceSha) { throw 'Third-party source archive hash mismatch.' }
if ((Get-FileHash -LiteralPath $javaSource).Hash -ne $javaSourceSha) { throw 'Temurin source hash mismatch.' }

$msi = Join-Path $output $name
$checksum = "$msi.sha256"
$sourceOutput = Join-Path $output $sourceName
if ((Test-Path -LiteralPath $msi) -or (Test-Path -LiteralPath $checksum)) {
    throw "Package already exists: $msi."
}

$stage = Join-Path $runtime ('msi-' + [guid]::NewGuid().ToString('N'))
$docs = Join-Path $stage 'rule-docs'
$lib = Join-Path $stage 'lib'
New-Item -ItemType Directory -Path $docs, $lib, $output -Force | Out-Null

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($source)
try {
    foreach ($file in 'LIBRARIES.csv', 'SOURCES.csv', 'THIRD-PARTY-NOTICES.txt', $serverSourceName) {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($file), (Join-Path $stage $file))
    }
} finally { $archive.Dispose() }

$inventory = @(Import-Csv -LiteralPath (Join-Path $stage 'LIBRARIES.csv'))
$sourceInventory = @(Import-Csv -LiteralPath (Join-Path $stage 'SOURCES.csv'))
if ($inventory.Count -ne 203 -or $sourceInventory.Count -ne $inventory.Count -or
    (Compare-Object ($inventory.JAR | Sort-Object) ($sourceInventory.JAR | Sort-Object))) {
    throw 'Expected matching source and binary inventories for 203 libraries.'
}
$zip = [IO.Compression.ZipFile]::OpenRead($layout)
try {
    $entries = @($zip.Entries | Where-Object Name)
    $expected = @($applicationJar) + @($inventory | ForEach-Object { 'lib/' + $_.JAR })
    if ($entries.Count -ne $expected.Count -or
        (Compare-Object ($entries.FullName | Sort-Object) ($expected | Sort-Object) -CaseSensitive)) {
        throw 'Spring Boot layout does not match the library inventory.'
    }
    $launcher = Join-Path $stage $applicationJar
    [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($applicationJar), $launcher)
    if ((Get-FileHash -LiteralPath $launcher).Hash -ne $applicationSha) {
        throw 'BSL Language Server launcher hash mismatch.'
    }
    foreach ($entry in $inventory) {
        $path = Join-Path $lib $entry.JAR
        [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('lib/' + $entry.JAR), $path)
        if ((Get-FileHash -LiteralPath $path).Hash -ne $entry.SHA256) {
            throw "Unexpected library SHA-256 for $($entry.JAR)."
        }
    }
} finally { $zip.Dispose() }

$zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $stage $serverSourceName))
try {
    $rules = @($zip.Entries | Where-Object FullName -Match '^[^/]+/docs/diagnostics/[A-Za-z0-9]+\.md$' | Sort-Object Name)
    if ($rules.Count -ne 187 -or @($rules.Name | Sort-Object -Unique).Count -ne 187) {
        throw 'Expected 187 distinct Russian rule descriptions.'
    }
    $license = $zip.GetEntry('bsl-language-server-1.0.7-preview.1/COPYING.md')
    [IO.Compression.ZipFileExtensions]::ExtractToFile($license, (Join-Path $stage 'BSL-LS-LGPL-3.0.md'))
    foreach ($rule in $rules) {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($rule, (Join-Path $docs $rule.Name))
    }
} finally { $zip.Dispose() }

& (Join-Path $PSScriptRoot 'Build.ps1') -RuntimeDirectory $stage
Copy-Item -LiteralPath (Join-Path $root 'src\BslLiveReview.ico') -Destination $stage
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $stage 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $root 'docs\INSTALL.md'), (Join-Path $root 'docs\PORTABLE.md'), (Join-Path $root 'docs\USER-GUIDE.md'), (Join-Path $root 'installer\GPL-3.0.txt'), (Join-Path $root 'installer\WIX-DTF-MS-RL.txt') -Destination $stage

$ruleFragment = Join-Path $stage 'RuleDocs.wxs'
$ruleFiles = foreach ($rule in $rules) {
    '        <File Source="$(Payload)\rule-docs\' + $rule.Name + '" />'
}
@"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Fragment>
    <DirectoryRef Id="RuleDocsFolder">
      <Component Id="RuleDocs" Guid="FC18090F-AEC8-45EF-A6B2-9BE2F5CED3C6">
$($ruleFiles -join [Environment]::NewLine)
        <RemoveFolder Id="RemoveRuleDocsFolder" On="uninstall" />
        <RegistryValue Root="HKCU" Key="Software\BslLiveReview" Name="RuleDocs" Type="integer" Value="1" KeyPath="yes" />
      </Component>
    </DirectoryRef>
  </Fragment>
</Wix>
"@ | Set-Content -LiteralPath $ruleFragment -Encoding utf8

$libFragment = Join-Path $stage 'SpringLibraries.wxs'
$libraryFiles = foreach ($entry in ($inventory | Sort-Object JAR)) {
    '        <File Source="$(Payload)\lib\' + $entry.JAR + '" />'
}
@"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Fragment>
    <DirectoryRef Id="SpringLibFolder">
      <Component Id="SpringLibraries" Guid="1D231920-EAEB-4576-AEA0-D937DDBF0B88">
$($libraryFiles -join [Environment]::NewLine)
        <RemoveFolder Id="RemoveSpringLibFolder" On="uninstall" />
        <RegistryValue Root="HKCU" Key="Software\BslLiveReview" Name="SpringLibraries" Type="integer" Value="1" KeyPath="yes" />
      </Component>
    </DirectoryRef>
  </Fragment>
</Wix>
"@ | Set-Content -LiteralPath $libFragment -Encoding utf8

$javaFragment = & (Join-Path $PSScriptRoot 'Stage-Java.ps1') -Archive $javaBinary -Sha256 $javaBinarySha -Stage $stage
$detector = Join-Path $stage 'java-detection'
& dotnet build (Join-Path $root 'installer\JavaDetection.csproj') -c Release -p:Platform=x64 "-p:BaseIntermediateOutputPath=$detector\obj\" -o $detector
if ($LASTEXITCODE -ne 0) { throw "Java detector build failed ($LASTEXITCODE)." }
Copy-Item -LiteralPath (Join-Path $detector 'JavaDetection.CA.dll') -Destination $stage

$incoming = Join-Path $stage $name
& $WixPath build -arch x64 -d "MsiVersion=$msiVersion" -d "Payload=$stage" -intermediateFolder (Join-Path $stage 'obj') -o $incoming (Join-Path $root 'installer\Product.wxs') $ruleFragment $javaFragment $libFragment
if ($LASTEXITCODE -ne 0) { throw "WiX compilation failed ($LASTEXITCODE)." }

if (Test-Path -LiteralPath $sourceOutput) {
    if ((Get-FileHash -LiteralPath $sourceOutput).Hash -ne $sourceSha) {
        throw "Conflicting source archive: $sourceOutput."
    }
} else {
    Copy-Item -LiteralPath $source -Destination $sourceOutput
}
$javaSourceOutput = Join-Path $output $javaSourceName
if (Test-Path -LiteralPath $javaSourceOutput) {
    if ((Get-FileHash -LiteralPath $javaSourceOutput).Hash -ne $javaSourceSha) {
        throw "Conflicting source archive: $javaSourceOutput."
    }
} else {
    Copy-Item -LiteralPath $javaSource -Destination $javaSourceOutput
}
$hash = (Get-FileHash -LiteralPath $incoming).Hash
[IO.File]::Copy($incoming, $msi, $false)
Set-Content -LiteralPath $checksum -Encoding ascii -Value "$hash  $name"
& (Join-Path $PSScriptRoot 'Remove-BuildStage.ps1') -Parent $runtime -Stage $stage -Prefix 'msi'
Get-Item -LiteralPath $msi, $checksum, $sourceOutput, $javaSourceOutput
