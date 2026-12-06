param([switch]$Show)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function Find-AppExecutable {
    $directory = Join-Path $root "src\AgentDock.App\bin"
    if (-not (Test-Path $directory)) {
        return $null
    }
    return Get-ChildItem -Path $directory -Filter "AgentDock.App.exe" -Recurse -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
}

$app = Find-AppExecutable
if (-not $app) {
    & dotnet build (Join-Path $root "AgentDock.slnx") | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "AgentDock build failed."
    }
    $app = Find-AppExecutable
}
if (-not $app) {
    throw "AgentDock.App.exe was not produced."
}

if (Get-Process -Name "AgentDock.App" -ErrorAction SilentlyContinue) {
    exit 0
}

$arguments = @()
if ($Show) {
    $arguments += "--show"
}
if ($arguments.Count -gt 0) {
    $process = Start-Process -FilePath $app.FullName -ArgumentList $arguments -WorkingDirectory $root -PassThru
}
else {
    $process = Start-Process -FilePath $app.FullName -WorkingDirectory $root -PassThru
}
Write-Output "AgentDock started (PID $($process.Id))."
