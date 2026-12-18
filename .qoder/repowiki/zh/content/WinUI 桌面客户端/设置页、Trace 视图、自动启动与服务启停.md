# 设置页、Trace 视图、自动启动与服务启停

<cite>
**本文引用的文件 **
- [SettingsPage.xaml.cs](file://src/AgentDock.App/SettingsPage.xaml.cs)
- [AutostartManager.cs](file://src/AgentDock.App/AutostartManager.cs)
- [ShortcutManager.cs](file://src/AgentDock.App/ShortcutManager.cs)
- [LocalServiceLauncher.cs](file://src/AgentDock.App/LocalServiceLauncher.cs)
- [TracePage.xaml.cs](file://src/AgentDock.App/TracePage.xaml.cs)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构与组件关系](#项目结构与组件关系)
3. [核心组件总览](#核心组件总览)
4. [组件详细分析](#组件详细分析)
5. [依赖与调用关系](#依赖与调用关系)
6. [性能与超时特征](#性能与超时特征)
7. [故障排查指南](#故障排查指南)
8. [结论](#结论)

## 引言

本文件面向使用 AgentDock 桌面应用的用户和运维人员，围绕五个紧密相关的运行时模块编写综合说明：

- 设置页把本地配置转换成界面状态，并把用户操作落盘。
- 自动启动管理器在打包环境和开发模式下分别管理开机任务。
- 快捷方式管理器负责桌面和启动文件夹中的 `.lnk` 目标解析。
- 本地服务启动器查找并拉起后台 `AgentDock.Service`，同时写入 `service.log`。
- Trace 页面把任务拓扑渲染成 Canvas 节点图，暴露调度关系和卡住的任务。

这些组件共同决定“开机行为、桌面入口、后台服务和任务可视化”的一致性。

## 项目结构与组件关系

```mermaid
graph TB
    Settings["设置页"]
    Autostart["自动启动管理器"]
    Shortcut["快捷方式管理器"]
    Launcher["本地服务启动器"]
    Trace["Trace 视图"]

    AppSettings["应用设置"]
    ServiceProcess["本地服务进程"]
    LogDirectory["本地数据日志目录"]

    Settings -->|"读取开关"| AppSettings
    Settings -->|"查询和切换自启动"| Autostart
    Autostart -->|"打包检测与快捷方式"| Shortcut
    Settings -->|"创建或移除桌面快捷方式"| Shortcut
    Settings -->|"提示状态"| LogDirectory
    Trace -->|"拉取任务"| ServiceProcess
    Launcher -->|"健康检查与进程控制"| ServiceProcess
    Launcher -->|"输出标准流"| LogDirectory
```

**图表来源 **
- [SettingsPage.xaml.cs:1-200](file://src/AgentDock.App/SettingsPage.xaml.cs#L1-L200)
- [AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)
- [LocalServiceLauncher.cs:1-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L1-L153)
- [TracePage.xaml.cs:1-220](file://src/AgentDock.App/TracePage.xaml.cs#L1-L220)

设置页是交互入口；自动启动管理器和快捷方式管理器构成开机路径；服务启动器提供后台运行态；Trace 页面则通过服务接口呈现调度结果。

## 核心组件总览

| 组件 | 主要职责 | 持久化或系统边界 | 关键反馈位置 |
|---|---|---|---|
| 设置页 | 同步界面、保存开关、触发自启动和本地服务 | 应用设置文件 | InfoBar、状态文本、自动启动状态提示 |
| 自动启动管理器 | 获取或修改开机启动状态 | MSIX 启动任务、启动文件夹 | 枚举状态的中文提示 |
| 快捷方式管理器 | 判断打包环境、创建或删除 `.lnk` | 桌面、系统启动目录、COM 对象 | `ui.log` 写入失败消息 |
| 本地服务启动器 | 定位服务可执行文件、拉取进程、轮询健康端点 | 工作目录、标准输出重定向 | `service.log`、退出码异常 |
| Trace 视图 | 构建层级图、计算坐标、绘制连线与节点 | 内存中的任务集合 | 摘要文字、任务悬停信息 |

**本节来源 **
- [SettingsPage.xaml.cs:1-200](file://src/AgentDock.App/SettingsPage.xaml.cs#L1-L200)
- [AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)
- [LocalServiceLauncher.cs:1-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L1-L153)
- [TracePage.xaml.cs:1-220](file://src/AgentDock.App/TracePage.xaml.cs#L1-L220)

## 组件详细分析

### 设置页

设置页继承自页面控件，持有 `_syncing` 防抖标志和 `_autostartBusy` 自启动保护标志。构造函数创建控件后直接调用同步方法填充界面；异步刷新自启动状态时不阻塞构造过程。

#### 参数和属性映射

| 控件 | 配置字段 | 语义 |
|---|---|---|
| RunServiceToggle | `RunLocalService` | 下次启动时是否拉起本地服务 |
| LaunchWindowToggle | `LaunchMainWindow` | 启动主窗口 |
| AutostartWindowToggle | `LaunchMainWindowOnAutostart` | 开机自启动时是否打开主窗口 |
| DesktopShortcutToggle | `DesktopShortcut` | 是否在桌面创建快捷方式 |
| DataFolderText | 无 | 显示 `%LOCALAPPDATA%\AgentDock` |
| VersionText | 无 | 显示显示版本 |
| AutostartToggle | `Autostart` | 当前生效的自启动状态 |

`SyncFromSettings` 先把 `_syncing` 置为 `true`，然后批量赋值开关、数据目录和版本文本，最后把 `_syncing` 复位并发起异步刷新。这个顺序保证界面一次性进入一致状态。

**本节来源 **
- [SettingsPage.xaml.cs:15-43](file://src/AgentDock.App/SettingsPage.xaml.cs#L15-L43)

#### _syncing 防抖机制

任何以 `_syncing` 开头的判断都用于防止初始化赋值再触发布局事件。具体做法是：

1. 同步赋值前先锁定 `_syncing`。
2. 所有 `Toggled` 处理函数优先返回已锁定的同步上下文。
3. `DesktopShortcutToggle_Toggled` 在回写失败时临时把 `_syncing` 设为 `true` 再改回原值，从而避免 UI 框架的回调再次改写配置。

这个模式只阻止“同步写入循环”，不影响正常的异步刷新；`RefreshAutostartAsync` 也不经过 `_syncing`，因此不会因用户快速点击而丢失自启动状态更新。

#### 各个按钮行为

| 操作 | 写入位置 | 成功反馈 | 失败或取消表现 |
|---|---|---|---|
| 运行本地服务开关 | `AppSettings.Instance.RunLocalService` | Informational 提示下次启动生效 | 无额外错误；开关保持用户选择 |
| 启动主窗口开关 | `AppSettings.Instance.LaunchMainWindow` | 无即时提示 | 无额外错误 |
| 开机启动时打开窗口开关 | `AppSettings.Instance.LaunchMainWindowOnAutostart` | 无即时提示 | 无额外错误 |
| 开机自启动开关 | `AutostartManager.SetEnabledAsync` 和 `AppSettings.Instance.Autostart` | 启用后回写 `Autostart` 并重新显示状态文本 | 捕获异常、恢复 `IsOn`、显示失败文本、恢复启用状态 |
| 桌面快捷方式开关 | `ShortcutManager.EnsureDesktopShortcut` 或 `RemoveDesktopShortcut` | Success 提示创建成功 | Warning 提示查看 `ui.log` 并把开关还原为 `false` |

`ApplyAutostart` 根据 `AutostartStatus` 写出不同提示：

| 状态 | 界面效果 |
|---|---|
| Enabled | 打包环境说明由系统设置管理，未打包环境说明使用了启动文件夹 |
| Disabled | 显示已关闭 |
| DisabledByUser | 提示到系统设置的应用启动项中允许 |
| DisabledByPolicy | 提示被系统策略禁用 |
| NotSupported | 不再支持并禁止开关，提示信息指向不支持场景 |

InfoBar 使用三种严重程度：

| 严重级别 | 含义 | 示例触发条件 |
|---|---|---|
| Informational | 普通提示，例如下一次启动才会改变行为 | 切换本地服务开关 |
| Success | 已成功完成 | 桌面快捷方式创建成功 |
| Warning | 警告，需要关注或查看日志 | 桌面快捷方式创建失败 |
| Error | 用于用户可见的错误；自启动设置异常通过状态文本展示 | 自动启动请求抛出异常时 |

手动关闭 InfoBar 的方式是通过 `StatusInfoBar.IsOpen` 的控制逻辑；实现中每次显示新消息时会重新打开通知条，以便把最近一次操作作为当前提示。若要保留历史多条提示，应显式复用已有实例并追加内容。

**本节来源 **
- [SettingsPage.xaml.cs:44-95](file://src/AgentDock.App/SettingsPage.xaml.cs#L44-L95)
- [SettingsPage.xaml.cs:96-160](file://src/AgentDock.App/SettingsPage.xaml.cs#L96-L160)
- [SettingsPage.xaml.cs:161-232](file://src/AgentDock.App/SettingsPage.xaml.cs#L161-L232)

#### 打开数据和日志目录

两个按钮最终都调用 `GetDataDirectory()`，其结果为：

```
%LOCALAPPDATA%\AgentDock
```

`OpenLogFileButton_Click` 虽然名为“打开日志”，但当前实现同样指向该数据目录。若需要分开查看 `service.log` 和 `ui.log`，应在按钮事件中追加文件名过滤或文件浏览器导航。

**本节来源 **
- [SettingsPage.xaml.cs:200-232](file://src/AgentDock.App/SettingsPage.xaml.cs#L200-L232)

### 自动启动管理器

该组件对外提供两种操作：查询状态和执行启用或禁用请求，并通过内部状态映射统一封装 Windows 启动任务。

#### 五种启动状态

| 枚举值 | 适用场景 |
|---|---|
| NotSupported | 无法在当前包环境下找到匹配的启动任务 |
| Enabled | 已启用或被策略启用 |
| Disabled | 默认禁用或未建立启动项 |
| DisabledByUser | 用户在系统设置中关闭了 AgentDock |
| DisabledByPolicy | 企业策略强制禁用自启动 |

#### 状态查询流程

```mermaid
flowchart TD
    Start["查询自启动状态"] --> Packaged{"是否打包运行"}
    Packaged -->|是| FindTask["读取当前包的启动任务"]
    FindTask --> Found{"任务存在吗"}
    Found -->|否| NotSupported["返回 NotSupported"]
    Found -->|是| Map["映射 Windows 启动任务状态"]
    Map --> EnabledPolicy{"是否为 Enabled<br/>或 EnabledByPolicy"}
    EnabledPolicy -->|是| ReturnEnabled["返回 Enabled"]
    EnabledPolicy -->|否| ReturnMapped["返回映射后的状态"]
    Packaged -->|否| CheckStartup{"启动文件夹存在 AgentDock.lnk 吗"}
    CheckStartup -->|是| DevEnabled["返回 Enabled"]
    CheckStartup -->|否| DevDisabled["返回 Disabled"]
```

**图表来源 **
- [AutostartManager.cs:34-56](file://src/AgentDock.App/AutostartManager.cs#L34-L56)

`GetStatusAsync` 的关键区别在于：

- 打包环境中通过 `StartupTask.GetForCurrentPackageAsync` 查找 `AgentDockAutostart`。
- 未打包开发模式直接检查启动文件夹中的快捷方式。
- 内部查找会吞掉异常并返回空，因此权限不足、包标识变化等问题只会表现为 `NotSupported`。

#### 启用或禁用流程

```mermaid
sequenceDiagram
    participant Page as "设置页"
    participant Auto as "自动启动管理器"
    participant Package as "Windows 启动任务"
    participant Shortcut as "快捷方式管理器"

    Page->>Auto: SetEnabledAsync(希望启用的布尔值)
    Alt 非打包环境且希望启用
        Auto->>Shortcut: EnsureStartupShortcut()
        Shortcut-->>Auto: 是否成功
        Auto-->>Page: Enabled 或 Disabled
    else 非打包环境且希望禁用
        Auto->>Shortcut: RemoveStartupShortcut()
        Auto-->>Page: Disabled
    else 打包环境
        Auto->>Package: 查找启动任务
        Package-->>Auto: 任务或空
        alt 任务为空
            Auto-->>Page: NotSupported
        else 已经启用或策略启用
            Auto-->>Page: 映射后的 Enabled
        else 启用分支
            Auto->>Package: RequestEnableAsync()
            Package-->>Auto: RequestResult
            Auto-->>Page: 映射后的结果
        else 禁用分支
            Auto->>Package: Disable()
            Auto->>Package: 再次查询
            Auto-->>Page: Disabled 或映射状态
        end
    end
```

**图表来源 **
- [AutostartManager.cs:58-104](file://src/AgentDock.App/AutostartManager.cs#L58-L104)

`SetEnabledAsync` 的重要语义包括：

- 启用时若任务已是 `Enabled` 或 `EnabledByPolicy`，立即返回对应映射状态，避免不必要的权限请求。
- 真正执行 `RequestEnableAsync` 可能需要用户确认或管理员权限。
- 禁用时对 `Enabled` 调用 `Disable`，随后再次查询以确定真实结果。
- `MapState` 把 `EnabledByPolicy` 视为已启用，因为此时用户不可自行关闭。

#### 管理员权限、系统策略和用户禁用的差异

| 现象 | 根源 | 建议动作 |
|---|---|---|
| `NotSupported` | 找不到 `AgentDockAutostart` 启动任务 | 检查 MSIX 清单、包标识或安装方式 |
| `EnabledByPolicy` → `Enabled` | 企业策略启用 | 策略由域或设备管理系统控制 |
| `DisabledByUser` | 用户在系统设置中拒绝 AgentDock | 到“设置 > 应用 > 启动”重新允许 |
| `DisabledByPolicy` | 组策略或 MAM 禁用 | 联系管理员解除策略 |
| `Disabled` | 正常关闭或未建立启动项 | 如需开机启动再启用一次 |

**本节来源 **
- [AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)

### 快捷方式管理器

快捷方式管理器是打包环境与开发环境的桥接层。它的目标不是固定某个路径，而是先回答“从哪里启动”，再据此生成快捷方式。

#### 打包检测

`IsPackaged` 缓存对 `Package.Current.Id` 的一次访问结果；访问失败说明没有包上下文，视为开发模式。缓存可以重复使用，避免每次判断都尝试访问打包 API。

#### 路径与目标解析规则

```mermaid
flowchart TD
    Resolve["解析快捷方式目标"] --> IsPackaged{"是否打包"}
    IsPackaged -->|是| IconPath["从安装目录读取图标"]
    IconPath --> AliasExists{"WindowsApps 别名存在吗"}
    AliasExists -->|是| UseAlias["使用 %LOCALAPPDATA%\\Microsoft\\WindowsApps\\AgentDock.exe"]
    AliasExists -->|否| UseAUMID["使用 explorer.exe shell:AppsFolder\\{AUMID}"]
    IsPackaged -->|否| DevExe["直接使用进程路径或构建目录下的 exe"]
    DevExe --> Tray{"是否需要托盘参数"}
    Tray -->|是| AddTray["添加 --tray 参数"]
    Tray -->|否| NoArgs["不带命令行参数"]
```

**图表来源 **
- [ShortcutManager.cs:117-155](file://src/AgentDesk.App/ShortcutManager.cs#L117-L155)

重要规则如下：

| 参数 | 桌面快捷方式 | 启动文件夹快捷方式 |
|---|---|---|
| 目标 | 应用别名、AUMID 或开发 exe | 同桌面规则 |
| 参数 | 空 | 打包时为 AUMID，未打包时为 `--tray` |
| 工作目录 | 未设置 | 开发模式下设置为 exe 所在目录 |
| 用途 | 用户手动双击 | 开机静默驻留托盘 |

`ResolveTarget` 的优先级为：

1. 打包环境：`%LOCALAPPDATA%\Microsoft\WindowsApps\AgentDock.exe` 存在时优先使用。
2. 打包环境失败时回退到 `explorer.exe shell:AppsFolder\{AUMID}`。
3. 开发环境使用 `Environment.ProcessPath`，不可用时退回 `AgentDock.App.exe`。

`CreateShortcut` 依赖 `WScript.Shell` COM。如果该组件不可用或用户没有文件写入权限，会抛出异常并被 `EnsureShortcut` 捕获，转为 `false`，同时写入 `ui.log`。

#### 删除失败的行为

`RemoveShortcut` 只在文件存在时尝试删除，捕获异常后仅写入 `ui.log`，不会向上抛出。这降低了卸载或切换设置对应用崩溃的影响。

**本节来源 **
- [ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)

### 本地服务启动器

服务启动器承担“发现服务、启动进程、等待就绪、收集日志”的职责。它不依赖系统服务注册表，而是以子进程方式托管 `AgentDock.Service`。

#### 健康检查与生命周期

```mermaid
flowchart TD
    Start["EnsureRunningAsync"] --> HealthCheck{"GET 127.0.0.1:18765/health 成功吗"}
    HealthCheck -->|是| ReturnRunning["返回：服务已在运行"]
    HealthCheck -->|否| FindExe["按优先级查找服务可执行文件"]
    FindExe --> Found{"找到 exe 或 dll 吗"}
    Found -->|否| ThrowNotFound["抛出找不到服务的异常"]
    Found -->|是| BuildStart["构建 ProcessStartInfo"]
    BuildStart --> ExeType{"扩展名是 exe 吗"}
    ExeType -->|是| DirectStart["直接启动服务"]
    ExeType -->|否| DotnetStart["通过 dotnet 加载 dll"]
    DirectStart --> Subscribe["订阅标准输出和标准错误"]
    DotnetStart --> Subscribe
    Subscribe --> Poll["每 250 毫秒轮询健康状态"]
    Poll --> ExitEarly{"HasExited 提前结束吗"}
    ExitEarly -->|是| ThrowExitCode["抛出带 ExitCode 的异常"]
    ExitEarly -->|否| HealthAgain{"健康检查通过吗"}
    HealthAgain -->|是| Ready["服务已就绪"]
    HealthAgain -->|否| Timeout{"超过 30 秒吗"}
    Timeout -->|否| Poll
    Timeout -->|是| ThrowTimeout["抛出 30 秒超时异常"]
```

**图表来源 **
- [LocalServiceLauncher.cs:18-96](file://src/AgentDock.App/LocalServiceLauncher.cs#L18-L96)

#### 可执行文件查找顺序

| 优先级 | 路径规则 | 用途 |
|---|---|---|
| 1 | 环境变量 `AGENTDOCK_SERVICE_DLL`，且文件存在 | 外部调试或测试接管 |
| 2 | `BaseDirectory\AgentDock.Service.exe` | 发布包内自包含服务 |
| 3 | `BaseDirectory\service\AgentDock.Service.exe` | 分层部署时的服务目录 |
| 4 | `BaseDirectory\AgentDock.Service.dll` | 开发输出的相对 DLL |
| 5 | 向上遍历根目录，遇到 `AgentDock.slnx` 后检查 Debug 和 Release 的 `net11.0` 输出 | 解决方案级开发环境 |

若全部未命中，`EnsureRunningAsync` 抛出 `FileNotFoundException`，提示用户构建解决方案或运行发布脚本。

#### 日志与异常时机

| 异常情况 | 触发条件 | 影响 |
|---|---|---|
| `FileNotFoundException` | 找不到服务可执行文件或 dll | 无法启动本地服务，上游通常表现为本地服务不可用 |
| `InvalidOperationException` | 服务在健康检查前退出 | 附带 `ExitCode`，适合判断进程崩溃原因 |
| `TimeoutException` | 30 秒内 `http://127.0.0.1:18765/health` 始终未成功 | 视为启动失败 |
| `OperationCanceledException` | 外部传入的取消令牌已取消 | 轮询循环主动退出 |
| 端口占用 | 后端服务启动后立即失败 | 日志写入 `service.log`，但仍可能报超时 |
| 标准输出缺失 | 服务进程没有产生可识别的行 | `WriteLog` 跳过空行，不产生无效日志 |

`IsHealthyAsync` 使用 1 秒超时的 HTTP 客户端，只对 `HttpRequestException` 和 `TaskCanceledException` 做宽容处理；其他网络异常也会被视为未就绪。

**本节来源 **
- [LocalServiceLauncher.cs:1-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L1-L153)

### Trace 视图

Trace 页面把任务列表转换为二维布局。它不引入第三方图形库，而是手动计算 `Canvas` 坐标。

#### 布局常量

| 常量 | 数值 | 作用 |
|---|---|---|
| `NodeWidth` | 200 | 单个任务卡片宽度 |
| `NodeHeight` | 78 | 单个任务卡片高度 |
| `HorizontalGap` | 24 | 相邻节点的水平间距 |
| `LayerHeight` | 110 | 相邻层之间的垂直距离 |
| `SlotWidth` | 224 | 每层一个任务占用的水平槽宽 |

`SlotWidth` 是 `NodeWidth + HorizontalGap`，使同级任务形成等距网格。

#### 树形构建算法

```mermaid
flowchart TD
    Load["加载任务"] --> Refresh["刷新代理显示名"]
    Refresh --> Fetch["拉取任务列表"]
    Fetch --> ClearChildren["清空旧画布"]
    ClearChildren --> IndexById["按 Id 索引任务"]
    IndexById --> GroupChildren["按 ParentTaskId 分组"]
    GroupChildren --> SortRoots["按 CreatedAt 排序根任务"]
    SortRoots --> Walk["深度遍历建立 levels 和 visited"]
    Walk --> Deficit["补全未被遍历的任务"]
    Deficit --> Center["按最大层宽度居中每一层"]
    Center --> DrawLines["画父节点底部到子节点顶部连线"]
    DrawLines --> DrawNodes["在每个位置添加节点"]
    DrawNodes --> SizeCanvas["设置 Canvas 宽度和高度"]
```

**图表来源 **
- [TracePage.xaml.cs:88-220](file://src/AgentDock.App/TracePage.xaml.cs#L88-L220)

算法要点：

1. 按 `CreatedAt` 排序，让时间早的任务排在前面。
2. 若 `ParentTaskId` 为空、等于自身或不在任务列表中，当前任务作为根。
3. 其余任务挂到对应父任务的 `childrenOf` 列表。
4. `Walk` 使用 `visited` 防御环状 `ParentTaskId`。
5. 未能通过根到达的任务仍会被追加为第 0 层，确保所有任务可见。
6. 水平方向以整层最大宽度为基准进行左右居中。
7. 连线先于节点绘制，使节点覆盖在线上方。

#### 状态统计和视觉反馈

| 统计字段 | 判定依据 |
|---|---|
| Running | `Running` 或 `Merging` |
| Stuck | `WaitingForInput`、`WaitingForApproval` 或 `Failed` |

卡片左侧颜色条表示状态：

| 状态 | 颜色语义 |
|---|---|
| Running / Merging | 蓝色 |
| Completed / NoChanges | 绿色 |
| WaitingForInput | 黄色 |
| WaitingForApproval / Failed / InvalidCompletion | 红色系 |
| Cancelled | 灰色 |
| 未知 | 中性灰 |

卡住的节点会有加粗边框和警告符号，并在悬浮提示中显示完整错误和父任务 ID。若没有任务，Canvas 会被显式设为 0×0 宽高并将可视性设为隐藏。

**本节来源 **
- [TracePage.xaml.cs:1-220](file://src/AgentDock.App/TracePage.xaml.cs#L1-L220)
- [TracePage.xaml.cs:221-447](file://src/AgentDock.App/TracePage.xaml.cs#L221-L447)

## 依赖与调用关系

```mermaid
classDiagram
    class SettingsPage {
        -bool _syncing
        -bool _autostartBusy
        -AutostartStatus _autostartStatus
        +SyncFromSettings()
        +RefreshAutostartAsync()
        +ApplyAutostart(status)
        +DesktopShortcutToggle_Toggled(sender, e)
        +AutostartToggle_Toggled(sender, e)
    }

    class AutostartManager {
        +StartupTaskId
        +GetStatusAsync() AutostartStatus
        +SetEnabledAsync(enabled) AutostartStatus
        -FindStartupTaskAsync() StartupTask
        -MapState(state) AutostartStatus
    }

    class ShortcutManager {
        +IsPackaged
        +DesktopShortcutPath
        +StartupShortcutPath
        +EnsureDesktopShortcut() bool
        +EnsureStartupShortcut() bool
        +RemoveDesktopShortcut() void
        +RemoveStartupShortcut() void
        -ResolveTarget(includeTrayArgument)
        -CreateShortcut(path, target, arguments, icon, workDir)
    }

    class LocalServiceLauncher {
        +EnsureRunningAsync(cancellationToken) Task
        -IsHealthyAsync(cancellationToken) bool
        -FindServiceExecutable() string
        -WriteLog(line) void
    }

    class TracePage {
        -AgentDockClient _client
        +LoadAsync() Task
        +Rebuild(tasks) void
        +AddNode(task, x, y) void
        +IsStuck(task) bool
    }

    SettingsPage --> AutostartManager : "查询和修改状态"
    SettingsPage --> ShortcutManager : "创建和删除快捷方式"
    SettingsPage --> LocalServiceLauncher : "间接管理本地服务"
    AutostartManager --> ShortcutManager : "开发模式启动目录"
    TracePage --> LocalServiceLauncher : "共享本地服务运行环境"
```

**图表来源 **
- [SettingsPage.xaml.cs:1-200](file://src/AgentDock.App/SettingsPage.xaml.cs#L1-L200)
- [AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)
- [LocalServiceLauncher.cs:1-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L1-L153)
- [TracePage.xaml.cs:1-220](file://src/AgentDock.App/TracePage.xaml.cs#L1-L220)

依赖方向清晰：设置页处于上层交互面，自动启动管理器和快捷方式管理器位于中间平台抽象层，服务启动器和 Trace 页面分别关注进程管理和任务可视化。

## 性能与超时特征

| 区域 | 行为 | 对用户的影响 |
|---|---|---|
| 设置页同步 | 单次构造串行设置开关 | 不会多次触发保存回调 |
| 自动启动查询 | 异步刷新，失败时保留可用状态 | 网络或权限问题不会锁死页面 |
| 快捷方式创建 | COM 创建失败后降级返回 false | 快速回到设置界面，不崩溃 |
| 服务健康检查 | 每 250 毫秒一次，HTTP 客户端 1 秒超时 | 启动较慢的服务仍可被检测，但最久约 30 秒 |
| 服务轮询 | 最多等待 30 秒 | 过长等待会统一报告超时 |
| Trace 视图 | 刷新时禁用按钮并清空旧画布 | 频繁刷新不会叠加多个布局任务 |

`_loading` 标志防止 `LoadAsync` 并发重建同一布局；`_syncing` 防止设置页同步阶段误触发用户事件；`_autostartBusy` 防止重复调用自启动 API。

## 故障排查指南

以下问题均对应实际代码分支。可按“现象 → 源码路径 → 验证命令”的路径排查。

### 开机自启动显示 NotSupported

**原因：** 打包环境没有找到 `AgentDockAutostart` 启动任务，或者 `GetForCurrentPackageAsync` 内部捕获异常后返回空。

**相关代码：**

- [AutostartManager.cs:34-56](file://src/AgentDock.App/AutostartManager.cs#L34-L56)
- [AutostartManager.cs:84-101](file://src/AgentDock.App/AutostartManager.cs#L84-L101)

**验证步骤：**

1. 确认应用以 MSIX 包方式运行。
2. 打开“设置 > 应用 > 启动”，查看是否有 AgentDock。
3. 在包清单中确认启动任务 ID。
4. 未打包模式下该字段不会出现；此时应检查 `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\AgentDock.lnk`。

### 开启后马上变为 Disabled

**原因：** 用户或策略拒绝了 `RequestEnableAsync`，或者禁用调用后第二次查询仍未保留 `Enabled` 状态。

**相关代码：**

- [AutoststartManager.cs:58-104](file://src/AgentDock.App/AutostartManager.cs#L58-L104)
- [SettingsPage.xaml.cs:124-160](file://src/AgentDock.App/SettingsPage.xaml.cs#L124-L160)

**验证步骤：**

1. 观察状态文本是否出现 `DisabledByUser` 或 `DisabledByPolicy`。
2. 重新进入“设置 > 应用 > 启动”手动开启。
3. 若为企业设备，请让管理员确认相关策略。

### 桌面快捷方式找不到

**原因：** `ResolveTarget` 生成的目标不可执行、`CreateShortcut` 抛异常、或 WindowsApps 别名尚未创建。

**相关代码：**

- [ShortcutManager.cs:83-108](file://src/AgentDock.App/ShortcutManager.cs#L83-L108)
- [ShortcutManager.cs:117-188](file://src/AgentDock.App/ShortcutManager.cs#L117-L188)

**验证步骤：**

1. 检查桌面是否存在 `AgentDock.lnk`。
2. 查看 `%LOCALAPPDATA%\AgentDock\ui.log` 中的创建失败记录。
3. 检查 `%LOCALAPPDATA%\Microsoft\WindowsApps\AgentDock.exe` 是否存在。
4. 在未打包模式下确认 exe 仍在构建目录中。

### 开机残留脚本

**原因：** 新版自动启动已由 `AutostartManager` 和 `ShortcutManager` 接管；旧的 `Install-Startup.cmd`、`uninstall-startup.ps1` 属于历史脚本，不应再使用。

**相关代码注释与命名表明：**

- [AutostartManager.cs:20-25](file://src/AgentDock.App/AutostartManager.cs#L20-L25)
- [scripts/install-startup.ps1](file://scripts/install-startup.ps1)
- [scripts/uninstall-startup.ps1](file://scripts/uninstall-startup.ps1)

**清理建议：**

1. 检查启动目录是否仍有自定义 `.cmd` 或 `.ps1`。
2. 若已启用“启动文件夹”方案，可通过 `AutostartManager.SetEnabledAsync(false)` 触发删除。
3. 手动确认 `AgentDock.lnk` 已被移除。

### 本地服务 30 秒超时

**原因：** 服务可执行文件缺失、端口占用导致进程退出、或者 `net11.0` 输出目录不存在。

**相关代码：**

- [LocalServiceLauncher.cs:18-96](file://src/AgentDock.App/LocalServiceLauncher.cs#L18-L96)
- [LocalServiceLauncher.cs:98-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L98-L153)

**验证步骤：**

1. 确认 `AgentDock.Service.exe` 或 `AgentDock.Service.dll` 存在于预期目录。
2. 若使用开发模式，确认 `src\AgentDock.Service\bin\Debug\net11.0` 或 `Release\net11.0` 已生成。
3. 检查 `service.log` 是否报端口 `18765` 被占用。
4. 若有残留服务进程，请先结束该进程后再重试。
5. 使用环境变量 `AGENTDOCK_SERVICE_DLL` 临时指定可运行 DLL 以隔离路径问题。

### service.log 报端口被占用

**原因：** 上一个服务进程未退出或端口仍在 TIME_WAIT 状态，导致新的服务进程启动后立即失败。

**相关代码：**

- [LocalServiceLauncher.cs:66-96](file://src/AgentDock.App/LocalServiceLauncher.cs#L66-L96)
- [LocalServiceLauncher.cs:135-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L135-L153)

**验证步骤：**

1. 查看 `service.log` 中的具体错误。
2. 终止仍在运行的 AgentDock 服务进程。
3. 重启应用并观察 `EnsureRunningAsync` 是否能在 30 秒内获得健康响应。
4. 若服务在等待期内退出，异常会携带 `ExitCode`。

### Trace 视图只显示一行

**原因：**

- 任务列表为空，Canvas 被设置为 0 宽高。
- 所有任务只有单根节点，没有父子层级。
- `MaxLines` 设置限制标题只显示一行，超出部分省略。
- 汇总文本只显示总数、运行数和卡住数。

**相关代码：**

- [TracePage.xaml.cs:88-122](file://src/AgentDock.App/TracePage.xaml.cs#L88-L122)
- [TracePage.xaml.cs:123-220](file://src/AgentDock.App/TracePage.xaml.cs#L123-L220)
- [TracePage.xaml.cs:360-390](file://src/AgentDock.App/TracePage.xaml.cs#L360-L390)

**验证步骤：**

1. 点击右上角“刷新”。
2. 查看顶部摘要是否显示多于一个任务。
3. 检查任务是否存在 `ParentTaskId` 且指向已有任务。
4. 悬停卡片查看详细提示，确认 `AssignedAgentId` 和父任务关系。
5. 检查本地服务是否正常运行，否则 `LoadAsync` 会把画布折叠并给出读取失败提示。

### Trace 视图布局错位

**原因：**

- 任务数量较少时整层宽度小于最大层宽度。
- 缺少 `Position` 的任务不会被绘制或连线。
- 根节点之间水平居中，而不是各自紧贴左上角。
- 父任务缺失或成环时，子任务被降为第 0 层根。

**相关代码：**

- [TracePage.xaml.cs:150-220](file://src/AgentDock.App/TracePage.xaml.cs#L150-L220)
- [TracePage.xaml.cs:200-216](file://src/AgentDock.App/TracePage.xaml.cs#L200-L216)

**验证步骤：**

1. 先检查 `maxLevelWidth` 和 `maxDepth` 是否由有效 `levels` 计算。
2. 确认每个任务都能从 `byId` 和 `positions` 查得。
3. 如果任务只有单根，横向居中符合设计；若需紧凑布局，应调整 `HorizontalGap` 或改用网格面板。
4. 检查 `ParentTaskId` 是否指向存在的父任务；成环会被 `visited` 拦截并按根补齐。

## 结论

设置页、自动启动管理器、快捷方式管理器、本地服务启动器和 Trace 视图构成了 AgentDock 桌面端的运行基线：

- 设置页负责把用户的偏好写成应用设置，并通过 `InfoBar` 与状态文本给出明确反馈。
- 自动启动管理器区分打包环境与开发环境，把 Windows 启动任务的状态统一映射为用户可读的五个状态。
- 快捷方式管理器以包标识为分界点，确保目标能在新建、删除和开机场景中可靠解析。
- 本地服务启动器通过健康检查、超时控制和标准输出重定向，把服务生命周期与日志写入解耦。
- Trace 视图以确定性布局算法呈现任务委派图，并突出运行中与卡住任务。

排查时应优先定位三个文件：`%LOCALAPPDATA%\AgentDock\ui.log`、`%LOCALAPPDATA%\AgentDock\service.log`，以及系统“设置 > 应用 > 启动”的真实状态。它们覆盖了权限、策略、路径、端口和任务引用等常见失败点。