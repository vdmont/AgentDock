#Requires -Version 5.1
<#
.SYNOPSIS
    构建 AgentDock MSIX 发布包：自包含发布 App 与 Service，用 winapp CLI 打包并签名。

.DESCRIPTION
    产物：
      artifacts\publish\App\    AgentDock.App 自包含发布布局（含 Package.appxmanifest 与图标资产）
      artifacts\publish\App\service\  AgentDock.Service 自包含发布
      artifacts\AgentDock.msix  签名后的 MSIX 安装包
      artifacts\AgentDock.cer   安装包签名证书公钥（安装前需信任）

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release-msix.ps1
#>
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$Publisher = "CN=AgentDock",
    [string]$CertificatePassword = "password"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root "artifacts"
$publishRoot = Join-Path $artifacts "publish"
$appPublish = Join-Path $publishRoot "App"
$servicePublish = Join-Path $appPublish "service"
$arch = "win-x64"

function Invoke-Step {
    param([string]$Name, [scriptblock]$Action)
    Write-Host "== $Name" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "$Name failed with exit code $LASTEXITCODE"
    }
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

New-Item -ItemType Directory -Force -Path $appPublish | Out-Null

# 1. 自包含发布 WinUI 应用（.NET 运行时与 WinAppSDK 运行时全部随包分发，目标机器零依赖）
Invoke-Step "发布 AgentDock.App ($Configuration / $arch)" {
    dotnet publish (Join-Path $root "src\AgentDock.App\AgentDock.App.csproj") `
        -c $Configuration -r $arch --self-contained true `
        -p:Platform=x64 -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true `
        -p:UseSharedCompilation=false -nr:false --nologo -o $appPublish
}

# 2. 自包含发布本地服务，放进应用目录的 service 子目录
Invoke-Step "发布 AgentDock.Service ($Configuration / $arch)" {
    dotnet publish (Join-Path $root "src\AgentDock.Service\AgentDock.Service.csproj") `
        -c $Configuration -r $arch --self-contained true `
        -p:UseSharedCompilation=false -nr:false --nologo -o $servicePublish
}

# 3. 同步清单与图标资产到发布布局
Copy-Item (Join-Path $root "src\AgentDock.App\Package.appxmanifest") $appPublish -Force
New-Item -ItemType Directory -Force -Path (Join-Path $appPublish "Assets") | Out-Null
Copy-Item (Join-Path $root "src\AgentDock.App\Assets\*") (Join-Path $appPublish "Assets") -Recurse -Force

# 3.1 用构建期生成的完整 PRI 作为包的 resources.pri（含 XamlTypeInfo 与全部 ms-appx 资源候选）
$priSource = Join-Path $appPublish "AgentDock.App.pri"
if (Test-Path $priSource) {
    Copy-Item $priSource (Join-Path $appPublish "resources.pri") -Force
} else {
    throw "发布布局缺少 AgentDock.App.pri，无法生成 resources.pri"
}

# 4. 生成/复用开发签名证书（Publisher 与清单一致；证书存在则复用，避免签名变化）
$certPath = Join-Path $artifacts "AgentDock.cer"
$pfxPath = Join-Path $artifacts "AgentDock.pfx"
if (-not (Test-Path $pfxPath)) {
    Invoke-Step "生成签名证书 ($Publisher)" {
        winapp cert generate --publisher $Publisher --output $pfxPath `
            --password $CertificatePassword --export-cer
    }
} else {
    Write-Host "== 复用现有签名证书 $pfxPath"
}

# 5. 打包并签名 MSIX（.NET 与 WinAppSDK 运行时已由发布步骤全部放入布局，无需 winapp 再注入）
$msixPath = Join-Path $artifacts "AgentDock.msix"
Invoke-Step "打包并签名 MSIX" {
    winapp package $appPublish `
        --manifest (Join-Path $appPublish "Package.appxmanifest") `
        --exe AgentDock.App.exe `
        --skip-pri `
        --cert $pfxPath --cert-password $CertificatePassword `
        --output $msixPath `
        -v
}

Write-Host ""
Write-Host "MSIX: $msixPath" -ForegroundColor Green
Write-Host "CERT: $certPath （安装前先信任：双击 .cer 安装到 本地计算机 > 受信任的人）" -ForegroundColor Green
