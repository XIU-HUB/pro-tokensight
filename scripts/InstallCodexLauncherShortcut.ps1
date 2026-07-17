$ErrorActionPreference = 'Stop'

$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$widgetPath = Join-Path $projectRoot 'dist\CodexQuotaWidget.exe'
$desktopPath = [Environment]::GetFolderPath('Desktop')
$shortcutPath = Join-Path $desktopPath 'Codex.lnk'
$backupPath = Join-Path $desktopPath 'Codex (Original).lnk'

if (-not (Test-Path -LiteralPath $widgetPath -PathType Leaf)) {
    throw "Widget executable was not found: $widgetPath"
}

$shell = New-Object -ComObject WScript.Shell
$alreadyInstalled = $false
if (Test-Path -LiteralPath $shortcutPath -PathType Leaf) {
    $existingShortcut = $shell.CreateShortcut($shortcutPath)
    $existingIsLauncher =
        [System.IO.Path]::GetFileName($existingShortcut.TargetPath) -ieq 'CodexQuotaWidget.exe' -and
        $existingShortcut.Arguments.Trim() -ieq '--launch-codex' -and
        $existingShortcut.Description -eq 'Launch Codex with the Codex quota widget'
    $alreadyInstalled =
        $existingShortcut.TargetPath -ieq $widgetPath -and
        $existingIsLauncher

    if (-not $alreadyInstalled -and -not $existingIsLauncher) {
        if (Test-Path -LiteralPath $backupPath) {
            throw "Backup shortcut already exists; refusing to overwrite it: $backupPath"
        }

        Copy-Item -LiteralPath $shortcutPath -Destination $backupPath
    }
}

if (-not $alreadyInstalled) {
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $widgetPath
    $shortcut.Arguments = '--launch-codex'
    $shortcut.WorkingDirectory = Split-Path -Parent $widgetPath
    $shortcut.IconLocation = $widgetPath + ',0'
    $shortcut.Description = 'Launch Codex with the Codex quota widget'
    $shortcut.WindowStyle = 1
    $shortcut.Save()
}

Write-Host "Installed: $shortcutPath"
if (Test-Path -LiteralPath $backupPath) {
    Write-Host "Original shortcut backup: $backupPath"
}
