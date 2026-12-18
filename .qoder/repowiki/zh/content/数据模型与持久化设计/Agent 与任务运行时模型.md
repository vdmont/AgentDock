# Agent 与任务运行时模型

<cite>
**本文引用的文件**   
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [IAgentAdapter.cs](file://src/AgentDock.Core/IAgentAdapter.cs)
- [AgentHub.cs](file://src/AgentDock.Core/AgentHub.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [EventStore.cs](file://src/AgentDock.Service/EventStore.cs)
- [registration-request.json](file://docs/examples/registration-request.json)
- [remote-task.json](file://docs/examples/remote-task.json)
</cite>

## 目录

1. [文档范围与阅读方式](#文档范围与阅读方式)
2. [领域模型总览](#领域模型总览)
3. [Agent 信息模型](#agent-信息模型)
4. [Agent 状态机](#agent-状态机)
5. [Agent 消息与运行事件](#agent-消息与运行事件)
6. [任务核心模型](#任务核心模型)
7. [完成模式与判定策略](#完成模式与判定策略)
8. [持久化、内存视图与瞬时查询](#持久化内存视图与瞬时查询)
9. [关键参数语义](#关键参数语义)
10. [调用关系与数据边界](#调用关系与数据边界)
11. [最小可运行载荷示例](#最小可运行载荷示例)
12. [序列化、枚举与时区约定](#序列化枚举与时区约定)
13. [反序列化与常见错误](#反序列化与常见错误)
14. [调试与排错建议](#调试与排错建议)
15. [结论](#结论)

### 文档范围与阅读方式

本文聚焦 AgentDock 的领域模型，包括 Agent 注册信息、能力描述、运行时状态、Agent 消息、运行事件、任务记录、工作区以及调用链日志。它不复制接口协议细节，而是把这些实体之间的关系、空值约定、默认值、状态机流转、持久化映射和调试用途讲清楚。

对于只关心“某个字段能不能为空”的读者，可直接跳到对应实体的表格；对于需要理解任务从提交到合并的流程，请继续阅读“任务核心模型”和“持久化、内存视图与瞬时查询”两部分。

### 领域模型总览

AgentDock 的运行时可以分为三层：

| 层次 | 职责 | 主要载体 |
|---|---|---|
| 运行时入参 | 外部系统或连接器提交的请求体 | `SubmitTaskRequest`、`DelegateTaskRequest`、`RegistrationRequest`、远程任务载荷 |
| 内存视图 | Hub 中的 Agent、State、Task、Message、Events | `AgentInfo`、`AgentState`、`DockTask`、`AgentMessage`、`HubEvent` |
| 持久化记录 | SQLite 表中可长期回放的数据 | `events`、`agent_registrations`、`call_log` |
| 临时对象 | 执行上下文、工作区结果、调用链条目等 | `AgentExecutionContext`、`WorkspaceCreationResult`、`CallLogEntry` |

`HubEvent` 是最薄的运行时事件壳，它只保存事件类型和任意负载。`EventStore.SaveAsync` 使用 JSON 字符串把负载写入 `payload` 列；这意味着持久化层不维护独立表结构，而是依赖 `AgentRuntimeEventKind` 等业务侧的类型标签做语义区分。

```mermaid
graph TB
    Request["注册或任务请求"]
    Orchestrator["AgentOrchestrator"]
    Workspace["WorkspaceManager"]
    Hub["AgentHub<br/>内存 Agent、State、Task、Messages"]
    Store["EventStore<br/>SQLite 持久化"]
    Adapter["IAgentAdapter<br/>实际 Agent 执行器"]

    Request --> Orchestrator
    Orchestrator --> Workspace
    Orchestrator --> Hub
    Orchestrator --> Adapter
    Hub --> Adapter
    Orchestrator --> Store
    Store --> "events"
    Store --> "agent_registrations"
    Store --> "call_log"
```

图表来源
- [AgentOrchestrator.cs:20-110](file://src/AgentDock.Core/AgentOrchestrator.cs#L20-L110)
- [AgentHub.cs:1-120](file://src/AgentDock.Core/AgentHub.cs#L1-L120)
- [EventStore.cs:26-90](file://src/AgentDock.Service/EventStore.cs#L26-L90)
- [WorkspaceManager.cs:20-70](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L70)
- [IAgentAdapter.cs:1-14](file://src/AgentDock.Core/IAgentAdapter.cs#L1-L14)

本节是总体说明，未直接分析具体实现行，因此不附加小节来源。

### Agent 信息模型

`AgentInfo` 描述一个已注册的 Agent 是什么、能做什么，而不是它当前正在做什么。它通常由 Agent 注册载荷填充，并作为运行时内存中的只读身份。

| 字段 | 数据类型 | 可为 null | 默认值 | 必填性 | 业务含义 |
|---|---|---:|---|---|---|
| `Id` | `string` | 否 | 无 | 必填 | 全局稳定标识，同时用作 Hub 字典键和持久化主键 |
| `DisplayName` | `string` | 否 | 无 | 必填 | 界面和用户显示名称 |
| `Kind` | `string` | 否 | 无 | 必填 | 接入形态，例如桌面型 Agent |
| `AvatarGlyph` | `string` | 否 | 无 | 必填 | 头像符号 |
| `AccentHex` | `string` | 否 | 无 | 必填 | 强调色 |
| `Capabilities` | `AgentCapabilities` | 否 | 无 | 必填 | 可引导、可调工具、流式传输等元能力 |
| `IconUrl` | `string?` | 是 | `null` | 可选 | 图标地址，可为空 |
| `IsAvailable` | `bool` | 否 | `true` | 隐式必填 | 服务认为该 Agent 是否可用 |
| `CanLaunchOffline` | `bool` | 否 | `false` | 可选 | 离线状态下能否恢复启动 |
| `LastSeenAt` | `DateTimeOffset?` | 是 | `null` | 可选 | 最近一次被发现的运行时时间 |

`AgentCapabilities` 所有属性都有默认值，允许 Agent 仅声明部分能力。`CanLead`、`CanCode`、`CanReview`、`CanUseTools`、`SupportsStreaming`、`SupportsApproval` 都为 `true`。`CompletionPolicy.Parse` 在解析完成模式时还暴露了可选能力语义：未知完成模式会抛出异常，但能力标志本身不改变已完成模型的字段契约。

**小节来源**
- [AgentModels.cs:13-35](file://src/AgentDock.Core/AgentModels.cs#L13-L35)
- [CompletionPolicy.cs:47-70](file://src/AgentDock.Core/CompletionPolicy.cs#L47-L70)

### Agent 状态机

`AgentState` 是 AgentHub 内存中的瞬时状态。它不是持久化 record：`EventStore` 没有 `agent_states` 表。只有最后一次更新的时间和 Agent 可见角色会被保存为内存索引的一部分。

| 字段 | 数据类型 | 可为 null | 默认值 | 必填性 | 业务含义 |
|---|---|---:|---:|---|---|
| `AgentId` | `string` | 否 | `string.Empty` | 必填 | 所属 Agent 标识 |
| `Status` | `AgentStatus` | 否 | `Offline` | 必填 | 当前生命周期状态 |
| `Role` | `AgentRole` | 否 | `Worker` | 必填 | Worker 或 Leader |
| `CurrentTaskId` | `string?` | 是 | `null` | 可选 | 活跃任务 |
| `Activity` | `string?` | 是 | `null` | 可选 | 人类可读活动描述 |
| `LastResult` | `string?` | 是 | `null` | 可选 | 最后一次完成结果摘要 |
| `UpdatedAt` | `DateTimeOffset` | 否 | `UtcNow` | 必填 | 状态更新时间 |

`AgentStatus` 的值包括：`Offline`、`Idle`、`Working`、`WaitingForInput`、`AwaitingApproval`、`Completed`、`Error`。其中 `Completed` 通过 `AgentHub.CompleteAgent` 进入；`Error` 由失败或非法完成分支写入；`Working`、`WaitingForInput`、`AwaitingApproval` 分别由进度、问题、审批路径更新。

需要注意，Agent 完成只是标记 Agent 完成当前分配任务，并不代表 DockTask 一定结束。根任务仍可能进入 Merging、NoChanges 或 InvalidCompletion。

```mermaid
stateDiagram-v2
    [*] --> Offline
    Offline --> Idle : "注册且可用"
    Idle --> Working : "开始任务"
    Working --> WaitingForInput : "报告待输入"
    Working --> AwaitingApproval : "需要审批或等待确认"
    AwaitingApproval --> Working : "继续处理"
    WaitingForInput --> Working : "补充输入后继续"
    Working --> Completed : "成功完成 Agent 分配"
    Working --> Error : "任务失败"
    AwaitingApproval --> Error : "确认或合并失败"
    WaitingForInput --> Error : "无法解决"
    Completed --> Idle : "空闲等待新任务"
    Error --> Idle : "释放后可恢复"
    Idle --> Offline : "注销或服务不可用"
    Offline --> Idle : "心跳恢复"
```

图表来源
- [AgentHub.cs:70-125](file://src/AgentDock.Core/AgentHub.cs#L70-L125)
- [AgentHub.cs:135-165](file://src/AgentDock.Core/AgentHub.cs#L135-L165)
- [AgentOrchestrator.cs:280-360](file://src/AgentDock.Core/AgentOrchestrator.cs#L280-L360)

**小节来源**
- [AgentModels.cs:37-48](file://src/AgentDock.Core/AgentModels.cs#L37-L48)
- [AgentHub.cs:70-165](file://src/AgentDock.Core/AgentHub.cs#L70-L165)

### Agent 消息与运行事件

`AgentMessage` 表示 Agent 之间、Agent 与用户之间的对话级消息。它包含完整收发方、消息类型、内容和创建时间。

| 字段 | 数据类型 | 可为 null | 默认值 | 必填性 | 业务含义 |
|---|---|---:|---|---|---|
| `Id` | `string` | 否 | 无 | 必填 | 由 Hub 生成 |
| `FromAgentId` | `string` | 否 | 无 | 必填 | 发起方 |
| `ToAgentId` | `string` | 否 | 无 | 必填 | 接收方，可以是 `user` |
| `Kind` | `AgentMessageKind` | 否 | 无 | 必填 | System、Task、Progress、Question、Approval、Result |
| `Content` | `string` | 否 | 无 | 必填 | 消息正文 |
| `CreatedAt` | `DateTimeOffset` | 否 | 无 | 必填 | UTC 时间 |
| `TaskId` | `string?` | 是 | `null` | 可选 | 关联任务 |
| `CorrelationId` | `string?` | 是 | `null` | 可选 | 链路相关标识 |

`AgentRuntimeEvent` 更接近执行流水。它用于适配器向调度器推送流式事件，随后 `AgentOrchestrator.RunTaskAsync` 把 Progress、Question、ApprovalRequired、Completed、Failed 翻译成任务状态和 UI 消息。

| 字段 | 数据类型 | 可为 null | 默认值 | 必填性 | 业务含义 |
|---|---|---:|---|---|---|
| `AgentId` | `string` | 否 | 无 | 必填 | 执行 Agent |
| `Kind` | `AgentRuntimeEventKind` | 否 | 无 | 必填 | 运行事件类别 |
| `Text` | `string` | 否 | 无 | 必填 | 文本输出或原因 |
| `CreatedAt` | `DateTimeOffset` | 否 | 无 | 必填 | UTC 时间 |
| `TaskId` | `string?` | 是 | `null` | 可选 | 所属任务 |
| `RawOutput` | `string?` | 是 | `null` | 可选 | 原始输出兜底 |

`AgentRuntimeEventKind` 包括 `Started`、`Progress`、`Output`、`Question`、`ApprovalRequired`、`Completed`、`Failed`。调度器显式处理的分支是 Progress、Question、ApprovalRequired、Completed 和 Failed，未匹配的运行时事件不会被转换为任务状态迁移，也不会抛错。这一点非常重要：运行时事件不是自动任务状态机输入。

`MailReceived` 是 mail.received 事件的类型化载荷，包含 id、发件人、收件人、主题和目标提交 sha，用于阻塞唤醒场景。

**小节来源**
- [AgentModels.cs:50-95](file://src/AgentDock.Core/AgentModels.cs#L50-L95)
- [AgentHub.cs:170-200](file://src/AgentDock.Core/AgentHub.cs#L170-L200)
- [AgentOrchestrator.cs:300-365](file://src/AgentDock.Core/AgentOrchestrator.cs#L300-L365)

### 任务核心模型

`DockTask` 是任务的主 record。它的必填字段形成一条完整的任务链路：从哪个 Agent 发起、分配给谁、在哪个仓库、工作区和分支是什么。

| 字段 | 数据类型 | 可为 null | 默认值 | 必填性 | 业务含义 |
|---|---|---:|---|---|---|
| `Id` | `string` | 否 | 无 | 必填 | 由 orchestrator 生成 |
| `Title` | `string` | 否 | 无 | 必填 | 界面标题 |
| `Prompt` | `string` | 否 | 无 | 必填 | 发送给 Agent 的任务描述 |
| `LeaderAgentId` | `string` | 否 | 无 | 必填 | 发起或确认任务的主 Agent |
| `AssignedAgentId` | `string` | 否 | 无 | 必填 | 执行任务的 Agent |
| `RepositoryPath` | `string` | 否 | 无 | 必填 | Git 仓库根 |
| `WorkspacePath` | `string` | 否 | 无 | 必填 | Agent 工作树 |
| `BranchName` | `string` | 否 | 无 | 必填 | agentdock/任务 id 分支 |
| `Status` | `DockTaskStatus` | 否 | 无 | 必填 | 任务状态 |
| `CreatedAt` | `DateTimeOffset` | 否 | 无 | 必填 | 提交时间 |
| `ParentTaskId` | `string?` | 是 | `null` | 可选 | 子任务指向父任务 |
| `StartedAt` | `DateTimeOffset?` | 是 | `null` | 可选 | 开始时间 |
| `CompletedAt` | `DateTimeOffset?` | 是 | `null` | 可选 | 终止时间 |
| `Result` | `string?` | 是 | `null` | 可选 | 成功总结 |
| `Error` | `string?` | 是 | `null` | 可选 | 失败或拒绝完成的原因 |
| `AllowNoChanges` | `bool` | 否 | `false` | 可选 | 允许 summaryOnly 语义下的无文件变更 |
| `RawOutput` | `string?` | 是 | `null` | 可选 | 拼接后的原始输出 |
| `MergeSummary` | `string?` | 是 | `null` | 可选 | 合并结果说明 |
| `CompletionMode` | `CompletionMode` | 否 | `FileChanges` | 必填 | fileChanges、summaryOnly、leaderConfirmed |
| `OutputsJson` | `string?` | 是 | `null` | 可选 | 不做校验的结果片段 |
| `SelfCheck` | `string?` | 是 | `null` | 可选 | Agent 自检信息 |

`DockTaskStatus` 的值包括 Queued、Running、WaitingForInput、WaitingForApproval、Merging、Completed、Failed、Cancelled、NoChanges、InvalidCompletion。终端状态集合由 orchestrator 维护，包括 Completed、Failed、Cancelled、NoChanges 和 InvalidCompletion。

`AgentExecutionContext` 是适配器执行上下文，包含taskId、AgentId、prompt、仓库路径、工作区路径、分支名、角色、leaderAgentId、parentTaskId、MCP endpoint 以及 allowNoChanges。它不用于持久化，只沿执行管道传给 IAgentAdapter。

**小节来源**
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [AgentOrchestrator.cs:130-165](file://src/AgentDock.Core/AgentOrchestrator.cs#L130-L165)
- [AgentOrchestrator.cs:570-610](file://src/AgentDock.Core/AgentOrchestrator.cs#L570-L610)

### 完成模式与判定策略

`CompletionMode` 决定“什么叫完成任务”。

| 模式 | 是否要求文件变更 | 是否触发自动合并 | 典型用途 |
|---|---:|---:|---|
| `FileChanges` | 默认要求；可通过 `AllowNoChanges` 绕过 | 根任务且有变更时会触发合并 | 代码修改、脚本更新 |
| `SummaryOnly` | 不要求 | 不触碰工作区 | 分析、审查、日志解读 |
| `LeaderConfirmed` | 不强制立即检查 | 先暂停为 WaitingForApproval，确认后按是否有变更决定是否合并 | 人工把关 |

`CompletionOutcome.Evaluate` 的判定点如下：

```mermaid
flowchart TD
    Start["收到完成判定"]
    SummaryEmpty{"总结是否为空白"}
    Invalid["返回 Invalid"]
    ModeSwitch{"完成模式"}
    SummaryOnly["返回 Completed"]
    LeaderConfirmed["返回 AwaitLeaderConfirmation"]
    Default["有文件或显式允许无变更"]
    NoChangesDefault["返回 NoChanges"]
    DefaultSuccess["返回 Completed"]
    End(["完成"])

    Start --> SummaryEmpty
    SummaryEmpty -->|是| Invalid
    SummaryEmpty -->|否| ModeSwitch
    ModeSwitch -->|SummaryOnly| SummaryOnly --> End
    ModeSwitch -->|LeaderConfirmed| LeaderConfirmed --> End
    ModeSwitch -->|其他| Default
    Default -->|有变更或 allowNoChanges| DefaultSuccess --> End
    Default -->|否则| NoChangesDefault --> End
```

图表来源
- [CompletionPolicy.cs:25-45](file://src/AgentDock.Core/CompletionPolicy.cs#L25-L45)
- [AgentOrchestrator.cs:350-430](file://src/AgentDock.Core/AgentOrchestrator.cs#L350-L430)

`CompletionModeParser` 对 completionMode 做大小写不敏感匹配，空值或缺省回退到 `FileChanges`。格式不正确时抛出 `InvalidOperationException`，异常信息中包含 `fileChanges`、`summaryOnly`、`leaderConfirmed` 三个候选。

**小节来源**
- [CompletionPolicy.cs:1-45](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L45)
- [CompletionPolicy.cs:47-70](file://src/AgentDock.Core/CompletionPolicy.cs#L47-L70)
- [AgentOrchestrator.cs:350-430](file://src/AgentDock.Core/AgentOrchestrator.cs#L350-L430)

### 持久化、内存视图与瞬时查询

#### EventStore 只保存三类数据

| 表 | 主要数据 | 设计意图 |
|---|---|---|
| `events` | 事件 id、type、JSON payload、created_at | 提供基于类型的纯事件回放 |
| `agent_registrations` | 注册 manifest、callback_url、心跳、超时、上次心跳、launch_spec、最后挂载时间 | 重启后重建 Agent 身份和可达性 |
| `call_log` | 调用方向、种类、关联 id、输入输出摘要、耗时 | 调用链回溯，不包含原始请求体 |

`events.created_at` 有索引；`call_log` 在 ts 上建降序索引，并在 from_agent、to_agent 上建组合索引。

`AgentRegistration` 的持久化字段包括 `manifest_json`、`callback_url`、`heartbeat_seconds`、`execution_timeout_seconds`、`last_heartbeat`、`is_available`、`launch_spec_json`、`last_mount_at`。`callback_url` 写空串而非 null；`last_mount_at` 可为 null；`launch_spec_json` 可为 null。布尔值以 INTEGER 存储。

| 注册字段 | JSON 名称 | 类型 | 可为 null | 默认行为 |
|---|---|---|---:|---|
| `agent_id` | `id` | TEXT | 否 | 主键 |
| `manifest_json` | `agent.*` | TEXT | 否 | 保存整个 `AgentInfo` 快照 |
| `callback_url` | `callbackUrl` | TEXT | 否 | 缺失时落库空串 |
| `heartbeat_seconds` | `heartbeatSeconds` | INTEGER | 否 | 必填 |
| `execution_timeout_seconds` | `executionTimeoutSeconds` | INTEGER | 否 | 必填 |
| `last_heartbeat` | 由服务写入 | TEXT | 否 | ISO-8601 |
| `is_available` | 由服务写入 | INTEGER | 否 | true=1，false=0 |
| `launch_spec_json` | 由服务写入 | TEXT | 是 | 可空 JSON |
| `last_mount_at` | 由服务写入 | TEXT | 是 | ISO-8601 或 NULL |

#### Hub 承担瞬时查询视图

AgentHub 保留以下内存索引：

- 按 Agent id 索引的 `AgentInfo`。
- 按 Agent id 索引的 `AgentState`。
- 按 task id 索引的 `DockTask`。
- 最多保留 500 条 `AgentMessage`。
- Channel 形式的 `HubEvent` 总线。

这说明 Hub 是一个高性能瞬时视图，不是数据库。任务查询、状态排序、长轮询事件都走 Hub；`AgentInfo`、`AgentState`、`DockTask`、`HubEvent` 的副本也不是持久化表中的对象，只能通过事件回放重新推导。

`AgentMessage` 队列超过 500 条后会丢弃最旧的消息，所以不能把它当作长期审计表。`call_log` 才是推荐的事后诊断表。

**小节来源**
- [AgentHub.cs:12-70](file://src/AgentDock.Core/AgentHub.cs#L12-L70)
- [AgentHub.cs:180-205](file://src/AgentDock.Core/AgentHub.cs#L180-L205)
- [EventStore.cs:26-120](file://src/AgentDock.Service/EventStore.cs#L26-L120)
- [EventStore.cs:160-234](file://src/AgentDock.Service/EventStore.cs#L160-L234)

### 关键参数语义

| 参数 | 所在模型 | 语义 |
|---|---|---|
| `LeaderAgentId` | `DockTask`、`RemoteTaskPayload`、`AgentExecutionContext` | 发起任务的主 Agent。完成回调或 `leaderConfirmed` 确认通常发给它 |
| `CallbackUrl` | `AgentRegistration` | Agent 汇报进度的回调地址；持久化时为 TEXT，可为空串 |
| `WorktreeRepositoryUrl` | 概念上的仓库定位 | 实际持久化和工作区操作使用 `RepositoryPath` 绝对路径 |
| `BranchName` | `DockTask`、`WorkspaceCreationResult` | 形如 `agentdock/任务 id`，由 Git worktree 管理 |
| `CompletionMode` | `DockTask`、`SubmitTaskRequest`、`DelegateTaskRequest` | 控制完成语义和自动合并策略 |
| `taskId` | `AgentMessage`、`RemoteTaskPayload`、任务查询 | 归属任务的唯一标识 |
| `leaderAgentId` | `RemoteTaskPayload`、`AgentExecutionContext` | 传递给远程 Worker 的执行上下文字段 |
| `parentTaskId` | `DockTask`、`RemoteTaskPayload`、`AgentExecutionContext` | 子任务引用父任务 id；根任务为 null |
| `allowNoChanges` | `DockTask`、`SubmitTaskRequest`、`RemoteTaskPayload` | 关闭 fileChanges 的强制文件变更要求 |
| `requestInput` | 概念动作 | 在模型侧对应 `RequestInput` 状态和 `AgentMessageKind.Question` |
| `requestApproval` | 概念动作 | 在模型侧对应 `WaitingForApproval` 和 `ApprovalRequired` 事件 |
| `status` | `DockTask`、`AgentState` | 分别是任务和 Agent 的运行时状态 |
| `summary` | `ReportCompletion` 逻辑 | 非空总结是完成前提；也出现在输出记录和 leader 确认提示中 |
| `failedAt` | 模型中不存在同名字段 | 失败终止使用 `CompletedAt`，`Error` 保存失败原因 |
| `completedAt` | `DockTask` | 成功、取消、失败或非法完成的终止时间 |
| `lastHeartbeatAt` | 注册快照中对应 `last_heartbeat` | 表示服务最后收到的心跳时间 |
| `lastMountAt` | `AgentRegistration` | Agent 工作区最后挂载时间 |

注意：模型中并没有统一的 `failedAt` 字段。任务结束的统一时间是 `CompletedAt`，而失败的具体信息保存在 `Error`。如果外部系统需要一个专用失败时间戳，应自己解析 `CompletedAt`，并结合 `Error` 判断失败。

**小节来源**
- [DockTask.cs:20-98](file://src/AgentDock.Core/DockTask.cs#L20-L98)
- [AgentModels.cs:50-95](file://src/AgentDock.Core/AgentModels.cs#L50-L95)
- [EventStore.cs:60-120](file://src/AgentDock.Service/EventStore.cs#L60-L120)

### 调用关系与数据边界

`IAgentAdapter` 是 Agent 的抽象入口，它暴露 Info、可用性检查、ExecuteAsync 和 CancelAsync。它不接受 DockTask 或 HubEvent；执行上下文的 taskId、repositoryPath、workspacePath、branchName、role 和 leaderAgentId 都由 orchestrator 构造后再传入。

`AgentOrchestrator` 是运行时编排者，负责：

- 注册与注销适配器。
- 刷新 Agent 可用性并把结果写入 Hub。
- 提交任务、委派子任务。
- 把工作树交给 WorkspaceManager。
- 把运行时事件翻译成任务状态和消息。
- 驱动 fileChanges 模式的变更探测、合并和结果回调。
- 防止重复完成、非法任务、不匹配 Agent。

`AgentHub` 只提供内存状态的读写和事件发布。它不访问磁盘，也不负责工作区操作。

`WorkspaceManager` 只关心 Git worktree：创建、检测变更、提交、测试命令、无冲突合并。错误码由 `WorkspaceCreationResult` 和 `WorkspaceMergeResult` 表达，不会混入任务消息体。

`EventStore` 只做持久化追加和调用链查询。它不缓存 Agent 状态、任务结果或消息历史。

```mermaid
sequenceDiagram
    participant Client as "外部调用方"
    participant Orchestrator as "AgentOrchestrator"
    participant Workspace as "WorkspaceManager"
    participant Hub as "AgentHub"
    participant Adapter as "IAgentAdapter"
    participant Store as "EventStore"

    Client->>Orchestrator: "提交任务"
    Orchestrator->>Workspace: "创建工作区"
    Workspace-->>Orchestrator: "工作区路径、分支名"
    Orchestrator->>Hub: "创建任务并发送任务消息"
    Orchestrator->>Adapter: "ExecuteAsync"
    Adapter-->>Orchestrator: "运行事件流"
    Orchestrator->>Hub: "更新状态和进度"
    Orchestrator->>Hub: "完成或失败"
    Orchestrator->>Store: "追加调用链"
```

图表来源
- [AgentOrchestrator.cs:55-110](file://src/AgentDock.Core/AgentOrchestrator.cs#L55-L110)
- [AgentOrchestrator.cs:280-365](file://src/AgentDock.Core/AgentOrchestrator.cs#L280-L365)
- [AgentOrchestrator.cs:450-520](file://src/AgentDock.Core/AgentOrchestrator.cs#L450-L520)
- [WorkspaceManager.cs:20-70](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L70)
- [EventStore.cs:160-195](file://src/AgentDock.Service/EventStore.cs#L160-L195)
- [IAgentAdapter.cs:3-14](file://src/AgentDock.Core/IAgentAdapter.cs#L3-L14)

**小节来源**
- [IAgentAdapter.cs:1-14](file://src/AgentDock.Core/IAgentAdapter.cs#L1-L14)
- [AgentOrchestrator.cs:20-110](file://src/AgentDock.Core/AgentOrchestrator.cs#L20-L110)
- [AgentHub.cs:12-70](file://src/AgentDock.Core/AgentHub.cs#L12-L70)
- [WorkspaceManager.cs:20-70](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L70)
- [EventStore.cs:160-210](file://src/AgentDock.Service/EventStore.cs#L160-L210)

### 最小可运行载荷示例

下面给出从注册到心跳、任务提交、进展上报、完成或失败的最小数据骨架。载荷只展示字段骨架，不展开注释。

#### 注册载荷

| 字段 | 示例值 | 说明 |
|---|---|---|
| `agent.id` | `my-agent` | Agent 唯一 id |
| `agent.displayName` | `My Agent` | 显示名称 |
| `agent.kind` | `desktop` | 接入类型 |
| `agent.avatarGlyph` | `MA` | 头像符号 |
| `agent.accentHex` | `#6366F1` | 强调色 |
| `agent.capabilities.canLead` | `true` | 可担任主 Agent |
| `agent.callbackUrl` | `http://127.0.0.1:18800/agentdock/tasks` | 回调地址 |
| `heartbeatSeconds` | `30` | 心跳间隔秒数 |
| `executionTimeoutSeconds` | `1800` | 执行超时秒数 |

#### 远程 Worker 任务载荷

| 字段 | 示例值 | 说明 |
|---|---|---|
| `taskId` | UUID 字符串 | 目标任务 |
| `agentId` | `my-agent` | 执行 Agent |
| `prompt` | `实现一个排序算法比较脚本` | 任务描述 |
| `repositoryPath` | 本地绝对路径 | 仓库根 |
| `workspacePath` | AgentDock worktrees 路径 | 工作树 |
| `branchName` | `agentdock/...` | 工作区分支 |
| `role` | `Worker` | 角色 |
| `leaderAgentId` | `leader-agent` | 主 Agent |
| `parentTaskId` | `null` | 根任务 |
| `mcpEndpoint` | MCP 端点 | 工具通信地址 |
| `progressUrl` | `/api/tasks/{taskId}/progress` | 进展上报地址 |
| `completeUrl` | `/api/tasks/{taskId}/complete` | 完成上报地址 |
| `failureUrl` | `/api/tasks/{taskId}/failure` | 失败上报地址 |
| `allowNoChanges` | `false` | 不允许无变更 |
| `correlationId` | UUID 字符串 | 链路追踪 |

#### 调用链条目

| 字段 | 类型 | 说明 |
|---|---|---|
| `Id` | 字符串 | 事件 id |
| `Timestamp` | DateTimeOffset | UTC 时间 |
| `Kind` | 字符串 | 调用类型，例如入参或出参 |
| `FromAgent` | 字符串 | 调用方 |
| `ToAgent` | 字符串 | 接收方 |
| `RefId` | 字符串或 null | 参考任务或消息 id |
| `SummaryIn` | 字符串或 null | 入参摘要 |
| `SummaryOut` | 字符串或 null | 出参摘要 |
| `DurationMs` | 数字或 null | 毫秒耗时 |

`SummaryIn` 和 `SummaryOut` 应保持精简，不要把整个远程任务 payload、Agent 配置或大段 prompt 放进去。`refId` 可回填 `taskId` 或 `correlationId`，但不要直接保存 `callbackUrl`。

**小节来源**
- [registration-request.json:1-21](file://docs/examples/registration-request.json#L1-L21)
- [remote-task.json:1-18](file://docs/examples/remote-task.json#L1-L18)
- [EventStore.cs:160-210](file://src/AgentDock.Service/EventStore.cs#L160-L210)

### 序列化、枚举与时区约定

#### JSON 名称与必需性

注册载荷中 `agent` 对象里的布尔字段必须拼写成 `canLead`、`canCode`、`canReview`、`canUseTopools`、`supportsStreaming`、`supportsApproval` 形式，因为 `AgentCapabilities` 是密封 record 且字段名是小驼峰。远程任务载荷中的键也是小驼峰。

#### 枚举字符串

| 模型 | 枚举 | 允许形式 |
|---|---|---|
| `CompletionMode` | `fileChanges`、`summaryOnly`、`leaderConfirmed` | 大小写不敏感，缺省 `fileChanges` |
| `DockTaskStatus` | Queued、Running、WaitingForInput、WaitingForApproval、Merging、Completed、Failed、Cancelled、NoChanges、InvalidCompletion | C# 枚举名 |
| `AgentStatus` | Offline、Idle、Working、WaitingForInput、AwaitingApproval、Completed、Error | C# 枚举名 |
| `AgentMessageKind` | System、Task、Progress、Question、Approval、Result | C# 枚举名 |
| `AgentRuntimeEventKind` | Started、Progress、Output、Question、ApprovalRequired、Completed、Failed | C# 枚举名 |

`CompletionMode.Parse` 会把未知字符串转换成 `InvalidOperationException`，异常信息中列出三个合法选项。`AgentStatus`、`DockTaskStatus`、`AgentMessageKind` 和 `AgentRuntimeEventKind` 的序列化位置由它们所在的 record 或 service 侧写入逻辑决定，因此不能假设所有枚举都用同一命名策略。

#### 日期时间

`EventStore` 显式使用 `DateTimeOffset.ToString("O")` 写入 `created_at`、`last_heartbeat` 和 `last_mount_at`。读取时用 `DateTimeOffset.Parse` 还原，因此期望 ISO-8601。UTC 语义由 `DateTimeOffset.UtcNow` 保证，不是简单 `DateTime.Now`。

如果下游消费者使用 naive `DateTime`，应先从带时区偏移的 `DateTimeOffset` 转换，避免把 UTC 时间当成本地时间。

**小节来源**
- [EventStore.cs:35-45](file://src/AgentDock.Service/EventStore.cs#L35-L45)
- [EventStore.cs:80-95](file://src/AgentDock.Service/EventStore.cs#L80-L95)
- [CompletionPolicy.cs:47-70](file://src/AgentDock.Core/CompletionPolicy.cs#L47-L70)

### 反序列化与常见错误

| 现象 | 可能原因 | 处理方式 |
|---|---|---|
| completionMode 解析失败 | 字符串不属于 `fileChanges`、`summaryOnly`、`leaderConfirmed` | 先做白名单校验，再使用 `CompletionModeParser` |
| `agent.capabilities.*` 缺失 | JSON 与 `AgentCapabilities` 小驼峰契约不一致 | 补全全部能力字段或使用兼容的反序列化配置 |
| `last_mount_at` 读取异常 | 旧数据库列不存在或格式不是 ISO-8601 | 由 `EnsureColumn` 补齐列；验证既有行的时间格式 |
| Hub 查询不到任务 | 进程重启后内存视图丢失 | 从 `events` 表按 type 或 `call_log` 回放重建 |
| Message 历史不完整 | 超过 500 条被丢弃 | 改用 `call_log` 或事件回放 |
| 任务重复提交完成 | `IsTerminal` 已被命中 | 先在应用层校验 `IsTerminal`，再调用完成接口 |
| 子任务找不到父任务 | 父任务尚未创建或已从 Hub 移除 | 先保证父任务写入 Hub，再委派 |
| Agent 与任务不匹配 | `RequireAssignedTask` 比较不通过 | 确保 taskId 归属于预期 `AssignedAgentId` |
| 工作区不存在 | Git worktree 初始化失败 | 先检查仓库根、Git 可用性和 worktree 根目录 |
| 确认领导任务无总结 | `Result` 为空 | 先确保运行时事件或 `report_completion` 写出非空总结 |

`CallLogEntry` 的 `DurationMs`、`RefId`、`SummaryIn`、`SummaryOut` 都是可为空的 long 或 string，SQL 层用 `DBNull.Value` 保存空值。如果下游把 `duration_ms` 当作数字，应先检查 null。

**小节来源**
- [CompletionPolicy.cs:47-70](file://src/AgentDock.Core/CompletionPolicy.cs#L47-L70)
- [AgentOrchestrator.cs:590-640](file://src/AgentDock.Core/AgentOrchestrator.cs#L590-L640)
- [EventStore.cs:160-234](file://src/AgentDock.Service/EventStore.cs#L160-L234)

### 调试与排错建议

#### 第一步：检查内存视图

`AgentHub` 对外暴露 `Agents`、`States`、`Tasks`、`Messages` 和 `Events` 通道。`GET /api/state` 这类视图接口适合快速回答“Hub 里现在有什么”。它能显示最新的 Agent 信息、Agent 状态、任务列表和最近消息。

#### 第二步：检查持久化事件

若进程已经重启或内存 view 为空，应回到 `events` 表和 `call_log` 表。`events.created_at` 有序列索引，适合按时间回放；`call_log.ts` 也有降序索引，适合最新调用顺序排查。`call_log` 还接受 kind 和 agent 过滤。

#### 第三步：核对工作区和分支

`WorkspaceManager` 的错误集中在 `WorkspaceCreationResult` 和 `WorkspaceMergeResult`。常见原因是目标 worktree 已存在、git 不可用、目标工作区未提交、测试命令失败或自动合并发生冲突。确认仓库根、worktree root、branch name 和 merge summary。

#### 第四步：不要只看控制台日志

控制台日志只记录 orchestrator 中捕获的例外。很多业务流程是由 `_hub.UpdateTask`、`Publish` 和 `_messages.Enqueue` 推进的，这些不产生结构化日志。排查任务状态时应优先查 Hub state 和 call_log，再结合 `errors` 和 `merge_summary` 字段。

```mermaid
flowchart TD
    Start["发现任务异常"]
    StateView["查看 /api/state"]
    EventsTable["回放 events 表"]
    CallLog["查询 call_log"]
    Workspace["检查工作区与工作树"]
    RootCause{"根因分类"}
    MemoryLost["内存视图已丢失"]
    BadMode["完成模式或摘要无效"]
    MergeFailure["合并失败"]
    AdapterFailure["Adapter 或任务执行失败"]
    Fix["修复并重新运行"]

    Start --> StateView
    StateView --> EventsTable
    EventsTable --> CallLog
    CallLog --> Workspace
    Workspace --> RootCause
    RootCause -->|内存丢失| MemoryLost --> Fix
    RootCause -->|模式或摘要| BadMode --> Fix
    RootCause -->|合并| MergeFailure --> Fix
    RootCause -->|执行| AdapterFailure --> Fix
```

图表来源
- [AgentHub.cs:20-70](file://src/AgentDock.Core/AgentHub.cs#L20-L70)
- [AgentOrchestrator.cs:590-640](file://src/AgentDock.Core/AgentOrchestrator.cs#L590-L640)
- [EventStore.cs:160-210](file://src/AgentDock.Service/EventStore.cs#L160-L210)
- [WorkspaceManager.cs:70-130](file://src/AgentDock.Core/WorkspaceManager.cs#L70-L130)

**小节来源**
- [AgentHub.cs:20-70](file://src/AgentDock.Core/AgentHub.cs#L20-L70)
- [EventStore.cs:160-210](file://src/AgentDock.Service/EventStore.cs#L160-L210)
- [WorkspaceManager.cs:70-130](file://src/AgentDock.Core/WorkspaceManager.cs#L70-L130)

### 结论

AgentDock 的模型可以归纳为三点。

第一，AgentInfo 代表身份与能力，AgentState 代表瞬时状态，DockTask 代表任务生命周期。三者虽然共享 `Id` 和 `AgentId`，但寿命不同：Hub 中的 State 和 Task 是易失视图，注册信息和事件日志才是持久证据。

第二，完成语义由 CompletionMode 和 AllowNoChanges 共同决定。fileChanges 是唯一可能主动访问 Git 的工作区模式；summaryOnly 完全不碰仓库；leaderConfirmed 先暂停，再由 leader 确认后才决定是否合并。

第三，EventStore 和 Hub 分工明确：EventStore 保存事件的扁平 JSON 快照、Agent 注册快照和调用链摘要；Hub 承担 Agent、State、Task、Message 和事件通道的实时视图。调试时应先看内存视图确认当前状态，再用事件表和调用链回放重建过程，不要用控制台日志替代持久数据。