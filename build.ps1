param(
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$sourceRoot = Join-Path $projectRoot 'src'
$outputRoot = Join-Path $projectRoot 'dist'

if ($Clean -and (Test-Path -LiteralPath $outputRoot)) {
    $resolvedOutput = [System.IO.Path]::GetFullPath($outputRoot)
    $resolvedProject = [System.IO.Path]::GetFullPath($projectRoot)
    if (-not $resolvedOutput.StartsWith($resolvedProject + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a directory outside the project: $resolvedOutput"
    }
    Remove-Item -LiteralPath $resolvedOutput -Recurse -Force
}

New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null

$compilerCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$compiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $compiler) {
    throw '.NET Framework C# compiler was not found. Install/enable .NET Framework 4.8.'
}

$iconPath = Join-Path $outputRoot 'CodexQuotaWidget.ico'
Add-Type -AssemblyName System.Drawing
if (-not ('CodexQuotaBuildNative' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CodexQuotaBuildNative
{
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr handle);
}
'@
}
$bitmap = New-Object System.Drawing.Bitmap 64, 64
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.Clear([System.Drawing.Color]::Transparent)
$bounds = New-Object System.Drawing.Rectangle 2, 2, 60, 60
$background = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    $bounds,
    [System.Drawing.Color]::FromArgb(89, 229, 193),
    [System.Drawing.Color]::FromArgb(117, 168, 255),
    45.0
)
$foreground = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(15, 23, 34))
$font = New-Object System.Drawing.Font 'Segoe UI', 34, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
$format = New-Object System.Drawing.StringFormat
$format.Alignment = [System.Drawing.StringAlignment]::Center
$format.LineAlignment = [System.Drawing.StringAlignment]::Center
$graphics.FillEllipse($background, $bounds)
$graphics.DrawString('C', $font, $foreground, (New-Object System.Drawing.RectangleF 1, 0, 62, 61), $format)
$iconHandle = $bitmap.GetHicon()
$icon = [System.Drawing.Icon]::FromHandle($iconHandle)
$stream = [System.IO.File]::Create($iconPath)
try {
    $icon.Save($stream)
} finally {
    $stream.Dispose()
    $icon.Dispose()
    [CodexQuotaBuildNative]::DestroyIcon($iconHandle) | Out-Null
    $format.Dispose()
    $font.Dispose()
    $foreground.Dispose()
    $background.Dispose()
    $graphics.Dispose()
    $bitmap.Dispose()
}

$outputExe = Join-Path $outputRoot 'CodexQuotaWidget.exe'
$sources = Get-ChildItem -LiteralPath $sourceRoot -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }
$programFilesRoot = ${env:ProgramFiles(x86)}
if (-not $programFilesRoot) { $programFilesRoot = $env:ProgramFiles }
$referenceCandidates = @(
    (Join-Path $programFilesRoot 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2'),
    (Join-Path $programFilesRoot 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8')
)
$referenceRoot = $referenceCandidates | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'PresentationFramework.dll') } | Select-Object -First 1
if (-not $referenceRoot) {
    throw '.NET Framework reference assemblies were not found. Enable the .NET Framework developer pack.'
}

$referenceNames = @(
    'mscorlib.dll',
    'System.dll',
    'System.Core.dll',
    'System.Drawing.dll',
    'System.Web.Extensions.dll',
    'System.Windows.Forms.dll',
    'System.Xml.dll',
    'WindowsBase.dll',
    'PresentationCore.dll',
    'PresentationFramework.dll',
    'System.Xaml.dll'
)
$references = $referenceNames | ForEach-Object { Join-Path $referenceRoot $_ }

$arguments = @(
    '/nologo',
    '/noconfig',
    '/nostdlib+',
    '/target:winexe',
    '/optimize+',
    '/platform:anycpu',
    '/warn:4',
    "/out:$outputExe",
    "/win32icon:$iconPath",
    ("/win32manifest:" + (Join-Path $projectRoot 'app.manifest'))
)
$arguments += $references | ForEach-Object { "/reference:$_" }
$arguments += $sources

& $compiler @arguments
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}

Copy-Item -LiteralPath (Join-Path $projectRoot 'app.config') -Destination ($outputExe + '.config') -Force

Write-Host "Built: $outputExe"
