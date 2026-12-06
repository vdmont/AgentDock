$ErrorActionPreference = "Stop"
$startupFolder = [Environment]::GetFolderPath("Startup")
$shortcutPath = Join-Path $startupFolder "AgentDock.lnk"
if (Test-Path $shortcutPath) {
    Remove-Item -LiteralPath $shortcutPath -Force
    Write-Output "Startup shortcut removed: $shortcutPath"
}
else {
    Write-Output "No AgentDock startup shortcut found."
}
