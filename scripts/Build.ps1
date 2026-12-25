[CmdletBinding()]
param([switch] $Probes, [string] $RuntimeDirectory, [switch] $Experiments)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$runtime = if ($RuntimeDirectory) { [IO.Path]::GetFullPath($RuntimeDirectory) } else { Join-Path $root 'runtime' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (($Probes -or $Experiments) -and -not (Test-Path -LiteralPath $compiler)) {
    throw 'The x64 .NET Framework C# compiler was not found.'
}
New-Item -ItemType Directory -Path $runtime -Force | Out-Null
$references = @(
    "/r:$framework\WPF\UIAutomationClient.dll"
    "/r:$framework\WPF\UIAutomationTypes.dll"
    "/r:$framework\WPF\WindowsBase.dll"
)

$previewSources = @('/resource:.\src\BslLiveReview.ico,BslLiveReview.ico', '.\src\AnalysisSchedule.cs', '.\src\LivePreview.cs', '.\src\ViewportNavigation.cs', '.\src\EditorShortcuts.cs', '.\src\ReviewTheme.cs', '.\src\TypoDisplaySpan.cs', '.\src\ConfiguratorSelection.cs', '.\src\DiagnosticsWindow.cs', '.\src\BslPreviewColoring.cs', '.\src\PreviewFonts.cs', '.\src\BslLanguageClient.cs', '.\src\PreviewLaunch.cs', '.\src\JavaRuntime.cs', '.\src\ModuleEdits.cs', '.\src\CommentTags.cs', '.\src\ModuleComparison.cs', '.\src\QueryParameters.cs', '.\src\QueryTable.cs', '.\src\DuplicateSearch.cs', '.\src\MethodMetrics.cs', '.\src\ReviewLog.cs', '.\src\ModuleAnalysis.cs', '.\src\RemarkBaseline.cs', '.\src\DiagnosticSettings.cs', '.\src\DiagnosticSettingsDialog.cs', '/resource:.\src\DiagnosticRules.json,DiagnosticRules.json')
Push-Location -LiteralPath $root
try {
    $intermediate = Join-Path $runtime ('desktop-obj-' + [guid]::NewGuid().ToString('N'))
    & dotnet build .\src\BslLiveReview.csproj -c Release "-p:BaseIntermediateOutputPath=$intermediate/" -o $runtime
    if ($LASTEXITCODE -ne 0) { throw "Preview compilation failed ($LASTEXITCODE)." }
    if ($Probes) {
        & $compiler /nologo /utf8output /codepage:65001 /platform:x64 "/out:$runtime\DiagnosticSettingsTest.exe" /r:System.Web.Extensions.dll /resource:.\src\DiagnosticRules.json,DiagnosticRules.json .\src\DiagnosticSettings.cs .\tests\DiagnosticSettingsTest.cs
        if ($LASTEXITCODE -ne 0) { throw 'DiagnosticSettingsTest build failed.' }
        & $compiler /nologo /utf8output /codepage:65001 /platform:x64 "/out:$runtime\AnalysisScheduleTest.exe" .\tests\AnalysisScheduleTest.cs .\src\AnalysisSchedule.cs
        if ($LASTEXITCODE -ne 0) { throw "AnalysisScheduleTest compilation failed ($LASTEXITCODE)." }
        & $compiler /nologo /utf8output /codepage:65001 /platform:x64 /main:PreviewLaunchTest "/out:$runtime\PreviewLaunchTest.exe" @references /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll .\tests\PreviewLaunchTest.cs @previewSources
        if ($LASTEXITCODE -ne 0) { throw "PreviewLaunchTest compilation failed ($LASTEXITCODE)." }
        & $compiler /nologo /utf8output /codepage:65001 /platform:x64 /main:ConfiguratorSelectionTest "/out:$runtime\ConfiguratorSelectionTest.exe" @references /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll .\tests\ConfiguratorSelectionTest.cs @previewSources
        if ($LASTEXITCODE -ne 0) { throw "ConfiguratorSelectionTest compilation failed ($LASTEXITCODE)." }
        & $compiler /nologo /utf8output /codepage:65001 /platform:x64 "/out:$runtime\ViewportPaintGateTest.exe" @references /r:System.Drawing.dll /r:System.Windows.Forms.dll .\src\ReviewTheme.cs .\tests\ViewportPaintGateTest.cs .\src\ViewportNavigation.cs .\src\EditorShortcuts.cs .\src\TypoDisplaySpan.cs .\src\AnalysisSchedule.cs
        if ($LASTEXITCODE -ne 0) { throw "ViewportPaintGateTest compilation failed ($LASTEXITCODE)." }
        & $compiler /nologo /utf8output /codepage:65001 /platform:x64 "/out:$runtime\LspClientProbe.exe" /r:System.Web.Extensions.dll .\tests\LspClientProbe.cs .\src\BslLanguageClient.cs
        if ($LASTEXITCODE -ne 0) { throw "LspClientProbe compilation failed ($LASTEXITCODE)." }
    }
    if ($Experiments) {
        foreach ($name in 'EditorProbe', 'EditorSurfaceProbe') {
            & $compiler /nologo /utf8output /codepage:65001 /platform:x64 "/out:$runtime\$name.exe" @references ".\experiments\$name.cs"
            if ($LASTEXITCODE -ne 0) { throw "$name compilation failed ($LASTEXITCODE)." }
        }
        & $compiler /nologo /utf8output /codepage:65001 /platform:x64 /target:winexe "/out:$runtime\InlinePreviewGuarded.exe" @references /r:System.Drawing.dll /r:System.Windows.Forms.dll .\experiments\InlinePreview.cs
        if ($LASTEXITCODE -ne 0) { throw "Inline preview compilation failed ($LASTEXITCODE)." }
        Copy-Item -LiteralPath .\experiments\lsp_probe.py -Destination $runtime -Force
    }
    & (Join-Path $PSScriptRoot 'Remove-BuildStage.ps1') -Parent $runtime -Stage $intermediate -Prefix 'desktop-obj'
} finally {
    Pop-Location
}
