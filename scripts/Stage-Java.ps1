param(
    [Parameter(Mandatory)][string] $Archive,
    [Parameter(Mandatory)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string] $Sha256,
    [Parameter(Mandatory)][string] $Stage
)

$ErrorActionPreference = 'Stop'
if ((Get-FileHash -LiteralPath $Archive).Hash -ne $Sha256) { throw 'Java archive hash mismatch.' }
$unpacked = Join-Path $Stage 'java-archive'
Expand-Archive -LiteralPath $Archive -DestinationPath $unpacked
$javaRoots = @(Get-Item -LiteralPath $unpacked; Get-ChildItem -LiteralPath $unpacked -Directory) |
    Where-Object {
        (Test-Path -LiteralPath (Join-Path $_.FullName 'bin\java.exe') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'release') -PathType Leaf)
    }
if (@($javaRoots).Count -ne 1) { throw 'Expected exactly one Java runtime in the archive.' }
$javaRoot = $javaRoots.FullName
$release = Get-Content -LiteralPath (Join-Path $javaRoot 'release') -Raw
if ($release -notmatch '(?m)^JAVA_VERSION="25(?:[.+][^"]*)?"\r?$' -or
    $release -notmatch '(?m)^OS_ARCH="(?:x86_64|amd64)"\r?$') {
    throw 'The bundled runtime must be Java 25 x64.'
}

$fragment = Join-Path $Stage 'PrivateJava.wxs'
$namespace = 'http://wixtoolset.org/schemas/v4/wxs'
$ids = [Collections.Generic.List[string]]::new()
$sha = [Security.Cryptography.SHA256]::Create()
$settings = [Xml.XmlWriterSettings]::new()
$settings.Indent = $true
$writer = [Xml.XmlWriter]::Create($fragment, $settings)
function New-Element([string]$Name, [hashtable]$Attributes) {
    $writer.WriteStartElement($Name, $namespace)
    foreach ($attribute in $Attributes.GetEnumerator()) {
        $writer.WriteAttributeString($attribute.Key, [string]$attribute.Value)
    }
}

function Write-JavaDirectory([string]$Path, [string]$Name) {
    $relative = $Path.Substring($javaRoot.Length).ToLowerInvariant()
    $digest = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("BslLiveReview:private-java:$relative")))).Replace('-', '')
    $suffix = $digest.Substring(0, 24)
    $directoryId = "JavaDir_$suffix"
    $componentId = "JavaFiles_$suffix"
    New-Element 'Directory' @{ Id = $directoryId; Name = $Name }
    $guid = '{0}-{1}-{2}-{3}-{4}' -f $digest.Substring(0,8), $digest.Substring(8,4),
        ('5' + $digest.Substring(13,3)), ('8' + $digest.Substring(17,3)), $digest.Substring(20,12)
    New-Element 'Component' @{ Id = $componentId; Guid = $guid }
    foreach ($file in (Get-ChildItem -LiteralPath $Path -File -Force | Sort-Object Name)) {
        New-Element 'File' @{ Source = $file.FullName }
        $writer.WriteEndElement()
    }
    New-Element 'RegistryValue' @{
        Root = 'HKCU'; Key = 'Software\BslLiveReview\PrivateJava'; Name = $suffix
        Type = 'integer'; Value = '1'; KeyPath = 'yes'
    }
    $writer.WriteEndElement()
    New-Element 'RemoveFolder' @{ Id = "RemoveJava_$suffix"; On = 'uninstall' }
    $writer.WriteEndElement()
    $writer.WriteEndElement()
    $ids.Add($componentId)

    foreach ($child in (Get-ChildItem -LiteralPath $Path -Directory -Force | Sort-Object Name)) {
        Write-JavaDirectory $child.FullName $child.Name
    }
    $writer.WriteEndElement()
}

try {
    New-Element 'Wix' @{}
    New-Element 'Fragment' @{}
    New-Element 'DirectoryRef' @{ Id = 'INSTALLFOLDER' }
    Write-JavaDirectory $javaRoot 'java'
    $writer.WriteEndElement()
    New-Element 'ComponentGroup' @{ Id = 'PrivateJavaFiles' }
    foreach ($id in $ids) {
        New-Element 'ComponentRef' @{ Id = $id }
        $writer.WriteEndElement()
    }
    $writer.WriteEndElement()
    $writer.WriteEndElement()
    $writer.WriteEndElement()
} finally {
    $writer.Dispose()
    $sha.Dispose()
}
$fragment
