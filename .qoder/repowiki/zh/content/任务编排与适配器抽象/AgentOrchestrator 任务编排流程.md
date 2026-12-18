# AgentOrchestrator 任务编排流程

<cite>
**本文引用的文件**   
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [IAgentAdapter.cs](file://src/AgentDock.Core/IAgentAdapter.cs)
- [AgentHub.cs](file://src/AgentDock.Core/AgentHub.cs)
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
</cite>

## 目录

1. [简介](#简介)
2. [项目结构与核心职责](#项目结构与核心职责)
3. [依赖与适配器注册](#依赖与适配器注册)
4. [主任务提交](#主任务提交)
5. [子任务委派](#子任务委派)
6. [状态转移模型](#状态转移模型)
7. [上报进展、请求输入与审批](#上报进展请求输入与审批)
8. [完成结果记录与确认路径](#完成结果记录与确认路径)
9. [阻塞等待与轮询语义](#阻塞等待与轮询语义)
10. [合并与子任务汇总](#合并与子任务汇总)
11. [错误短路和诊断方法](#错误短路和诊断方法)
12. [结论](#结论)

## 简介

`AgentOrchestrator` 是 AgentDock 的编排中心：它不直接实现具体智能体，而是维护已注册的 `IAgentAdapter`、把用户或上层调用者提交的 `SubmitTaskRequest` 转换为 Hub 中的 `DockTask`、把工作区创建交给 `WorkspaceManager`、把最终状态发布到 `AgentHub`，并在执行期间协调进展、输入、审批、完成、失败和合并。

对使用者而言，关键入口是四个公共方法：

| 方法 | 典型用途 | 主要副作用 |
|---|---|---|
| `RegisterAdapter` / `UnregisterAdapter` | 生命周期内挂载和卸载连接器 | 修改内部适配器字典 |
| `RefreshAvailabilityAsync` | 同步所有适配器的在线状态 | 向 Hub 广播代理可用性和状态事件 |
| `SubmitTaskAsync` | 由主 Agent 或调用方发起顶层任务 | 创建任务、创建工作区、发送用户消息并启动后台运行 |
| `DelegateTaskAsync` | 子任务委派给其他 Agent | 继承父任务的 leader 和工作区根路径，创建派生子任务 |
| `WaitForTaskAsync` | 调用方按超时阻塞等待任务结束 | 周期性读取 Hub 中的任务快照 |
| `ReportProgress` / `RequestInput` / `RequestApproval` / `ReportCompletion` | 运行时驱动任务状态机 | 更新任务字段、代理状态和用户消息 |
| `ConfirmCompletionAsync` | 处理 `leaderConfirmed` 场景的最终确认 | 检查是否真正有变更，选择直接完成或走合并路径 |

**Section sources**
- [AgentOrchestrator.cs:9-64](file://src/AgentDock.Core/AgentOrchestrator.cs#L9-L64)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)

## 项目结构与核心职责

```mermaid
graph TB
    Orchestrator["AgentOrchestrator<br/>编排器"]
    Hub["AgentHub<br/>任务、代理、状态与消息总线"]
    Workspaces["WorkspaceManager<br/>Git 工作区与合并"]
    Adapter1["IAgentAdapter<br/>连接器抽象"]
    Adapter2["IAgentAdapter<br/>连接器抽象"]
    Model["DockTask<br/>状态与完成模式"]

    Orchestrator --> Hub
    Orchestrator --> Workspaces
    Orchestrator --> Adapter1
    Orchestrator --> Adapter2
    Orchestrator --> Model
    Hub --> Model
```

这个图描述的是源码中实际存在的协作关系：

- `AgentOrchestrator` 保存 `AgentHub`、`WorkspaceManager`、日志器和适配器字典。
- `_adapters` 是区分大小写不敏感的键值容器，键是适配器暴露的 `Info.Id`。
- `DockTask` 同时被构造代码写入 `AgentHub._tasks`，并被状态枚举作为调度依据。
- 各适配器的 `ExecuteAsync` 返回的事件被解析为运行时的状态变化。

**Diagram sources**
- [AgentOrchestrator.cs:9-64](file://src/AgentDock.Core/AgentOrchestrator.cs#L9-L64)
- [AgentHub.cs:7-32](file://src/AgentDock.Core/AgentHub.cs#L7-L32)
- [WorkspaceManager.cs:8-16](file://src/AgentDock.Core/WorkspaceManager.cs#L8-L16)
- [DockTask.cs:3-15](file://src/AgentDock.Core/DockTask.cs#L3-L15)
- [IAgentAdapter.cs:3-13](file://src/AgentDock.Core/IAgentAdapter.cs#L3-L13)

**Section sources**
- [AgentOrchestrator.cs:9-22](file://src/AgentDock.Core/AgentOrchestrator.cs#L9-L22)
- [AgentHub.cs:7-32](file://src/AgentDock.Core/AgentHub.cs#L7-L32)

## 依赖与适配器注册

### 构造函数依赖

`AgentOrchestrator` 是密封类，通过显式构造函数注入三个依赖：

| 依赖 | 类型 | 作用 |
|---|---|---|
| Hub | `AgentHub` | 存放任务、代理信息和状态；对外广播事件 |
| Workspaces | `WorkspaceManager` | 创建 Git worktree、检测变更、提交与合并 |
| Logger | `ILogger<AgentOrchestrator>` | 统一记录异常 |

构造函数本身不做业务校验，因此依赖对象不能为空引用。真正的空检查发生在后续资源查找阶段，例如找不到适配器时抛出 `InvalidOperationException`。

### `_adapters` 的键规则

`_adapters` 使用字符串比较规则的并发字典，默认不区分大小写。这意味着：

- 以不同大小写注册同一 `Id`，后者会覆盖前者。
- 查询时也不区分大小写。
- 如果两个真实不同的适配器拥有相同 `Id`（只是大小写不同），当前实现不会产生额外冲突提示。

因此，适配器 `Info.Id` 应被视为唯一业务标识；`DisplayName` 是展示名，不应替代 `Id` 作为路由键。

```mermaid
flowchart TD
    Start["适配器进入系统"] --> Register["RegisterAdapter(adapter)"]
    Register --> Store["_adapters[adapter.Info.Id] = adapter"]
    Store --> Ready["可参与 RefreshAvailabilityAsync"]
    Ready --> Unregister["UnregisterAdapter(agentId)"]
    Unregister --> Remove{"键是否存在"}
    Remove -->|是| Delete["删除键"]
    Remove -->|否| Ignore["忽略"]
```

**Diagram sources**
- [AgentOrchestrator.cs:19-22](file://src/AgentDock.Core/AgentOrchestrator.cs#L19-L22)
- [IAgentAdapter.cs:5-6](file://src/AgentDock.Core/IAgentAdapter.cs#L5-L6)

### `RefreshAvailabilityAsync` 的同步语义

`RefreshAvailabilityAsync` 遍历适配器集合，并行度由迭代器决定，每次只串行调用一个适配器的 `IsAvailableAsync`。随后立即调用 `_hub.RegisterAgent`，把最新 `Info` 和当前可用性写入 Hub 的代理字典和状态字典。

需要注意三个细节：

1. 即使某个适配器的 `IsAvailableAsync` 抛异常，循环仍继续处理其余适配器。
2. Hub 内部会合并旧状态对象，避免无意义状态重建。
3. 该方法是“刷新当前已知适配器”的操作，不是重新发现新连接器的操作；新 `Id` 必须先进入 `_adapters`。

**Section sources**
- [AgentOrchestrator.cs:24-32](file://src/AgentDock.Core/AgentOrchestrator.cs#L24-L32)
- [AgentHub.cs:77-101](file://src/AgentDock.Core/AgentHub.cs#L77-L101)
- [AgentHub.cs:113-132](file://src/AgentDock.Core/AgentHub.cs#L113-L132)

## 主任务提交

`SubmitTaskAsync` 的主调顺序可以分解为六个阶段。

### 第一阶段：校验主 Agent

调用 `RequireAgent(request.LeaderAgentId)`。该方法先查适配器字典；若未注册则抛出 `InvalidOperationException("Agent 未注册：{agentId}")`。随后检查适配器的 `IsAvailable`，仅在离线且 `CanLaunchOffline` 也为真时才拒绝。

### 第二阶段：检查主 Agent 能力

代码明确要求 `agent.Capabilities.CanLead` 为真。如果主任务委派给不具备主能力的 Agent，会立即抛出 `InvalidOperationException`，文本表明该 Agent 当前不具备主 Agent 能力。这是能力维度的硬约束，而非异步网络错误。

### 第三阶段：生成任务标识

`Guid.NewGuid().ToString("N")` 会生成不含连字符的 32 位十六进制字符串。此 `taskId` 同时用于：

- `DockTask.Id`
- Git worktree 安全化后的目录前缀
- 分支名前缀 `agentdock/{safeTaskId}`
- 后续 `WaitForTaskAsync(taskId, ...)` 的寻址键

由于没有去重逻辑，重复传入相同参数不会产生幂等效果。

### 第四阶段：创建工作区

`CreateWorktreeAsync` 接收原始仓库路径和 `taskId`，找到 Git 根目录，再按 `_worktrees/safeTaskId` 布局创建 worktree。若目标目录已存在，不会覆盖，而是返回 `Success = false` 并附带“任务工作区已存在”的错误信息。

创建工作区失败后，`SubmitTaskAsync` 立即抛出 `InvalidOperationException`，错误文本优先使用 workspace 结果中的 `Error`，否则回退到通用消息。任务此时**尚未**创建，因此不会留下悬空的 Hub 任务。

### 第五阶段：构造 DockTask 并发布创建事件

任务记录包含以下字段来源：

| `DockTask` 字段 | 来源 |
|---|---|
| `Id` | 刚生成的 GUID N 格式 |
| `Title` | `request.Title`，否则取 prompt 第一行 |
| `Prompt` | `request.Prompt` |
| `LeaderAgentId` | `agent.Id` |
| `AssignedAgentId` | `agent.Id`，因为这是主任务 |
| `RepositoryPath` | 原始仓库路径 |
| `WorkspacePath` | 成功创建的 worktree 路径 |
| `BranchName` | Git worktree 分配的名称 |
| `Status` | `Queued` |
| `CreatedAt` | 当前 UTC 时间 |
| `AllowNoChanges` | 请求标志 |
| `CompletionMode` | `FileChanges`、`SummaryOnly` 或 `LeaderConfirmed` |
| `OutputsJson` / `SelfCheck` | 原样透传，供仪表盘、回放及恢复读取 |

Hub 的 `CreateTask` 把它写入 `_tasks` 并发出 `task.created` 事件，然后返回该任务。

### 第六阶段：通知用户并异步启动执行

调用方收到 `DockTask` 引用后，会看到队列中的初始状态。随后编排器向“user”与主 Agent 通道发送类型为 `Task` 的消息，携带 `prompt` 和 `task.Id`。最后以 `_ = RunTaskAsync(task)` 启动后台任务；返回值不代表执行已完成。

```mermaid
sequenceDiagram
    participant Caller as "调用方"
    participant Orchestrator as "AgentOrchestrator"
    participant Hub as "AgentHub"
    participant WS as "WorkspaceManager"
    participant Adapter as "IAgentAdapter"

    Caller->>Orchestrator: "SubmitTaskAsync(request)"
    Orchestrator->>Orchestrator: "RequireAgent(LeaderAgentId)"
    Orchestrator->>Orchestrator: "校验 CanLead"
    Orchestrator->>WS: "CreateWorktreeAsync(RepositoryPath, taskId)"
    WS-->>Orchestrator: "WorkspaceCreationResult"
    Orchestrator->>Hub: "CreateTask(DockTask.Queued)"
    Orchestrator->>Hub: "SendMessage(user, Task, Prompt, taskId)"
    Orchestrator-->>Caller: "DockTask"
    Orchestrator->>Orchestrator: "RunTaskAsync(task)"
    Orchestrator->>Adapter: "ExecuteAsync(context)"
```

**Diagram sources**
- [AgentOrchestrator.cs:34-64](file://src/AgentDock.Core/AgentOrchestrator.cs#L34-L64)
- [AgentHub.cs:155-161](file://src/AgentDock.Core/AgentHub.cs#L155-L161)
- [WorkspaceManager.cs:24-58](file://src/AgentDock.Core/WorkspaceManager.cs#L24-L58)

**Section sources**
- [AgentOrchestrator.cs:34-64](file://src/AgentDock.Core/AgentOrchestrator.cs#L34-L64)
- [AgentOrchestrator.cs:620-629](file://src/AgentDock.Core/AgentOrchestrator.cs#L620-L629)
- [AgentHub.cs:155-161](file://src/AgentDock.Core/AgentHub.cs#L155-L161)
- [WorkspaceManager.cs:24-58](file://src/AgentDock.Core/WorkspaceManager.cs#L24-L58)

## 子任务委派

`DelegateTaskAsync` 负责把 Agent 在运行期发现的独立工作从当前上下文拆分出去。

### 路由与父任务校验

第一步用 `ToAgentId` 查找目标适配器，未注册时同样抛出 `InvalidOperationException("Agent 未注册：{agentId}")`。

第二步通过 `_hub.GetTask(request.ParentTaskId)` 获取父任务。如果 Hub 中没有这条记录，方法立即抛出 `InvalidOperationException("父任务不存在。")`。这一点非常关键：子任务不存在意味着当前进程无法还原仓库、leader、工作区和完成策略，因此不允许隐式假定父任务。

### 继承规则

子任务的 `DockTask` 构造方式体现如下继承：

| 字段 | 来源 |
|---|---|
| `Id` | 新 GUID N 字符串 |
| `Title` / `Prompt` | 委派请求 |
| `LeaderAgentId` | **父任务的 `LeaderAgentId`** |
| `AssignedAgentId` | `target.Id` |
| `RepositoryPath` | 父任务的 `RepositoryPath` |
| `WorkspacePath` / `BranchName` | 以父任务仓库新建的独立 worktree |
| `ParentTaskId` | 父任务 `Id` |
| `CompletionMode` / `AllowNoChanges` / `OutputsJson` / `SelfCheck` | 委派请求，默认沿用父任务行为但允许覆盖 |

这种设计保证 `LeaderAgentId` 始终指向根任务领导者，而 `AssignedAgentId` 指向本次执行的 Worker。

### 工作区与安全假设

委派任务再次调用 `CreateWorktreeAsync`，但目标是**父任务的仓库路径**。这意味着子任务与父任务共享同一个 Git 仓库，但各自拥有独立 branch 和 workspace 目录。如果 `taskId` 安全化后产生相同目录，也会复用 `WorkspaceManager` 的“已存在则失败”保护。

### 路由消息

消息通道路径是 `request.FromAgentId → target.Id`，类型为 `Task`，载荷包含任务标识、prompt 以及父任务标识。最后一个可选参数 `parent.Id` 使调用方能够建立父子链路，便于 UI 或回放显示委派树。

```mermaid
flowchart TD
    Start["DelegateTaskAsync"] --> LookupTarget["根据 ToAgentId 查适配器"]
    LookupTarget --> TargetOk{"适配器存在？"}
    TargetOk -->|否| ThrowUnknown["抛出未注册异常"]
    TargetOk -->|是| LookupParent["根据 ParentTaskId 查 Hub 任务"]
    LookupParent --> ParentOk{"父任务存在？"}
    ParentOk -->|否| ThrowParentMissing["抛出父任务不存在异常"]
    ParentOk -->|是| CreateSub["基于父仓库创建子 worktree"]
    CreateSub --> CreateTask["构造任务并继承 LeaderAgentId"]
    CreateTask --> Send["FromAgentId → ToAgentId 发送委派任务"]
    Send --> Back["返回子任务"]
```

**Diagram sources**
- [AgentOrchestrator.cs:66-93](file://src/AgentDock.Core/AgentOrchestrator.cs#L66-L93)
- [AgentHub.cs:146-153](file://src/AgentDock.Core/AgentHub.cs#L146-L153)

**Section sources**
- [AgentOrchestrator.cs:66-93](file://src/AgentDock.Core/AgentOrchestrator.cs#L66-L93)

## 状态转移模型

`DockTaskStatus` 由编排器和执行器共同驱动：

| 状态 | 含义 | 首次进入位置 |
|---|---|---|
| `Queued` | 主任务创建时的初始状态 | `SubmitTaskAsync` |
| `Running` | 已进入适配器执行管道 | `RunTaskAsync` |
| `WaitingForInput` | 需要 Agent 向用户提问并暂停 | `RequestInput` |
| `WaitingForApproval` | 总结有效，等待确认或 `leaderConfirmed` | `ReportCompletion`、`RunTaskAsync` |
| `Merging` | 正在合并工作区 | `MergeTaskAsync` |
| `Completed` | 正常结束 | 多种完成分支 |
| `Failed` | 明确失败 | `ReportFailure`、合并失败、异常捕获 |
| `Cancelled` | 取消 | 取消取消捕获分支 |
| `InvalidCompletion` | Agent 退出码为零但无有效总结 | `RunTaskAsync` |
| `NoChanges` | 文件变更判定为空，但未要求无变更 | `RunTaskAsync` |

### 终端状态判定

`IsTerminal` 把下列状态视为不可逆终点：

- `Completed`
- `Failed`
- `Cancelled`
- `NoChanges`
- `InvalidCompletion`

终端判断在多个位置重用：

1. `WaitForTaskAsync` 在轮询中看到终端状态即提前返回。
2. `RunTaskAsync` 遍历事件后检查当前状态，防止一次事件循环重复推进。
3. `ReportCompletion` 在写入任何完成数据前先校验 `IsTerminal`，避免覆盖已结束的任务。

需要注意的是，`WaitingForApproval` 并不属于 `IsTerminal`。因此它可以继续被 `ConfirmCompletionAsync` 推进为 `Completed` 或保持等待，也可以被外层清理逻辑替换。

### 主任务典型流转

```mermaid
stateDiagram-v2
    [*] --> Queued : "SubmitTaskAsync"
    Queued --> Running : "开始适配器执行"
    Running --> WaitingForInput : "RequestInput"
    Running --> WaitingForApproval : "RequestApproval 或 leaderConfirmed"
    Running --> Completed : "非终端路径直接完成"
    Running --> Failed : "适配器抛错或 ReportFailure"
    Running --> NoChanges : "fileChanges 且无文件变更"
    Running --> InvalidCompletion : "无有效总结"
    WaitingForInput --> Running : "用户提供输入"
    WaitingForApproval --> Completed : "ConfirmCompletionAsync"
    Completed --> [*]
    Failed --> [*]
    NoChanges --> [*]
    InvalidCompletion --> [*]
```

**Diagram sources**
- [DockTask.cs:3-15](file://src/AgentDock.Core/DockTask.cs#L3-L15)
- [AgentOrchestrator.cs:616-617](file://src/AgentDock.Core/AgentOrchestrator.cs#L616-L617)
- [AgentOrchestrator.cs:376-430](file://src/AgentDock.Core/AgentOrchestrator.cs#L376-L430)

**Section sources**
- [DockTask.cs:3-15](file://src/AgentDock.Core/DockTask.cs#L3-L15)
- [AgentOrchestrator.cs:616-617](file://src/AgentDock.Core/AgentOrchestrator.cs#L616-L617)

## 上报进展、请求输入与审批

这三个方法都位于 Agent 运行时路径上，并通过 Hub 把状态和消息同时推送给用户和任务。

### `ReportProgress` 的空白校验

该方法的步骤如下：

1. 用 `RequireAssignedTask` 验证任务存在于 Hub，并且 `AssignedAgentId` 与调用方匹配。
2. 如果文本为空、纯空白或换行符，立即抛出 `InvalidOperationException("进展说明不能为空。")`。
3. 把 agent 状态设为 `Working`，并把这段文本写入活动信息。
4. 向 user 发送 `AgentMessageKind.Progress` 消息。

为什么要求非空文本：编排器下游通常依赖该摘要做日志串联、UI 活动和失败分析。空摘要会失去可读性，也可能让“无输出”与“正常无话”难以区分。

### `RequestInput` 的同步三更新

`RequestInput` 依次完成：

1. 校验任务归属。
2. 校验 `question` 非空白。
3. 更新任务：`Status = WaitingForInput`、`Error = question`。
4. 更新 agent：`Status = WaitingForInput`，activity 为问题文本。
5. 向 user 发送类型为 `Question` 的消息。

把问题放入 `Error` 字段是为了让调用方能区分“失败原因”和“等待原因”——虽然当前实现共用同一字段，但从状态语义看，`WaitingForInput` 表示人类介入点，而不是终止性故障。

### `RequestApproval` 的同步三更新

它与输入路径结构相同，区别在于：

| 维度 | `RequestInput` | `RequestApproval` |
|---|---|---|
| 任务状态 | `WaitingForInput` | `WaitingForApproval` |
| agent 状态 | `WaitingForInput` | `AwaitingApproval` |
| activity | 问题内容 | 审批说明 |
| 消息类型 | `Question` | `Approval` |

`AwaitingApproval` 表示等待外部批准，而不是等待具体输入内容；后续必须由 `ConfirmCompletionAsync` 显式推进到 `Completed`。

```mermaid
flowchart LR
    Caller["Agent 报告输入/审批"] --> Verify["RequireAssignedTask"]
    Verify --> Empty{"内容是否为空？"}
    Empty -->|是| Fail["抛出不可操作异常"]
    Empty -->|否| UpdateTask["更新 DockTask.Status 和 Error"]
    UpdateTask --> UpdateState["设置 AgentState 和 CurrentTaskId"]
    UpdateState --> SendMsg["向 user 发送 Question 或 Approval 消息"]
    SendMsg --> Done["等待用户操作"]
```

**Diagram sources**
- [AgentOrchestrator.cs:114-156](file://src/AgentDock.Core/AgentOrchestrator.cs#L114-L156)
- [AgentHub.cs:134-149](file://src/AgentDock.Core/AgentHub.cs#L134-L149)

**Section sources**
- [AgentOrchestrator.cs:114-156](file://src/AgentDock.Core/AgentOrchestrator.cs#L114-L156)
- [AgentOrchestrator.cs:606-614](file://src/AgentDock.Core/AgentOrchestrator.cs#L606-L614)

## 完成结果记录与确认路径

### `ReportCompletion` 的数据记录原则

`ReportCompletion` 的执行顺序是：

1. 验证任务和 Agent 匹配。
2. 校验 `summary` 不为空白。
3. 校验任务尚未进入 `IsTerminal` 集合，否则抛出 `InvalidOperationException`。
4. 仅更新以下字段：
   - `Result = summary.Trim()`
   - `OutputsJson`：如果传入为空则保留原值
   - `SelfCheck`：如果传入为空则保留原值
5. 计算收件人：若调用者是 leader，则发给 user；否则发给 `LeaderAgentId`。
6. 发送 `AgentMessageKind.Progress` 消息。
7. 返回 Hub 中的最新任务。

这里的关键点是：**该方法不把任务状态写成 `Completed`**。它的职责是把最终产物持久化到任务记录，让仪表盘、回放、恢复和审批流程都能读取。真正决定是否完成由编排器的执行管线或确认流程决定。这样可以让 `waitingForApproval`、`noChanges`、`invalidCompletion` 和 `leaderConfirmed` 在同一结果字段下保持一致的历史。

### `ReportFailure`

失败路径比完成更严格：如果 `error` 为空会抛出异常；成功后任务进入 `Failed`，写入完成时间和错误文本，agent 进入 `Error`，并向 user 发送系统消息。这是一个终态，不能由普通 `ReportCompletion` 反转。

### `ConfirmCompletionAsync` 与 leaderConfirmed

确认流程首先排除以下非法调用：

- 确认方 Agent 为空
- 任务不存在
- 任务状态不是 `WaitingForApproval`
- 任务没有可确认的结果摘要

随后探测是否有变更，并按以下分支决策：

| 条件 | 结果 |
|---|---|
| 根任务且检测到工作区变更 | 进入 `Merging`，合并后转为 `Completed` 或 `Failed` |
| 非根任务或非变更任务 | 直接标记 `Completed`，写入 `MergeSummary` |
| 探测失败 | 不阻断确认，把失败原因记录进 `MergeSummary` |

对 `LeaderConfirmed`，这一确认动作就是最终边界：调用方必须显式确认，因为普通 Agent 无权自行把 `WaitingForApproval` 变成 `Completed`。

**Section sources**
- [AgentOrchestrator.cs:201-277](file://src/AgentDock.Core/AgentOrchestrator.cs#L201-L277)
- [AgentOrchestrator.cs:279-296](file://src/AgentDock.Core/AgentOrchestrator.cs#L279-L296)
- [AgentOrchestrator.cs:298-335](file://src/AgentDock.Core/AgentOrchestrator.cs#L298-L335)

## 阻塞等待与轮询语义

`WaitForTaskAsync` 的典型调用方式是：

```text
await orchestrator.WaitForTaskAsync(taskId, timeout, cancellationToken);
```

内部实现包括：

| 步骤 | 行为 |
|---|---|
| 1 | 计算截止时间：当前 UTC + `timeout` |
| 2 | 循环读取 `Hub.GetTask(taskId)` |
| 3 | 若任务不存在或已经是终端状态，立即返回 |
| 4 | 等待 `150` 毫秒，不忙等 |
| 5 | 直到截止时间后返回最后一次读取的任务，可能为 `null` |

这个等待不是 Hub 上的 Channel 订阅；它是调用方自己的轻量轮询。优点是简单、无需额外事件处理器；缺点是无法保证零延迟唤醒，也无法在长时间无交互任务中精确触发回调。

### 推荐用法

调用方应将返回值作为最终快照，而不是当作“事件回调”。对于 UI 层，建议结合 `AgentHub.Events` 订阅 `task.updated`；对于脚本或测试，可直接使用该轮询方法。

**Section sources**
- [AgentOrchestrator.cs:95-112](file://src/AgentDock.Core/AgentOrchestrator.cs#L95-L112)
- [AgentHub.cs:9-27](file://src/AgentDock.Core/AgentHub.cs#L9-L27)

## 合并与子任务汇总

合并路径主要在两条入口汇聚：

1. `RunTaskAsync` 在非 terminal、有有效总结、且满足默认 `FileChanges` 模式下触发。
2. `ConfirmCompletionAsync` 对根任务且有变更的场景触发。

两者都会进入 `MergeTaskAsync`，并以 `_mergeLock` 串行化合并，避免同一路径出现并发合并。

```mermaid
flowchart TD
    Start["进入 MergeTaskAsync"] --> Lock["获取 _mergeLock"]
    Lock --> Commit["CommitChangesAsync 提交 workspace"]
    Commit --> ChildError{"子任务合并失败？"}
    ChildError -->|是| Fail["失败"]
    ChildError -->|否| CheckChanges{"HasChanges"}
    CheckChanges -->|否| SuccessNoChange["Completed 只读无变更"]
    CheckChanges -->|是| Merge["MergeWorktreeAsync"]
    Merge --> MergeOk{"合并成功？"}
    MergeOk -->|是| Success["Completed 并写入 MergeSummary"]
    MergeOk -->|否| Fail["Failed 并写入 Error 与 MergeSummary"]
    Success --> Release["释放锁"]
    Fail --> Release
```

**Diagram sources**
- [AgentOrchestrator.cs:444-498](file://src/AgentDock.Core/AgentOrchestrator.cs#L444-L498)
- [WorkspaceManager.cs:60-130](file://src/AgentDock.Core/WorkspaceManager.cs#L60-L130)

### 子任务合并顺序

`MergeCompletedChildrenAsync` 按 `ParentTaskId == parent.Id` 收集已完成子任务，并按 `CreatedAt` 排序逐条处理。它对每个子任务：

1. 尝试提交。
2. 递归合并其自身的子任务。
3. 若无变更则跳过。
4. 尝试合并到父 worktree。
5. 一旦出错就向上冒泡，不再继续兄弟任务。

这个顺序保证祖先变更先于后代提交到上一层，从而减少合并冲突。

### 变更探测的两种用途

- 主任务正常完成时使用 `TaskHasChangesAsync`，结果影响 `NoChanges`、`AwaitLeaderConfirmation`、合并或立即完成分支。
- 确认完成时使用 `TryTaskHasChangesAsync`，即使探测抛异常也返回 `(false, probeError)`，让确认仍可继续，但 `MergeSummary` 带上失败原因。

**Section sources**
- [AgentOrchestrator.cs:444-585](file://src/AgentDock.Core/AgentOrchestrator.cs#L444-L585)
- [WorkspaceManager.cs:60-130](file://src/AgentDock.Core/WorkspaceManager.cs#L60-L130)

## 错误短路和诊断方法

下表汇总了常见错误及其诊断方向。

| 错误 | 触发条件 | 诊断方法 |
|---|---|---|
| “Agent 未注册” | 任务分配的目标 ID 不在 `_adapters` | 检查 `RegisterAdapter` 是否已调用、ID 是否与 `Info.Id` 一致 |
| “Agent 当前离线，且没有保存可用的启动规格” | `IsAvailable` 为假且 `CanLaunchOffline` 为假 | 检查连接器挂载状态和本地缓存的离线启动规格 |
| “主 Agent 不具备主任务能力” | `Capabilities.CanLead` 为假 | 检查适配器能力声明；主任务只能分配给具备主能力的 Agent |
| “无法创建任务工作区” | `workspace.Success` 为假 | 检查 `WorkspaceCreationResult.Error`、Git 安装、仓库路径和 worktree 目录 |
| “父任务不存在” | `_hub.GetTask(ParentTaskId)` 返回空 | 检查 `DelegateTaskRequest.ParentTaskId` 是否来自当前 Hub 中的已有任务 |
| “任务不存在” | 上报或更新时找不到 taskId | 检查 task 是否已被删除、过期或被另一进程接管 |
| “Agent 与任务不匹配” | 调用 Agent ID 不等于 `task.AssignedAgentId` | 检查路由是否正确转发到当前工作区对应的 Agent |
| “进展说明不能为空” | `ReportProgress` 的文本为空 | 确保 Agent 每次汇报都有实际可读摘要 |
| “问题不能为空” | `RequestInput` 的问题为空 | 检查 Agent 是否在缺少上下文时仍尝试请求输入 |
| “审批说明不能为空” | `RequestApproval` 的 detail 为空 | 检查审批消息来源 |
| “完成总结不能为空” | `ReportCompletion` 的 summary 为空 | 确保 Agent 退出前提供了可验证总结 |
| “任务已经结束，不能重复提交完成结果” | 任务已是终端状态 | 检查 `Completed` / `Failed` / `NoChanges` / `InvalidCompletion` 是否已经被外部推进 |
| “没有可确认的完成总结” | 确认时 `Result` 为空 | 说明上游没有写入有效摘要，应先完成而非直接确认 |
| “只有等待审批的任务才能被确认完成” | 状态不是 `WaitingForApproval` | 不要对 `Completed`、`Failed` 或 `Queued` 调用确认 |
| “任务未产生任何文件变更” | `CompletionMode.FileChanges` 且无变更 | 改用 `allowNoChanges=true`、`SummaryOnly` 或修正 Agent 产出 |
| “Agent 退出码为零但没有提供非空完成结果” | 事件循环结束且无 `Result` | 检查 `RawOutput`，查看流式输出是否缺少明确的 completed 事件 |
| “自动合并失败” | Git merge 返回非零 | 检查 `MergeSummary` 和 `Error` 是否含冲突；必要时手动处理冲突 |

### 错误定位建议

1. **先看 `DockTask.Status`。** 它是主路径、辅路径、取消和失败状态的权威来源。
2. **再看 `DockTask.Error`。** 用户可见的失败原因通常在这里；而运行时异常消息多记录在日志。
3. **最后看 `RawOutput`。** 对 `InvalidCompletion` 和 `NoChanges`，完整流式输出是判断 Agent 是否真的产出过有效信息的依据。
4. **核对 `LeaderAgentId`。** 委派失败最常来自父子链路断裂，尤其是跨进程或重启后只持有旧 `taskId`。
5. **核对 `OutputsJson` 与 `SelfCheck`。** 这两个字段由外部传入并由编排器原样保存，适合接入第三方校验框架。

**Section sources**
- [AgentOrchestrator.cs:34-93](file://src/AgentDock.Core/AgentOrchestrator.cs#L34-L93)
- [AgentOrchestrator.cs:114-335](file://src/AgentDock.Core/AgentOrchestrator.cs#L114-L335)
- [AgentOrchestrator.cs:444-585](file://src/AgentDock.Core/AgentOrchestrator.cs#L444-L585)
- [AgentOrchestrator.cs:606-629](file://src/AgentDock.Core/AgentOrchestrator.cs#L606-L629)
- [WorkspaceManager.cs:24-130](file://src/AgentDock.Core/WorkspaceManager.cs#L24-L130)

## 结论

`AgentOrchestrator` 通过清晰的职责分层完成了智能体任务编排：

- 适配器字典使用 `Info.Id` 作为不区分大小写的键；注册与注销必须与 Hub 的生命周期保持一致。
- 主任务提交先校验主 Agent 能力和可用性，再创建唯一工作区，最后把任务、用户消息和执行任务全部落盘或派发。
- 子任务委派通过 `ParentTaskId`、`LeaderAgentId` 和工作区继承形成稳定父子链；父任务缺失时应快速失败。
- `WaitingForInput` 与 `WaitingForApproval` 都是非终端中间态，分别对应人类输入与人类或主 Agent 确认。
- `ReportCompletion` 只记录最终结果元数据，不急于完成调度，从而兼容文件变更、只总结、领导确认等多种完成策略。
- `ConfirmCompletionAsync` 是 `leaderConfirmed` 场景的唯一合法完成门控，同时保护根任务走合并路径。
- 所有公开错误都以 `InvalidOperationException` 表达，调用方可根据消息和 `DockTask` 字段快速区分配置错误、运行时错误和资源操作错误。