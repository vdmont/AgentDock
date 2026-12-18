# 托盘弹窗、状态卡片与 Agent 图标缓存

<cite>
**本文引用的文件 **
- [TrayFlyoutWindow.cs](file://src/AgentDock.App/TrayFlyoutWindow.cs)
- [TrayStatusControl.xaml](file://src/AgentDock.App/TrayStatusControl.xaml)
- [TrayStatusControl.xaml.cs](file://src/AgentDock.App/TrayStatusControl.xaml.cs)
- [AgentIconCache.cs](file://src/AgentDock.App/AgentIconCache.cs)
- [AppSettings.cs](file://src/AgentDock.App/AppSettings.cs)
- [verify-tray-flyout.ps1](file://tests/e2e/verify-tray-flyout.ps1)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构与相关文件](#项目结构与相关文件)
3. [整体架构](#整体架构)
4. [TrayFlyoutWindow：托盘悬浮窗](#trayflyoutwindow托盘悬浮窗)
5. [TrayStatusControl：轻量状态卡片](#traystatuscontrol轻量状态卡片)
6. [AgentIconCache：图标缓存层](#agenticoncache图标缓存层)
7. [依赖关系分析](#依赖关系分析)
8. [性能与设计权衡](#性能与设计权衡)
9. [故障诊断](#故障诊断)
10. [结论](#结论)

## 引言

AgentDock 的托盘区需要一个贴近 Windows 任务栏的轻量弹出层，用来展示服务连接状态、已注册 Agent 和最近通信。实现上由三层协作：

| 层级 | 职责 | 关键约束 |
|---|---|---|
| TrayFlyoutWindow | 自定义无边框圆角弹窗 | 用 `SetWindowPos` 硬对齐任务栏；高度由测量得出；通过轮询处理外部点击 |
| TrayStatusControl | 事件订阅、Agent 列表、消息列表 | 空列表显示「暂无 Agent」；连线变化上报内容变更 |
| AgentIconCache | 图标下载、磁盘缓存、内存去重 | `HttpClient` 超时 10 秒；SHA256 前 24 位做文件名；失败回退字母头像 |

WinUI 自带的 `Flyout` 会把弹出窗口底边钉在锚定元素上方，并自带约 31 DIP 底部投影内边距。这个行为会让弹窗贴死任务栏或露出宿主底色黑块，而且难以通过常规补丁彻底解决，因此本项目选择自建无边框圆角窗口，并把尺寸和定位交给 DWM 与底层 Win32 API。

**本节来源**
- [TrayFlyoutWindow.cs:9-41](file://src/AgentDock.App/TrayFlyoutWindow.cs#L9-L41)
- [TrayStatusControl.xaml:1-13](file://src/AgentDock.App/TrayStatusControl.xaml#L1-L13)

## 项目结构与相关文件

与本次文档直接相关的源文件集中在 `src/AgentDock.App` 下：

- `TrayFlyoutWindow.cs` 提供窗口外观、定位、动画、关闭策略和 Win32 交互。
- `TrayStatusControl.xaml` 声明卡片布局，包括头部、Agent 滚动面板、最近通信以及打开完整面板按钮。
- `TrayStatusControl.xaml.cs` 维护 `_agents` 与 `_nodes` 两个字典，订阅 `AgentDockClient` 的事件。
- `AgentIconCache.cs` 提供静态图标加载接口，负责网络访问、磁盘落盘与内存缓存。
- `AppSettings.cs` 是应用设置持久化入口，图标缓存所在目录同样位于 `%LOCALAPPDATA%\AgentDock`。
- `tests/e2e/verify-tray-flyout.ps1` 是一个自动化脚本，枚举可见窗口矩形、截图并输出弹窗宽度、距离任务栏物理像素和逻辑 DPI 距离。

```mermaid
graph TB
    App["AgentDock App"]
    Flyout["TrayFlyoutWindow"]
    Panel["TrayStatusControl"]
    Client["AgentDockClient"]
    Hub["Hub 通道与当前消息"]
    Cache["AgentIconCache"]
    Disk["%LOCALAPPDATA\\AgentDock\\icons"]
    Service["AgentDock.Service"]

    App --> Flyout
    Flyout --> Panel
    Panel --> Client
    Client --> Hub
    Hub --> Service
    Panel --> Cache
    Cache --> Disk
    Cache --> Service
```

**图示来源**
- [TrayFlyoutWindow.cs:42-145](file://src/AgentDock.App/TrayFlyoutWindow.cs#L42-L145)
- [TrayStatusControl.xaml.cs:14-60](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L14-L60)
- [AgentIconCache.cs:12-25](file://src/AgentDock.App/AgentIconCache.cs#L12-L25)

**本节来源**
- [TrayFlyoutWindow.cs:42-145](file://src/AgentDock.App/TrayFlyoutWindow.cs#L42-L145)
- [TrayStatusControl.xaml.cs:14-60](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L14-L60)
- [AgentIconCache.cs:12-25](file://src/AgentDock.App/AgentIconCache.cs#L12-L25)
- [AppSettings.cs:28-48](file://src/AgentDock.App/AppSettings.cs#L28-L48)
- [verify-tray-flyout.ps1:1-102](file://tests/e2e/verify-tray-flyout.ps1#L1-L102)

## 整体架构

TrayFlyoutWindow 不直接使用 WinUIEx 或 WinUI `Flyout`，而是创建一个标准窗口，把 XAML 控件挂到窗口内容上，再用 Win32 调整窗口风格、标题栏与非客户区。状态卡片只是 XAML 用户控件，不承担底层定位工作。图标加载是独立静态类，不会阻止 UI 线程，也不与弹窗生命周期强耦合。

```mermaid
sequenceDiagram
    participant User as "用户"
    participant Tray as "托盘图标"
    participant Flyout as "TrayFlyoutWindow"
    participant Panel as "TrayStatusControl"
    participant Client as "AgentDockClient"
    participant Hub as "Hub 服务"

    User->>Tray: 单击
    Tray->>Flyout: Toggle()
    Flyout->>Flyout: 检查 450 毫秒去抖
    Flyout->>Panel: ApplyContentSize()
    Flyout->>Flyout: SetWindowPos 绝对定位
    Flyout->>Panel: Show 窗口并开始滑入动画
    Panel->>Client: ConnectAsync()
    Client->>Hub: 获取 Agent 与消息
    Hub-->>Client: 返回注册信息
    Client-->>Panel: AgentInfoReceived / AgentStateReceived
    Panel->>Panel: RebuildAgents()
    Panel->>Flyout: ContentChanged()
```

**图示来源**
- [TrayFlyoutWindow.cs:146-199](file://src/AgentDock.App/TrayFlyoutWindow.cs#L146-L199)
- [TrayFlyoutWindow.cs:200-243](file://src/AgentDock.App/TrayFlyoutWindow.cs#L200-L243)
- [TrayStatusControl.xaml.cs:61-99](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L61-L99)

## TrayFlyoutWindow：托盘悬浮窗

### 为什么不使用 WinUI Flyout

`TrayFlyoutWindow` 的注释明确记录了两条基础问题：

1. 弹出窗口底边被锚定元素锁住，无法自由贴合任务栏上沿。
2. 弹出区域自带约 31 DIP 底部投影内边距，导致弹窗要么贴死任务栏，要么露出背景黑块。

因此实现改为以下方案：

| 设计点 | 实现方式 | 原因 |
|---|---|---|
| 定位 | `SetWindowPos` 绝对位置 | 让底边等于任务栏上沿减去间隙 |
| 材质 | `DesktopAcrylicBackdrop` | 跟随系统主题，避免自行绘制半透明色块 |
| 圆角与阴影 | DWM 的 `DwmSetWindowAttribute` | `SetBorderAndTitleBar(false, false)` 会移除 `WS_THICKFRAME` |
| 标题栏 | `WM_NCCALCSIZE` 返回零 | 保留 DWM 标准框架，只抹掉系统按钮和非客户区 |
| 关闭 | 轮询鼠标与按键状态 | 不依赖失焦事件，防止刚弹出就被关掉 |

**本节来源**
- [TrayFlyoutWindow.cs:9-41](file://src/AgentDock.App/TrayFlyoutWindow.cs#L9-L41)
- [TrayFlyoutWindow.cs:114-141](file://src/AgentDock.App/TrayFlyoutWindow.cs#L114-L141)
- [TrayFlyoutWindow.cs:493-547](file://src/AgentDock.App/TrayFlyoutWindow.cs#L493-L547)

### 四条对齐硬约束

#### 一、绝对定位

窗口底边计算公式为任务栏上沿减去 12 DIP。代码在 `ComputeTargetPosition` 中查找 `Shell_TrayWnd`，读取任务栏矩形，再把光标水平居中作为弹窗横坐标基准。`GapDip = 12` 对应 150% DPI 下的 18 个物理像素，测试脚本也使用 1.5 的缩放换算验证逻辑结果。

如果任务栏窗口不可得，方法退回使用已有窗口位置；如果光标位置不可得，则从任务栏右边缘附近取默认点。最终横纵坐标还会按显示器工作区夹紧，避免弹窗跑到屏幕外。

#### 二、材质、圆角与标题栏处理

构造器把 `SystemBackdrop` 设为 `DesktopAcrylicBackdrop`。`ApplyDwmAppearance` 设置圆角偏好与边框颜色，颜色随 `RequestedTheme` 切换。`ApplyWindowStyle` 从窗口样式中摘掉标题栏、系统菜单、最小化和最大化标志，再发送 `SwpFrameChanged`，让 DWM 重新计算框架而不破坏 `WS_THICKFRAME`。

标题栏与拖拽控制则在 `OnWindowMessage` 中拦截：

- `WM_NCCALCSIZE` 返回 `IntPtr.Zero`，使非客户区尺寸为 0。
- `WM_NcHitTest` 返回 `HtClient`，让整窗都当作客户区。
- 系统命令中的尺寸调整、移动、最大化请求被忽略。
- `VK_ESCAPE` 直接触发隐藏。

#### 三、高度来自期望测量

`MeasureContentHeightDip` 对 `_content` 调用 `Measure(WidthDip, double.PositiveInfinity)`，然后读取 `DesiredSize.Height`。这是唯一可信的高度来源。

实际窗口高度还要加上框架上下内边距。如果 `ActualHeight` 直接取自已拉伸窗口，它只会返回当前窗口高度，导致窗口永远按初始 240 DIP 高显示，更多内容被裁切。`ApplyContentSize` 还会把修改请求包装进 `_applyingSize`，并在宽高变化不足 2 像素时短路。

#### 四、关闭策略

关闭由 `PollOutsideClick` 驱动，每 40 毫秒检查一次。当 ESC 被按下、鼠标左键处于按下状态且光标落在窗口外部时，触发隐藏。该检查没有安装全局钩子，也没有绑定窗口失焦事件。

失焦事件存在一个反例：点击托盘图标后系统焦点回到任务栏，若此时执行隐藏逻辑，刚弹出的窗口会被立即销毁，表现为“点击只能弹出一次”。

### 常量设计意图

| 常量 | 值 | 用途 |
|---|---|---|
| `ToggleDebounceMs` | 450 | 单次物理点击可能产生多次 `TrayIconSelected`，需要合并快速双击 |
| `OutsideClickSuppressMs` | 700 | 因外部点击关闭后，不再响应紧接着的一次托盘点击 |
| `ShowGraceMs` | 700 | 从按下托盘图标到窗口显示，这 700 毫秒内的外部按下不被视为离开窗口 |
| `OutsideClickPollMs` | 40 | 轮询间隔，兼顾 CPU 占用与鼠标状态刷新速度 |
| `SlideDip` | 16 | 弹窗从任务栏方向滑入的位移 |
| `OpenDurationMs` | 170 | 展开动画时长 |
| `CloseDurationMs` | 90 | 收起动画时长 |

`Toggle` 依次检查去抖、当前可见性、外部点击抑制时间，最后才调用 `Show`。`Show` 清理残留的 Escape 标记、启动外部点击轮询、先显示窗口，再通过调度队列再次调用 `ApplyContentSize`，得到真实渲染后的目标位置，开始滑入动画。

```mermaid
flowchart TD
    Start(["Toggle()"]) --> Debounce{"是否 450 毫秒内重复?"}
    Debounce -->|是| Ignore["忽略本次点击"]
    Debounce -->|否| Visible{"窗口是否可见?"}
    Visible -->|是| Hide["调用 Hide()"]
    Visible -->|否| Suppress{"是否在 700 毫秒内刚被关闭?"}
    Suppress -->|是| Ignore
    Suppress -->|否| Show["Show()"]
    Show --> Measure["Measure 期望高度"]
    Measure --> Position["SetWindowPos 定位"]
    Position --> Animate["滑入动画"]
    Animate --> Wait["等待外部点击或 ESC"]
    Wait --> Close(["Hide()"])
```

**图示来源**
- [TrayFlyoutWindow.cs:146-199](file://src/AgentDock.App/TrayFlyoutWindow.cs#L146-L199)
- [TrayFlyoutWindow.cs:200-243](file://src/AgentDock.App/TrayFlyoutWindow.cs#L200-L243)
- [TrayFlyoutWindow.cs:245-305](file://src/AgentDock.App/TrayFlyoutWindow.cs#L245-L305)
- [TrayFlyoutWindow.cs:364-381](file://src/AgentDock.App/TrayFlyoutWindow.cs#L364-L381)

### 高度与定位时序

```mermaid
sequenceDiagram
    participant Window as "TrayFlyoutWindow"
    participant Control as "TrayStatusControl"
    participant WndProc as "Win32 消息循环"
    participant Taskbar as "Shell_TrayWnd"

    Window->>Control: Measure(360 宽, 无限高)
    Control-->>Window: DesiredSize
    Window->>Taskbar: FindWindow 取任务栏上沿
    Taskbar-->>Window: 任务栏矩形
    Window->>Window: ComputeTargetPosition()
    Window->>WndProc: SetWindowPos(x, y)
    Window->>Window: Show() 并启动动画
    Window->>WndProc: WM_NCCALCSIZE → 非客户区为零
    Window->>WndProc: WM_NcHitTest → HtClient
```

**图示来源**
- [TrayFlyoutWindow.cs:318-348](file://src/AgentDock.App/TrayFlyoutWindow.cs#L318-L348)
- [TrayFlyoutWindow.cs:364-381](file://src/AgentDock.App/TrayFlyoutWindow.cs#L364-L381)
- [TrayFlyoutWindow.cs:493-547](file://src/AgentDock.App/TrayFlyoutWindow.cs#L493-L547)

### 公开事件契约

| 成员 | 类型 | 语义 |
|---|---|---|
| `FullPanelRequested` | `Action` | 状态卡片要求打开宿主主面板，弹窗应先隐藏再派发 |
| `Closed` | `Action` | 动画收拢完毕、窗口真正隐藏后触发 |
| `IsVisible` | `bool` | 反映 `AppWindow.IsVisible`，供外部点击校验使用 |
| `Toggle()` | 方法 | 开关托盘弹窗 |
| `Show()` | 方法 | 定位、显示并滑入 |
| `Hide()` | 方法 | 停止轮询、执行收起动画并隐藏 |

`FullPanelRequested` 在构造时被绑定到 `Hide()` 与委托调用；`CloseRequested` 绑定到 `Hide()`；`ContentChanged` 绑定到 `ApplyContentSize`，从而让窗口高度随 Agent 数量自动变化。

**本节来源**
- [TrayFlyoutWindow.cs:146-199](file://src/AgentDock.App/TrayFlyoutWindow.cs#L146-L199)
- [TrayFlyoutWindow.cs:245-305](file://src/AgentDock.App/TrayFlyoutWindow.cs#L245-L305)
- [TrayFlyoutWindow.cs:318-348](file://src/AgentDock.App/TrayFlyoutWindow.cs#L318-L348)
- [TrayFlyoutWindow.cs:384-484](file://src/AgentDock.App/TrayFlyoutWindow.cs#L384-L484)

## TrayStatusControl：轻量状态卡片

### 订阅模型

`TrayStatusControl` 通过构造函数接收 `AgentDockClient`，在 `Loaded` 中订阅 `ConnectionChanged`、`AgentInfoReceived`、`AgentStateReceived`、`MessageReceived` 和 `AgentUnregisteredReceived`。这些事件都走 `DispatcherQueue.TryEnqueue` 切回 UI 队列，避免后台数据更新直接修改 XAML。

`_agents` 使用 `StringComparer.OrdinalIgnoreCase` 保存 `AgentViewModel`；`_nodes` 保存 `FrameworkElement` 节点，便于按 AgentId 找到旧行以便后续替换。`RefreshAsync` 清空旧数据、调用 `ConnectAsync()`、重建 Agent 行和最近消息，并把连接文本设为「已连接」；异常路径显示「服务未启动」。

### 空 Agent 提示

`RebuildAgents` 清除 `AgentPanel.Children` 与 `_nodes`。如果 `_agents.Count == 0`，添加一行「暂无 Agent」，其前景使用 `TextFillColorSecondaryBrush`，然后直接触发 `ContentChanged`。这样既符合用户预期，也能保持窗口高度稳定。

### AgentRowState 与可见性切换

每个 Agent 行创建时记录以下引用：

| 字段 | 类型 | 作用 |
|---|---|---|
| `LatestInfo` | `AgentInfo` | 判断当前行对应的图标 URL 是否仍是最新 |
| `LetterAvatar` | `TextBlock` | 字母头像 |
| `IconImage` | `Image` | 网络或本地图标 |
| `Tile` | `Border` | 头像底色容器 |

`AgentRowState` 把这些对象聚合在一起，避免每次重建行都持有散乱引用。创建状态徽章时使用不同颜色区分 Working、Completed、WaitingForInput、AwaitingApproval、Error 和 Offline。

`LoadAgentIconAsync` 的行为如下：

1. 图标 URL 为空或空白时直接返回，保持字母头像。
2. 从缓存取得 `ImageSource`；失败返回 `null`。
3. 校验当前行仍然存在，并且 `row.Tag.LatestInfo.IconUrl` 与待加载 URL 相同。
4. 设置 `IconImage.Source`，把 `IconImage.Visibility` 设为 `Visible`，把 `LetterAvatar.Visibility` 设为 `Collapsed`。
5. 把 `Tile.Background` 设为 `null`，取消彩色底色。

第三步的关键在于“同一行可能在卸载前已被重建”。如果 Agent 重新注册并更换了 iconUrl，旧异步回调不应覆盖新行的显示状态。

### 连线变化时的内容变更

`SetConnection` 根据连接状态改变连接点颜色和文案；`OnConnectionChanged` 将其排入 UI 队列。`ApplyAgentInfo`、`ApplyAgentState`、`RebuildAgents`、`RebuildMessages` 都会触发 `ContentChanged`。窗口收到该事件后重新测量内容，并按固定底边规则重新定位，从而保持弹窗始终紧贴任务栏下方。

```mermaid
flowchart LR
    Hub["Hub 事件"] --> Info["AgentInfoReceived"]
    Hub --> State["AgentStateReceived"]
    Hub --> Msg["MessageReceived"]
    Hub --> Unreg["AgentUnregisteredReceived"]

    Info --> Agents["_agents 字典"]
    State --> Agents
    Msg --> Messages["当前消息集合"]
    Unreg --> Agents

    Agents --> Rebuild["RebuildAgents"]
    Messages --> RebuildMsg["RebuildMessages"]
    Rebuild --> Row["AgentRowState"]
    RebuildMsg --> MessageRows["最近消息"]
    Rebuild --> Notify["ContentChanged"]
    RebuildMsg --> Notify
```

**图示来源**
- [TrayStatusControl.xaml.cs:14-99](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L14-L99)
- [TrayStatusControl.xaml.cs:143-195](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L143-L195)
- [TrayStatusControl.xaml.cs:300-372](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L300-L372)

**本节来源**
- [TrayStatusControl.xaml:1-55](file://src/AgentDock.App/TrayStatusControl.xaml#L1-L55)
- [TrayStatusControl.xaml.cs:14-99](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L14-L99)
- [TrayStatusControl.xaml.cs:101-195](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L101-L195)
- [TrayStatusControl.xaml.cs:197-265](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L197-L265)

## AgentIconCache：图标缓存层

### 组件结构

`AgentIconCache` 是静态类，对外暴露唯一的公共方法 `GetAsync(string? iconUrl)`。内部维护三个核心资源：

| 成员 | 类型 | 职责 |
|---|---|---|
| `Http` | `static HttpClient` | 网络请求，超时 10 秒 |
| `MemoryCache` | `Dictionary<string, ImageSource>` | 进程内去重，使用大小写不敏感比较 |
| `Gate` | `SemaphoreSlim` | 保证同一 URL 并发下载只有一个 IO 操作 |
| `CacheDirectory` | `string` | `%LOCALAPPDATA%\AgentDock\icons` |

### 读取流程

`GetAsync(iconUrl)` 首先跳过空值，然后在内存锁中查缓存。命中就立刻返回；未命中再进入 `Gate.WaitAsync()`。临界区内做一次双重检查，因为另一个线程可能已经下载并写入缓存。

随后调用 `EnsureLocalFileAsync` 得到本地文件路径；如果为空，方法返回 `null`，调用方回退到字母头像。成功时尝试 `BitmapImage`，异常后尝试 `SvgImageSource`，仍失败就把 `source` 置空。只有最终源不为 `null` 才写入内存缓存。

```mermaid
flowchart TD
    Input(["GetAsync(iconUrl)"]) --> NullCheck{"URL 为空?"}
    NullCheck -->|是| ReturnNull["返回 null"]
    NullCheck -->|否| MemLock["加内存锁并查询"]
    MemLock --> Hit{"内存命中?"}
    Hit -->|是| ReturnCached["返回缓存 ImageSource"]
    Hit -->|否| Gate["Gate.WaitAsync()"]
    Gate --> DoubleCheck["双重检查内存缓存"]
    DoubleCheck --> Local["EnsureLocalFileAsync(iconUrl)"]
    Local --> LocalNull{"本地文件有效?"}
    LocalNull -->|否| Release["释放 Gate 并返回 null"]
    LocalNull -->|是| Bitmap["BitmapImage"]
    Bitmap --> BmpOk{"成功?"}
    BmpOk -->|是| SaveMem["写入内存缓存"]
    BmpOk -->|否| Svg["SvgImageSource"]
    Svg --> SvgOk{"成功?"}
    SvgOk -->|是| SaveMem
    SvgOk -->|否| Fail["source = null"]
    SaveMem --> Exit(["返回 ImageSource 或 null"])
    Fail --> Exit
```

**图示来源**
- [AgentIconCache.cs:32-83](file://src/AgentDock.App/AgentIconCache.cs#L32-L83)

### 本地文件命名规则

`EnsureLocalFileAsync` 的逻辑如下：

1. 必须能解析为绝对 URI，否则返回 `null`。
2. `file://` 协议直接返回本地路径，且要求文件确实存在。
3. HTTP 和 HTTPS 使用 `SHA256` 对 UTF-8 编码的原始 URL 求哈希，再截取十六进制字符串的前 24 个字符作为文件名主体。
4. 拼接扩展名；如果原路径无扩展名，追加 `.img`。
5. 优先返回已有本地文件，避免重复 IO。
6. 网络请求失败或非成功状态码时返回 `null`。
7. 成功响应按流复制到磁盘。

前 24 位十六进制长度较短，但足够避免常见 URL 碰撞，同时保持单个文件名字符串较短。SHA256 输入必须是原始 URL 字面量，所以带查询参数的不同链接会产生不同文件名。

由于 `MemoryCache` 使用 `StringComparer.OrdinalIgnoreCase`，同一个 agent 在不同连接间反复加载相同 URL 不会重复走网络和磁盘；但跨进程也不会共享这份内存缓存。

### 为什么相同 Agent 不会重复 IO

第一次请求：

- 内存未命中。
- 进入 Gate 临界区。
- 本地文件不存在。
- 发起网络请求。
- 落盘并写入内存。

第二次请求同一 URL：

- 内存命中，直接返回。
- 不走 Gate、不走网络、不读写磁盘。

第三次请求同一 Agent 但不同 iconUrl：

- URL 不同，哈希不同，本地文件名也不同。
- 即使缓存里已有其他 Icon 文件，也不会命中。
- 会重复检查本地文件和下载，因此尽量保持 Agent 注册信息里的 iconUrl 稳定。

**本节来源**
- [AgentIconCache.cs:1-15](file://src/AgentDock.App/AgentIconCache.cs#L1-L15)
- [AgentIconCache.cs:32-83](file://src/AgentDock.App/AgentIconCache.cs#L32-L83)
- [AgentIconCache.cs:85-140](file://src/AgentDock.App/AgentIconCache.cs#L85-L140)

## 依赖关系分析

TrayFlyoutWindow 依赖 WinUI 窗口、XAML 根布局、桌面亚克力背景和 DWM。状态卡片依赖 `AgentDockClient` 提供的 Hub 事件与消息集。图标缓存依赖 .NET `HttpClient`、文件系统与 XAML 的 `ImageSource` 族类型。

```mermaid
classDiagram
    class TrayFlyoutWindow {
        +IsVisible bool
        +Toggle() void
        +Show() void
        +Hide() void
        -ApplyContentSize() void
        -ComputeTargetPosition() tuple
        -PollOutsideClick() void
        -OnWindowMessage(hWnd, msg, wParam, lParam) IntPtr
    }

    class TrayStatusControl {
        +OpenFullPanelRequested Action
        +CloseRequested Action
        +ContentChanged Action
        -_agents Dictionary
        -_nodes Dictionary
        -RebuildAgents() void
        -LoadAgentIconAsync(agent) Task
    }

    class AgentIconCache {
        +GetAsync(iconUrl) Task~ImageSource?~
        -EnsureLocalFileAsync(iconUrl) Task~string?~
    }

    class AgentRowState {
        +LatestInfo AgentInfo
        +LetterAvatar TextBlock
        +IconImage Image
        +Tile Border
    }

    TrayFlyoutWindow --> TrayStatusControl : "承载"
    TrayStatusControl --> AgentIconCache : "下载图标"
    TrayStatusControl --> AgentRowState : "创建并保存"
```

**图示来源**
- [TrayFlyoutWindow.cs:42-145](file://src/AgentDock.App/TrayFlyoutWindow.cs#L42-L145)
- [TrayStatusControl.xaml.cs:14-37](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L14-L37)
- [TrayStatusControl.xaml.cs:244-265](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L244-L265)
- [AgentIconCache.cs:12-25](file://src/AgentDock.App/AgentIconCache.cs#L12-L25)

**本节来源**
- [TrayFlyoutWindow.cs:42-145](file://src/AgentDock.App/TrayFlyoutWindow.cs#L42-L145)
- [TrayStatusControl.xaml.cs:14-37](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L14-L37)
- [AgentIconCache.cs:12-25](file://src/AgentDock.App/AgentIconCache.cs#L12-L25)

## 性能与设计权衡

| 决策 | 收益 | 代价 |
|---|---|---|
| 不使用 Flyout | 可精确控制任务栏间隙、投影、圆角 | 需要自己处理 Win32 窗口消息与窗口风格 |
| 绝对定位 | 弹窗底边稳定贴近任务栏 | 必须跟踪任务栏矩形和 DPI 缩放 |
| 40 毫秒轮询外部点击 | 窗口未被聚焦也能关闭 | 比事件模型多占少量 CPU 周期 |
| 700 毫秒外部点击抑制 | 避免点击窗口外后立即再次弹开 | 短时间双击托盘可能被吞掉 |
| 期望高度测量 | 高度随内容自适应 | 不能频繁测量，已由 `_applyingSize` 保护 |
| SemaphoreSlim + 双检查 | 同一 URL 并发只发一个网络请求 | 短暂等待 Gate 的线程会阻塞 |
| SHA256 前 24 位文件名 | 地址空间分散，减少冲突概率 | 不能还原原始 URL，也无法按 URL 枚举 |
| Bitmap 失败转 Svg | SVG 适合图标场景，体积较小 | 需要额外解析步骤，极端损坏文件仍回退 null |
| 内存缓存仅进程内 | 实现简单，无需序列化 | 重启或新进程仍需再次下载 |

测试脚本通过 `user32.dll` 的 `EnumWindows`、`GetWindowRect`、`IsWindowVisible` 枚举进程可见窗口，并用 `primary screen bounds` 截屏。它会报告弹窗位置、宽度及距离任务栏的物理像素差和逻辑 DIP 差，适合回归 DPI=150% 等缩放场景。

**本节来源**
- [TrayFlyoutWindow.cs:245-348](file://src/AgentDock.App/TrayFlyoutWindow.cs#L245-L348)
- [AgentIconCache.cs:32-140](file://src/AgentDock.App/AgentIconCache.cs#L32-L140)
- [verify-tray-flyout.ps1:1-102](file://tests/e2e/verify-tray-flyout.ps1#L1-L102)

## 故障诊断

### 点击托盘只弹一次

可能原因：

1. 两次点击间隔小于 450 毫秒，第二次被 `ToggleDebounceMs` 忽略。
2. 上次是通过外部点击关闭，剩余抑制时间未达到 700 毫秒。
3. 首次 `Show` 抛异常进入 `catch`，但错误仅写入日志。
4. `LastToggleAt` 使用时间戳判断去抖，但时间比较依赖统一时钟语义。

排查建议：

- 连续手动点击两次，确认间隔大于 450 毫秒。
- 点击弹窗外部后再点击托盘，观察是否需要等待约 700 毫秒。
- 查看 `AgentDockLog` 中是否出现 `TrayFlyoutWindow.Show failed`。
- 检查托盘点击是否真的到达 `Toggle()`，而不是只触发了单播事件但没有转发。

### 窗口被任务栏遮挡

`ComputeTargetPosition` 依赖 `Shell_TrayWnd` 的 `GetWindowRect`。如果该句柄为空或返回无效矩形，会退回已有窗口位置。也可能出现任务栏在多显示器场景中出现在非工作区的情况。

排查建议：

- 用 `verify-tray-flyout.ps1` 观察 `gap_px` 是否接近 18（DPI=150%）。
- 把 DPI 分别设为 100%、125%、150%、200%，检查间距换算是否正常。
- 确认 `GetWindowRect` 返回的 `Top` 确实是任务栏上沿。
- 使用 `DisplayArea.GetFromPoint` 的工作区夹紧结果判断弹窗是否被挤出主显示器。

### 高度不正确

如果使用了 `ActualHeight`，窗口不会再随 Agent 数量增大。正确流程应满足：

1. `ContentChanged` 通知窗口。
2. `ApplyContentSize` 检查 `_applyingSize` 和 `_animating`。
3. `MeasureContentHeightDip` 在无限高度下测量。
4. 算出包含框架内边距的目标宽高。
5. 变化小于 2 像素时短路。
6. 调整窗口后重新定位。

排查建议：

- 逐步增加 Agent，确认行高是否变化。
- 观察 `ApplyContentSize` 是否被 `_applyingSize` 或 `_animating` 短路。
- 确认 `Measure` 传入的是 `double.PositiveInfinity`，而不是固定高度。

### 边缘锯齿

圆角和阴影由 DWM 提供。如果使用 `SetBorderAndTitleBar(false, false)`、`SetWindowRgn` 或自定义裁剪区域，会丢失投影或产生锯齿。当前实现通过保留 `WS_THICKFRAME` 并使用 `WM_NCCALCSIZE` 抹掉标题栏来规避这些问题。

排查建议：

- 不要手动裁剪窗口区域。
- 检查 `ApplyDwmAppearance` 是否抛出异常。
- 检查 `DwmSetWindowAttribute` 返回值是否为 0。
- 观察缩放大于 100% 时，圆角是否清晰。

### 内容被裁剪

最常见原因是没有使用 `DesiredSize.Height`，或者窗口宽度被固定而内容换行溢出。`TrayStatusControl` 顶部 Grid 使用 Auto 行定义，ScrollViewer 有 `MaxHeight="380"`，超出部分应由垂直滚动条展示，而不是被窗口裁剪。

排查建议：

- 确认 Agent 名称、Activity、消息文字支持 `TextTrimming.CharacterEllipsis`。
- 检查 ScrollViewer 是否出现水平滚动条（代码禁用水平滚动）。
- 观察 `ApplyContentSize` 计算的 target height 是否超过 `MaxHeightDip`。
- 检查是否误用 `LayoutUpdated` 直接读取 `ActualHeight`。

### 外部点击未关闭

如果 `PollOutsideClick` 没有运行，或光标检测失败，弹窗将保持打开。可能的原因：

1. 外部点击轮询定时器被提前停止。
2. `_closing` 或 `!IsVisible` 条件短路。
3. `ShowGraceMs` 尚未结束，托盘按下仍在保护期内。
4. 轮询周期内鼠标状态高位未设置，`GetAsyncKeyState(VkLeftButton)` 漏检。
5. `GetCursorPos` 或可见矩形计算失败。

排查建议：

- 点击窗口外，等待 1～2 秒。
- 确认 40 毫秒轮询仍在运行，没有在 `Hide()` 中被遗漏。
- 检查 `TryGetVisibleRect` 是先用 `DwmExtendedFrameBounds`，再回退到 `GetWindowRect`。
- 检查光标是否真的位于窗口外部。

### 图标下载慢

`HttpClient.Timeout` 固定为 10 秒。网络延迟、代理、DNS 或目标主机响应慢都会导致长时间等待。由于 `Gate` 串行化同一 URL 的下载，多个相同 Agent 不会并行拉取，但它们仍会依次等待。

排查建议：

- 在代理环境下单独请求同一段 iconUrl。
- 观察日志是否包含超时或网络异常。
- 检查磁盘目录是否已经生成对应文件。
- 对于离线场景，确认本地文件是否存在，因为 file URI 只做存在性检查。

### SVG 报错

图片初始化先尝试 `BitmapImage`，失败后才尝试 `SvgImageSource`。SVG 可能因路径、颜色或版本问题解析失败，此时 `source` 会被置空，界面回退到字母头像。

排查建议：

- 用浏览器打开 SVG 地址，确认不是 404 或损坏文件。
- 检查下载得到的本地文件后缀是否与扩展名一致。
- 确认 SVG 不是纯二进制 PNG/JPG 被命名为 svg。
- 在开发者工具或日志中观察是否有 `SvgImageSource` 异常。

### 离线文件不存在

`EnsureLocalFileAsync` 对 `uri.IsFile` 分支只做 `File.Exists(uri.LocalPath)` 判断，找不到文件时返回 `null`。这意味着缓存缺失或文件删除后，下一次加载会从原始 iconUrl 重新尝试解析，而不是继续使用旧图。

排查建议：

- 检查 `%LOCALAPPDATA%\AgentDock\icons` 目录下是否存在哈希命名文件。
- 确认原始 URL 是可访问的文件路径。
- 对离线 Agent，确保 iconUrl 指向存在的本地文件。
- 如果文件存在但无法以随机访问流打开，`BitmapImage` 异常会落入 SVG 分支。

### Windows API 相关检查清单

| 检查项 | 关注点 |
|---|---|
| `FindWindow` | 类名 `Shell_TrayWnd` 是否可用，句柄是否为空 |
| `GetWindowRect` | 任务栏和弹窗矩形是否左右/上下正常 |
| `GetWindowLongPtrW` | 样式修改前是否读回原值 |
| `SetWindowLongPtrW` | 是否抛出平台调用异常 |
| `DwmSetWindowAttribute` | 返回码是否为 0 |
| `DwmGetWindowAttribute` | `DwmExtendedFrameBounds` 是否返回合法矩形 |
| `CallWindowProc` | 默认分支是否交由原窗口过程处理 |
| DPI | 缩放值由 `GetDpiForWindow` 得到，除 96 得到浮点 Scale |
| 权限 | 图标目录创建需写入 `%LOCALAPPDATA\AgentDock` |
| 网络状态码 | `IsSuccessStatusCode` 为假时丢弃响应 |
| HTTP 超时 | 固定 10 秒，长时间 404 仍会完成请求 |

### 测试方法

建议使用端到端脚本配合手动复现：

1. 构建 AgentDock 应用并确保服务可连。
2. 运行 `tests/e2e/verify-tray-flyout.ps1`。
3. 检查输出的第一个弹窗宽度是否落在 300～900 之间，高度小于 800。
4. 对比 `gap_px` 与 18 的差距，注意 DPI 影响。
5. 第二次点击应得到 `CLOSED OK`。
6. 第三次点击应重新弹出，而不是停留在关闭状态。
7. 人工检查截图中是否有黑块、圆角、投影和内容裁剪。

**本节来源**
- [TrayFlyoutWindow.cs:146-348](file://src/AgentDock.App/TrayFlyoutWindow.cs#L146-L348)
- [TrayFlyoutWindow.cs:384-547](file://src/AgentDock.App/TrayFlyoutWindow.cs#L384-L547)
- [TrayStatusControl.xaml.cs:101-195](file://src/AgentDock.App/TrayStatusControl.xaml.cs#L101-L195)
- [AgentIconCache.cs:32-140](file://src/AgentDock.App/AgentIconCache.cs#L32-L140)
- [verify-tray-flyout.ps1:1-102](file://tests/e2e/verify-tray-flyout.ps1#L1-L102)

## 结论

托盘弹窗的核心难点不在 XAML 渲染本身，而在与 Windows 外壳的精确定位：任务栏上沿、DPI 缩放、窗口框架内边距、DWM 圆角投影，以及与 WinUI 自身布局约定的边界。`TrayFlyoutWindow` 用四条硬约束替代 Flyout，换取可控的底边对齐和视觉一致性；`TrayStatusControl` 把 Hub 事件收敛成稳定的视图更新模型，并通过 `ContentChanged` 让弹窗高度随 Agent 数动态调整；`AgentIconCache` 用 SHA256 文件名、进程内去重和 `SemaphoreSlim` 避免重复 IO，同时在网络失败、文件缺失和图片解码失败时回退到字母头像。

这套设计降低了与 WinUI Flyout 行为的耦合，但也引入了 Win32 窗口消息和轮询机制。未来若需要改进，可以考虑保留当前定位思路的同时优化轮询频率、扩展图标缓存失效策略，或增加更明确的调试日志，但仍应避免回到 Flyout 带来的投影和内边距限制。