## 总体方案

AgentDock 是一个 .NET / C# 项目，使用 `dotnet` SDK（目标框架 `net11.0`，即 .NET 11）通过 **Solution Explorer 扩展文件格式 `.slnx`**（非传统 `.sln`）聚合四个编译单元；打包阶段由 PowerShell 脚本调用 `winapp` CLI（WindowsAppSDK 配套工具）完成 MSIX 签名与出包。测试通过反射宿主 `tests/AgentDock.Tests.Runner` 规避沙箱下 `vstest` 的 OpenProcess 限制。没有 Dockerfile、Makefile、CI 流水线文件或跨编译配置。

## 关键文件

- `AgentDock.slnx` — 以 Folder+Project 形式声明项目集合：
  - `/src/`：`AgentDock.Adapters`、`AgentDock.App`、`AgentDock.Core`、`AgentDock.Service`
  - `/tests/`：`AgentDock.Tests`
- `scripts/release-msix.ps1` — 官方发布入口；参数含 `Version`、`Configuration`、`Publisher`、`CertificatePassword`，产物写 `artifacts/`。
- `docs/wiki/02-build-and-release.md` — 构建 / 测试 / 打包 / 安装 / 发布 / 图标 / 通用桥验证的完整命令清单，是对外约定的权威说明。
- `scripts/install-startup.ps1`、`scripts/uninstall-startup.ps1`、`scripts/start-agentdock.ps1` — Windows 启动项、卸载、开发期启动辅助。
- `scripts/make-icons.py` — 生成 AppIcon.ico/.svg。
- `connector/vendor-icon.mjs`、`connector/vendor-icon.ps1` — 连接器图标提取管线。
- `src/AgentDock.App/AgentDock.App.csproj` — WinUI 3 应用工程（包含 PublishTrimmed=false、WinAppSDKSelfContained=true 等发布属性）。
- `src/AgentDock.Service/AgentDock.Service.csproj`、`src/AgentDock.Core/AgentDock.Core.csproj`、`src/AgentDock.Adapters/AgentDock.Adapters.csproj` — 各层工程文件。

## 构建流程约定

### 1. 编译

仓库根目录执行：

```cmd
set DOTNET_NOLOGO=1&& dotnet build AgentDock.slnx -c Debug -nr:false -m:1 -p:UseSharedCompilation=false --nologo
```

日志重定向到 `artifacts/`（该目录已纳入 `.gitignore`）；文档明确要求不要在仓库根目录产生 `*.log` / `*.txt` / `*.b64` 等临时文件。

### 2. 测试

在 `dsch` / 沙箱环境中 `dotnet test` 因 vstest 无法 OpenProcess 父进程而中止，因此统一改用反射测试宿主：

```cmd
dotnet run --project tests/AgentDock.Tests.Runner -c Debug
```

退出码 = 失败数，基线为 33/33（22 基础 + 5 git 邮箱 + 6 阻塞唤醒/调用链回放）。日志同样落 `artifacts/`，且必须用外层 `cmd /c "..."` 包裹再写 `artifacts\test.log 2>&1`，以避免 PowerShell 管道捕获原生输出导致 EPERM。

