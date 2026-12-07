param(
    [int] $DesignerPid,
    [string] $JavaPath,
    [string] $ConfigurationPath
)

$ErrorActionPreference = 'Stop'
if ($ConfigurationPath -and [IO.Path]::GetExtension($ConfigurationPath) -ne '.json') {
    throw 'Use a JSON profile for BSL Language Server.'
}
$work = Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime'
foreach ($file in 'BslLiveReview.exe', 'bsl-language-server-1.0.7-exec.jar') {
    if (-not (Test-Path -LiteralPath (Join-Path $work $file))) {
        throw "Missing $file. Run scripts\Get-Dependencies.ps1 and scripts\Build.ps1."
    }
}
$preview = (Resolve-Path (Join-Path $work 'BslLiveReview.exe')).Path

if ($DesignerPid) {
    $designer = Get-Process -Id $DesignerPid -ErrorAction SilentlyContinue
    $caption = @($designer.MainWindowTitle -split ' - ')
    $isDesigner = $caption[0] -notin '1С:Предприятие', '1C:Enterprise' -and
        ('Designer' -in $caption -or 'Конфигуратор' -in $caption)
    if (!$designer -or $designer.ProcessName -ne '1cv8' -or $designer.MainWindowHandle -eq 0 -or
        !$isDesigner) {
        throw "Open Configurator with PID $DesignerPid was not found."
    }
}

$existing = @(Get-Process -Name BslLiveReview -ErrorAction SilentlyContinue | Where-Object Path -eq $preview)
if ($existing.Count -and $DesignerPid) {
    "BSL Live Review is already running (PID $($existing.Id -join ', '))."
    return
}

$launchArguments = @{}
if ($DesignerPid -or $JavaPath -or $ConfigurationPath) {
    $java = if ($JavaPath) { (Resolve-Path -LiteralPath $JavaPath).Path } else { '' }
    $arguments = @(($DesignerPid.ToString()), ('"' + $java + '"'))
    if ($ConfigurationPath) {
        $configuration = (Resolve-Path -LiteralPath $ConfigurationPath).Path
        $arguments += ('"' + $configuration + '"')
    }
    $launchArguments.ArgumentList = $arguments
}

$process = Start-Process -FilePath $preview -WorkingDirectory $work -WindowStyle Normal -PassThru @launchArguments
if ($DesignerPid) {
    "BSL Live Review PID $($process.Id), Configurator PID $DesignerPid."
} else {
    "BSL Live Review PID $($process.Id)."
}
