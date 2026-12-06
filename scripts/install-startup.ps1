$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$appDirectory = Join-Path $root "src\AgentDock.App\bin"
$app = if (Test-Path $appDirectory) {
    Get-ChildItem -Path $appDirectory -Filter "AgentDock.App.exe" -Recurse -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
}
if (-not $app) {
    & dotnet build (Join-Path $root "AgentDock.slnx") | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "AgentDock build failed."
    }
    $app = Get-ChildItem -Path $appDirectory -Filter "AgentDock.App.exe" -Recurse -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
}
if (-not $app) {
    throw "AgentDock.App.exe was not produced."
}

$startupFolder = [Environment]::GetFolderPath("Startup")
$shortcutPath = Join-Path $startupFolder "AgentDock.lnk"
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $app.FullName
$shortcut.WorkingDirectory = $root
$shortcut.WindowStyle = 7
$shortcut.Description = "AgentDock local multi-agent scheduler"
$shortcut.Save()
Write-Output "Startup shortcut installed: $shortcutPath"