### 3. 打包 MSIX

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/release-msix.ps1
```

脚本按顺序完成：
1. `dotnet publish` App（`--self-contained true -r win-x64 -p:WindowsAppSDKSelfContained=true -p:WindowsPackageType=None -p:Platform=x64`），输出 `artifacts/publish/App`。
2. `dotnet publish` Service 到 `artifacts/publish/App/service`（自包含布局）。
3. 同步 `Package.appxmanifest` 与 `Assets/*` 到发布布局。
4. 把构建期生成的 `AgentDock.App.pri` 复制到 `resources.pri`——这是关键修复步骤，因为 `winapp package` 自行扫描 PRI 会丢失 XamlTypeInfo，导致打包版直接抛出 `XamlParseException`。
5. 检测/生成签名证书（`AgentDock.pfx` 与导出 `AgentDock.cer`），已存在则复用，避免证书变化引发重复重装问题。
6. 调用 `winapp package <布局> --manifest ... --exe AgentDock.App.exe --skip-pri --cert ... --output artifacts/AgentDock.msix`。要求带 `--skip-pri`（pri 已由脚本准备），且不要用 `--self-contained`（运行时已在布局中）。

产物：`artifacts/AgentDock.msix`（约 170MB，自包含）+ `AgentDock.cer`。

### 4. 安装与冒烟验证

```powershell
Get-AppxPackage -Name AgentDock | Remove-AppxPackage   # 同版本重装前才需要
Add-AppxPackage ./artifacts/AgentDock.msix
explorer.exe "shell:AppsFolder/AgentDock_2wsrf541w2b20!AgentDock"
Invoke-WebRequest http://127.0.0.1:18765/health -UseBasicParsing
```

UI 层面可用 winapp CLI：`winapp ui inspect -a AgentDock.App`、`winapp ui invoke -a AgentDock.App SettingsButton`、`winapp ui screenshot -a AgentDock.App -o artifacts/shot.png`。

### 5. 发行到 GitHub

```cmd
git tag vX.Y.Z
git -c http.version=HTTP/1.1 push origin master vX.Y.Z
gh release create vX.Y.Z --title "..." --notes-file artifacts/RELEASE_NOTES.md artifacts/AgentDock.msix artifacts/AgentDock.cer artifacts/SHA256SUMS.txt
```

注意 push 偶发 `Recv failure: Connection was reset`，文档给出的解决办法是加 `-c http.version=HTTP/1.1`。

### 6. 启动项与开发期启动

- `scripts/install-startup.ps1`：若 `src\AgentDock.App\bin` 下不存在 `AgentDock.App.exe`，会先对 `AgentDock.slnx` 执行一次 `dotnet build`，随后在 `%USERPROFILE%\Startup` 下创建 `AgentDock.lnk`，WorkingDirectory 指向仓库根。
- `scripts/start-agentdock.ps1`、`Install-Startup.cmd`、`Uninstall-Startup.cmd` 提供快捷入口。

### 7. 图标管线

- `scripts/make-icons.py` 仅生成应用本体图标。
- 连接器图标由 `connector/vendor-icon.mjs` / `connector/vendor-icon.ps1` 自动从宿主软件真实图标提取（见 `docs/03-protocols.md`）。
- 更新 AppIcon 后需执行 `winapp manifest update-assets src/AgentDock.App/Assets/AppIcon.svg --manifest src/AgentDock.App/Package.appxmanifest` 同步清单资产。

### 8. DSH 沙箱特别约束（影响所有构建/测试命令）

- 跑 dotnet 命令需 `danger-full-access` 提权（MSBuild/Roslyn 要开命名管道，否则出现 MSB3883/EPERM）。
- 永远不要让 PowerShell 直接捕获原生程序输出（`2>&1`、管道）；标准姿势是用 `cmd /c "命令 > 文件 2>&1"`。
- 含中文 `.ps1`：目标宿主为 PowerShell 5.1 时须带 BOM；首选 pwsh 7（用户明确要求），UTF-8 无 BOM 也安全。
- 新脚本宿主选择顺序：`pwsh.exe` → `powershell.exe`。

### 9. Version 编号策略

版本号同时出现在两处：`src/AgentDock.App/AgentDock.App.csproj` 的 `<Version>`（当前 `1.0.1`）以及 `scripts/release-msix.ps1` 的 `-Version` 参数默认值（`1.0.0`），两者目前不一致，发布时需保持一致。Tag 与 `gh release` 的 `VX.Y.Z` 标签配合形成发行标记。

## 架构与组织设计决策

- **多工程分层 + Solution Explorer 汇总**：`.slnx` 用 Folder 分组承载 src/tests 两个顶层集合，比手写 `.sln` 更易维护扩展。
- **App 与 Service 双 self-contained publish**：WinUI 前端与 ASP.NET Core 服务分别 publish，Service 被放进 App 的 `service/` 子目录，最终由 winapp 一并打包进 MSIX，使目标机器零依赖即可运行。
- **PRI 预置 + 跳过二次解析**：构建期生成的 `AgentDock.App.pri` 被复制为 `resources.pri`，并用 `--skip-pri` 让 winapp 直接使用它，绕过其对 XamlTypeInfo 的丢失问题。
- **证书可复用**：`AgentDock.pfx` 存在即复用，避免每次重建 MSIX 都变更签名从而强制重装。
- **测试宿主隔离**：由于 xunit testhost 在受限环境无法反查父进程，提供一个 `AgentDock.Tests.Runner` 反射宿主来自愈 `TEMP` 到工作区并收集结果。
- **无容器化/CI 定义**：仓库未发现 Dockerfile、Docker Compose、GitHub Actions YAML、Jenkinsfile 等 CI/CD 配置文件；构建与发布的“流水线”全部落在 `scripts/` 和 `docs/wiki/02-build-and-release.md` 里。

## 约定与约束清单

| 编号 | 规则 | 来源 |
| --- | --- | --- |
| 1 | 构建统一以 `dotnet build AgentDock.slnx` 为目标 | `docs/wiki/02-build-and-release.md` |
| 2 | 构建日志与测试日志写入 `artifacts/`，不得在仓库根目录产出生成文件 | 同上（`.gitignore` 约束） |
| 3 | 调用原生程序时必须套 `cmd /c "..."`，禁止 PowerShell 直接管道捕获 | 同上（DSH 沙箱 EPERM 行为） |
| 4 | 测试必须走 `dotnet run --project tests/AgentDock.Tests.Runner`，不得使用 `dotnet test` | 同上（vstest host 限制） |
| 5 | 打包必须带 `--skip-pri`，且不要加 `--self-contained` | `scripts/release-msix.ps1` 注释与 `02-build-and-release.md` |
| 6 | 发布布局中的 `AgentDock.App.pri` 必须复制到 `resources.pri`，否则打包后抛 `XamlParseException` | `scripts/release-msix.ps1` + `02-build-and-release.md` |
| 7 | 证书已存在则复用，不重新生成 | `scripts/release-msix.ps1` |
| 8 | 同版本重装前先 `Remove-AppxPackage` | `02-build-and-release.md` |
| 9 | 发布到 GitHub 时使用 `git tag vX.Y.Z` 并 `--notes-file artifacts/RELEASE_NOTES.md` 附带 msix/cer/SHA256SUMS | `02-build-and-release.md` |
| 10 | AppIcon 变更后需 `winapp manifest update-assets` 同步清单资产 | `02-build-and-release.md` |
| 11 | `.csproj` 中 `PublishTrimmed` 恒为 false（WinUI XAML 反射不兼容裁剪） | `AgentDock.App.csproj` |
| 12 | `EnableMsixTooling` 关闭、`WindowsPackageType= None`，交给 `winapp` 负责打包 | `AgentDock.App.csproj` |
| 13 | `.ps1` 脚本宿主优先选 `pwsh.exe`，其次 `powershell.exe` | `02-build-and-release.md` |
| 14 | 含中文 `.ps1` 在 PowerShell 5.1 目标上须带 BOM | `02-build-and-release.md` |