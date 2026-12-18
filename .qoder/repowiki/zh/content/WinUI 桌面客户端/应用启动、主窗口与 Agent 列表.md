# 应用启动、主窗口与 Agent 列表

<cite>
**本文引用的文件**   
- [App.xaml.cs](file://src/AgentDock.App/App.xaml.cs)
- [MainWindow.xaml.cs](file://src/AgentDock.App/MainWindow.xaml.cs)
- [MainPage.xaml.cs](file://src/AgentDock.App/MainPage.xaml.cs)
- [MainPage.xaml](file://src/AgentDock.App/MainPage.xaml)
- [AppSettings.cs](file://src/AgentDock.App/AppSettings.cs)
- [LocalServiceLauncher.cs](file://src/AgentDock.App/LocalServiceLauncher.cs)
- [AgentViewModel.cs](file://src/AgentDock.App/AgentViewModel.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [AutostartManager.cs](file://src/AgentDock.App/AutostartManager.cs)
- [AgentDockLog.cs](file://src/AgentDock.App/AgentDockLog.cs)
- [TracePage.xaml.cs](file://src/AgentDock.App/TracePage.xaml.cs)
- [TrayFlyoutWindow.cs](file://src/AgentDock.App/TrayFlyoutWindow.cs)
- [App.xaml](file://src/AgentDock.App/App.xaml)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [关键组件详细分析](#关键组件详细分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能与设计注意事项](#性能与设计注意事项)
8. [故障排查指南](#故障排查指南)
9. [结论](#结论)

## 引言

本文面向已经熟悉 C# 与 XAML 的开发者，按实际执行顺序说明 AgentDock WinUI 桌面版如何从进程启动进入 Agent 列表界面。文档重点覆盖以下环节：

- `App.OnLaunched` 的单实例控制、本地服务启动决策与主窗口显隐决策；
- 未显示窗口时的事件唤醒机制；
- 全局异常日志到 `%LOCALAPPDATA%\AgentDock\ui.log` 的路径；
- `MainWindow` 的托盘、菜单和“关闭即隐藏”行为；
- `MainPage` 的连接、注册回调、Agent 渲染和消息累计逻辑；
- 连接失败、托盘重复点击、图标不更新、代理列表不刷新等问题的定位步骤。

理解这条链路后，读者可以安全地扩展托盘弹窗、Agent 卡片样式或错误提示策略，而不会破坏现有单实例和线程调度约定。

## 项目结构

本功能相关代码主要分布在 `src/AgentDock.App` 下的四个入口类和一个模型类中：

| 角色 | 主要文件 | 职责 |
|---|---|---|
| 应用生命周期 | `App.xaml.cs` | 单实例互斥、本地服务启动、事件唤醒、连接初始化 |
| 设置持久化 | `AppSettings.cs` | 加载并保存 `settings.json` |
| 主窗口 | `MainWindow.xaml.cs` | 初始化页面、托盘图标、上下文菜单、隐藏而不是退出 |
| 主界面 | `MainPage.xaml.cs`、`MainPage.xaml` | 订阅代理事件、构建代理行与消息流 |
| 代理服务启动器 | `LocalServiceLauncher.cs` | 查找并启动本地 `AgentDock.Service`，轮询健康端点 |
| 视图模型 | `AgentViewModel.cs` | 状态文字、颜色、属性变更通知 |
| 数据模型 | `AgentModels.cs` | `AgentInfo`、`AgentState`、`AgentCapabilities`、`AgentMessage` |

```mermaid
flowchart LR
    App["应用 App"] --> Mutex["Local\\AgentDock.App 互斥量"]
    Mutex --> Settings["AppSettings.settings.json"]
    App --> Launcher["LocalServiceLauncher"]
    App --> Client["AgentDockClient"]
    Client --> MainWindow["MainWindow"]
    MainWindow --> MainPage["MainPage"]
    MainPage --> ViewModel["AgentViewModel"]
    MainPage --> Models["AgentModels"]
    App --> Log["ui.log"]
    MainWindow --> Tray["托盘与菜单"]
```

**图表来源**   
- [App.xaml.cs:24-93](file://src/AgentDock.App/App.xaml.cs#L24-L93)
- [MainWindow.xaml.cs:20-113](file://src/AgentDock.App/MainWindow.xaml.cs#L20-L113)
- [MainPage.xaml.cs:31-77](file://src/AgentDock.App/MainPage.xaml.cs#L31-L77)

**章节来源**   
- [App.xaml.cs:1-163](file://src/AgentDock.App/App.xaml.cs#L1-L163)
- [AppSettings.cs:1-82](file://src/AgentDock.App/AppSettings.cs#L1-L82)
- [LocalServiceLauncher.cs:1-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L1-L153)

## 核心组件

### 应用生命周期

`App` 承担进程级协调职责：

1. 构造时订阅 `Application.Current.UnhandledException` 与 `AppDomain.CurrentDomain.UnhandledException`，统一写入 `ui.log`；
2. `OnLaunched` 获取当前线程的 `DispatcherQueue`；
3. 以 `Local\AgentDock.App` 为命名空间创建 `Mutex`，若已存在则向已有实例的 `Local\AgentDock.ShowUI` 发信号并退出自身；
4. 读取 `AppSettings.Load()`；
5. 创建 AutoReset 类型的 `Local\AgentDock.ShowUI` 事件句柄，并在后台线程中监听它；
6. 调用 `IsAutostartLaunch()` 判断是否为开机自启动或静默启动；
7. 在 `RunLocalService` 配置为真时调用 `LocalServiceLauncher.EnsureRunningAsync()`，异常仅记录到 `ui.log`，不会阻止窗口创建；
8. 构造 `AgentDockClient` 和 `MainWindow`；
9. 根据自启动标志、`launchMainWindow` 或 `launchMainWindowOnAutostart` 以及 `--show` / `AGENTDOCK_SHOW_UI=1` 决定是否立即隐藏窗口；
10. 通过 `InitializeClientAsync()` 异步尝试连接，连接失败由 UI 保持断开态并支持重试。

`ui.log` 由 `AgentDockLog.Write` 追加到 `%LOCALAPPDATA%\AgentDock\ui.log`，打包模式下该路径会被 MSIX 重定向到包私有数据目录。本地服务的标准输出和标准错误由 `LocalServiceLauncher` 写到同一目录下的 `service.log`。

```mermaid
flowchart TD
    Start["进程启动"] --> GetDispatcher["获取当前线程 DispatcherQueue"]
    GetDispatcher --> CheckMutex{"是否创建成功<br/>Local\\AgentDock.App？"}
    CheckMutex -->|否| SignalOld["打开并设置<br/>Local\\AgentDock.ShowUI"]
    SignalOld --> ExitSelf["退出当前进程"]
    CheckMutex -->|是| LoadSettings["AppSettings.Load"]
    LoadSettings --> CreateShowEvent["创建 Local\\AgentDock.ShowUI 事件"]
    CreateShowEvent --> ListenShow["后台线程 WaitOne"]
    ListenShow --> Autostart{"是否自启动或托盘启动？"}
    Autostart --> CheckService{"RunLocalService 是否启用？"}
    CheckService -->|是| EnsureService["EnsureRunningAsync"]
    EnsureService --> BuildWindow["构造 AgentDockClient 与 MainWindow"]
    CheckService -->|否| BuildWindow
    BuildWindow --> DecideVisible{"是否应显示主窗口？"}
    DecideVisible -->|否| Hide["隐藏 AppWindow"]
    DecideVisible -->|是| Show["激活窗口"]
    Hide --> ConnectAsync["异步 InitializeClientAsync"]
    Show --> ConnectAsync
    ConnectAsync --> End["界面可用"]
    ExitSelf --> End
```

**图表来源**       
- [App.xaml.cs:24-93](file://src/AgentDock.App/App.xaml.cs#L24-L93)
- [App.xaml.cs:130-141](file://src/AgentDock.App/App.xaml.cs#L130-L141)
- [App.xaml.cs:143-161](file://src/AgentDock.App/App.xaml.cs#L143-L161)

**章节来源**       
- [App.xaml.cs:16-22](file://src/AgentDock.App/App.xaml.cs#L16-L22)
- [App.xaml.cs:24-93](file://src/AgentDock.App/App.xaml.cs#L24-L93)
- [App.xaml.cs:130-161](file://src/AgentDock.App/App.xaml.cs#L130-L161)
- [AgentDockLog.cs:1-28](file://src/AgentDock.App/AgentDockLog.cs#L1-L28)

### 主窗口

`MainWindow` 负责把 `MainPage` 接入窗口体系、绑定托盘资源并管理显隐：

- 构造函数中先调用 `InitializeComponent`，失败时写入 `ui.log` 并重新抛出异常；
- 开启 `ExtendsContentIntoTitleBar`，并通过 `SetTitleBar` 指定自定义标题栏容器；
- 使用 `Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")` 设置系统托盘和任务栏图标；
- 通过 `WinUIEx.WindowManager` 启用托盘图标、注册 `TrayIconSelected` 与 `TrayIconContextMenu`；
- 托盘菜单提供三个条目：打开主窗口、刷新状态、退出；
- `Closing` 事件中默认取消关闭，改为 `AppWindow.Hide()`；只有 `_allowClose` 为真时才真正退出；
- 最后导航到 `MainPage`，等待其 `Loaded` 中完成事件订阅与首次连接。

`WinUIEx` 的托盘实现也会触发 `TrayIconSelected`，因此托盘弹窗采用 `TrayFlyoutWindow.Toggle()` 中的去抖逻辑，避免一次物理点击产生多次弹出或收起。

**章节来源**       
- [MainWindow.xaml.cs:20-116](file://src/AgentDock.App/MainWindow.xaml.cs#L20-L116)
- [TrayFlyoutWindow.cs:130-200](file://src/AgentDock.App/TrayFlyoutWindow.cs#L130-L200)

### 主界面

`MainPage` 是 Agent 监控塔台：

- 维护按 `Id` 索引的 `_agents` 字典与按 `Id` 缓存的 `_nodes` 节点容器；
- 第一次 `Loaded` 时一次性订阅五个事件，然后调用 `ConnectAsync()`；
- `Unloaded` 时对称取消订阅，防止跨页面导航后的内存引用或二次 UI 更新；
- 所有代理、连接状态和消息更新都通过 `DispatcherQueue.TryEnqueue` 切回界面线程；
- 连接成功后清空旧代理，合并客户端返回快照，重建 UI 并统计初始消息数；
- `RefreshButton_Click` 再次拉取代理与消息，并把最后一次操作结果写入连接文本；
- 消息区最多保留 30 条，按创建时间倒序排列，每条显示发送方、接收方、正文和本地时间戳。

**章节来源**       
- [MainPage.xaml.cs:31-77](file://src/AgentDock.App/MainPage.xaml.cs#L31-L77)
- [MainPage.xaml.cs:79-99](file://src/AgentDock.App/MainPage.xaml.cs#L79-L99)
- [MainPage.xaml.cs:201-270](file://src/AgentDock.App/MainPage.xaml.cs#L201-L270)
- [MainPage.xaml.cs:314-372](file://src/AgentDock.App/MainPage.xaml.cs#L314-L372)
- [MainPage.xaml:1-71](file://src/AgentDock.App/MainPage.xaml#L1-L71)

## 架构总览

下图将实际文件映射到运行时角色：

```mermaid
graph TB
    subgraph "进程与系统对象"
        Mutex["命名互斥 Local\\AgentDock.App"]
        ShowUi["命名事件 Local\\AgentDock.ShowUI"]
        Service["AgentDock.Service<br/>127.0.0.1:18765"]
        LogFile["%LOCALAPPDATA%\\AgentDock\\ui.log"]
        ServiceLog["service.log"]
    end

    subgraph "WinUI 应用"
        AppClass["App"]
        Window["MainWindow"]
        Page["MainPage"]
        Tray["TrayFlyoutWindow"]
        Settings["AppSettings"]
    end

    subgraph "通信层"
        Client["AgentDockClient"]
        Hub["AgentHub"]
    end

    AppClass --> Mutex
    AppClass --> ShowUi
    AppClass --> Settings
    AppClass --> Client
    AppClass --> LogFile
    Window --> Page
    Window --> Tray
    Window --> LogFile
    Page --> Client
    Client --> Hub
    Hub --> Service
    AppClass --> Service
    Service --> ServiceLog
    Tray --> Client
```

**图表来源**       
- [App.xaml.cs:24-93](file://src/AgentDock.App/App.xaml.cs#L24-L93)
- [MainWindow.xaml.cs:20-116](file://src/AgentDock.App/MainWindow.xaml.cs#L20-L116)
- [MainPage.xaml.cs:31-77](file://src/AgentDock.App/MainPage.xaml.cs#L31-L77)
- [LocalServiceLauncher.cs:15-79](file://src/AgentDock.App/LocalServiceLauncher.cs#L15-L79)
- [AgentDockLog.cs:12-27](file://src/AgentDock.App/AgentDockLog.cs#L12-L27)

## 关键组件详细分析

### 应用启动链路分析

#### 单实例保证

`OnLaunched` 使用命名互斥量 `Local\AgentDock.App`：

| 情况 | 行为 | 返回值影响 |
|---|---|---|
| 没有运行实例 | 创建成功，继续正常初始化 | `createdNew` 为真 |
| 已有实例 | `OpenExisting(Local\AgentDock.ShowUI)` 并 `Set`，随后 `Application.Current.Exit()` | 新进程立即结束 |

需要特别注意：第二次启动时当前进程仍会走 `OnLaunched` 流程，只是尽早退出；真正的界面仍然由第一个实例承载。

**章节来源**       
- [App.xaml.cs:30-40](file://src/AgentDock.App/App.xaml.cs#L30-L40)
- [App.xaml.cs:95-105](file://src/AgentDock.App/App.xaml.cs#L95-L105)

#### 自启动检测

`IsAutostartLaunch` 按如下优先级判断：

1. 通过 `AppInstance.GetCurrent()` 获取激活参数；
2. 若 `activation.Kind == ExtendedActivationKind.StartupTask`，视为 MSIX 自启动；
3. 否则检查命令行参数是否包含 `--tray` 或 `--minimized`；
4. 或者环境变量 `AGENTDOCK_TRAY` 等于 `"1"`。

这个分支用于决定窗口是否在启动时立即显示。

**章节来源**       
- [App.xaml.cs:118-141](file://src/AgentDock.App/App.xaml.cs#L118-L141)

#### 本地服务启动容错

`EnsureRunningAsync` 的行为包括：

| 阶段 | 检查或动作 | 失败表现 |
|---|---|---|
| 健康探测 | GET `http://127.0.0.1:18765/health` | 非成功响应视为不可用 |
| 进程发现 | 优先 `AGENTDOCK_SERVICE_DLL`，其次 `BaseDirectory` 及 `service` 子目录、最近上级包根开发目录 | 找不到可执行文件时抛出异常 |
| 启动 | 对 `.exe` 直接启动；否则使用 `dotnet` 启动对应程序集 | 启动失败抛异常 |
| 日志捕获 | 订阅标准输出和错误输出，写进 `service.log` | 写入失败被吞掉，不影响进程 |
| 就绪超时 | 最多轮询 30 秒 | 超过时限抛出超时异常 |

`App.OnLaunched` 捕获该异常并记录 `Local service startup failed`，然后继续创建窗口和客户端。这是一种“尽力而为”的设计：即使服务启动失败，用户仍可看到断开的 UI。

**章节来源**       
- [LocalServiceLauncher.cs:15-79](file://src/AgentDock.App/LocalServiceLauncher.cs#L15-L79)
- [LocalServiceLauncher.cs:80-153](file://src/AgentDock.App/LocalServiceLauncher.cs#L80-L153)
- [App.xaml.cs:61-69](file://src/AgentDock.App/App.xaml.cs#L61-L69)

#### 连接失败的界面容错

`InitializeClientAsync` 只调用 `await Client.ConnectAsync()`，并把全部 `catch` 分支留空。注释明确指出：界面和托盘弹窗会显示断开状态，并在用户打开相关面板时重试。这种设计让界面能够快速出现，而网络或令牌错误只影响实际数据请求。

不过需注意：由于捕获块为空，调用方的异步操作无法感知具体错误原因。若要新增诊断页，建议把异常信息暴露给调用者或通过日志通道上报。

```mermaid
sequenceDiagram
    participant User as "用户"
    participant App as "App.OnLaunched"
    participant Launcher as "LocalServiceLauncher"
    participant Client as "AgentDockClient"
    participant Service as "AgentDock.Service"
    participant Ui as "UI 线程"

    User->>App: 启动进程
    App->>App: 创建 Local\\AgentDock.App 互斥量
    App->>App: 读取 AppSettings
    App->>Launcher: EnsureRunningAsync
    Launcher->>Service: GET /health
    Service-->>Launcher: 健康响应或无响应
    Launcher-->>App: 成功或抛出异常
    App->>App: 构造 AgentDockClient 与 MainWindow
    App->>Client: ConnectAsync
    Client->>Service: 建立连接
    Service-->>Client: 代理快照或连接错误
    Client-->>Ui: ConnectionChanged 回调
    Note over App,Service: 连接失败时界面保持“未连接”，托盘弹窗也使用相同断开语义
```

**图表来源**       
- [App.xaml.cs:30-93](file://src/AgentDock.App/App.xaml.cs#L30-L93)
- [App.xaml.cs:143-161](file://src/AgentDock.App/App.xaml.cs#L143-L161)
- [LocalServiceLauncher.cs:15-79](file://src/AgentDock.App/LocalServiceLauncher.cs#L15-L79)

### 事件模型与线程调度

主界面只订阅五个事件。下表列出每个处理器及其职责：

| 事件 | 参数类型 | 返回值 | 处理方式 |
|---|---|---|---|
| `ConnectionChanged` | `string text` | 无 | `TryEnqueue` 到 `SetConnection` |
| `AgentInfoReceived` | `AgentInfo info` | 无 | `TryEnqueue` 到 `ApplyAgentInfo` |
| `AgentStateReceived` | `AgentState state` | 无 | `TryEnqueue` 到 `ApplyAgentState` |
| `MessageReceived` | `AgentMessage message` | 无 | `TryEnqueue` 到 `AddMessage` |
| `AgentUnregisteredReceived` | `string agentId` | 无 | `TryEnqueue` 到移除字典并按需 `RebuildAgents` |

所有处理器的典型形式都是委托包装加 `DispatcherQueue.TryEnqueue`，这表示：

- `HubBroadcaster` 或服务端的推送可能不在 WinUI 界面线程上；
- 不能直接在回调里修改 `TextBlock.Text`、`Border.Child` 或 `Children.Add`；
- 若某个业务场景确实希望同步等待，应改用同步派发或封装专门的 `SynchronizationContext`。

当前 `Connected` 回调是 `async void`，这是 WinUI 事件订阅常见写法，但不应在其中做长期阻塞调用。

**章节来源**       
- [MainPage.xaml.cs:44-77](file://src/AgentDock.App/MainPage.xaml.cs#L44-L77)

### Agent 状态更新与去重

#### `ApplyAgentInfo`

当收到 `AgentInfo` 时，代码先尝试在 `_agents` 中找到现有条目：

- 找到时调用 `UpdateInfo`，再重建整个列表；
- 找不到时新建 `AgentViewModel`，并将初始状态设为可用时 `Idle`，不可用时 `Offline`；
- 两种分支都会重建 UI。

这意味着 `AgentInfoReceived` 不仅是新增信号，也是代理基本信息（名称、标识、强调色）更新的信号。

#### `ApplyAgentState`

`AgentState` 只更新已有代理的状态和活跃任务文字：

- 如果 `_agents` 中没有对应 `AgentId`，本次状态更新会被忽略；
- 如果代理存在，则调用 `agent.UpdateState(state)`，再通过 `RebuildAgents` 刷新 UI。

需要注意：当前没有在缺失时主动降级为离线显示。若服务端在连接完成后补发一个未知代理的状态，该行逻辑是安全的，但不会产生新条目。

**章节来源**       
- [MainPage.xaml.cs:101-130](file://src/AgentDock.App/MainPage.xaml.cs#L101-L130)
- [AgentViewModel.cs:1-60](file://src/AgentDock.App/AgentViewModel.cs#L1-L60)
- [AgentModels.cs:1-60](file://src/AgentDock.Core/AgentModels.cs#L1-L60)

### 颜色强调语义

强调色来自 `AgentInfo.AccentHex`，而不是静态全局主题：

| 应用位置 | 颜色来源 | 用途 |
|---|---|---|
| 边框描边 | `AccentHex` 转为 ARGB，不透明度设为 90 | 区分不同 Agent 卡片 |
| 头像背景底色 | `AccentHex` 转为 ARGB，不透明度设为 38 | 占位字母头像背景 |
| 头像字体 | `AccentHex` 完整透明度 | 默认字母字符 |
| 连接指示圆点 | 已连接为绿色 `#22C55E`，失败为灰蓝 `#94A3B8` | 连接健康度 |
| 状态徽标 | `AgentStatus` 固定语义色 | 工作、完成、警告、错误、离线 |
| 活动任务文字 | `AgentViewModel.StatusColor` | 空闲、工作中、等待输入等状态文字 |

`ParseColor` 接受带或不带 `#` 的六位十六进制值；位数不是 6 时回退为 `Colors.SlateGray`。服务端注册的 `AccentHex` 必须通过正则校验，否则渲染可能意外回退成灰色。

```mermaid
flowchart TD
    Info["AgentInfo.AccentHex"] --> Parse["ParseColor"]
    Parse --> Valid{"长度是否为 6？"}
    Valid -->|否| Default["回退为 SlateGray"]
    Valid -->|是| Color["解析 R、G、B"]
    Color --> Border["不透明 90% 边框"]
    Color --> Avatar["不透明 38% 头像底色"]
    Color --> Glyph["完整 Alpha 字模"]
    Info2["AgentStatus"] --> Badge["状态徽标固定色"]
```

**图表来源**       
- [MainPage.xaml.cs:170-178](file://src/AgentDock.App/MainPage.xaml.cs#L170-L178)
- [MainPage.xaml.cs:369-383](file://src/AgentDock.App/MainPage.xaml.cs#L369-L383)
- [AgentModels.cs:30-60](file://src/AgentDock.Core/AgentModels.cs#L30-L60)

### 主界面交互流程图

```mermaid
flowchart TD
    Loaded["Page Loaded"] --> Subscribe["订阅连接、代理、状态、消息、注销事件"]
    Subscribe --> Connect["ConnectAsync"]
    Connect --> Connected{"连接成功？"}
    Connected -->|是| Merge["清空 _agents 并合并快照"]
    Merge --> RebuildAgents["按 DisplayName 排序重建代理行"]
    RebuildAgents --> RebuildMessages["重建消息列表"]
    RebuildMessages --> Idle["等待事件"]
    Connected -->|否| Failed["连接文字为“本地服务未启动”<br/>并附加异常 ToolTip"]
    Idle --> Event{"收到哪种事件？"}
    Event -->|AgentInfoReceived| ApplyInfo["更新或新增代理"]
    Event -->|AgentStateReceived| ApplyState["刷新活动任务文字"]
    Event -->|MessageReceived| Add["累计消息数并插入卡片"]
    Event -->|AgentUnregisteredReceived| Remove["从字典删除并重建"]
    ApplyInfo --> RebuildAgents
    ApplyState --> RebuildAgents
    Remove --> RebuildAgents
    Add --> Idle
```

**图表来源**       
- [MainPage.xaml.cs:44-77](file://src/AgentDock.App/MainPage.xaml.cs#L44-L77)
- [MainPage.xaml.cs:79-130](file://src/AgentDock.App/MainPage.xaml.cs#L79-L130)
- [MainPage.xaml.cs:132-168](file://src/AgentDock.App/MainPage.xaml.cs#L132-L168)

### 最小可运行示例

对于初次接触 AgentDock 桌面版的开发者，可按以下步骤验证基本链路：

1. 确保 `src/AgentDock.Service` 可构建并可独立运行；
2. 启动 WinUI 应用，或在 `AppSettings` 中启用 `runLocalService`；
3. 确认 `AgentDock.Service` 的 `/health` 能返回成功状态码；
4. 在同一个机器上启动一个注册自身的 Agent 或连接器；
5. 观察主界面顶部连接点由灰蓝变为绿色；
6. 确认 `AgentListPanel` 中出现新的代理卡片；
7. 通过代理发送消息，确认右侧消息区增加一条卡片；
8. 如需查看任务委派图，切换到 TracePage 并点击刷新按钮；
9. 如果需要日志，检查 `%LOCALAPPDATA%\AgentDock` 下的 `ui.log` 和 `service.log`。

## 依赖关系分析

`MainPage` 与外部协作关系的重点如下：

```mermaid
classDiagram
    class App {
        +AgentDockClient Client
        +OnLaunched(args)
        +SignalRunningInstanceToShowUi()
        +StartShowUiListener()
        +IsAutostartLaunch() bool
        +HasShowUiFlag() bool
        +InitializeClientAsync() Task
        +Log(message) void
    }

    class MainWindow {
        -AgentDockClient _client
        -TrayFlyoutWindow _trayFlyout
        -bool _allowClose
        +ShowMainWindow() void
        +Log(message) void
    }

    class MainPage {
        -AgentDockClient _client
        -Dictionary~string, AgentViewModel~ _agents
        -Dictionary~string, Border~ _nodes
        -int _messageCount
        -bool _subscribed
        +ConnectAsync() Task
        +ApplyAgentInfo(info) void
        +ApplyAgentState(state) void
        +AddMessage(message) void
        +RebuildAgents() void
        +LoadAgentIconAsync(agent) Task
    }

    class AgentDockClient {
        +ConnectionChanged
        +AgentInfoReceived
        +AgentStateReceived
        +MessageReceived
        +AgentUnregisteredReceived
        +ConnectAsync() IReadOnlyDictionary
        +RefreshAsync() IReadOnlyDictionary
        +FetchTasksAsync() IReadOnlyList
        +CurrentAgents
        +CurrentMessages
    }

    class AgentViewModel {
        +AgentInfo Info
        +AgentState State
        +string StatusText
        +string StatusColor
        +UpdateInfo(info) void
        +UpdateState(state) void
    }

    App --> MainWindow : "创建并激活"
    MainWindow --> MainPage : "RootFrame 导航"
    MainWindow --> TrayFlyoutWindow : "托盘弹窗"
    App --> AgentDockClient : "持有客户端"
    MainPage --> AgentDockClient : "订阅事件并拉取数据"
    MainPage --> AgentViewModel : "创建和更新"
```

**图表来源**       
- [App.xaml.cs:11-22](file://src/AgentDock.App/App.xaml.cs#L11-L22)
- [App.xaml.cs:24-93](file://src/AgentDock.App/App.xaml.cs#L24-L93)
- [MainWindow.xaml.cs:20-116](file://src/AgentDock.App/MainWindow.xaml.cs#L20-L116)
- [MainPage.xaml.cs:31-77](file://src/AgentDock.App/MainPage.xaml.cs#L31-L77)
- [AgentViewModel.cs:1-60](file://src/AgentDock.App/AgentViewModel.cs#L1-L60)

### 组件耦合评价

| 关注点 | 现状 | 风险与建议 |
|---|---|---|
| 服务启动失败 | `App` 捕获异常继续运行 | 风险较低，但诊断信息停留在日志；建议新增错误横幅以便可见 |
| 主窗口依赖静态 `Application.Current` | 构造 `App.Client` 的方式简单直接 | 便于演示，但对单元测试不利；建议注入测试替换件 |
| `MainPage` 同时持有 UI 节点和代理字典 | 减少了一次查找成本 | 需要在卸载、重建、异常时保持一致性 |
| 连接回调使用 `TryEnqueue` | 避免跨线程异常 | 若未来改为同步回调，需要同步替换派发方式 |
| `LocalServiceLauncher` 通过硬编码端口轮询 | 启动流程稳定简单 | 端口变化时应同时更新客户端、健康检查和说明文档 |

**章节来源**       
- [App.xaml.cs:55-69](file://src/AgentDock.App/App.xaml.cs#L55-L69)
- [MainWindow.xaml.cs:20-34](file://src/AgentDock.App/MainWindow.xaml.cs#L20-L34)
- [MainPage.xaml.cs:31-43](file://src/AgentDock.App/MainPage.xaml.cs#L31-L43)
- [LocalServiceLauncher.cs:80-99](file://src/AgentDock.App/LocalServiceLauncher.cs#L80-L99)

## 性能与设计注意事项

- **代理重建频率。** `ApplyAgentInfo`、`ApplyAgentState` 和 `ApplyAgentInfo` 的新增分支都会调用 `RebuildAgents`。每次重建会清空 `AgentListPanel.Children` 并重建全部 `Border`。频繁状态切换时会出现大量元素创建与销毁，建议在后续版本中加入增量更新。
- **图标异步加载。** `LoadAgentIconAsync` 在 `RebuildAgents` 中逐项异步加载。如果某次代理列表变化很大，可能出现短时间内的并发图片请求，应继续依赖 `AgentIconCache`。
- **消息数量上限。** `AddMessage` 保持最多 30 条消息，`RebuildMessages` 也截断为 30 条，防止长会话撑大 UI 树。
- **托盘去抖。** `TrayFlyoutWindow.Toggle` 使用时间戳抑制 450 毫秒内连续触发；点击窗口外导致的关闭会在 700 毫秒内抑制同一次点击重新打开。
- **连接点颜色计算。** `SetConnection` 每次都用 `ColorHelper.FromArgb` 创建新的 `SolidColorBrush`，短期频繁调用时会增加垃圾回收压力。可以在连接状态不变时复用画笔。
- **托盘图标路径。** `MainWindow` 使用 `AppContext.BaseDirectory` 拼接 `Assets\AppIcon.ico`。部署产物变更后必须保证安装目录下仍存在该资源。
- **自启动标志。** `IsAutostartLaunch` 每次都在命令行参数和环境变量上扫描数组；日常调用开销很小，但若将来增加复杂判断，应考虑缓存结果。

[本节为通用性能讨论，不直接分析特定源码行]

## 故障排查指南

### 启动后立即退出或没有窗口

检查项：

1. 查看 `ui.log` 中是否存在 `OnLaunched begin`；
2. 检查是否有另一个 AgentDock 实例仍在运行；
3. 如果已存在实例，确认第二个进程是否正确退出；
4. 检查 `--show`、`AGENTDOCK_SHOW_UI`、`launchMainWindow`、`launchMainWindowOnAutostart` 的组合；
5. 如果是自启动触发且不需要窗口，预期行为就是只显示托盘弹窗。

### 本地服务始终不可达

1. 查看 `ui.log` 中是否出现 `Local service startup failed`；
2. 检查 `service.log`，确认服务是否打印了标准输出或错误输出；
3. 确认 `AGENTDOCK_SERVICE_DLL`、服务可执行文件或开发解路径能够被 `FindServiceExecutable` 发现；
4. 确认本机 `http://127.0.0.1:18765/health` 是否可访问；
5. 如果服务在 30 秒内退出，日志中会反映提前退出退出码；
6. 如果服务一直不健康，界面会显示“本地服务未启动”。

### Token 失效或认证失败

Token 问题通常不体现在连接初始化失败，而是体现在具体的 API 调用失败：

1. 先确认连接点是否变绿；
2. 点击 TracePage 的刷新按钮；
3. 若 TracePage 报“无法读取任务列表：本地服务未响应”，优先检查服务连通性；
4. 若服务可达但接口失败，检查服务侧的认证、代理注册和权限；
5. 将具体异常放入 `ui.log` 后再结合服务端日志交叉分析。

### Hub 回调延迟

如果连接成功但 Agent 列表长时间不更新，按以下顺序排查：

1. 确认 `ConnectionChanged` 已把连接点改成“已连接”；
2. 确认 `AgentInfoReceived` 有对应代理 ID 到达；
3. 检查服务端是否通过 Hub 广播事件；
4. 检查是否存在后台线程未按 `DispatcherQueue.TryEnqueue` 切换到界面线程，导致事件看似丢失；
5. 在服务端加入 Hub 连接与事件发送时间戳，与 `ui.log` 的时间戳对照。

### Agent 列表不刷新

| 现象 | 可能原因 | 排查方式 |
|---|---|---|
| 全新启动后没有条目 | 服务不可达，`ConnectAsync` 进入 catch 分支 | 查看 `ConnectionText` 与 `ToolTip` 中的异常信息 |
| 已有条目后不再变化 | `AgentInfoReceived` 或 `AgentStateReceived` 未到达 | 检查服务 Hub 广播和 `ui.log` |
| 手动点击刷新无反应 | `RefreshAsync` 抛异常 | 界面会把连接文字置为“刷新失败” |
| 刷新后条目为空 | 服务返回空字典 | 检查服务 `state` 查询和代理注册表 |

### 连接点始终为灰色

可能的原因是：

1. 首次连接完全失败；
2. `ConnectAsync` 抛出异常；
3. 服务端返回连接失败但没有更新 UI 上的连接文字；
4. `SetConnection` 的文本仍为“正在连接本地服务…”；
5. 连接被重新建立但未触发正确的 `ConnectionChanged` 回调。

### Agent 重复显示

`_agents` 和 `_nodes` 都以 `agent.Id` 作为键。如果出现重复显示，应检查：

1. 是否存在两个不同 `Id` 但相同 `DisplayName` 的代理；
2. 是否存在 `null` 或空 `Id`；
3. 是否有旧代理未被 `AgentUnregisteredReceived` 清理；
4. 是否在某处直接往 `AgentListPanel.Children` 追加而绕过 `RebuildAgents`。

### 图标不更新

`LoadAgentIconAsync` 的条件较严格：

1. `iconUrl` 为空则直接返回；
2. 若当前节点已从 UI 上移除，则跳过；
3. 若 `row.Tag.LatestInfo.IconUrl` 与请求 `iconUrl` 不一致，则认为有新图标请求，丢弃本次结果；
4. 成功时启用 `Image` 并隐藏字母头像，同时把头像 `Background` 设为空。

若图标完全不显示，请检查 `AvatarGlyph` 是否同时存在；若偶发不更新，请核对 `LatestInfo` 是否已在后续重建中被替换。

### 界面卡死

最可能的原因是在非界面线程上执行耗时 IO：

- 连接初始化已在后台等待；
- 消息绘制和状态重建应尽量保持轻量；
- 若自定义逻辑使用了 `await` 前的阻塞调用，会导致 WinUI 消息泵停滞；
- 托盘动画和点击检测依赖 `DispatcherQueueTimer`，长时间阻塞 UI 线程会让弹窗定位和关闭检测失效。

建议在耗时请求前先禁用按钮，并使用 `TracePage.LoadAsync` 中的“加载中”布尔值防止重复请求。

### 日志定位建议

| 日志文件 | 内容 | 典型用途 |
|---|---|---|
| `ui.log` | 生命周期、异常、托盘、窗口、连接、TracePage 错误 | 定位界面侧初始化、异常和服务连通状态 |
| `service.log` | `AgentDock.Service` 标准输出和错误 | 定位服务崩溃、配置错误和网络错误 |
| TracePage 摘要 | 任务数量、运行中和卡住任务数 | 定位代理委派链条是否断裂 |
| `settings.json` | `launchMainWindow`、`runLocalService`、`autostart` 等 | 复现不同的启动策略 |

**章节来源**       
- [App.xaml.cs:16-22](file://src/AgentDock.App/App.xaml.cs#L16-L22)
- [App.xaml.cs:30-93](file://src/AgentDock.App/App.xaml.cs#L30-L93)
- [App.xaml.cs:143-161](file://src/AgentDock.App/App.xaml.cs#L143-L161)
- [MainWindow.xaml.cs:20-116](file://src/AgentDock.App/MainWindow.xaml.cs#L20-L116)
- [MainPage.xaml.cs:79-130](file://src/AgentDock.App/MainPage.xaml.cs#L79-L130)
- [MainPage.xaml.cs:314-372](file://src/AgentDock.App/MainPage.xaml.cs#L314-L372)
- [TracePage.xaml.cs:45-104](file://src/AgentDock.App/TracePage.xaml.cs#L45-L104)
- [LocalServiceLauncher.cs:15-79](file://src/AgentDock.App/LocalServiceLauncher.cs#L15-L79)

## 结论

AgentDock 的桌面启动链路体现了几个清晰的设计边界：

1. **进程级别只有一个真实界面。** 命名互斥量负责保护首个实例，其余实例只充当“显示已有窗口”的信号发送器。
2. **服务启动失败不阻塞界面。** 应用尽量快速呈现 UI，并把服务状态反馈为“未连接”。
3. **UI 线程隔离明确。** 所有 Hub 回调通过 `DispatcherQueue.TryEnqueue` 切回界面线程，避免跨线程直接改元素。
4. **关闭窗口不等于退出进程。** 默认只隐藏窗口，真正退出需要用户从托盘菜单选择“退出”或允许关闭。
5. **错误可落盘。** `ui.log`、`service.log` 与 TracePage 共同构成定位本地服务、令牌、Hub 回调和任务链路的三层信息。

对于下一步扩展，建议优先补充连接错误的可视化提示、代理列表增量更新、画笔对象复用，以及把 `InitializeClientAsync` 的异常详情暴露给 UI 诊断组件。这样既能保持现有轻量实现，又能显著改善初次体验时的排障效率。