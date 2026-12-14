# 02 · 构建 / 测试 / 打包 / 发布 / 验证

以下命令都在本仓库根目录验证过可跑（含 DSH 沙箱注意事项，见 05-environment-notes.md）。
路径统一写成正斜杠，Windows 工具链直接兼容。

## 0. 沙箱纪律（先读）

- 在 DSH 里跑 dotnet 相关命令需要 danger-full-access 提权（MSBuild/Roslyn 要开命名管道，否则 MSB3883/EPERM）。
- 永远不要让 PowerShell 直接捕获原生程序输出（2>&1、管道）——沙箱会以命名管道 EPERM 拒绝。
  标准姿势：`cmd /c "命令 > 文件 2>&1"`，然后读文件。
- 含中文的 .ps1：目标宿主是 PowerShell 5.1 就必须带 BOM；但首选直接用 pwsh 7（用户明确要求），UTF-8 无 BOM 也安全。
- 新脚本的宿主选择顺序：pwsh.exe → powershell.exe（参考 connector/vendor-icon.mjs 的实现）。

## 1. 构建

```cmd
set DOTNET_NOLOGO=1&& dotnet build AgentDock.slnx -c Debug -nr:false -m:1 -p:UseSharedCompilation=false --nologo
```

构建日志重定向到 `artifacts/`（已在 .gitignore 里，目录不存在就先 `mkdir artifacts`），
**不要在仓库根目录产生 `*.log` / `*.txt` / `*.b64`**。从 pwsh 调用时外面套一层 `cmd /c`，
避免 PowerShell 直接捕获原生输出（沙箱会用命名管道 EPERM 拒绝）：

```cmd
cmd /c "dotnet build AgentDock.slnx -c Debug -nr:false -m:1 -p:UseSharedCompilation=false > artifacts\build.log 2>&1"
```

## 2. 测试（33 个，必须过）

**新沙箱里 vstest 的 testhost 无法 OpenProcess 父进程，`dotnet test` 会中止**——
用反射测试宿主跑（它会自愈 TEMP 到工作区）：

```cmd
dotnet run --project tests/AgentDock.Tests.Runner -c Debug
```

退出码 = 失败数。当前基线：33/33（22 个基础 + 5 个 git 邮箱测试 + 6 个阻塞唤醒与调用链回放测试）。

日志同样落 `artifacts/`（同样套 `cmd /c`）：

```cmd
cmd /c "dotnet run --project tests/AgentDock.Tests.Runner -c Debug > artifacts\test.log 2>&1"
```

## 3. 打包 MSIX（scripts/release-msix.ps1）

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/release-msix.ps1
```

流程：publish App（自包含 .NET + WindowsAppSDKSelfContained）→ publish Service（自包含，放布局的
service/ 子目录）→ 组装布局（**把构建期生成的 AgentDock.App.pri 复制成 resources.pri**，这是关键修复：
winapp 自扫 PRI 会丢 XamlTypeInfo，导致打包版启动即 XamlParseException）→
`winapp package <布局> --skip-pri --cert artifacts/AgentDock.pfx` → artifacts/AgentDock.msix。

要点：
- 证书只生成一次（脚本检测已存在则复用），重装同版本前先 `Get-AppxPackage AgentDock | Remove-AppxPackage`。
- 证书信任：`winapp cert install artifacts/AgentDock.pfx`（一次即可）。
- `--skip-pri` 必须带（pri 由脚本准备）；winapp 的 `--self-contained` 不要用（运行时已由发布进布局）。
- 产物：artifacts/AgentDock.msix（约 170MB 自包含）+ AgentDock.cer。

## 4. 安装与本地冒烟

```powershell
Get-AppxPackage -Name AgentDock | Remove-AppxPackage   # 同版本重装前才需要
Add-AppxPackage ./artifacts/AgentDock.msix
explorer.exe "shell:AppsFolder/AgentDock_2wsrf541w2b20!AgentDock"   # 启动
Get-Content "$env:LOCALAPPDATA/AgentDock/ui.log" -Tail 12            # 启动日志（崩溃定位靠它）
(Invoke-WebRequest http://127.0.0.1:18765/health -UseBasicParsing).Content
```

UI 验证用 winapp CLI（src/AgentDock.App/AGENTS.md 有完整说明）：

```cmd
winapp ui inspect -a AgentDock.App
winapp ui invoke -a AgentDock.App SettingsButton
winapp ui screenshot -a AgentDock.App -o artifacts/shot.png
```

模型读不了图时：起一个子 Agent 用 Pillow 像素分析 + OCR 验证截图内容（已实践有效）。

## 5. 发布到 GitHub

```cmd
git tag vX.Y.Z
git -c http.version=HTTP/1.1 push origin master vX.Y.Z
gh release create vX.Y.Z --title "..." --notes-file artifacts/RELEASE_NOTES.md artifacts/AgentDock.msix artifacts/AgentDock.cer artifacts/SHA256SUMS.txt
```

注意：push 偶发 `Recv failure: Connection was reset`，加 `-c http.version=HTTP/1.1` 重试即可。

## 6. 图标

```powershell
python scripts/make-icons.py    # 只生成应用本体图标（AppIcon.ico/.svg）
```

连接器图标不手绘：由 vendor-icon 管线自动提取宿主软件真实图标（见 03-protocols.md）。
改完 AppIcon 后跑 `winapp manifest update-assets src/AgentDock.App/Assets/AppIcon.svg --manifest src/AgentDock.App/Package.appxmanifest` 同步清单资产。

## 7. 通用桥验证（免打包快速验证）

```cmd
set AGENTDOCK_AGENTS=dsh-agentdock
node tools/bridge/server.mjs --connector --daemon
```

然后查塔台：GET /api/agents（带 X-AgentDock-Token，token 在 %LOCALAPPDATA%/AgentDock/service-token），
应看到对应 Agent available=true 且 iconUrl 指向提取出的 256px PNG。
