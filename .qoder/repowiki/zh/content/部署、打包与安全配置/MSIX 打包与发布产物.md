# MSIX 打包与发布产物

<cite>
**本文档引用的文件**
- [src/AgentDock.App/AgentDock.App.csproj](file://src/AgentDock.App/AgentDock.App.csproj)
- [src/AgentDock.App/Package.appxmanifest](file://src/AgentDock.App/Package.appxmanifest)
- [src/AgentDock.App/App.xaml.cs](file://src/AgentDock.App/App.xaml.cs)
- [src/AgentDock.App/App.xaml](file://src/AgentDock.App/App.xaml)
- [src/AgentDock.App/AutostartManager.cs](file://src/AgentDock.App/AutostartManager.cs)
- [src/AgentDock.App/ShortcutManager.cs](file://src/AgentDock.App/ShortcutManager.cs)
- [src/AgentDock.Service/AgentDock.Service.csproj](file://src/AgentDock.Service/AgentDock.Service.csproj)
- [scripts/release-msix.ps1](file://scripts/release-msix.ps1)
- [scripts/install-startup.ps1](file://scripts/install-startup.ps1)
- [scripts/uninstall-startup.ps1](file://scripts/uninstall-startup.ps1)
- [Install-Startup.cmd](file://Install-Startup.cmd)
- [Uninstall-Startup.cmd](file://Uninstall-Startup.cmd)
- [docs/wiki/02-build-and-release.md](file://docs/wiki/02-build-and-release.md)
- [docs/wiki/01-directory-map.md](file://docs/wiki/01-directory-map.md)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [详细组件分析](#详细组件分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能考量](#性能考量)
8. [故障排查](#故障排查)
9. [结论](#结论)
10. [附录：MSIX 发布前检查清单](#附录msix-发布前检查清单)

## 引言

AgentDock.App 的 MSIX 构建链路不是由 Visual Studio 自动生成项目，而是由项目文件、WindowsAppSDK 工具链和 `scripts/release-msix.ps1` 共同构成。`csproj` 关闭了 MSIX 设计器工具，把打包职责交给 `dotnet publish` 与 `winapp package`；`Package.appxmanifest` 声明应用身份、完整信任能力、执行别名和开机自启动任务；发布脚本把应用与服务全部放入一个自包含布局，显式复制构建期生成的 PRI 资源文件，再完成签名和打包。

理解这条链路时，需要同时看四件事：项目属性、清单能力、运行时启动行为，以及发布脚本对输出文件和证书的依赖。其中最容易在包内失败的是 XAML 反射类型注册、PRI 打包、原生 SQLite 库加载、代理图标路径以及 SelfHost 服务启动条件。本文逐层展开，并提供可定位错误信息的索引。

## 项目结构

MSIX 相关代码集中在以下位置：

| 关注点 | 关键路径 |
|---|---|
| WinUI 应用工程 | `src/AgentDock.App/AgentDock.App.csproj` |
| 清单、标识、扩展 | `src/AgentDock.App/Package.appxmanifest` |
| 启动逻辑 | `src/AgentDock.App/App.xaml.cs` |
| 开机自启动策略 | `src/AgentDock.App/AutostartManager.cs` |
| 快捷方式与打包检测 | `src/AgentDock.App/ShortcutManager.cs` |
| 本地塔台服务工程 | `src/AgentDock.Service/AgentDock.Service.csproj` |
| MSIX 发布脚本 | `scripts/release-msix.ps1` |
| 开发模式开机引导 | `scripts/install-startup.ps1`、`scripts/uninstall-startup.ps1` |
| 开发模式批处理入口 | `Install-Startup.cmd`、`Uninstall-Startup.cmd` |
| 构建文档 | `docs/wiki/02-build-and-release.md` |
| 仓库地图 | `docs/wiki/01-directory-map.md` |

```mermaid
graph TB
    AppProject["WinUI 应用工程<br/>AgentDock.App.csproj"] --> PublishStep["dotnet publish 自包含输出"]
    ServiceProject["ASP.NET Core Web 工程<br/>AgentDock.Service.csproj"] --> PublishStep
    PublishStep --> Layout["发布布局 artifacts\\publish\\App"]
    Layout --> PriCheck["查找 AgentDock.App.pri"]
    PriCheck --> ResourcesPri["复制为 resources.pri"]
    Layout --> Manifest["Package.appxmanifest"]
    Layout --> Assets["Assets 图标与资源"]
    ResourcesPri --> PackageTool["winapp package 打包并签名"]
    Manifest --> PackageTool
    Assets --> PackageTool
    PackageTool --> OutputMsix["artifacts\\AgentDock.msix"]
    PackageTool --> OutputCert["artifacts\\AgentDock.cer"]
```

**图示来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)

**本节来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [docs/wiki/01-directory-map.md:1-110](file://docs/wiki/01-directory-map.md#L1-L110)

## 核心组件

### 应用工程与 MSIX 工具开关

`AgentDock.App.csproj` 是 WinUI 3 桌面应用的主工程。它使用 Windows 平台 .NET 框架目标，启用 WinUI，但关闭了内置的 `Microsoft.WindowsAppSDK` SDK 引用，并把 `WindowsPackageType` 设为 `None`。这是有意选择：应用本身以 `WinExe` 形式运行，而 MSIX 封装由发布阶段的 `winapp package` 完成。

最重要的属性是 `EnableMsixTooling false`。它关闭 MSIX 构建期 IDE 集成和自动清单生成逻辑，避免 MSBuild 在构建阶段误操作清单或重复执行打包流程。因此，清单必须手工维护，打包也必须显式调用发布脚本。

其余关键属性包括：

| 属性 | 作用 | 对签名的影响 |
|---|---|---|
| `OutputType` | `WinExe` 表示图形窗口程序 | 决定 `--exe` 参数应指向 `.exe`，而不是类库 |
| `TargetFramework` | `net11.0-windows10.0.26100.0` | 决定目标机器需要安装相应 WindowsAppSDK 支持集 |
| `TargetPlatformMinVersion` | 最低 Windows 版本 | 低于此版本的系统无法安装 |
| `PublishTrimmed False` | 关闭裁剪 | 保留 XAML 反射所需类型注册 |
| `ApplicationIcon` | 从 `Assets\ArtIcon.ico` 读取图标 | 影响构建期和发行图标的来源 |
| `RuntimeIdentifier` | 按当前处理器生成 `win-x64`、`win-arm64` | 决定发布的原生运行时架构 |

`PublishReadyToRun` 在非 Debug 配置中开启，有助于减少首次冷启动时间；但它不会覆盖 `PublishTrimmed False`，因此仍依赖 XAML 反射类型注册而非裁剪后的类型发现。

```mermaid
flowchart TD
    Start(["解析 csproj"]) --> OutputType{"OutputType 是 WinExe"}
    OutputType -->|是| MsixDisabled{"EnableMsixTooling 是否 false"}
    MsixDisabled -->|是| PackFromNone{"WindowsPackageType 是否为 None"}
    PackFromNone -->|是| UseWinApi["构建产物供 winapp package 打包"]
    MsixDisabled -->|否| DesignTimeWarning["MSIX 设计期行为可能生效"]
    OutputType -->|否| LibraryBuild["作为类库构建"]
```

**图示来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)

**本节来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [docs/wiki/02-build-and-release.md:1-109](file://docs/wiki/02-build-and-release.md#L1-L109)

### 清单中的能力、别名和自启动任务

`Package.appxmanifest` 定义了 MSIX 包的可见面。它的 Identity 是 `AgentDock` / `CN=AgentDock`，版本号是 `1.0.4.0`，与应用工程中的 `1.0.1` 并不相同。这个差异直接影响重装顺序和用户感知：卸载旧包后再次安装时，系统依据 Version 决定是否要求用户确认或升级；两者不一致时需要先手动卸载或更新证书。

清单中的五个扩展点决定了分发渠道、信任边界和用户体验：

| 清单元素 | 取值 | 作用 |
|---|---|---|
| `Capabilities > rescap:runFullTrust` | 打开 | 允许以完整桌面信任级别运行托管进程和服务 |
| `Applications.Application.EntryPoint` | `Windows.FullTrustApplication` | 整个进程获得完整桌面应用程序权限 |
| `uap5:AppExecutionAlias` | `AgentDock.exe` | 可通过命令行别名启动已安装包中的应用 |
| `uap5:StartupTask` | `AgentDockAutostart` | 默认禁用，可在“设置 > 应用 > 启动”中切换 |
| `Properties.Logo` | `Assets\StoreLogo.png` | 商店和包管理器使用的标志位图标 |

`runFullTrust` 是最敏感的能力。它会绕过 UWP 沙盒限制，使应用访问文件系统、网络、COM、命名空间和桌面环境的能力接近传统 Win32 程序。对于 AgentDock 这类需要拉起本地服务和读写工作区的应用，它是必要的；但对分发渠道而言，它意味着用户安装时对应用的信任程度更高，也更容易成为恶意软件伪装的目标。因此，安装包必须由受控管道生成、附带 SHA256 校验和，并通过可信渠道发布。

`AppExecutionAlias` 让普通命令提示符通过 `AgentDock.exe` 直接打开已安装应用，而不需要在 PowerShell `$env:PATH` 中加入绝对路径。打包部署后，该别名会被注册到用户的 WindowsApps 路径。如果图标、菜单项、连接器或其他外部工具用别名定位进程，清单中的 `Alias` 必须与实际引用一致。

`StartupTask` 提供的是“系统级开关”的自启动能力：用户在系统设置中打开或关闭，状态可以被查询，也可以在未开启时主动请求开启。它与 `.lnk` 开机快捷方式的区别在于，前者受 Windows 管理，后者容易被安全软件清理。

```mermaid
stateDiagram-v2
    [*] --> 未安装
    未安装 --> 已安装 : "Add-AppxPackage"
    已安装 --> 自启动可用 : "设置 > 应用 > 启动 打开"
    已安装 --> 自启动禁用 : "未打开（默认）"
    自启动可用 --> 策略禁用 : "组策略限制"
    策略禁用 --> 自启动禁用 : "策略解除"
    自启动禁用 --> 用户禁用 : "用户显式关闭"
    用户禁用 --> 自启动禁用 : "重新启用"
    自启动可用 --> 未安装 : "卸载包"
```

**图示来源**
- [src/AgentDock.App/Package.appxmanifest:1-72](file://src/AgentDock.App/Package.appxmanifest#L1-L72)
- [src/AgentDock.App/AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)

**本节来源**
- [src/AgentDock.App/Package.appxmanifest:1-72](file://src/AgentDock.App/Package.appxmanifest#L1-L72)
- [docs/wiki/01-directory-map.md:1-110](file://docs/wiki/01-directory-map.md#L1-L110)

### 发布脚本的职责

`scripts/release-msix.ps1` 是目前唯一的 MSIX 打包入口。它以 PowerSheLL 5.1 以上语法编写，并在每个步骤中检查退出码。

| 步骤 | 输入 | 操作 | 输出 |
|---|---|---|---|
| 环境变量准备 | PowerShell 控制台 | 关闭遥测和徽标 | 构建日志更紧凑 |
| 发布应用 | `src/AgentDock.App/AgentDock.App.csproj` | 自包含发布 x64，禁用共享编译和 ReadyToRun | `artifacts/publish/App` |
| 发布服务 | `src/AgentDock.Service/AgentDock.Service.csproj` | 自包含发布到 `service/` 子目录 | `artifacts/publish/App/service` |
| 同步清单和图标 | 源工程中的 `Package.appxmanifest` 和 `Assets/*` | 复制到发布布局 | 完整的 manifest 与图片资产 |
| 替换 PRI | `AgentDock.App.pri` | 复制为 `resources.pri` | 包内 XAML 反射和资源候选 |
| 证书处理 | `artifacts/AgentDock.pfx` | 不存在则生成；存在则复用 | `artifacts/AgentDock.cer` |
| 打包签名 | 发布布局和 pfx | `winapp package` 指定 exe、跳过 PRI 重算、写入 pfx | `artifacts/AgentDock.msix` |

需要注意三点。第一，脚本不生成 `*.appxbundle` 或 `*.msixbundle`；它直接生成单架构 `AgentDock.msix`。如果要产出 bundle，需要额外传入多架构输出并改用 bundle 打包选项。第二，`--skip-pri` 与显式复制 `AgentDock.App.pri` 成 `resources.pri` 配合使用，原因是 winapp 默认扫描 PRI 时会丢失 XAML 反射信息。第三，证书只在不存在时生成；同一证书会使同一版本包的文件签名哈希保持稳定，便于缓存和比较。

**本节来源**
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)
- [docs/wiki/02-build-and-release.md:1-109](file://docs/wiki/02-build-and-release.md#L1-L109)

### 开机自启动的两条实现路径

系统中有两个起点负责开机启动，它们的职责必须分开看待。

| 起点 | 运行场景 | 修改位置 | 适用性 |
|---|---|---|---|
| `AutostartManager` | 打包后的 MSIX 应用内部代码 | `src/AgentDock.App/AutostartManager.cs` | 正式安装包 |
| `Install-Startup.cmd` → `scripts/install-startup.ps1` | 开发者工作站上的临时脚本 | `Install-Startup.cmd` 和 `scripts/install-startup.ps1` | 快速调试 |

`AutostartManager` 先判断进程是否处于打包上下文。若 `Package.Current.Id` 成功创建，则认为运行在 MSIX 包内；否则进入开发模式回退。打包模式下它通过 `StartupTask.GetForCurrentPackageAsync()` 查找 `AgentDockAutostart`，并把 Windows 的 `StartupTaskState` 映射为 `Enabled`、`Disabled`、`DisabledByUser` 和 `DisabledByPolicy`。在未打包模式下，`SetEnabledAsync` 会调用 `ShortcutManager.EnsureStartupShortcut()`，在用户登录文件夹下写入带 `--tray` 参数的快捷方式。

这与 `AutostartManager` 的 XML 注释一致：脚本化开机自启动已被应用内逻辑取代，`Install-Startup.cmd` 属于遗留入口。

```mermaid
flowchart TD
    Entry(["启动或设置"]) --> Packaged{"是否运行于 MSIX"}
    Packaged -->|是| FindTask["查找 StartupTask AgentDockAutostart"]
    FindTask --> TaskFound{"任务是否存在"}
    TaskFound -->|否| NotSupported["返回 NotSupported"]
    TaskFound -->|是| Request{"要启用吗"}
    Request -->|否| Disable["调用 Disable 并刷新状态"]
    Request -->|是| Ask["RequestEnableAsync"]
    Disable --> Map["映射为 Disabled"]
    Ask --> Map
    Packaged -->|否| CreateShortcut["写入登录目录 AgentDock.lnk"]
    CreateShortcut --> ShortcutOk{"快捷方式写入成功"}
    ShortcutOk -->|是| ReturnEnabled["返回 Enabled"]
    ShortcutOk -->|否| ReturnDisabled["返回 Disabled"]
    NotSupported --> End(["结束"])
    Map --> End
    ReturnEnabled --> End
    ReturnDisabled --> End
```

**图示来源**
- [src/AgentDock.App/AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [src/AgentDock.App/ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)

**本节来源**
- [src/AgentDock.App/AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [src/AgentDock.App/ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)
- [docs/wiki/01-directory-map.md:1-110](file://docs/wiki/01-directory-map.md#L1-L110)

## 架构总览

MSIX 发布链路由工程定义、清单描述、发布脚本和系统打包工具组成。

```mermaid
sequenceDiagram
    participant Developer as "开发者或 CI"
    participant Script as "release-msix.ps1"
    participant Msbuild as "dotnet 构建引擎"
    participant WasmSdk as "WinAppSDK 工具链"
    participant System as "Windows 打包与证书子系统"
    participant User as "最终用户"

    Developer->>Script: "以发布者、版本、证书密码参数执行"
    Script->>Msbuild: "自包含发布 App 与 Service"
    Msbuild-->>Script: "AgentDock.App.pri 与可执行文件"
    Script->>Script: "复制清单、Assets 与 resources.pri"
    Script->>System: "按需生成 pfx 并导出 cer"
    Script->>System: "winapp package 打包并签名"
    System-->>Script: "AgentDock.msix 与 AgentDock.cer"
    Developer->>User: "上传 msix 与证书"
    User->>System: "安装 .cer 并运行 Add-AppxPackage"
    System-->>User: "注册 FullTrust、别名、StartupTask"
```

**图示来源**
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)
- [src/AgentDock.App/Package.appxmanifest:1-72](file://src/AgentDock.App/Package.appxmanifest#L1-L72)

## 详细组件分析

### 构建链路与 XamlTypeInfo、PRI、XAML T4 的关系

本项目没有使用自定义 XAML T4 模板，也没有单独生成代码后置类的 T4 脚本；XAML 的后置类和 `XamlTypeInfo.g.cs` 由 WinUI SDK 在构建阶段生成。`App.xaml` 只是声明应用资源字典并合并 `Microsoft.UI.Xaml.Controls` 的资源。真正关键的点是 `resources.pri` 中保存的 XAML 类型注册表。

`csproj` 把 XAML 相关资源纳入发布内容，而 `publish -o` 会把构建输出放到 `artifacts/publish/App`。在此目录下，WinAppSDK 会在构建过程中生成 `AgentDock.App.pri`，其中包含 XAML 元数据、资源候选和反射所需类型。发布脚本把它复制为 `resources.pri`，然后以 `--skip-pri` 告诉 `winapp package` 不要重新扫描并丢弃这部分元数据。

如果省略这一步，包能生成，但在某些设备上会出现 XAML 初始化异常，尤其在使用托盘弹窗、动态控件树、XAML 绑定或 `Microsoft.UI.Xaml` 反射类型时。

```mermaid
flowchart TD
    Build["dotnet publish"] --> CodeGen["生成 XamlTypeInfo 类型注册"]
    CodeGen --> GeneratedPri["生成 AgentDock.App.pri"]
    GeneratedPri --> ManualCopy["手动复制为 resources.pri"]
    ManualCopy --> SkipRebuild["winapp package --skip-pri"]
    SkipRebuild --> PackagedPri["资源文件中保留原始 XAML 元数据"]
```

**图示来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [src/AgentDock.App/App.xaml:1-16](file://src/AgentDock.App/App.xaml#L1-L16)
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)

**本节来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)

### 启动、全信令和托盘弹窗的分发影响

`App.OnLaunched` 实现了多条分发生命线：

1. 通过线程本地互斥量 `Local\AgentDock.App` 保证只有一个实例；
2. 已有实例时，向现有的 `EventWaitHandle Local\AgentDock.ShowUI` 发信号并退出；
3. 根据是否由 StartupTask 激活、命令行参数或环境变量决定最小托盘启动；
4. 可选择启动本地 Service；
5. 在开发模式下为打包应用建立桌面快捷方式；
6. 连接 SignalR 客户端，静默失败，由 UI 和托盘弹窗重试。

由于应用使用 `Windows.FullTrustApplication` 和 `runFullTrust`，托盘弹窗、进程间通信、SignalR 客户端和本地服务都不受 UWP 受限进程约束。这对用户体验有利，对安全审计不利：任何通过 `AgentDock.exe` 别名触发的一次注入都可能获得完整信任。建议在防火墙规则中仅放行环回地址，并在服务鉴权中使用令牌机制。

`IsAutostartLaunch` 把三种唤醒方式归为一类：`ExtendedActivationKind.StartupTask`、`--tray`、`--minimized` 以及 `AGENTDOCK_TRAY=1`。这使 `AutostartManager` 启用的开机任务不必强制弹出主界面。

**本节来源**
- [src/AgentDock.App/App.xaml.cs:1-163](file://src/AgentDock.App/App.xaml.cs#L1-L163)
- [src/AgentDock.App/Package.appxmanifest:1-72](file://src/AgentDock.App/Package.appxmanifest#L1-L72)

### 本机安装脚本的开发模式假设

`Install-Startup.cmd` 只有一行，用于在 Windows 控制面板式的脚本入口下调用 PowerShell 脚本。`scripts/install-startup.ps1` 的逻辑是：

1. 优先在 `src\AgentDock.App\bin` 递归查找最新生成的 `AgentDock.App.exe`；
2. 找不到就构建 `AgentDock.slnx`；
3. 把 `AgentDock.lnk` 写入用户登录启动目录；
4. 把工作目录设为仓库根；
5. 若构建失败或最终没有 exe，抛出终止错误。

这意味着该脚本依赖 VS 或 `dotnet build` 能在 `AgentDock.slnx` 上成功生成 App 工程。如果 `src/AgentDock.App/` 下的项目被删除或解决方案名改变，安装脚本不会自行恢复，只会报构建失败或未生成 exe。

`Uninstall-Startup.cmd` 与 `scripts/uninstall-startup.ps1` 只做一件事：删除用户登录目录中的 `AgentDock.lnk`。它们不会影响 `Package.appxmanifest`、`StartupTask`、`AppExecutionAlias` 或安装包状态。这一点非常关键：很多用户认为“卸载开机自启动等于卸载脚本”，实际应该通过 Windows“设置 > 应用 > 启动”关闭 MSIX StartupTask，或使用 `Remove-AppxPackage`。

**本节来源**
- [Install-Startup.cmd:1-2](file://Install-Startup.cmd#L1-L2)
- [Uninstall-Startup.cmd:1-2](file://Uninstall-Startup.cmd#L1-L2)
- [scripts/install-startup.ps1:1-31](file://scripts/install-startup.ps1#L1-L31)
- [scripts/uninstall-startup.ps1:1-10](file://scripts/uninstall-startup.ps1#L1-L10)

### AutostartManager 与 Shell 脚本的职责边界

```mermaid
classDiagram
    class AutostartStatus {
        +NotSupported
        +Enabled
        +Disabled
        +DisabledByUser
        +DisabledByPolicy
    }

    class AutostartManager {
        +string StartupTaskId
        +GetStatusAsync() Task~AutostartStatus~
        +SetEnabledAsync(enabled) Task~AutostartStatus~
        -FindStartupTaskAsync() Task~StartupTask~
        -MapState(state) AutostartStatus
    }

    class ShortcutManager {
        +bool IsPackaged
        +EnsureDesktopShortcut() bool
        +EnsureStartupShortcut() bool
        +RemoveStartupShortcut() void
        +DesktopShortcutExists() bool
        +StartupShortcutExists() bool
    }

    class StartupTask {
        +TaskId string
        +State StartupTaskState
        +RequestEnableAsync() Task~StartupTaskEnableResult~
        +Disable() void
    }

    AutostartManager ..> ShortcutManager : "未打包时回退"
    AutostartManager ..> StartupTask : "打包后查询和控制"
    AutostartManager --> AutostartStatus : "返回状态"
```

**图示来源**
- [src/AgentDock.App/AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [src/AgentDock.App/ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)

职责边界如下：

| 责任 | AutostartManager | scripts/install-startup.ps1 |
|---|---|---|
| 主要使用者 | 应用运行时和设置页 | 开发者或自动化测试脚本 |
| 运行上下文 | 打包应用内 | PowerShell 会话 |
| 持久化方式 | MSIX StartupTask | 用户登录目录 `.lnk` |
| 可取消性 | 系统设置可查看、可读、可请求启用 | 只能删除快捷方式 |
| 错误语义 | 返回明确枚举 | 失败时抛终止异常 |
| 与发布产品关系 | 正式发布功能 | 历史兼容入口 |

**本节来源**
- [src/AgentDock.App/AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [src/AgentDock.App/ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)

## 依赖关系分析

发布脚本同时依赖构建产品和系统工具，形成较清晰的单向链：

```mermaid
graph LR
    Solution["AgentDock.slnx"] --> AppCsproj["AgentDock.App.csproj"]
    Solution --> ServiceCsproj["AgentDock.Service.csproj"]
    AppCsproj --> MsixLib["Microsoft.WindowsAppSDK"]
    AppCsproj --> MsixTooling["Microsoft.WindowsAppSDK.MSIX"]
    ServiceCsproj --> Sqlite["Microsoft.Data.Sqlite"]
    AppCsproj --> Core["AgentDock.Core"]
    ReleaseScript["release-msix.ps1"] --> DotnetPublish["dotnet publish"]
    ReleaseScript --> CopyPri["复制 resources.pri"]
    ReleaseScript --> Winapp["winapp CLI"]
    Winapp --> Certificate["pfx 证书"]
    Certificate --> MsixBundle["AgentDock.msix"]
```

**图示来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [src/AgentDock.Service/AgentDock.Service.csproj:1-18](file://src/AgentDock.Service/AgentDock.Service.csproj#L1-L18)
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)

### 构建链路的输入依赖

| 依赖 | 提供方 | 缺失时的典型现象 |
|---|---|---|
| .NET 11 SDK | dotnet SDK 安装 | `dotnet publish` 找不到目标框架 |
| WindowsAppSDK | NuGet 还原 | WinUI、`winapp`、PRT 等工具不可用 |
| Windows SDK Build Tools | `Microsoft.Windows.SDK.BuildTools` | 清单、资源或 PRI 工具失败 |
| 构建期 PRI | 应用项目第一次构建输出 | 发布脚本抛“缺少 AgentDock.App.pri” |
| 已发布应用和服务二进制 | `dotnet publish` | 输出目录不完整，`--exe` 找不到 exe |
| pfx 证书或密码 | 脚本首次生成或外部导入 | `winapp package` 证书参数失败 |
| `winapp` CLI | WinAppSDK/Microsoft.WindowsAppSDK.MSIX | 打包命令不可用 |
| `Package.appxmanifest` | 发布脚本复制 | `--manifest` 报错 |
| `AgentDockAutostart` 任务 ID | `Package.appxmanifest` | `AutostartManager` 找不到任务并返回 `NotSupported` |
| `AgentDock.exe` 别名 | 清单中的 `uap5:AppExecutionAlias` | 别名调用或图标解析失败 |

### Service 与 SQLite 的原生依赖

`AgentDock.Service.csproj` 引用 `Microsoft.Data.Sqlite`，并基于 ASP.NET Core Web SDK 构建。它在宿主应用自包含发布之后作为独立二进制随包运行。如果应用使用 AOT 或裁剪，SQLite 原生依赖和 EF/存储层的动态类型可能被移除。当前项目在应用侧关闭裁剪，但 Service 工程未关闭裁剪；发布脚本也未对 Service 应用 `PublishTrimmed`。因此，若将来对 Service 启用 Native AOT，应首先验证 SQLite 原生库加载、事件名动态访问、SignalR/MCP 路由类型、`AgentRegistryMonitor` 的文件监视回调、邮箱 Git 命令调用及 JSON 反射反序列化。

**本节来源**
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [src/AgentDock.Service/AgentDock.Service.csproj:1-18](file://src/AgentDock.Service/AgentDock.Service.csproj#L1-L18)
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)

## 性能考量

发布产物约 170MB，主要来自自包含 .NET 运行时和 WindowsAppSDK 运行时。这不是缺点，而是降低目标机依赖成本的方式。

| 优化点 | 当前状态 | 建议 |
|---|---|---|
| ReadyToRun | 非 Debug 开启 | 保留；避免在 WinUI 应用中启用裁剪 |
| 裁剪 | 应用关闭 | 暂时保持关闭，直到静态分析消除所有 XAML 反射路径 |
| 共享编译 | 发布脚本禁用 | 保持 `UseSharedCompilation=false` 以获得稳定缓存隔离 |
| ReadyToRun 缓存 | 发布时 `-nr:false` | 如需提升后续冷启动速度，可在非调试、非 CI 构建中尝试 |
| PRI 重建 | `--skip-pri` | 保持人工复制，避免重新扫描导致 XAML 类型丢失 |
| 服务预编译 | Service 项目未关闭裁剪 | 如需 AOT，必须先单独验证 SQLite 与动态类型 |
| 图标加载 | 托盘使用绝对路径 | 发布布局中的 `Assets\` 路径应在应用内以 `InstalledPath` 计算，而非 `Environment.CurrentDirectory` |
| 自包含体积 | 双运行时 | 如仅面向 x64，保持单一架构 bundle；ARM64 需单独产出 |
| 初次启动服务 | 按需启动 | 已遵循仅在 `RunLocalService` 时拉起的约定 |
| 磁盘 I/O | `ui.log` 追加写入 | 生产包应加日志轮转和异常保护 |
| 证书生成 | 仅首次生成 pfx | 在 CI 中缓存 pfx，减少证书变更引起的增量重建失效 |

## 故障排查

### 按错误消息定位文件

| 错误信息特征 | 优先检查 |
|---|---|
| `DotNetCliToolNotFoundException`、`winapp` 不可见 | `scripts/release-msix.ps1`、`src/AgentDock.App/AgentDock.App.csproj` 中 WinAppSDK 包 |
| `Unable to find executable... AgentDock.App.exe` | 发布输出目录、`--exe` 参数、`dotnet publish` 失败 |
| `missing AgentDock.App.pri` | `src/AgentDock.App/bin` 是否先构建过一次，或清理了构建缓存 |
| `XamlParseException`、XAML 反射失败 | `AgentDock.App.pri` 是否被 `resources.pri` 正确覆盖 |
| `Package.appxmanifest` 不存在 | 发布脚本中的清单复制步骤 |
| Identity、Publisher 与证书不一致 | `src/AgentDock.App/Package.appxmanifest` 和 `winapp cert generate` |
| `StartupTask` 找不到 | 清单中的 `TaskId` 与 `AutostartManager.StartuptaskId` |
| 开机后无托盘窗口 | `App.IsAutostartLaunch`、`AppSettings`、托盘初始化日志 |
| 托盘弹窗空白或图标消失 | 应用当前工作目录是否为 `system32`，图标是否改为 `InstalledPath` |
| 数据库写入失败 | `AgentDock.Service`、`%LOCALAPPDATA%\AgentDock\agentdock.db` 路径和权限 |
| HTTP 健康检查失败 | Service 端口、`Program.cs` 的监听范围和 `LocalServiceLauncher` |
| `WScript.Shell COM 组件不可用` | `ShortcutManager.CreateShortcut`，多见于受限进程 |
| `Create shortcut failed`、`Delete shortcut failed` | `ShortcutManager` 日志和桌面/登录目录写入权限 |

### 常见原因分类

**项目文件问题。** `EnableMsixTooling`、`WindowsPackageType`、`OutputType`、`TargetFramework` 和 `PublishTrimmed` 组合不当会导致构建、打包或运行时初始化失败。更改这些属性后应重新清理 `obj` 和发布布局。

**清单问题。** Identity、Publisher、Version、Executable、EntryPoint、ExecutionAlias、StartupTask、Logo、Resources 任一字段与脚本或运行时期望不一致都会表现为安装失败、别名不可用、开机任务不可见或图标缺失。

**T4/XAML 类型问题。** 本项目由 WinAppSDK 生成 XAML 类型注册，不依赖手工 T4。若未来引入 T4 模板，应确保模板的输出进入构建依赖，且不再与 `--skip-pri` 冲突。

**发布脚本问题。** 证书名称、Publisher、密码、发布架构、输出目录、CLI 工具名或 pri 路径变化都会中断流水线。所有路径都从 `$root` 推导出，修改仓库布局时要一并更新脚本。

**原生库问题。** Service 使用 SQLite 和数据访问层；若未来启用裁剪或 AOT，必须在 Service 工程单独回归 `Microsoft.Data.Sqlite` 原生加载、JSON 类型反射、SignalR/MCP 动态路由和文件系统监控。

### 本机诊断顺序

```mermaid
flowchart TD
    Fail(["打包或运行失败"]) --> WhichStep{"发生在哪一步"}
    WhichStep -->|dotnet publish| CheckDeps["检查 .NET、WinAppSDK 和源码"]
    WhichStep -->|winapp package| CheckPri["检查 AgentDock.App.pri 和 resources.pri"]
    WhichStep -->|Add-AppxPackage| CheckManifest["检查 Identity、Publisher、Version、证书"]
    WhichStep -->|应用启动| CheckTrust["检查 runFullTrust、EntryPoint 和别名"]
    WhichStep -->|开机无响应| CheckAuto["检查 StartupTask 和 AutostartManager"]
    WhichStep -->|服务无响应| CheckService["检查 Health 端点、SQLitE 和端口"]
    CheckDeps --> Log["查看 ui.log、服务日志和构建输出"]
    CheckPri --> Log
    CheckManifest --> Log
    CheckTrust --> Log
    CheckAuto --> Log
    CheckService --> Log
    Log --> Fix(["修复后再执行对应步骤"])
```

**本节来源**
- [scripts/release-msix.ps1:1-99](file://scripts/release-msix.ps1#L1-L99)
- [src/AgentDock.App/AgentDock.App.csproj:1-58](file://src/AgentDock.App/AgentDock.App.csproj#L1-L58)
- [src/AgentDock.App/Package.appxmanifest:1-72](file://src/AgentDock.App/Package.appxmanifest#L1-L72)
- [src/AgentDock.App/AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [src/AgentDock.App/App.xaml.cs:1-163](file://src/AgentDock.App/App.xaml.cs#L1-L163)

## 结论

AgentDock.App 的 MSIX 构建链路由三个环节强耦合：

1. 项目文件只负责定义 WinUI 应用、平台目标和工具依赖，明确关闭 MSIX 设计器工具和裁剪；
2. 清单显式声明完全信任能力、执行别名和默认禁用的开机自启动任务；
3. 发布脚本负责自包含发布、布局组装、pri 资源处理和签名打包。

这种拆分提高了发布确定性，但也要求构建者同时维护 csproj、manifest 和脚本三处信息。最危险的隐患是“可以打包成功但运行时因 XAML 反射、原生库或权限不足而崩溃”。建议把资源复制、证书校验、别名存在性、StartupTask ID、Service 健康和签名哈希校验纳入统一检查清单。

## 附录 MSIX 发布前检查清单

| 检查项 | 位置 | 验证方法 |
|---|---|---|
| 证书 Publisher 与清单一致 | `winapp cert generate --publisher`、`Package.appxmanifest` | 比较 `CN=` 前后缀 |
| 应用证书私钥可信 | CI 密钥库或本机受信任证书存储 | `winapp cert install artifacts/AgentDock.pfx` |
| `Identity.Name`、`Identity.Publisher`、`Identity.Version` | `Package.appxmanifest` | 与上次发布记录对比 |
| 应用工程版本 | `AgentDock.App.csproj` 中的 `Version` | 确认是否与发布标签一致 |
| `runFullTrust` | `Package.appxmanifest` | 确认仍为正式发布需求 |
| `EntryPoint` 为 `Windows.FullTrustApplication` | `Package.appxmanifest` | 确认未退回受限启动 |
| `OutputType` 为 `WinExe` | `AgentDock.App.csproj` | 确认输出是 exe |
| `EnableMsixTooling` 为 `false` | `AgentDock.App.csproj` | 确认不受 IDE 自动行为影响 |
| `WindowsPackageType` 为 `None` | `AgentDock.App.csproj` | 防止中间层提前打包 |
| 执行别名 `AgentDock.exe` | `Package.appxmanifest` | 验证包内别名和调用路径 |
| `StartupTask.TaskId` 为 `AgentDockAutostart` | `Package.appxmanifest`、`AutostartManager` | 两侧字符串必须一致 |
| StartupTask 默认禁用 | `Package.appxmanifest` | 不得默认 `Enabled="true"` |
| 代理图标 | `Package.appxmanifest` 的 Logo、Tile 和 `Assets/AppIcon.ico` | 生成后运行清单资源同步命令 |
| 托盘弹窗资源 | `TrayStatusControl.xaml` 和对应代码 | 在不同 DPI 和主题下截图验证 |
| XAML 反射类型注册 | `AgentDock.App.pri` | 发布时必须复制为 `resources.pri` |
| `PublishTrimmed False` | `AgentDock.App.csproj` | 确保未误改 |
| PRI 替换 | `scripts/release-msix.ps1` | 缺少 pri 时立即失败 |
| `--skip-pri` 传入 | `scripts/release-msix.ps1` | 禁止 winapp 重新扫描 PRI |
| Service 自包含发布 | `services/release-msix.ps1` 的 Service 发布步骤 | 确认位于 `service/` 目录 |
| SQLite 原生库加载 | `AgentDock.Service.csproj`、SQLite 运行时 | 在安装环境中验证健康端点和数据库写入 |
| Trimming 和 Native AOT 不兼容代码 | `AgentDock.Core`、`AgentDock.Service` | 单独对 Service 启用裁剪/AOT 回归 |
| SignalR、MCP、Git 邮件、事件回放 | `AgentDock.Service` 中的工具、广播、事件和存储 | 用 e2e 任务覆盖长轮询与回放 |
| 包大小与架构 | `scripts/release-msix.ps1` 中的 `win-x64` | 多架构应产出 bundle，否则保持一致 |
| 发布输出位置 | `artifacts/AgentDock.msix`、`artifacts/AgentDock.cer` | 核对脚本末尾打印路径 |
| GitHub Release 附件 | `docs/wiki/02-build-and-release.md` | 包含 msix、cer 和 SHA256 校验文件 |
| 开发模式开机入口 | `Install-Startup.cmd`、`Uninstall-Startup.cmd` | 删除后仅影响 `.lnk`，不影响 MSIX |
| 正式版开机入口 | `AutostartManager` | 通过系统设置页面验证 Enable/Disable 状态 |

最后建议把本清单变成 CI 步骤：先校验 manifest 与证书，再校验_PRI 和发布产物，然后安装包、检查健康端点、打开托盘弹窗、验证执行别名和开机自启动，最后输出截图、`ui.log` 和校验和。这样可以在错误进入用户设备之前，把问题定位到 csproj、清单、T4、XAML 元数据或发布脚本的具体一行。