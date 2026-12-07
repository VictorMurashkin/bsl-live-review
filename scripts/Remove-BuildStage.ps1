[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Parent,
    [Parameter(Mandatory)][string] $Stage,
    [Parameter(Mandatory)][ValidateSet('desktop-obj', 'msi', 'portable')][string] $Prefix
)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $Parent).FullName
$directory = Get-Item -LiteralPath $Stage
if (!$directory.PSIsContainer -or $directory.Parent.FullName -ne $root -or
    $directory.Name -cnotmatch ('^' + [regex]::Escape($Prefix) + '-[0-9a-f]{32}$') -or
    ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Unexpected build stage: $Stage"
}
if (Get-ChildItem -LiteralPath $directory.FullName -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1) {
    throw "Build stage contains a link: $Stage"
}
Remove-Item -LiteralPath $directory.FullName -Recurse -Force
