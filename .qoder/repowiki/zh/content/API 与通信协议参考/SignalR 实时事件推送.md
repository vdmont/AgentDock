# SignalR 实时事件推送

<cite>
**本文引用的文件**
- [Program.cs](file://src/AgentDock.Service/Program.cs)
- [HubBroadcaster.cs](file://src/AgentDock.Service/HubBroadcaster.cs)
- [EventStore.cs](file://src/AgentDock.Service/EventStore.cs)
- [AgentRegistryMonitor.cs](file://src/AgentDock.Service/AgentRegistryMonitor.cs)
- [App.xaml.cs](file://src/AgentDock.App/App.xaml.cs)
- [AgentDockClient.cs](file://src/AgentDock.App/AgentDockClient.cs)
- [AgentHub.cs](file://src/AgentDock.Core/AgentHub.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [03-protocols.md](file://docs/wiki/03-protocols.md)
</cite>

## 目录

1. [文档目标与适用范围](#文档目标与适用范围)
2. [服务端进程、端口与权限边界](#服务端进程端口与权限边界)
3. [客户端连接建立方式](#客户端连接建立方式)
4. [浏览器与外部消费者可用地址](#浏览器与外部消费者可用地址)
5. [核心数据结构：事件、载荷与状态视图](#核心数据结构事件载荷与状态视图)
6. [SignalR 广播通道与事件字段规范](#signalr-广播通道与事件字段规范)
7. [内部实现机制](#内部实现机制)
8. [不同消费者的订阅骨架](#不同消费者的订阅骨架)
9. [连接问题排查](#连接问题排查)
10. [UI 线程与消息更新注意要点](#ui-线程与消息更新注意要点)
11. [性能与可扩展性建议](#性能与可扩展性建议)

### 文档目标与适用范围

本文面向三类消费者：

- WinUI 桌面客户端。
- 托盘弹窗与托盘状态页面。
- 通过 `/hubs/agentdock` 订阅 SignalR 的其他消费者，包括 PowerShell、原生 JavaScript / TypeScript、Node.js、Python、C++ 等 SignalR 客户端运行时。

读者不需要了解全部项目，但需要理解一件事：所有 Agent、任务、消息和运行态变化，都经过 `AgentHub.PublishAsync` 写入 `HubEvent`；`HubBroadcaster` 再把 `ReceiveEvent` 广播给已连接的 Socket 端点，同时持久化到 SQLite 的 `events` 表，并派生出调用链记录。因此，任何一个合法消费者都可以通过同一频道获得一致视图，而不是各自轮询全量状态。

信号本身是最终一致性广播，不是可靠事务投递；消费者应当以最新快照为权威源，用事件做增量驱动。

### 服务端进程、端口与权限边界

服务监听 `http://127.0.0.1:{port}`，默认端口由配置键 `AgentDock:Port` 决定，默认值是 `18765`。启动时会创建一个进程级互斥对象 `Local\AgentDock.Service`，重复启动的服务进程直接返回，不会重复绑定相同 URL。

URL、SignalR Hub 路由和认证相关设置集中在服务构造及管线中：

| 配置项或路径 | 作用 | 默认值或行为 |
|---|---|---|
| `AgentDock:Port` | 本地服务监听端口 | `18765` |
| `http://127.0.0.1:{port}/hubs/agentdock` | SignalR Hub 路由 | 唯一实时通道入口 |
| `X-AgentDock-Token` | HTTP 请求头中的身份令牌 | 所有受保护端点校验 |
| `AGENTDOCK_TOKEN` | 进程环境变量中的相同令牌 | 由服务启动后设置 |
| `/health` | 存活与健康检查 | 成功直接返回 OK，不进入授权中间件 |
| `/api/state` | 拉取 agents、states、tasks、messages 完整快照 | 受相同 Token 中间件保护 |
| `/mcp` | MCP HTTP 传输端点 | 与实时通道隔离 |

令牌在服务构建完成后从 `LocalSecurity` 取出并写入环境变量 `AGENTDOCK_TOKEN`，而所有 REST 与 Hub 请求都会经过统一安全中间件。未携带正确令牌的请求会收到 `401 Unauthorized`，响应体包含 `error` 字段。因此，浏览器开发者工具调试时，必须在同一个用户会话下执行，并由宿主或登录流程先写出本地令牌文件；不能简单地在任意终端发起不受保护的跨用户请求。

```mermaid
flowchart TD
    Start["进程启动"] --> MutexCheck["创建 Local\\AgentDock.Service 互斥体"]
    MutexCheck --> OnlyOnce{"是否为首个实例"}
    OnlyOnce -->|否| Exit["直接退出"]
    OnlyOnce -->|是| Build["初始化 WebApplicationBuilder"]
    Build --> Port["读取 AgentDock:Port 并绑定 http://127.0.0.1:port"]
    Port --> Register["注册 AgentHub、AgentOrchestrator、AgentRegistry<br/>EventStore、MailStore、HubBroadcaster 等"]
    Register --> Middleware["添加统一授权中间件"]
    Middleware --> Routes["注册 REST、/hubs/agentdock、/mcp"]
    Routes --> Environment["写入 AGENTDOCK_TOKEN 环境变量"]
    Environment --> Run["app.Run() 等待请求"]
```

**图示来源**
- [Program.cs:1-20](file://src/AgentDock.Service/Program.cs#L1-L20)
- [Program.cs:21-60](file://src/AgentDock.Service/Program.cs#L21-L60)
- [Program.cs:61-90](file://src/AgentDock.Service/Program.cs#L61-L90)
- [Program.cs:180-190](file://src/AgentDock.Service/Program.cs#L180-L190)

**本节来源**
- [Program.cs:1-20](file://src/AgentDock.Service/Program.cs#L1-L20)
- [Program.cs:61-90](file://src/AgentDock.Service/Program.cs#L61-L90)
- [Program.cs:175-190](file://src/AgentDock.Service/Program.cs#L175-L190)

### 客户端连接建立方式

WinUI 客户端在 `App.OnLaunched` 中完成三件重要事情：

1. 通过互斥体 `Local\AgentDock.App` 确保只有一个主窗口实例。
2. 如果设置了 `RunLocalService`，则尝试启动本地服务；失败只写日志，不阻断 UI 初始化。
3. 创建 `AgentDockClient`，再创建并激活 `MainWindow`，然后异步初始化客户端。

`InitializeClientAsync` 仅捕获顶层异常。也就是说，SignalR 握手或初始刷新失败不会被进程抛出，而是让 UI 显示“已断开”状态，后续由 `AgentDockClient` 的自动重连回调持续更新连接文案。

`AgentDockClient` 负责：

- 从 `%LOCALAPPDATA%\AgentDock\service-token` 读取令牌。
- 把令牌同时放入 HTTP 请求头 `X-AgentDock-Token` 和 SignalR 请求头。
- 连接 `http://127.0.0.1:18765/hubs/agentdock`。
- 启用自动重连。
- 在 `ReceiveEvent` 上注册事件处理器。
- 将连接变化转换为 `ConnectionChanged` 事件，便于托盘、设置页和主界面刷新。
- 使用 `SemaphoreSlim` 保证 `ConnectAsync` 内部串行刷新。

`ConnectAsync` 的优先级是“先同步一次 `/api/state` 当前全局快照，再启动连接”。这使新连接能立刻呈现现有 Agent、任务和最近 100 条历史消息，而不是从零开始累积。

```mermaid
sequenceDiagram
    participant OS as "操作系统"
    participant App as "App"
    participant Client as "AgentDockClient"
    participant Service as "AgentDock.Service"
    participant Hub as "AgentHub"
    participant Broadcaster as "HubBroadcaster"
    participant Store as "EventStore"

    OS->>App: "OnLaunched"
    App->>App: "检查本地服务是否运行"
    App->>Client: "new AgentDockClient()"
    App->>Client: "ConnectAsync"
    Client->>Service: "GET /api/state"
    Service-->>Client: "Agents、States、Tasks、Messages"
    Client->>Service: "START http://127.0.0.1:18765/hubs/agentdock"
    Service->>Broadcaster: "ExecuteAsync 开始消费 AgentHub.Events"
    Hub-->>Broadcaster: "Publish HubEvent"
    Broadcaster->>Store: "持久化 events 表"
    Broadcaster->>Service: "Send ReceiveEvent"
    Service-->>Client: "ReceiveEvent(hubEvent)"
```

**图示来源**
- [App.xaml.cs:56-102](file://src/AgentDock.App/App.xaml.cs#L56-L102)
- [App.xaml.cs:143-155](file://src/AgentDock.App/App.xaml.cs#L143-L155)
- [AgentDockClient.cs:18-70](file://src/AgentDock.App/AgentDockClient.cs#L18-L70)
- [AgentDockClient.cs:71-101](file://src/AgentDock.App/AgentDockClient.cs#L71-L101)
- [HubBroadcaster.cs:83-115](file://src/AgentDock.Service/HubBroadcaster.cs#L83-L115)
- [Program.cs:180-183](file://src/AgentDock.Service/Program.cs#L180-L183)

**本节来源**
- [App.xaml.cs:56-102](file://src/AgentDock.App/App.xaml.cs#L56-L102)
- [App.xaml.cs:143-163](file://src/AgentDock.App/App.xaml.cs#L143-L163)
- [AgentDockClient.cs:18-70](file://src/AgentDock.App/AgentDockClient.cs#L18-L70)
- [AgentDockClient.cs:71-123](file://src/AgentDock.App/AgentDockClient.cs#L71-L123)

### 浏览器与外部消费者可用地址

浏览器可以直接打开以下地址进行 SignalR Hub 调试：

| 用途 | URL |
|---|---|
| SignalR Hub WebSocket/长轮询地址 | `http://127.0.0.1:{port}/hubs/agentdock` |
| 健康检查 | `http://127.0.0.1:{port}/health` |
| 当前全局快照 | `http://127.0.0.1:{port}/api/state` |
| Agent 列表 | `http://127.0.0.1:{port}/api/agents` |

浏览器调试必须满足一个前提：请求头 `X-AgentDock-Token` 与服务端 `AGENTDOCK_TOKEN` 一致。`/health` 通常不应被中间件拦截，但其余 API 和 SignalR 路由都属于受保护资源。实际测试时，应先确认服务已在当前用户的 `%LOCALAPPDATA%\AgentDock` 目录下生成 `service-token`，再由同一用户上下文发起请求。

需要注意，SignalR 客户端库在不同语言中的 SDK 名称和包名不同。例如 .NET 使用 `Microsoft.AspNetCore.SignalR.Client`；JavaScript/TypeScript 对应 `@microsoft/signalr`；Python、C++ 等则由各自官方或社区仓库提供。这些不属于本项目源码，因此本文不列举具体依赖版本，但连接逻辑是一致的。

### 核心数据结构：事件、载荷与状态视图

SignalR 消息采用统一信封结构：事件类型在 `hubEvent.Type` 中，载荷在 `hubEvent.Payload` 中。服务端内部用一组并发数据结构维护活跃视图。

| 内部字段 | 集合类型 | 语义 |
|---|---|---|
| `_agents` | `ConcurrentDictionary<string, AgentInfo>` | 在线注册过的 Agent |
| `_states` | `ConcurrentDictionary<string, AgentState>` | Agent 运行状态、当前任务、角色、结果摘要 |
| `_tasks` | `ConcurrentDictionary<string, DockTask>` | 全部任务，含待处理、运行中、已完成和失败任务 |
| `_messages` | `ConcurrentQueue<AgentMessage>` | 最多保留 500 条文本消息 |
| `_events` | `Channel<HubEvent>` | 无界事件流，单生产者、多消费者模型 |
| `_waiters` | `ConcurrentDictionary<Guid, EventWaiter>` | 带超时和谓词匹配的阻塞等待者 |

`HubEvent` 只有 `Type` 和 `Payload`，这是协议简化后的设计：真实负载可能是 `AgentInfo`、`AgentState`、`DockTask` 或 `AgentMessage`。JSON 反序列化时需要按 `Type` 分派。

**本节来源**
- [AgentHub.cs:9-27](file://src/AgentDock.Core/AgentHub.cs#L9-L27)
- [AgentHub.cs:58-70](file://src/AgentDock.Core/AgentHub.cs#L58-L70)
- [AgentHub.cs:149-173](file://src/AgentDock.Core/AgentHub.cs#L149-L173)
- [AgentHub.cs:175-200](file://src/AgentDock.Core/AgentHub.cs#L175-L200)
- [AgentModels.cs:1-26](file://src/AgentDock.Core/AgentModels.cs#L1-L26)
- [AgentModels.cs:43-70](file://src/AgentDock.Core/AgentModels.cs#L43-L70)
- [DockTask.cs:1-31](file://src/AgentDock.Core/DockTask.cs#L1-L31)
- [DockTask.cs:33-60](file://src/AgentDock.Core/DockTask.cs#L33-L60)

```mermaid
classDiagram
    class AgentHub {
        -_agents ConcurrentDictionary
        -_states ConcurrentDictionary
        -_tasks ConcurrentDictionary
        -_messages ConcurrentQueue
        -_events Channel
        -_waiters ConcurrentDictionary
        +Events ChannelReader
        +RegisterAgent(agent, available)
        +SetAvailability(id, available)
        +RemoveAgent(id)
        +CreateTask(task)
        +UpdateTask(task)
        +AddMessage(message)
        +SendMessage(from, to, kind, content, taskId, correlationId)
        +Publish(event)
        +WaitForEventAsync(kind, match, timeout, cancellationToken)
    }

    class HubBroadcaster {
        -_agentHub AgentHub
        -_signalR IHubContext
        -_eventStore EventStore
        -_logger ILogger
        +ExecuteAsync(stoppingToken)
    }

    class EventStore {
        -_connectionString string
        +SaveAsync(hubEvent, cancellationToken)
        +AppendCallLogAsync(entry, cancellationToken)
    }

    class AgentInfo {
        +Id string
        +DisplayName string
        +Kind string
        +AvatarGlyph string
        +AccentHex string
        +Capabilities AgentCapabilities
        +IconUrl string?
        +IsAvailable bool
        +CanLaunchOffline bool
        +LastSeenAt DateTimeOffset?
    }

    class AgentState {
        +AgentId string
        +Status AgentStatus
        +Role AgentRole
        +CurrentTaskId string?
        +Activity string?
        +LastResult string?
        +UpdatedAt DateTimeOffset
    }

    class DockTask {
        +Id string
        +Title string
        +Prompt string
        +LeaderAgentId string
        +AssignedAgentId string
        +RepositoryPath string
        +WorkspacePath string
        +BranchName string
        +Status DockTaskStatus
        +ParentTaskId string?
        +StartedAt DateTimeOffset?
        +CompletedAt DateTimeOffset?
        +CompletionMode CompletionMode
    }

    HubBroadcaster --> AgentHub : "读取 Events"
    HubBroadcaster --> EventStore : "持久化事件"
    AgentHub --> AgentInfo : "维护和广播"
    AgentHub --> AgentState : "维护和广播"
    AgentHub --> DockTask : "创建并广播"
```

**图示来源**
- [AgentHub.cs:9-27](file://src/AgentDock.Core/AgentHub.cs#L9-L27)
- [AgentHub.cs:29-57](file://src/AgentDock.Core/AgentHub.cs#L29-L57)
- [AgentHub.cs:58-70](file://src/AgentDock.Core/AgentHub.cs#L58-L70)
- [HubBroadcaster.cs:1-25](file://src/AgentDock.Service/HubBroadcaster.cs#L1-L25)
- [HubBroadcaster.cs:83-115](file://src/AgentDock.Service/HubBroadcaster.cs#L83-L115)
- [EventStore.cs:1-27](file://src/AgentDock.Service/EventStore.cs#L1-L27)
- [AgentModels.cs:43-70](file://src/AgentDock.Core/AgentModels.cs#L43-L70)
- [DockTask.cs:33-60](file://src/AgentDock.Core/DockTask.cs#L33-L60)

### SignalR 广播通道与事件字段规范

SignalR Hub 类本身是空的桥接类型，实际方法由服务端 `IHubContext<AgentDockSignalRHub>` 转发。客户端订阅的是名为 `ReceiveEvent` 的方法，参数是一个 `HubEvent` 对象，其中：

| 字段 | 含义 |
|---|---|
| `hubEvent.Type` | 事件标识，即 `hubEvent.kind` 的实际实现字段 |
| `hubEvent.Payload` | 事件载荷，类型随事件变化 |

下表列出服务端主要事件及其载荷。

| `hubEvent.Type` | 触发时机 | 载荷类型 | 字段重点 |
|---|---|---|---|
| `agent.registered` | Agent 注册成功 | `AgentInfo` | `Id`、`DisplayName`、`Kind`、`AvatarGlyph`、`AccentHex`、`IconUrl`、`Capabilities`、`IsAvailable`、`CanLaunchOffline`、`LastSeenAt` |
| `agent.availability` | 心跳刷新、离线 detach、注销或可用性变化 | `AgentInfo` | `Id`、`IsAvailable`、`LastSeenAt` |
| `agent.state` | Agent 运行状态、活动、角色、最后结果变更 | `AgentState` | `AgentId`、`Status`、`Role`、`CurrentTaskId`、`Activity`、`LastResult`、`UpdatedAt` |
| `agent.unregistered` | Agent 被移除 | `AgentInfo` | `Id` |
| `task.created` | 新任务入队 | `DockTask` | `Id`、`Title`、`Prompt`、`LeaderAgentId`、`AssignedAgentId`、`RepositoryPath`、`WorkspacePath`、`BranchName`、`Status`、`CreatedAt` |
| `task.updated` | 任务状态进展、完成、失败、审批、输入等待 | `DockTask` | 以上字段加 `StartedAt`、`CompletedAt`、`Result`、`Error`、`CompletionMode`、`OutputsJson`、`SelfCheck`、`MergeSummary` |
| `message` | 用户消息、Agent 消息、邮箱投递、系统通知 | `AgentMessage` | `Id`、`FromAgentId`、`ToAgentId`、`Kind`、`Content`、`CreatedAt`、`TaskId`、`CorrelationId` |

#### agent.registered

Agent 通过注册接口登记后，服务端会把 `AgentInfo` 写入 `_agents`。若已有该 Agent 的运行态，会复用并调整其 `AgentState.Status`；否则新建 `AgentState`，初始状态根据 `IsAvailable` 选择 `Idle` 或 `Offline`。此后立即广播 `agent.registered`。

`AgentInfo.IsAvailable` 表示是否能承接任务；`AgentState.Status` 表达它当前是否在空闲、工作、等待输入、等待审批、已完成或报错。两者语义不同：一个 Agent 可以已注册且不可用，也可以在离线后重新变为空闲。

#### agent.availability

当心跳刷新、长时间没有心跳的 Agent 被视为离线、显式 detach 或注销时，会更新 `_agents[agentId].IsAvailable` 并广播 `agent.availability`。如果同时存在 `AgentState`，还会进一步广播 `agent.state`，把离线 Agent 的状态改为 `Offline`，或者在恢复时回到 `Idle`。

消费者可以把 `agent.availability` 作为轻量连通性信号，把 `agent.state` 作为界面图标、气泡和最后活动时间更新的权威来源。

#### agent.state

`agent.state` 是最常出现的增量事件之一，涵盖：

- 首次注册后产生的初始状态。
- `SetAvailability` 引起的离线/上线切换。
- Agent 开始工作、完成工作、报告错误。
- `SetState` 传入新 `taskId` 或 `role`。
- `CompleteAgent` 清空当前任务并把状态置为 `Completed`。

`AgentState.UpdateAt` 可用于 UI 去抖：多次快速刷新可合并成一次图标或时间线更新。`CurrentTaskId` 应与 `task.updated` 中的任务 ID 保持一致，从而判断某个 Agent 正在处理哪个分支任务。

#### task.created

新任务由编排层提交后写入 `_tasks`，并广播 `task.created`。`DockTask` 关键字段如下：

| 字段 | 类型 | 含义 |
|---|---|---|
| `Id` | string | 任务主键 |
| `Title` | string | 展示标题 |
| `Prompt` | string | 原始指令，可较长 |
| `LeaderAgentId` | string | 负责协调的主 Agent |
| `AssignedAgentId` | string | 当前执行 Agent |
| `RepositoryPath` | string | 仓库物理路径 |
| `WorkspacePath` | string | 工作副本路径 |
| `BranchName` | string | 临时分支名 |
| `Status` | `DockTaskStatus` | 初始通常为 `Queued` |
| `CreatedAt` | DateTimeOffset | 进入队列的时间 |
| `ParentTaskId` | string? | 委派任务的父任务 |
| `StartedAt` | DateTimeOffset? | 真正开始时间 |
| `CompletedAt` | DateTimeOffset? | 完成、失败或取消时间 |
| `Result` | string? | 输出总结 |
| `Error` | string? | 错误信息 |
| `AllowNoChanges` | bool | 是否允许空提交完成 |
| `CompletionMode` | `CompletionMode` | 文件变更、仅总结、需审批 |
| `OutputsJson` | string? | 结构化输出 |
| `SelfCheck` | string? | 自检说明 |
| `MergeSummary` | string? | 合并摘要 |

对于委派任务，`ParentTaskId` 非空；对于由用户提交的任务，`task.created` 会在调用链回放中被记作 `task.submit`，委派则记作 `task.delegate`。

#### task.updated

运行中的任务通过 `task.updated` 逐步上报状态。`DockTaskStatus` 包括：

| 状态 | 说明 |
|---|---|
| `Queued` | 排队 |
| `Running` | 执行中 |
| `WaitingForInput` | 需要用户输入 |
| `WaitingForApproval` | 需要用户或 Leader Agent 审批 |
| `Merging` | 进入合并阶段 |
| `Completed` | 成功完成 |
| `Failed` | 失败 |
| `Cancelled` | 取消 |
| `NoChanges` | 没有产生预期变更 |
| `InvalidCompletion` | 完成语义非法 |

当 `task.updated` 携带非空 `CompletedAt` 时，`HubBroadcaster` 会把该事件派生为 `task.complete`、`task.fail`、`task.cancel`、`task.nochanges` 或 `task.invalid` 的调用链记录，并根据 `CreatedAt` 与 `CompletedAt` 计算耗时毫秒数。

#### message

`message` 事件表示纯文本通信内容。它可用于：

- Agent 之间传递进展、问题或结果。
- 用户向 Agent 提问。
- 邮件投递成功后产生的提示。
- 系统级通知。

`AgentMessage` 包含 `Id`、`FromAgentId`、`ToAgentId`、`Kind`、`Content`、`CreatedAt`、`TaskId`、`CorrelationId`。`AgentMessageKind` 包括 `System`、`Task`、`Progress`、`Question`、`Approval`、`Result`。

注意消息是“追加型”队列，而不是严格有序事务。如果多个生产线程同时 `Publish`，`Channel` 的 `TryWrite` 会尽量排队；消费者应保持幂等处理，避免对同一条 `AgentMessage.Id` 显示两次。

**本节来源**
- [AgentHub.cs:72-103](file://src/AgentDock.Core/AgentHub.cs#L72-L103)
- [AgentHub.cs:105-147](file://src/AgentDock.Core/AgentHub.cs#L105-L147)
- [AgentHub.cs:149-200](file://src/AgentDock.Core/AgentHub.cs#L149-L200)
- [HubBroadcaster.cs:27-82](file://src/AgentDock.Service/HubBroadcaster.cs#L27-L82)
- [AgentModels.cs:1-26](file://src/AgentDock.Core/AgentModels.cs#L1-L26)
- [AgentModels.cs:43-104](file://src/AgentDock.Core/AgentModels.cs#L43-L104)
- [DockTask.cs:3-31](file://src/AgentDock.Core/DockTask.cs#L3-L31)
- [DockTask.cs:33-98](file://src/AgentDock.Core/DockTask.cs#L33-L98)

### 内部实现机制

#### 事件发布管道

`AgentHub.Publish(HubEvent)` 只做两件事：

1. 把 `HubEvent` 写入 `Channel.Writer`。
2. 立即遍历 `_waiters`，匹配 `Type` 和匹配函数后完成对应的 `TaskCompletionSource`。

`Channel` 创建时关闭了同步续体，并允许多个读取方，这意味着 `HubBroadcaster` 和内部的阻塞等待器可以同时消费同一个事件流。写入失败会返回 `false`，但当前实现不做重试或背压上报；在高吞吐场景下，应关注内存增长和底层写入积压。

`HubBroadcaster.ExecuteAsync` 是 `BackgroundService`，在 Host 启动后启动：

1. 通过 `_agentHub.Events.ReadAllAsync` 消费事件流。
2. 调用 `SendAsync("ReceiveEvent", hubEvent)` 发送给所有 SignalR 客户端。
3. 调用 `EventStore.SaveAsync` 把 `type`、`payload`、`created_at` 写入 SQLite 的 `events` 表。
4. 调用 `AppendCallLogAsync` 记录任务提交、委托、完成、失败、取消、无效完成以及邮件发送。
5. 任何异常只写警告日志，不会因为单个事件失败中断整个广播循环。

事件持久化使用 JSON 序列化原 payloads，因此前端和后端共享的 record 定义变更后，旧事件可能无法反序列化为新版强类型模型。长期消费者应按需要增加版本字段或解析兜底策略。

#### 带超时的阻塞等待

`AgentHub.EventWaiter` 封装了一个 GUID、事件 `kind`、载荷匹配函数和 `TaskCompletionSource<HubEvent>`。调用方进入 `WaitForEventAsync` 的步骤是：

1. 分配 Guid 并创建 waiter。
2. 加入 `_waiters`。
3. 同时等待 `Completion.Task` 和 `Task.Delay(timeout)`。
4. 先完成的返回 `HubEvent`；超时返回 `null`。
5. `finally` 中移除自身，避免泄漏。

`DispatchToWaiters` 会对每个等待者检查事件 `Type` 是否与 `kind` 完全匹配；匹配成功后调用匹配函数，再从字典移除并 `TrySetResult`。由于 Waiter 是逐出型结构，同一连接不应在同一时刻重复注册相同语义的长阻塞等待，除非确实在做重放或补偿查询。

```mermaid
flowchart TD
    Publish["Publish(HubEvent)"] --> Write["Channel.Writer.TryWrite"]
    Write --> Dispatch["DispatchToWaiters"]
    Dispatch --> Loop{"是否存在 EventWaiter"}
    Loop -->|是| MatchKind{"Type 是否等于 Kind"}
    MatchKind -->|否| NextWaiter["继续下一个等待者"]
    MatchKind -->|是| CallMatch["调用 Match(payload)"]
    CallMatch --> MatchOk{"谓词是否匹配"}
    MatchOk -->|是| SetResult["TrySetResult 并移除 Waiter"]
    MatchOk -->|否| NextWaiter
    NextWaiter --> Loop
    Loop -->|否| Done(["广播完成"])

    WaitForStart["WaitForEventAsync"] --> CreateWaiter["创建 TaskCompletionSource 并登记"]
    CreateWaiter --> WhenAny["等待 Completion.Task 或超时"]
    WhenAny --> Timeout{"是否先完成"}
    Timeout -->|超时| ReturnNull["返回 null"]
    Timeout -->|事件| ReturnEvent["返回 HubEvent"]
    ReturnEvent --> RemoveWaiter["清理等待者"]
    ReturnNull --> RemoveWaiter
```

**图示来源**
- [AgentHub.cs:29-57](file://src/AgentDock.Core/AgentHub.cs#L29-L57)
- [AgentHub.cs:175-218](file://src/AgentDock.Core/AgentHub.cs#L175-L218)

**本节来源**
- [AgentHub.cs:29-57](file://src/AgentDock.Core/AgentHub.cs#L29-L57)
- [AgentHub.cs:175-218](file://src/AgentDock.Core/AgentHub.cs#L175-L218)
- [HubBroadcaster.cs:83-115](file://src/AgentDock.Service/HubBroadcaster.cs#L83-L115)
- [EventStore.cs:28-42](file://src/AgentDock.Service/EventStore.cs#L28-L42)

### 不同消费者的订阅骨架

以下骨架描述连接、订阅和断线处理的通用流程，具体语法请替换为目标语言的 SignalR SDK。

#### .NET 客户端骨架

```text
1. 创建 HubConnectionBuilder。
2. WithUrl("http://127.0.0.1:18765/hubs/agentdock")。
3. 在 options.Headers 中添加 X-AgentDock-Token。
4. WithAutomaticReconnect()。
5. On<HubEvent>("ReceiveEvent", handler)。
6. 订阅 Reconnecting、Reconnected、Closed。
7. 调用 StartAsync()。
8. 连接稳定后 GET /api/state 补充最新快照。
9. 收到 agent.registered / agent.availability / agent.state / task.created / task.updated / message 后按 Type 分发。
10. UI 更新走 DispatcherQueue。
```

`AgentDockClient` 的实现可以作为参考：令牌来自 `%LOCALAPPDATA%\AgentDock\service-token`，HTTP 和 SignalR 都要携带相同请求头；连接过程先获取 `/api/state`，再确保 `HubConnectionState.Connected`；连接状态变化通过事件通知。

#### JavaScript 或 TypeScript 骨架

```text
1. 安装 SignalR JS 客户端库。
2. const connection = new HubConnectionBuilder()
       .withUrl("http://127.0.0.1:18765/hubs/agentdock", {
         headers: { "X-AgentDock-Token": token }
       })
       .withAutomaticReconnect()
       .build();
3. connection.on("ReceiveEvent", (hubEvent) => { ... });
4. connection.onclose(() => { ... });
5. await connection.start();
6. start 成功后再次 fetch /api/state。
7. 按 hubEvent.Type 区分 agent.registered、agent.availability、agent.state、task.created、task.updated、message。
8. 重试断开后用指数退避或固定间隔重试 start，并限制最大重试次数。
```

PowerShell 或其他脚本适合用于诊断：先用 `Invoke-RestMethod` 验证 `/health`、`/api/agents`、`/api/state`，再用 `X-AgentDock-Token` 调用 `ReceiveEvent`。PowerShell 的 SignalR 支持程度因运行时而异，因此调试时可优先使用浏览器控制台，再以脚本验证 REST 链路。

#### 连接状态机

```mermaid
stateDiagram-v2
    [*] --> 未连接
    未连接 --> 连接中 : "StartAsync"
    连接中 --> 已连接 : "连接成功"
    连接中 --> 已断开 : "握手失败或网络错误"
    已连接 --> 连接中 : "自动重连"
    连接中 --> 已断开 : "达到重连上限或手动停止"
    已断开 --> 未连接 : "业务层决定重试"
    已连接 --> 已连接 : "ReceiveEvent"
```

**本节来源**
- [AgentDockClient.cs:18-70](file://src/AgentDock.App/AgentDockClient.cs#L18-L70)
- [AgentDockClient.cs:71-123](file://src/AgentDock.App/AgentDockClient.cs#L71-L123)
- [Program.cs:180-183](file://src/AgentDock.Service/Program.cs#L180-L183)
- [03-protocols.md:116-152](file://docs/wiki/03-protocols.md#L116-L152)

### 连接问题排查

#### Token 错误导致连接被拒绝

现象：连接建立后立即被关闭，或 REST 请求返回 `401 Unauthorized`。

原因：`X-AgentDock-Token` 不存在、为空或与 `AGENTDOCK_TOKEN` 不一致。

处理方式：

1. 确认服务已通过 `LocalSecurity` 创建令牌，并写入当前用户的 `%LOCALAPPDATA%\AgentDock\service-token`。
2. 检查客户端是否真的在请求中包含该头。
3. 浏览器开发者工具的 Network 面板查看 `X-AgentDock-Token` 是否被正确发出。
4. 如果使用的是容器或跨用户环境，不要直接复制令牌到另一个用户账户；令牌绑定到服务进程所在用户上下文的令牌文件。

#### 长时间空闲后连接失效

SignalR 的 WebSocket 可能因网络设备缓存保活策略、代理或 NAT 超时被关闭。客户端已启用 `WithAutomaticReconnect`，因此大多数情况下会自动重建连接。但连接断开期间到达的事件如果没有持久回放能力，仍可能丢失。

建议：

- 监听 `Reconnecting`、`Reconnected`、`Closed`。
- 重连成功后重新请求 `/api/state`，补全 `Agents`、`States`、`Tasks`、`Messages`。
- 不要把“重连后收到的第一条消息”当作全量数据源。
- 如果需要严格顺序，应结合 `HubEvent` 中的 `CreatedTimestamp` 或任务 `CreatedAt`、`CompletedAt` 排序。

#### 大量任务造成消息积压

`s`et tasks`、`task.updated` 和 `message` 都可能频繁出现。尤其 `task.updated` 如果每个进展都发消息，UI 会被大量增量更新淹没。

代码层面的缓解措施：

- `_messages` 最多保留 500 条；超出部分从队列头部删除。
- `AgentHub.Tasks` 返回基于值的集合；消费者应避免每帧重新绑定整个任务树。
- `HubBroadcaster` 对广播失败使用警告日志而非抛错，避免单条事件拖死后台线程。
- `Channel` 是无界的；如果发布者远快于广播写入和磁盘持久化，应警惕内存持续增长。

应用层面优化方向：

- 对 `task.updated` 做短时间窗口合并。
- 仅在关键状态转换时刷新图标。
- UI 层对 `agent.state` 的更新合并到下一帧或最小刷新频率。
- 大批量导入任务时先暂停高频 UI 刷新，或通过设置标记批量提交。

#### 同一连接重复收到重复事件

SignalR 在重连过程中有可能重新下发尚未被上层确认的消息，或者 `ConnectAsync` 先读快照、后又收到快照范围内的历史事件。

推荐策略：

- 对 `Task.Id`、`AgentMessage.Id`、`AgentState.AgentId` 建立去重映射。
- 把事件视为增量，始终以最近一次强类型的完整视图为主。
- `task.completed` 或 `task.updated` 带有 `CompletedAt` 后不再覆盖已完成任务。
- `agent.state` 应以较大的 `UpdatedAt` 为准。
- UI 层不要只依赖消息计数渲染，还要保持独立状态。

#### 事件类型或载荷不兼容

`HubEvent.Payload` 是 `object`。前端解析时不应假设固定属性存在，应：

1. 判断 `hubEvent.Type`。
2. 用与后端相同的 record 字段集解析。
3. 对缺失字段给出降级 UI。
4. 对未知事件类型忽略，并打印类型名称以便升级后补齐。

### UI 线程与消息更新注意要点

WinUI 的 XAML 元素只能在 UI 线程操作。`App.xaml.cs` 明确取得 `DispatcherQueue.GetForCurrentThread()`，并把它用于“显示主窗口”和托盘唤醒。`App.InitializeClientAsync` 中的 SignalR 初始化发生在异步生命周期内，但其返回值未被等待；连接失败的异常被吃掉，以免阻断整个应用启动。

`AgentDockClient` 只是把 Hub 事件分发给领域事件。若直接在这些事件中修改 `AgentViewModel`、`MainWindow`、托盘控件或 `TrayStatusControl`，可能触发行列外访问。正确的做法是：

1. 在 Hub 事件中仅更新缓冲数据。
2. 通过 `ConnectionChanged`、`AgentInfoReceived`、`AgentStateReceived`、`MessageReceived`、`AgentUnregisteredReceived` 向外发布领域事件。
3. 订阅方使用 `DispatcherQueue.TryEnqueue` 或 `DispatcherQueue.Send` 切回 UI 线程。
4. 在重连、窗口隐藏、托盘弹出前，暂停频繁 UI 更新。

托盘弹窗本身有额外的可见性、焦点、位置与点击去抖逻辑，但这不影响 SignalR 事件流；它只会影响“看到的通知如何表现”。

```mermaid
flowchart LR
    HubEvent["SignalR ReceiveEvent"] --> Parser["按 hubEvent.Type 分派"]
    Parser --> StateChange["更新 AgentViewModel 或缓冲队列"]
    Parser --> QueueTask["入队任务或消息视图"]
    StateChange --> DomainEvent["触发 AgentInfoReceived 或 AgentStateReceived"]
    QueueTask --> DomainEvent
    DomainEvent --> UiQueue["DispatcherQueue 切回 UI 线程"]
    UiQueue --> Render["渲染主窗口、托盘、托盘弹窗"]
```

**图示来源**
- [App.xaml.cs:15-25](file://src/AgentDock.App/App.xaml.cs#L15-L25)
- [App.xaml.cs:56-102](file://src/AgentDock.App/App.xaml.cs#L56-L102)
- [AgentDockClient.cs:102-123](file://src/AgentDock.App/AgentDockClient.cs#L102-L123)
- [AgentDockClient.cs:125-200](file://src/AgentDock.App/AgentDockClient.cs#L125-L200)

**本节来源**
- [App.xaml.cs:15-25](file://src/AgentDock.App/App.xaml.cs#L15-L25)
- [App.xaml.cs:104-117](file://src/AgentDock.App/App.xaml.cs#L104-L117)
- [AgentDockClient.cs:125-200](file://src/AgentDock.App/AgentDockClient.cs#L125-L200)

### 性能与可扩展性建议

当前实现偏向单服务、本地调试和桌面消费。它在设计上已经做了若干合理选择：

- Agent 信息、状态、任务使用哈希表或队列，查找近似 O(1)。
- 任务按 `CreatedAt` 倒序排列后对外暴露，但不改变内部存储。
- 消息队列长度有上限，防止无限累积。
- 事件写入 Channel 使用异步延续。
- 广播失败和持久化失败只降级记录日志。

潜在瓶颈主要在：

1. **事件持久化串行写入 SQLite**。每条 `ReceiveEvent` 都会打开连接、插入一行并关闭连接。未来如需长期保留完整事件流，应考虑批处理、事务合并或独立归档表。
2. **无界 Channel**。高并发 Agent 与高频 `task.updated` 可能导致内存上升。可考虑限制 Writer 或为不同事件类别设定优先级。
3. **全局广播到所有连接**。目前没有按 Agent、任务或连接标签过滤的能力。未来若引入多租户、按 Agent 订阅或按任务过滤，可在 Hub 层使用 ConnectionManager 或自定义 Tag。
4. **`/api/state` 全量快照**。每次刷新都会序列化 agents、states、tasks 和 messages。连接较多时应避免高频主动轮询该端点。

对订阅者的建议：

- 把 `/api/state` 作为冷启动快照，日常增量以 SignalR 为准。
- 对 `task.updated` 与 `message` 做短期节流。
- 只在状态真正变化时刷新图标和气泡。
- 对重复 Id 使用缓存去重。
- 对长时间无心跳的 Agent，以 `_registry.ExpireStaleAgentsAsync` 周期为准，不要仅凭最后一次 `agent.availability` 推断离线。
- 如果需要精确回溯，应从 `events` 表按 `created_at` 查询，而不是只依赖内存中的 Channel。

**本节来源**
- [AgentHub.cs:58-70](file://src/AgentDock.Core/AgentHub.cs#L58-L70)
- [AgentHub.cs:175-200](file://src/AgentDock.Core/AgentHub.cs#L175-L200)
- [HubBroadcaster.cs:27-115](file://src/AgentDock.Service/HubBroadcaster.cs#L27-L115)
- [EventStore.cs:28-42](file://src/AgentDock.Service/EventStore.cs#L28-L42)
- [AgentRegistryMonitor.cs:17-32](file://src/AgentDock.Service/AgentRegistryMonitor.cs#L17-L32)
- [03-protocols.md:116-152](file://docs/wiki/03-protocols.md#L116-L152)

### 结论

SignalR 实时通道把 Agent 注册、可用性、运行状态、任务生命周期和用户消息统一到 `hubEvent.Type` 和 `hubEvent.Payload` 两种稳定字段中。服务端由 `AgentHub` 维护并发视图并通过 `Channel` 发布事件；`HubBroadcaster` 承担广播、SQLite 持久化和调用链派生。WinUI 客户端和服务端之间的鉴权依赖 `X-AgentDock-Token`，任何外部消费者也必须携带相同令牌。

可靠性方面，`WithAutomaticReconnect` 覆盖常见断线场景，但消费者仍需通过 `/api/state` 补齐快照、以 Id 去重，并在 UI 线程更新界面。长期来看，若事件吞吐量显著增长，应在 Channel、持久化与广播三方面分别评估背压和归档策略。对于普通桌面消费和托盘弹窗，当前模型足以支撑增量更新与弱一致最终视图。