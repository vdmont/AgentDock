# WinUI 桌面客户端

<cite>
**本文引用的文件**   
- [App.xaml.cs](file://src/AgentDock.App/App.xaml.cs)
- [MainWindow.xaml.cs](file://src/AgentDock.App/MainWindow.xaml.cs)
- [MainPage.xaml.cs](file://src/AgentDock.App/MainPage.xaml.cs)
- [SettingsPage.xaml.cs](file://src/AgentDock.App/SettingsPage.xaml.cs)
- [TracePage.xaml.cs](file://src/AgentDock.App/TracePage.xaml.cs)
- [TrayFlyoutWindow.cs](file://src/AgentDock.App/TrayFlyoutWindow.cs)
- [TrayStatusControl.xaml.cs](file://src/AgentDock.App/TrayStatusControl.xaml.cs)
- [AgentIconCache.cs](file://src/AgentDock.App/AgentIconCache.cs)
- [AgentViewModel.cs](file://src/AgentDock.App/AgentViewModel.cs)
- [AppSettings.cs](file://src/AgentDock.App/AppSettings.cs)
- [LocalServiceLauncher.cs](file://src/AgentDock.App/LocalServiceLauncher.cs)
- [AutostartManager.cs](file://src/AgentDock.App/AutostartManager.cs)
- [ShortcutManager.cs](file://src/AgentDock.App/ShortcutManager.cs)
- [Install-Startup.cmd](file://Install-Startup.cmd)
- [Uninstall-Startup.cmd](file://Uninstall-Startup.cmd)
- [scripts/install-startup.ps1](file://scripts/install-startup.ps1)
- [scripts/uninstall-startup.ps1](file://scripts/uninstall-startup.ps1)
- [scripts/start-agentdock.ps1](file://scripts/start-agentdock.ps1)
</cite>

## 目录

1. [介绍](#介绍)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [关键组件详解](#关键组件详解)
6. [依赖关系分析](#依赖关系分析)
7. [性能与体验特性](#性能与体验特性)
8. [故障排查](#故障排查)
9. [结论](#结论)

## 介绍

WinUI 3 桌面客户端是 AgentDock 的多 Agent 调度中枢的人机界面。它的职责不是直接执行 AI Agent，而是：

- 保证进程只运行一个实例，并能在已有实例运行时把新请求转为“显示主窗口”。
- 可选地启动 `AgentDock.Service`，建立 SignalR 通道，订阅 `/hubs/agentdock`。
- 在主窗口中展示 Agent 列表、颜色状态、SVG 角标和实时消息。
- 在设置页中管理本地服务开关、开机自启动、桌面快捷方式和日志位置。
- 在 Trace 页面展示任务的调用拓扑图。
- 通过托盘图标提供独立悬浮面板，不依赖系统 Flyout 定位模型。
- 缓存远程或本地 Agent 图标，支持 http、https、file URL 及 SVG 回退。
- 用 MSIX StartupTask 或在开发模式下使用启动文件夹快捷方式实现开机驻留。

它适合已经了解如何构建解决方案的桌面用户和运维人员，也适合作为二次开发的扩展参考。

## 项目结构

客户端主要位于 `src/AgentDock.App`，可划分为五层：

| 层次 | 典型文件 | 责任 |
|---|---|---|
| 应用生命周期 | [App.xaml.cs](file://src/AgentDock.App/App.xaml.cs) | 单实例 Mutex、开机自启动判定、Show UI 跨进程通知、SignalR 初始化、`ui.log` |
| 顶层窗口 | [MainWindow.xaml.cs](file://src/AgentDock.App/MainWindow.xaml.cs) | 托盘、标题栏、隐藏策略、菜单、主内容导航 |
| 页面 | [MainPage.xaml.cs](file://src/AgentDock.App/MainPage.xaml.cs)、[SettingsPage.xaml.cs](file://src/AgentDock.App/SettingsPage.xaml.cs)、[TracePage.xaml.cs](file://src/AgentDock.App/TracePage.xaml.cs) | Agent 监控、应用设置、任务拓扑 |
| 托盘浮层 | [TrayFlyoutWindow.cs](file://src/AgentDock.App/TrayFlyoutWindow.cs)、[TrayStatusControl.xaml.cs](file://src/AgentDock.App/TrayStatusControl.xaml.cs) | 无边框圆角窗体、DWM 外观、位置动画、关闭策略、Agent 速览 |
| 资源与持久化 | [AgentIconCache.cs](file://src/AgentDock.App/AgentIconCache.cs)、[AppSettings.cs](file://src/AgentDock.App/AppSettings.cs)、[LocalServiceLauncher.cs](file://src/AgentDock.App/LocalServiceLauncher.cs)、[AutostartManager.cs](file://src/AgentDock.App/AutostartManager.cs)、[ShortcutManager.cs](file://src/AgentDock.App/ShortcutManager.cs) | 图标缓存、设置、服务发现、开机项、快捷方式 |

```mermaid
graph TB
    App["App<br/>单实例与启动流程"] --> MainWindow["MainWindow<br/>托盘与宿主窗口"]
    MainWindow --> MainPage["MainPage<br/>Agent 监控"]
    MainWindow --> Tray["TrayFlyoutWindow<br/>托盘浮层"]
    Tray --> TrayStatus["TrayStatusControl<br/>Agent 速览"]
    MainPage --> Settings["SettingsPage<br/>设置"]
    MainPage --> Trace["TracePage<br/>任务拓扑"]
    MainPage --> IconCache["AgentIconCache<br/>图标缓存"]
    MainWindow --> IconCache
    Tray --> IconCache
    App --> Launcher["LocalServiceLauncher<br/>本地服务"]
    Settings --> Autostart["AutostartManager<br/>开机自启动"]
    Settings --> Shortcut["ShortcutManager<br/>快捷方式"]
    MainPage --> Client["AgentDockClient<br/>SignalR 客户端"]
    Tray --> Client
```

**图示来源**   
- [App.xaml.cs:25-114](file://src/AgentDock.App/App.xaml.cs#L25-L114)
- [MainWindow.xaml.cs:14-103](file://src/AgentDock.App/MainWindow.xaml.cs#L14-L103)
- [MainPage.xaml.cs:14-108](file://src/AgentDock.App/MainPage.xaml.cs#L14-L108)
- [TrayFlyoutWindow.cs:45-120](file://src/AgentDock.App/TrayFlyoutWindow.cs#L45-L120)
- [AgentIconCache.cs:11-27](file://src/AgentDock.App/AgentIconCache.cs#L11-L27)
- [AutostartManager.cs:24-50](file://src/AgentDock.App/AutostartManager.cs#L24-L50)

**章节来源**   
- [App.xaml.cs:25-114](file://src/AgentDock.App/App.xaml.cs#L25-L114)
- [MainWindow.xaml.cs:14-103](file://src/AgentDock.App/MainWindow.xaml.cs#L14-L103)

## 核心组件

### 应用入口与单实例控制

`App.OnLaunched` 是客户端的单一入口。它按以下顺序工作：

1. 记录是否打包运行。
2. 获取当前线程的 `DispatcherQueue`，用于跨线程更新界面。
3. 以命名互斥量 `Local\AgentDock.App` 声明独占实例。
4. 若互斥量创建失败，表示已存在实例：向已有实例发送 Show UI 信号后退出。
5. 加载 `settings.json`。
6. 创建 `Local\AgentDock.ShowUI` 等待句柄，并启动后台监听线程。
7. 判断是否为静默启动。
8. 如果设置要求自动拉起本地服务，则尝试确保 `AgentDock.Service` 健康。
9. 创建 `AgentDockClient`、`MainWindow`、激活窗口。
10. 根据开机自启动标志、Show UI 标志和用户设置决定是否隐藏主窗口。
11. 在 MSIX 环境下按需维护桌面快捷方式。
12. 异步连接 SignalR，但不阻塞主启动流程。

其中，开机自启动判定会检查：

- `ExtendedActivationKind.StartupTask`；
- 命令行参数 `--tray` 或 `--minimized`；
- 环境变量 `AGENTDOCK_TRAY=1`。

Show UI 判定还会额外接受 `--show` 和 `AGENTDOCK_SHOW_UI=1`。

跨进程通知的核心逻辑是：第二个实例先打开已有进程的 `Local\AgentDock.ShowUI` 事件并调用 `Set()`；第一个实例则在 `StartShowUiListener` 中由后台线程等待该事件，再通过 `DispatcherQueue.TryEnqueue` 回到 UI 线程调用 `ShowMainWindow`。这种设计让双击开始菜单图标、快捷方式或脚本时，不会出现多进程同时显示窗口。

未捕获异常会被写入 `%LOCALAPPDATA%\AgentDock\ui.log`，而不是直接崩溃。这是排查第一道问题的关键出口。

```mermaid
flowchart TD
    Start(["应用启动"]) --> Mutex["创建 Local\\AgentDock.App 互斥量"]
    Mutex --> NewInstance{"是否首个实例？"}
    NewInstance -->|"否"| Notify["打开 Local\\AgentDock.ShowUI 并 Set()"]
    Notify --> Exit(["退出本进程"])
    NewInstance -->|"是"| LoadSettings["加载 settings.json"]
    LoadSettings --> Listen["注册 Show UI 事件并启动监听线程"]
    Listen --> AutostartCheck{"是否静默启动？"}
    AutostartCheck --> LaunchService{"设置要求启动本地服务？"}
    LaunchService -->|"是"| Service["确保 http://127.0.0.1:18765/health 健康"]
    LaunchService -->|"否"| CreateMainWindow["创建 MainWindow"]
    Service --> CreateMainWindow
    CreateMainWindow --> DecideVisible["结合开机标记与用户设置决定窗口可见性"]
    DecideVisible --> Connect["异步连接 AgentDockClient"]
    Connect --> End(["完成引导"])
```

**图示来源**   
- [App.xaml.cs:25-114](file://src/AgentDock.App/App.xaml.cs#L25-L114)

**章节来源**   
- [App.xaml.cs:12-163](file://src/AgentDock.App/App.xaml.cs#L12-L163)

### 主窗口与托盘集成

`MainWindow` 承担四项职责：

1. 将界面延伸到标题栏，设置 `AgentDock` 标题、图标和固定尺寸。
2. 创建 `TrayFlyoutWindow`，并将托盘图标选中事件转发给其 `Toggle`。
3. 使用 WinUIEx 的 `WindowManager` 启用托盘图标，并提供右键菜单。
4. 取消默认关闭窗口，改为仅隐藏窗口到托盘。

右键菜单暴露三项操作：

| 菜单项 | 行为 |
|---|---|
| 打开 AgentDock | 调用 `ShowMainWindow` |
| 刷新状态 | 调用 `AgentDockClient.RefreshAsync` |
| 退出 | 置 `_allowClose = true` 后调用 `Application.Current.Exit` |

托盘点击选择事件将 `args.Handled` 设为 `true`，避免 WinUIEx 默认的 Flyout，转而打开自定义无边框圆角弹窗。关闭行为上，`Closing` 处理器在不允许真正退出时会取消关闭并隐藏窗口。

托盘浮层的完整呈现、定位、DPI、投影和动画细节由 `TrayFlyoutWindow` 实现，而其中的 Agent 面板内容由 `TrayStatusControl` 实现。

**章节来源**   
- [MainWindow.xaml.cs:14-116](file://src/AgentDock.App/MainWindow.xaml.cs#L14-L116)

### 主界面：Agent 列表与实时进展

`MainPage` 是一个“监控塔台”视图，不再承载任务派发表单。它使用 `AgentDockClient` 的事件模型：

| 事件 | 触发场景 | UI 影响 |
|---|---|---|
| `ConnectionChanged` | SignalR 连接状态变化 | 连接点绿色为“已连接”，灰色为其他状态 |
| `AgentInfoReceived` | 新增或更新 Agent 信息 | 新建 `AgentViewModel` 或更新已有条目 |
| `AgentStateReceived` | Agent 工作态变化 | 更新运行中和色值 |
| `MessageReceived` | 收到跨 Agent 消息 | 在消息面板顶部插入新卡片 |
| `AgentUnregisteredReceived` | Agent 注销 | 从内部字典移除并重建列表 |

列表重建完成后，每个 Agent 都会发起异步图标加载。图标来自 `AgentIconCache.GetAsync(iconUrl)`：

- 没有 `IconUrl` 时保留字母头像。
- 成功下载或找到本地文件后显示图片，隐藏字母头像。
- 成功后去掉背景色块，因为真实图标本身就是头像。
- 目标 Agent 行不存在、最近一次注册的 `IconUrl` 已变更，则放弃本次更新，避免重复或错位的图片替换。

状态角标使用内嵌 SVG 图片，并依据 `AgentStatus` 映射颜色：

| 状态 | 含义 | 角标颜色 |
|---|---|---|
| `Working` | 正在处理 | 蓝色 |
| `Completed` | 已完成 | 绿色 |
| `WaitingForInput` | 等待回答 | 橙色 |
| `AwaitingApproval`、`Error` | 等待审批或出错 | 红色 |
| `Offline` | 离线 | 深灰 |

Agent 名称排序按 `DisplayName`。消息面板最多保留 30 条，超出时从末尾删除，避免界面节点无限增长。

**章节来源**   
- [MainPage.xaml.cs:14-430](file://src/AgentDock.App/MainPage.xaml.cs#L14-L430)
- [AgentViewModel.cs:1-60](file://src/AgentDock.App/AgentViewModel.cs#L1-L60)

### 设置页：本地服务、MSIX 开关与目录管理

`SettingsPage` 负责把 `AppSettings` 字段与控件双向同步。它会显示数据目录路径、版本号，并读取开机自启动状态。

| 设置项 | 持久化键 | 效果 |
|---|---|---|
| 自动运行本地服务 | `runLocalService` | 下次启动时尝试确保 `http://127.0.0.1:18765` 就绪 |
| 正常启动打开主窗口 | `launchMainWindow` | 影响非静默启动时的窗口显示 |
| 开机启动打开主窗口 | `launchMainWindowOnAutostart` | 影响开机静默唤醒后的窗口显示 |
| 维护桌面快捷方式 | `desktopShortcut` | MSIX 下首次运行自动维护，也可手动增减 |
| 开机自启动 | `autostart` | 打包模式映射为 MSIX StartupTask |

本地服务开关只会保存设置，实际服务由 `LocalServiceLauncher.EnsureRunningAsync` 在服务准备阶段和后续连接中负责。

开机自启动有三种能力模型：

```mermaid
flowchart LR
    Environment["环境检测"] --> Packaged{"是否 MSIX 包？"}
    Packaged -->|"是"| Task["StartupTask：AgentDockAutostart"]
    Packaged -->|"否"| Folder["启动文件夹快捷方式：AgentDock.lnk"]
    Task --> Managed["受“设置 > 应用 > 启动”管理"]
    Folder --> Fallback["开发模式回退方案"]
```

**图示来源**   
- [AutostartManager.cs:24-113](file://src/AgentDock.App/AutostartManager.cs#L24-L113)
- [ShortcutManager.cs:10-188](file://src/AgentDock.App/ShortcutManager.cs#L10-L188)

MSIX 环境的限制需要特别说明：

- 只有 MSIX 应用才能访问 `StartupTask` 集合。
- 非打包开发模式不能修改系统 StartupTask。
- 启用 StartupTask 可能弹出用户确认对话框；若被策略禁用则返回 `DisabledByPolicy`。
- `Enable` 后仍显示为用户手动禁用时，会返回 `DisabledByUser`。
- `WScript.Shell` 创建的启动文件夹快捷方式依赖 Windows Script COM 对象；COM 不可用时抛出不兼容错误。
- MSIX 中应用安装路径与开发模式的 `bin` 输出不同，因此快捷方式目标必须走 `AppExecutionAlias`、AUMID `shell:AppsFolder` 或 `ProcessPath`。

桌面快捷方式失败时，界面会将开关撤销成未勾选，并提示查看 `ui.log`。

**章节来源**   
- [SettingsPage.xaml.cs:10-232](file://src/AgentDock.App/SettingsPage.xaml.cs#L10-L232)
- [AppSettings.cs:10-82](file://src/AgentDock.App/AppSettings.cs#L10-L82)
- [AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)

### Trace 页面：任务拓扑与单次刷新保护

`TracePage` 不是单行 Console 输出器。它是按 `ParentTaskId` 构建的层级调度拓扑图：

1. 进入页面后先调用 `RefreshAsync`。
2. 清除上一次加载状态，禁用刷新按钮。
3. 再次调用 `RefreshAsync` 拿最新 Agent 显示名。
4. 拉取任务列表。
5. 计算根任务、父子关系、层级与 DFS 顺序。
6. 防御环状 `ParentTaskId`。
7. 绘制连线，再绘制节点。
8. 卡片左边缘用色带表达任务状态。
9. “卡住”的任务获得加粗边框和警告标记。
10. 超时失败时清空画布，恢复刷新按钮。

任务耗时文本会根据任务是否结束选择不同的表述：排队、运行中、总耗时、失败等。Tooltip 中还展开父任务和错误信息。

日志写入方面，Trace 页面本身只会在加载失败时写一条 `ui.log` 错误；真正的控制台式实时运行日志由 `AgentDockLog` 系列组件产出，通常落到 `ui.log`。

**章节来源**   
- [TracePage.xaml.cs:14-447](file://src/AgentDock.App/TracePage.xaml.cs#L14-L447)

### 托盘浮层：无边框、DWM 圆角、投影、DPI 与关闭策略

`TrayFlyoutWindow` 明确没有复用 WinUI 的 `Flyout`。原因是：

- Flyout 会把弹出框底边钉死在锚定元素上方。
- 自带约 31 DIP 底部投影内边距。
- 容易出现“贴死任务栏”和露出宿主底色黑块。

因此它采用以下组合：

1. 使用 `DesktopAcrylicBackdrop` 作为系统材质背景。
2. 设置 DWM 圆角属性和主题相关的边框颜色。
3. 通过 `WM_NCCALCSIZE` 抹掉标题栏和非客户区计算。
4. 通过 `WM_NcHitTest` 把所有命中测试都当成客户区，避免拖动误触发。
5. 用 `SetWindowPos` 做绝对定位，不使用 MoveWindow 的相对布局。
6. 计算“任务栏上沿 − 12 DIP”，水平居中于光标。
7. 用 `Measure` + 无限高度取得内容期望高度，再用 `AppWindow.Resize` 调整。
8. 用 16 ms 定时器做滑入滑出，开启时使用缓动函数，关闭时使用二次曲线。

关闭策略是轮询：

- 每 40 毫秒检查一次 Esc 是否按下。
- 检查鼠标左键是否按下。
- 取得光标位置，判断是否在窗口的可见矩形内。
- 如果在窗外，则认为应关闭。

去抖方面：

- 托盘单击有 450 毫秒去抖，防止一次物理点击产生多次 `TrayIconSelected`。
- 因点击窗口外关闭后 700 毫秒内不会重新打开。
- 打开后 700 毫秒内忽略“窗口外点击”，否则刚弹出的弹窗会因为这次点击立刻被关闭。

关闭过程还先做滑动动画，动画结束后才真正 `Hide` 并触发 `Closed` 事件。

```mermaid
stateDiagram-v2
    [*] --> 空闲
    空闲 --> 打开动画 : "托盘点击"
    打开动画 --> 已显示 : "达到目标位置"
    已显示 --> 关闭动画 : "Esc、点击窗口外"
    关闭动画 --> 空闲 : "动画结束"
    空闲 --> 空闲 : "450 毫秒内重复点击"
    已显示 --> 已显示 : "内容测量变化后调整尺寸"
```

**图示来源**   
- [TrayFlyoutWindow.cs:45-581](file://src/AgentDock.App/TrayFlyoutWindow.cs#L45-L581)

**章节来源**   
- [TrayFlyoutWindow.cs:1-581](file://src/AgentDock.App/TrayFlyoutWindow.cs#L1-L581)
- [TrayStatusControl.xaml.cs:1-372](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L1-L372)

### Agent 图标缓存：内存缓存、SHA256 文件名与降级

`AgentIconCache` 承担三类任务：

| 功能 | 实现要点 |
|---|---|
| 进程内去重 | `MemoryCache` 使用原始 `iconUrl` 作不区分大小写的键 |
| 并发保护 | `Gate` 是长度为 1 的信号量，第二次并发请求会等待第一次结果 |
| 磁盘缓存 | 下载到 `%LOCALAPPDATA%\AgentDock\icons` |
| URL 解析 | 只接受绝对 URI |
| file 协议 | 仅返回本地存在的文件路径 |
| http/https | 超时 10 秒，非成功状态码视为失败 |
| 文件名 | 对原始 URL 做 UTF-8 字节 SHA256，取前 24 个十六进制字符，加上原扩展名 |
| 无扩展名 | 补充 `.img` |
| 解码优先 | 先用 `BitmapImage` 解码 |
| SVG 回退 | 二进制解码失败后用 `SvgImageSource` 解码 |
| 全部失败 | 返回 `null` |
| 成功缓存 | 写回 `MemoryCache` |

需要注意的是：如果 `Http.Timeout` 或网络请求被取消、服务器返回非成功状态、本地磁盘不可写、文件损坏、`BitmapImage` 和 `SvgImageSource` 都无法解码，缓存中都不会写入这个 URL。因此调用方始终应按“未拿到有效图像源”处理，保持字母头像。

此外，图标 URL 变更后，`MainPage` 和 `TrayStatusControl` 会通过对比 `LatestInfo.IconUrl` 拒绝陈旧更新；这能减少同一图标在不同 Agent 之间错误替换。

```mermaid
flowchart TD
    Request["GetAsync(iconUrl)"] --> Empty{"URL 为空？"}
    Empty -->|"是|Null["返回 null"]
    Empty -->|"否"| MemoryCheck{"内存缓存命中？"}
    MemoryCheck -->|"是"| ReturnCached["返回 ImageSource"]
    MemoryCheck -->|"否"| Gate["等待 Gate"]
    Gate --> DoubleCheck{"双重检查是否已被其他线程缓存？"}
    DoubleCheck -->|"是"| ReleaseAndReturn["释放 Gate 并返回"]
    DoubleCheck -->|"否"| EnsureFile["EnsureLocalFileAsync"]
    EnsureFile --> FileScheme{"是否为 file 协议？"}
    FileScheme -->|"是"| LocalExists{"文件是否存在？"}
    LocalExists -->|"是"| Decode["解码文件"]
    LocalExists -->|"否"| Null
    FileScheme -->|"否"| CacheFile{"缓存文件是否已存在？"}
    CacheFile -->|"是"| Decode
    CacheFile -->|"否"| Download["HTTP GET"]
    Download --> Success{"响应成功？"}
    Success -->|"否"| Null
    Success -->|"是"| WriteLocal["写出到图标缓存目录"]
    WriteLocal --> Decode
    Decode --> Bitmap{"BitmapImage 成功？"}
    Bitmap -->|"是"| CacheImage["缓存 ImageSource"]
    Bitmap -->|"否"| SvgFallback{"SvgImageSource 成功？"}
    SvgFallback -->|"是"| CacheImage
    SvgFallback -->|"否"| ReturnNull["返回 null"]
```

**图示来源**   
- [AgentIconCache.cs:28-139](file://src/AgentDock.App/AgentIconCache.cs#L28-L139)

**章节来源**   
- [AgentIconCache.cs:1-140](file://src/AgentDock.App/AgentIconCache.cs#L1-L140)

### 开机自启动与快捷方式

| 模块 | 用途 | 行为 |
|---|---|---|
| `AutostartManager` | 统一抽象开机自启动 | 打包模式操作 StartupTask；开发模式操作启动文件夹快捷方式 |
| `ShortcutManager` | 快捷方式文件管理 | 查找、创建、删除桌面快捷方式和启动文件夹快捷方式 |
| `Install-Startup.cmd` | 传统入口 | 转发到 `scripts/install-startup.ps1` |
| `scripts/install-startup.ps1` | 旧版开发安装脚本 | 构建或定位 `AgentDock.App.exe`，写入启动文件夹 `AgentDock.lnk` |
| `Uninstall-Startup.cmd` | 传统卸载入口 | 转发到 `scripts/uninstall-startup.ps1` |
| `scripts/uninstall-startup.ps1` | 旧版开发卸载脚本 | 删除启动文件夹快捷方式 |
| `scripts/start-agentdock.ps1` | 调试启动脚本 | 查找或构建 exe，传入可选 `--show` 参数 |

现代客户端的推荐路径是 `AutostartManager`。但 `Install-Startup.cmd`、`Uninstall-Startup.cmd`、`scripts/install-startup.ps1`、`scripts/uninstall-startup.ps1` 仍然保留，用于：

- 面向历史文档的手动开机配置；
- 在没有 MSIX 的环境下快速安装启动文件夹快捷方式；
- 配合 `scripts/start-agentdock.ps1` 进行开发和幂等启动。

需要注意两者的区别：

- 开发安装脚本会把快捷方式的工作目录指向仓库根，而不是 exe 所在目录。
- MSIX 下 `AutostartManager.SetEnabledAsync` 会调用 `RequestEnableAsync`，可能出现需要用户交互的状态。
- 桌面快捷方式在 MSIX 下优先使用 `Microsoft\WindowsApps\AgentDock.exe`，其次使用 AUMID 形式的 `shell:AppsFolder`。
- 开发模式下桌面快捷方式直接指向 `AgentDock.App.exe`。
- `--tray` 只对启动文件夹快捷方式生效，桌面快捷方式不附加该参数。
- 所有快捷方式相关失败都会被追加到 `ui.log`，并对外返回布尔结果。

**章节来源**   
- [AutostartManager.cs:1-113](file://src/AgentDock.App/AutostartManager.cs#L1-L113)
- [ShortcutManager.cs:1-188](file://src/AgentDock.App/ShortcutManager.cs#L1-L188)
- [Install-Startup.cmd:1-2](file://Install-Startup.cmd#L1-L2)
- [Uninstall-Startup.cmd:1-2](file://Uninstall-Startup.cmd#L1-L2)
- [scripts/install-startup.ps1:1-31](file://scripts/install-startup.ps1#L1-L31)
- [scripts/uninstall-startup.ps1:1-10](file://scripts/uninstall-startup.ps1#L1-L10)
- [scripts/start-agentdock.ps1:1-42](file://scripts/start-agentdock.ps1#L1-L42)

## 架构总览

整个 WinUI 客户端处于上层，SignalR 客户端只负责订阅服务推送的数据；Agent 的具体逻辑仍位于服务和适配器层。

```mermaid
sequenceDiagram
    participant User as "用户"
    participant App as "App"
    participant Window as "MainWindow"
    participant Tray as "TrayFlyoutWindow"
    participant Status as "TrayStatusControl"
    participant Page as "MainPage"
    participant Client as "AgentDockClient"
    participant Service as "AgentDock.Service"

    User->>App: 启动或双击图标
    App->>App: 创建 Local\\AgentDock.App 互斥量
    App->>App: 判断 IsAutostartLaunch
    App->>Service: 条件启动并确保 http://127.0.0.1:18765/health 健康
    App->>Client: ConnectAsync
    Client-->>Service: 建立 SignalR 通道
    App->>Window: 创建主窗口
    Window->>Page: 导航到 MainPage
    Window->>Tray: 创建托盘浮层
    Tray->>Status: 创建托盘 Agent 面板
    Page->>Client: 订阅 ConnectionChanged、AgentInfoReceived、AgentStateReceived、MessageReceived
    Status->>Client: 订阅同样一组事件
    Service-->>Client: /hubs/agentdock 推送 Agent 信息
    Client-->>Page: ApplyAgentInfo / ApplyAgentState
    Client-->>Status: ApplyAgentInfo / ApplyAgentState
    Service-->>Client: 推送 AgentMessage
    Client-->>Page: AddMessage 并在面板顶部插入
    User->>Tray: 点击托盘图标
    Tray->>Tray: Toggle 去抖
    Tray->>Tray: 计算任务栏距离与 DPI 位置
    Tray->>Tray: 滑入动画
```

**图示来源**   
- [App.xaml.cs:25-163](file://src/AgentDock.App/App.xaml.cs#L25-L163)
- [MainWindow.xaml.cs:14-116](file://src/AgentDock.App/MainWindow.xaml.cs#L14-L116)
- [MainPage.xaml.cs:36-108](file://src/AgentDock.App/MainPage.xaml.cs#L36-L108)
- [TrayFlyoutWindow.cs:120-241](file://src/AgentDock.App/TrayFlyoutWindow.cs#L120-L241)
- [TrayStatusControl.xaml.cs:33-120](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L33-L120)

## 关键组件详解

### 本地服务启动与 URL 配置

`LocalServiceLauncher` 解决的是“一键启动”问题：客户端不需要用户记住命令，也不需要手动打开服务窗口。

关键约定：

| 项目 | 说明 |
|---|---|
| 健康检查 URL | `http://127.0.0.1:18765/health` |
| 健康客户端超时 | 1 秒 |
| 最大等待时间 | 30 秒 |
| 重试间隔 | 250 毫秒 |
| 服务可执行文件搜索顺序 | `AGENTDOCK_SERVICE_DLL` → `AgentDock.Service.exe` → `service` 子目录下的 `AgentDock.Service.exe` → 同级的 `AgentDock.Service.dll` → 向上查找包含解决方案的工作区路径 |
| 开发 DLL | 通过 `dotnet AgentDock.Service.dll` 启动 |
| 发布可执行文件 | `UseShellExecute = false`，隐藏控制台，直接执行 |
| 标准输出 | 写入 `%LOCALAPPDATA%\AgentDock\service.log` |
| 标准错误 | 同样写入 `service.log` |
| 提前退出 | 抛出 `InvalidOperationException` |
| 超时无健康 | 抛出 `TimeoutException` |

注意 `IsHealthyAsync` 只捕获 `HttpRequestException` 和 `TaskCanceledException`，其他异常可能向上抛出，这是排查服务端口占用、防火墙拦截和 `service.log` 不一致问题时的重要线索。

```mermaid
flowchart TD
    Ensure["EnsureRunningAsync"] --> Healthy{"已健康？"}
    Healthy -->|"是"| Done(["无需操作"])
    Healthy -->|"否"| Find["FindServiceExecutable"]
    Find --> Found{"找到服务文件？"}
    Found -->|"否"| ThrowNotFound["抛出找不到服务"]
    Found -->|"是"| ChooseMode{"exe 还是 dll？"}
    ChooseMode -->|"exe"| StartExe["直接启动 AgentDock.Service.exe"]
    ChooseMode -->|"dll"| StartDotnet["dotnet AgentDock.Service.dll"]
    StartExe --> HealthLoop["轮询健康检查"]
    StartDotnet --> HealthLoop
    HealthLoop --> Exited{"进程已退出？"}
    Exited -->|"是"| ThrowEarly["抛出提前退出"]
    Exited -->|"否"| HealthyAgain{"health 接口成功？"}
    HealthyAgain -->|"是"| Done
    HealthyAgain -->|"否"| Wait["延迟 250 毫秒"]
    Wait --> HealthLoop
```

**图示来源**   
- [LocalServiceLauncher.cs:12-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L12-L153)

**章节来源**   
- [LocalServiceLauncher.cs:1-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L1-L153)

### 托盘代理列表与状态

`TrayStatusControl` 是 `MainPage` 的逻辑副本，但尺寸更小、更贴近托盘空间。它实现了：

- 初次 `Loaded` 时订阅 `AgentDockClient` 的五组事件；
- `Unloaded` 时对称取消订阅；
- `RefreshAsync` 先尝试连接并重建 Agent 缓存；
- 连接失败时显示“服务未启动”，并把异常详情放入 ToolTip；
- `RebuildAgents` 按 `DisplayName` 排序，空列表显示“暂无 Agent”；
- 图标加载与主页面共用 `AgentIconCache`，并通过 `ContentChanged` 通知宿主重测高度；
- 关闭事件通过 `CloseRequested` 返回给 `TrayFlyoutWindow`；
- 打开主面板事件通过 `OpenFullPanelRequested` 关闭浮层并触发 `MainWindow.FullPanelRequested`。

这意味着托盘和主窗口看到的是同一份 `AgentDockClient` 状态，而不是各自维护独立 Socket。

**章节来源**   
- [TrayStatusControl.xaml.cs:1-372](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L1-L372)

## 依赖关系分析

```mermaid
graph LR
    App["App"] --> Dispatcher["DispatcherQueue"]
    App --> Client["AgentDockClient"]
    App --> Settings["AppSettings"]
    App --> Launcher["LocalServiceLauncher"]
    App --> Window["MainWindow"]
    Window --> WindowManager["WinUIEx WindowManager"]
    Window --> Tray["TrayFlyoutWindow"]
    Tray --> Dwmapi["dwmapi.dll"]
    Tray --> User32["user32.dll"]
    Tray --> TrayStatus["TrayStatusControl"]
    TrayStatus --> Client
    Window --> IconCache["AgentIconCache"]
    TrayStatus --> IconCache
    SettingsPage["SettingsPage"] --> Autostart["AutostartManager"]
    SettingsPage --> Shortcut["ShortcutManager"]
    SettingsPage --> Settings
    TracePage["TracePage"] --> Client
    MainPage["MainPage"] --> Client
    MainPage --> AgentModel["AgentViewModel"]
    MainIcon["AgentIconCache"] --> Net["System.Net.Http"]
```

**图示来源**   
- [App.xaml.cs:1-5](file://src/AgentDock.App/App.xaml.cs#L1-L5)
- [MainWindow.xaml.cs:1-8](file://src/AgentDock.App/MainWindow.xaml.cs#L1-L8)
- [TrayFlyoutWindow.cs:1-9](file://src/AgentDock.App/TrayFlyoutWindow.cs#L1-L9)
- [AgentIconCache.cs:1-4](file://src/AgentDock.App/AgentIconCache.cs#L1-L4)
- [SettingsPage.xaml.cs:1-4](file://src/AgentDock.App/SettingsPage.xaml.cs#L1-L4)

**章节来源**   
- [MainWindow.xaml.cs:1-116](file://src/AgentDock.App/MainWindow.xaml.cs#L1-L116)
- [TrayFlyoutWindow.cs:1-581](file://src/AgentDock.App/TrayFlyoutWindow.cs#L1-L581)
- [AppSettings.cs:1-82](file://src/AgentDock.App/AppSettings.cs#L1-L82)

## 性能与体验特性

客户端在多处做了针对桌面场景的优化：

| 优化点 | 具体做法 |
|---|---|
| UI 线程安全 | 所有服务端回调使用 `DispatcherQueue.TryEnqueue` |
| 图标并发 | `SemaphoreSlim(1,1)` 保证同一个 URL 最多只有一个网络下载 |
| 图标去重 | 原始 URL 哈希后存入内存缓存 |
| 图标持久化 | SHA256 前缀避免长 URL 造成文件系统混乱 |
| 消息数量上限 | `MainPage` 的消息卡片最多 30 条 |
| 刷新频率保护 | `TracePage.LoadAsync` 有 `_loading` 标志 |
| 托盘切换保护 | 450 毫秒切换去抖 |
| 关闭抑制 | 点击窗口外关闭后 700 毫秒抑制重新打开 |
| 打开容宽限 | 打开后 700 毫秒不执行窗口外点击检测 |
| 动画帧率 | 16 ms 定时器，对应大约 60 FPS |
| 尺寸更新保护 | `_applyingSize` 和 `_animating` 防止重入 |
| 服务启动保护 | `HttpClient.Timeout = 1s`、`Delay(250ms)`、30 秒超时 |
| 文件日志锁 | `service.log` 使用 `LogLock` |

这些机制共同保证了托盘浮层不抖动、图标不闪烁、列表不过载、服务启动不过快耗尽 CPU。

## 故障排查

### 界面无法正常显示

1. 打开 `%LOCALAPPDATA%\AgentDock\ui.log`，查找“UnhandledException”“AppDomain.UnhandledException”“MainWindow InitializeComponent FAILED”。
2. 若是打包应用，确认 `Assets\AppIcon.ico` 可用，因为窗口图标使用 `AppContext.BaseDirectory\Assets\AppIcon.ico`。
3. 确认 `RootFrame.Navigate(typeof(MainPage))` 未被上层逻辑取消。
4. 如果是首次运行且 `RunLocalService` 为真，检查 `service.log` 是否出现 30 秒超时。

### 登录态失效或服务断开

`MainPage` 的 `ConnectAsync` 捕获全部异常，将连接点设为非连接状态，并把异常信息放入 ToolTip。`AgentDockLog` 也会写入未捕获异常。请重点检查：

- 本地服务端口 `127.0.0.1:18765` 是否被占用；
- `AGENTDOCK_SERVICE_DLL` 指向的可执行文件是否仍在；
- `service.log` 中的服务输出；
- 防火墙或第三方安全软件是否拦截了本地 HTTP 健康检查。

### 代理列表不刷新

请按以下顺序排除：

1. 确认 `MainPage` 已触发 `Loaded`，从而订阅了五组事件。
2. 确认 `TrayStatusControl` 也在 `Loaded` 后才订阅；它在 `Unloaded` 中会取消订阅。
3. 确认信号已通过 `/hubs/agentdock` 到达 `AgentDockClient`。
4. 确认 `ApplyAgentInfo` 能通过 `_agents.TryGetValue(info.Id, out var existing)` 命中已有 Agent；否则会用新状态创建 `AgentViewModel`。
5. 如果图标没变但文字变了，检查 `RebuildAgents` 是否被调用。
6. 如果图片没有更新，检查 `LoadAgentIconAsync` 里最新 `IconUrl` 是否与当前 Agent 一致。

### 托盘窗体显示异常

常见症状是托盘浮层出现在错误位置、被任务栏遮住、尺寸不正确，或点了弹不出来。

排查方法：

- 观察 `TrayFlyoutWindow.Show failed` 或 `ApplyContentSize failed` 等 `ui.log` 错误。
- 检查 DWM 圆角属性是否被第三方窗口美化程序覆盖。
- 确认 `SetWindowPos` 使用的是像素而非 DIP；DIP 到像素转换依赖 `XamlRoot.RasterizationScale` 和 `GetDpiForWindow`。
- 确认任务栏窗口类 `Shell_TrayWnd` 可以查得；如果找不到，会以现有窗口位置回退。
- 如果每次点击托盘图标都无响应，检查 450 毫秒去抖时间窗。
- 如果弹窗刚显示就被关掉，检查 700 毫秒的 `ShowGraceMs` 是否足够覆盖鼠标按下到弹窗显示的时间。
- 如果浮层被其他窗口挡住，检查 `HwndTopMost` 置顶逻辑。
- 如果拖拽任务栏或缩放屏幕后位置偏移，检查 `ComputeTargetPosition` 中 `WorkArea` 的边界裁剪。

### 图标不更新

原因通常是 URL 缓存语义或图片解码失败：

- 若 `iconUrl` 完全相同，`MemoryCache` 会直接返回旧 `ImageSource`。
- 若 HTTP 响应不是成功状态码，`EnsureLocalFileAsync` 返回 `null`。
- 若本地文件损坏，`BitmapImage` 抛异常，再由 `SvgImageSource` 回退；两者都失败才会返回 `null`。
- 如果 Agent 更换了 `IconUrl`，`MainPage` 和 `TrayStatusControl` 会通过比较 `LatestInfo.IconUrl` 避免旧图片替换到新 Agent 行。
- 要强制刷新，可从服务侧更新 Agent 的 `IconUrl`，而不是只换图片文件。

### 开机项残留

这是最常见的迁移期问题。请按类型分别清理：

| 类型 | 位置 | 清理方式 |
|---|---|---|
| MSIX StartupTask | 系统“设置 > 应用 > 启动”中的 `AgentDockAutostart` | 通过设置页关闭；必要时重新安装包以重置启动项 |
| 开发模式启动文件夹快捷方式 | `%AppData%\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\AgentDock.lnk` | 运行 `Uninstall-Startup.cmd` 或 `scripts/uninstall-startup.ps1` |
| 手动复制的快捷方式 | 用户自行放置的位置 | 由用户手工删除 |
| MSIX 桌面快捷方式 | 桌面 `AgentDock.lnk` | 设置页关闭桌面快捷方式，或由 `ShortcutManager.RemoveDesktopShortcut` 删除 |
| 应用数据中的设置 | `%LOCALAPPDATA%\AgentDock\settings.json` | 关闭后重启应用生效；极端情况可备份后删除重建 |

特别注意：

- `AutostartManager` 只会在打包模式读取 StartupTask；开发模式只看启动文件夹快捷方式是否存在。
- `Install-Startup.cmd` 会尝试构建 `AgentDock.slnx`，构建失败时停止；`scripts/start-agentdock.ps1` 遇到同名进程会直接退出。
- MSIX 应用无法直接修改系统全局 StartupTask，必须由 `StartupTask.RequestEnableAsync` 请求用户授权。
- 如果 `WScript.Shell` 不可用，开发模式下任何快捷方式创建都会抛出不兼容异常。

**章节来源**   
- [App.xaml.cs:12-163](file://src/AgentDock.App/App.xaml.cs#L12-L163)
- [MainWindow.xaml.cs:14-116](file://src/AgentDock.App/MainWindow.xaml.cs#L14-L116)
- [MainPage.xaml.cs:36-200](file://src/AgentDock.App/MainPage.xaml.cs#L36-L200)
- [TrayFlyoutWindow.cs:120-581](file://src/AgentDock.App/TrayFlyoutWindow.cs#L120-L581)
- [AgentIconCache.cs:60-139](file://src/AgentDock.App/AgentIconCache.cs#L60-L139)
- [AutostartManager.cs:24-113](file://src/AgentDock.App/AutostartManager.cs#L24-L113)
- [ShortcutManager.cs:10-188](file://src/AgentDock.App/ShortcutManager.cs#L10-L188)

## 结论

WinUI 客户端的核心价值在于稳定地把后端 Agent 状态、通信消息和工作拓扑翻译成直观的桌面界面。它的边界很清晰：

- 生命周期、互斥量和跨进程通知集中在 `App`；
- 窗口形态和托盘集成集中在 `MainWindow`；
- 业务展示分散在 `MainPage`、`SettingsPage`、`TracePage`；
- 视觉增强集中在 `TrayFlyoutWindow` 与 `TrayStatusControl`；
- 资源管理集中在 `AgentIconCache`、`AppSettings`、`LocalServiceLauncher`、`AutostartManager` 和 `ShortcutManager`。

扩展客户端时应优先继承这些边界：不要侵入互斥与 Show UI 线程，不要在非 UI 线程更新界面，不要绕过 `AgentIconCache` 的缓存与降级语义，也不要在 MSIX 环境下直接假设可以操控系统启动项。遇到界面异常时，`ui.log` 和 `service.log` 通常比断点更早暴露真实原因。