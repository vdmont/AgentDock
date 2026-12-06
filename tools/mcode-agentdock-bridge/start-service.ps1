# start-service.ps1
# AgentDock 服务自检 / 兜底启动。
#
# 协议 2 起，服务由 AgentDock 托盘程序（AgentDock.App.exe）托管：
# 托盘程序发现 18765 不健康时，会自己拉起 AgentDock.Service.dll。
# 因此这个脚本默认只做体检；只有你明确要用脚本托管服务时才加 -Start。
#
# 刻意不重建解决方案：dotnet build 会往 src/*/obj|bin 写产物。

param(
  [switch]$Start,
  [int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:18765'

function Test-AgentDockHealth {
  try {
    $response = Invoke-RestMethod -Uri ($base + '/health') -TimeoutSec 3
    return ($response.status -eq 'ok')
  } catch {
    return $false
  }
}

if (Test-AgentDockHealth) {
  Write-Output "AgentDock 服务已在运行（$base）。协议 2 由托盘程序托管。"
  Write-Output "如需托管：Stop-Process -Name AgentDock.App -Force 之后再执行本脚本 -Start。"
  exit 0
}

if (-not $Start) {
  Write-Output "AgentDock 服务未运行。托盘程序启动后会自动拉起；也可以执行本脚本 -Start。"
  exit 1
}

$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$candidates = @(
  (Join-Path $root 'src\AgentDock.Service\bin\Debug\net11.0\AgentDock.Service.dll'),
  (Join-Path $root 'src\AgentDock.Service\bin\Release\net11.0\AgentDock.Service.dll')
)
$dll = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $dll) {
  Write-Error "找不到 AgentDock.Service.dll，请先构建解决方案。"
}

Write-Output "启动 AgentDock 服务（$dll）..."
$process = Start-Process -FilePath 'dotnet' -ArgumentList @($dll) -WorkingDirectory (Split-Path $dll) -PassThru -WindowStyle Hidden
Write-Output ("PID=" + $process.Id)

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
  if (Test-AgentDockHealth) {
    Write-Output 'AgentDock 服务已就绪。'
    exit 0
  }
  Start-Sleep -Milliseconds 400
}

Write-Error "AgentDock 服务在 $TimeoutSeconds 秒内没有就绪。"
exit 1
