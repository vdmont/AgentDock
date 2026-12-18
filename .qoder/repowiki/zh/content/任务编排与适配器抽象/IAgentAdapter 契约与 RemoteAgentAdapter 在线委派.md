# IAgentAdapter 契约与 RemoteAgentAdapter 在线委派

<cite>
**本文引用的文件**
- [IAgentAdapter.cs](file://src/AgentDock.Core/IAgentAdapter.cs)
- [RemoteAgentAdapter.cs](file://src/AgentDock.Core/RemoteAgentAdapter.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [AgentRegistration.cs](file://src/AgentDock.Core/AgentRegistration.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [AgentLaunchRunner.cs](file://src/AgentDock.Core/AgentLaunchRunner.cs)
- [CliAgentAdapterBase.cs](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs)
- [RemoteAgentAdapterTests.cs](file://tests/AgentDock.Tests/RemoteAgentAdapterTests.cs)
</cite>

## 目录

1. [引言](#引言)
2. [接口契约：IAgentAdapter](#接口契约iaagentadapter)
3. [事件消费模型：IAsyncEnumerable 与 AgentRuntimeEvent](#事件消费模型iasyncenumerable-与-agentruntimeevent)
4. [适配器注册与离线降级](#适配器注册与离线降级)
5. [远程代理实现：RemoteAgentAdapter](#远程代理实现remoteagentadapter)
6. [回调投递与双头鉴权](#回调投递与双头鉴权)
7. [回调轮询、超时与离线重试](#回调轮询超时与离线重试)
8. [任务输出、退出码与非空完成约束](#任务输出退出码与非空完成约束)
9. [典型调用示例](#典型调用示例)
10. [依赖关系分析](#依赖关系分析)
11. [性能注意事项](#性能注意事项)
12. [故障排查指南](#故障排查指南)
13. [结论](#结论)

## 引言

本仓库通过一个统一的 `IAgentAdapter` 抽象，把本地命令行式 Agent、已注册并持有一个临时回调端点的“远端 Agent”，以及基于历史挂载信息的一次性离线执行统一起来。`Orchestrator` 不需要区分具体实现，只需提交任务；而 `RemoteAgentAdapter` 则负责把任务以 HTTP JSON 的形式派发到注册回调地址，并等待远端通过 Hub 回填任务结果。

这套设计的关键目标是：

- 保持上层调度逻辑仅依赖轻量接口。
- 在远端连接器可用时优先使用会话回调路径。
- 在线失败或超时时，自动退化到保存过的 `launch.command`。
- 把所有结果规范化为 `AgentRuntimeEvent`，由 `Orchestrator` 统一完成状态机推进。

## 接口契约：IAgentAdapter

`IAgentAdapter` 是适配器层的核心契约。它不包含连接参数或 HTTP 细节，只暴露四个面向调度的操作。

| 成员 | 语义 |
|---|---|
| `Info` | 不可变描述对象，可包含 `IsAvailable`、`CanLaunchOffline`、`LastSeenAt` 等运行时能力。 |
| `IsAvailableAsync` | 检测当前是否具备直接执行条件。默认实现应避免阻塞耗时网络探测。 |
| `ExecuteAsync` | 异步枚举执行过程中的运行事件。返回流结束后，代表该任务在本次适配器生命周期内已结束。 |
| `CancelAsync` | 请求取消指定 `taskId` 的执行。返回值不代表进程一定终止，只是通知适配器尝试清理。 |

类型签名要点如下：

- `IsAvailableAsync` 接受可选的 `CancellationToken`，返回 `ValueTask<bool>`，适合无 IO 的快速可用性与本地资源探测。
- `ExecuteAsync` 同时接受 `AgentExecutionContext` 与 `CancellationToken`。`CancellationToken` 用于取消整个事件流；`context.TaskId`、`context.RepositoryPath`、`context.WorkspacePath`、`context.McpEndpoint`、`context.AllowNoChanges`、`context.CorrelationId` 等字段决定任务边界和回调目标。
- `CancelAsync` 的 `cancellationToken` 仅覆盖取消动作本身，不应阻止适配器清理自身持有的子进程。

`ExecuteAsync` 的职责不是直接返回布尔成功结果，而是通过 `yield return` 发送一系列 `AgentRuntimeEvent`。上层应把 `Completed` 视为成功，把 `Failed` 视为失败，把 `Progress`、`Output`、`Question`、`ApprovalRequired` 作为中间状态。

**章节来源**
- [IAgentAdapter.cs:1-14](file://src/AgentDock.Core/IAgentAdapter.cs#L1-L14)
- [AgentModels.cs:68-93](file://src/AgentDock.Core/AgentModels.cs#L68-L93)

## 事件消费模型：IAsyncEnumerable 与 AgentRuntimeEvent

`AgentRuntimeEvent` 是跨所有适配器共享的中性记录，包含：

| 字段 | 含义 |
|---|---|
| `AgentId` | 执行方标识。 |
| `Kind` | 事件类别：`Started`、`Progress`、`Output`、`Question`、`ApprovalRequired`、`Completed`、`Failed`。 |
| `Text` | 可读消息，可作为用户界面显示文本。 |
| `CreatedAt` | 事件生成时间，默认用 `DateTimeOffset.UtcNow`。 |
| `TaskId` | 所属任务标识。 |
| `RawOutput` | 原始输出，便于回放和排查。 |

`RemoteAgentAdapter` 在每个分支入口都会先产生 `Started` 事件，确保即使回调立刻失败，消费侧也能观察到任务已开始派发。此后按顺序产出 `Progress` 调试消息、远端回传的 `Progress` 或 `Completed`，或在无法恢复时产出 `Failed`。

```mermaid
flowchart TD
    Start["进入 ExecuteAsync"] --> Started["产生 Started 事件"]
    Started --> BuildPayload["构造 RemoteTaskPayload"]
    BuildPayload --> AvailableCheck{"_isAvailable 且<br/>_callbackUri 不为空？"}
    AvailableCheck -->|是| Dispatch["TryDispatchCallbackAsync"]
    AvailableCheck -->|否| OfflinePath["跳过回调，走历史 launchSpec"]
    Dispatch --> Success{"HTTP 成功？"}
    Success -->|否| HasLaunchSpec{"是否存在 launchSpec？"}
    HasLaunchSpec -->|否| FailedImmediate["输出 Failed 并结束"]
    HasLaunchSpec -->|是| OfflineFallback["输出进度并转离线路径"]
    Success --> Wait["WaitForCallbackCompletionAsync"]
    Wait --> ResultFound{"Hub 中存在明确结果？"}
    ResultFound -->|是| EmitResult["产出 Completed 或 Failed"]
    ResultFound -->|否| DeadlineReached{"达到 deadline？"}
    DeadlineReached -->|是| Timeout["产出超时 Failed"]
    DeadlineReached -->|否| Poll["延迟并继续查询 Hub"]
    Poll --> ResultFound
    OfflinePath --> LaunchRunner["AgentLaunchRunner.RunAsync"]
```

**图示来源**
- [RemoteAgentAdapter.cs:63-185](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L63-L185)
- [AgentLaunchRunner.cs:15-149](file://src/AgentDock.Core/AgentLaunchRunner.cs#L15-L149)

**章节来源**
- [AgentModels.cs:78-93](file://src/AgentDock.Core/AgentModels.cs#L78-L93)
- [RemoteAgentAdapter.cs:63-185](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L63-L185)

## 适配器注册与离线降级

`AgentRegistrationRequest` 决定适配器如何被持久化为 `AgentRegistration`。其中对远程 Agent 最重要的字段是：

| 字段 | 用途 |
|---|---|
| `Agent` | 固定标识、名称、类型、头像颜色和能力的静态元数据。 |
| `CallbackUrl` | 远端 Agent 接收任务的绝对 HTTP(S) 回环地址。 |
| `ExecutionTimeoutSeconds` | 计算 `_executionTimeout`，用于轮询截止时间和一次性离线任务的内部超时。 |
| `Launch` | 保存离线启动规格后成为降级路径；其 `Command` 不能为空，且目前只支持 `stdin-json` 模式。 |
| `HeartbeatSeconds`、`LastHeartbeat`、`IsAvailable` | 心跳刷新后的可用性快照。 |

`AgentRegistrationPolicy.Validate` 保证注册阶段就拒绝不合法的回调地址和非本机回环方案，同时要求至少提供 `CallbackUrl` 或 `Launch`。若两者都为 null，注册会失败。

`RemoteAgentAdapter` 构造时会把 `registration.ExecutionTimeoutSeconds` 转换为 `TimeSpan`；若 `CallbackUrl` 为空字符串或空白值，则 `_callbackUri` 为 `null`。构造方法还保留原始的 `AgentLaunchSpec`，使适配器既能在远端失败时使用同一份命令重新执行，又能在远端正常工作时避免重复启动外部进程。

`Info` 属性通过 C# record with 语法组合出最新可用性：

- `IsAvailable` 来自缓存的 `_isAvailable`。
- `CanLaunchOffline` 取决于是否保存了非空的 `AgentLaunchSpec`。
- `LastSeenAt` 来自最近一次心跳时间。

`Orchestrator.RequireAgent` 在未注册适配器、或适配器既不可用又无离线启动规格时抛出明确的异常。这构成第一次失败防护，防止上层把任务提交给完全不可恢复的目标。

```mermaid
classDiagram
    class IAgentAdapter {
        +AgentInfo Info
        +IsAvailableAsync(token) ValueTask~bool~
        +ExecuteAsync(context, token) IAsyncEnumerable~AgentRuntimeEvent~
        +CancelAsync(taskId, token) ValueTask
    }

    class RemoteAgentAdapter {
        -Uri _callbackUri
        -AgentLaunchSpec _launchSpec
        -HttpClient _http
        -AgentHub _hub
        -string _token
        -TimeSpan _executionTimeout
        -bool _isAvailable
        +Info AgentInfo
        +IsAvailableAsync(token) ValueTask~bool~
        +ExecuteAsync(context, token) IAsyncEnumerable~AgentRuntimeEvent~
        +CancelAsync(taskId, token) ValueTask
        -CreatePayload(context) RemoteTaskPayload
        -TryDispatchCallbackAsync(payload, token) Task~string?~
        -WaitForCallbackCompletionAsync(context, token) IAsyncEnumerable~AgentRuntimeEvent~
    }

    class AgentLaunchRunner {
        +RunAsync(payload, launchSpec, timeout, token) IAsyncEnumerable~AgentRuntimeEvent~
    }

    class CliAgentAdapterBase {
        +Info AgentInfo
        +IsAvailableAsync(token) ValueTask~bool~
        +ExecuteAsync(context, token) IAsyncEnumerable~AgentRuntimeEvent~
        +CancelAsync(taskId, token) ValueTask
    }

    IAgentAdapter <|.. RemoteAgentAdapter
    IAgentAdapter <|.. CliAgentAdapterBase
    RemoteAgentAdapter --> AgentLaunchRunner : "离线降级"
```

**图示来源**
- [IAgentAdapter.cs:1-14](file://src/AgentDock.Core/IAgentAdapter.cs#L1-L14)
- [RemoteAgentAdapter.cs:5-221](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L5-L221)
- [AgentLaunchRunner.cs:8-183](file://src/AgentDock.Core/AgentLaunchRunner.cs#L8-L183)
- [CliAgentAdapterBase.cs:10-144](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L10-L144)

**章节来源**
- [AgentRegistration.cs:1-126](file://src/AgentDock.Core/AgentRegistration.cs#L1-L126)
- [RemoteAgentAdapter.cs:7-61](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L7-L61)
- [AgentOrchestrator.cs:597-610](file://src/AgentDock.Core/AgentOrchestrator.cs#L597-L610)

## 远程代理实现：RemoteAgentAdapter

`RemoteAgentAdapter` 是“在线远端连接器”的典型实现。它持有 HttpClient、Hub、服务基地址和一次性令牌，并在每次 `ExecuteAsync` 中重新构建任务载荷。

### RegisterAdapter 阶段的职责

`AgentOrchestrator.RegisterAdapter(adapter)` 仅按 `Info.Id` 存储适配器实例；真正的注册校验由远端连接器调用服务端的注册 API 完成。但 Adapter 构造函数承担了重要的初始化：

1. 从 `registration.Agent` 读取静态描述。
2. 解析 `registration.CallbackUrl` 成绝对 Uri，空白值为 `null`。
3. 保存 `registration.Launch` 供离线降级使用。
4. 用 `serviceBaseUri` 拼接 `taskPath`、`progress`、`complete`、`failure`。
5. 使用 `registration.ExecutionTimeoutSeconds` 生成超时时间。
6. 保存服务态令牌，稍后作为两个鉴权头发送。
7. 缓存初始 `IsAvailable` 和最后心跳时间。

### CreatePayload 的任务路由地址

`CreatePayload` 是任务派发的数据源。其填充规则为：

| 负载字段 | 来源 | 作用 |
|---|---|---|
| `TaskId` | `context.TaskId` | 全局唯一任务键。 |
| `AgentId` | `context.AgentId` | 说明该任务由哪个适配器承担。 |
| `Prompt`、`RepositoryPath`、`WorkspacePath`、`BranchName`、`Role`、`LeaderAgentId`、`ParentTaskId` | `AgentExecutionContext` | 提供工作区与协作拓扑。 |
| `McpEndpoint` | `context.McpEndpoint` | 让远端 Agent 调用本地 MCP 工具。 |
| `ServiceBaseUrl` | 去除尾部 `/` 的 serviceBaseUri | 远端可以据此反算其他回调地址。 |
| `ProgressUrl` | `api/tasks/{taskId}/progress` | 远端上报进展。 |
| `CompleteUrl` | `api/tasks/{taskId}/complete` | 远端提交成功总结。 |
| `FailureUrl` | `api/tasks/{taskId}/failure` | 远端提交失败原因。 |
| `AllowNoChanges` | `context.AllowNoChanges` | 告诉远端允许无文件变更任务。 |
| `CorrelationId` | `context.CorrelationId` | 追踪调用链回放。 |

这些 URL 都不是直接由调用方填写的，而是根据当前 `serviceBaseUri` 和 `taskId` 生成，从而避免远端凭猜测拼接错误路径。

**章节来源**
- [RemoteAgentAdapter.cs:7-61](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L7-L61)
- [RemoteAgentAdapter.cs:127-147](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L127-L147)
- [AgentModels.cs:21-47](file://src/AgentDock.Core/AgentRegistration.cs#L21-L47)

## 回调投递与双头鉴权

`TryDispatchCallbackAsync` 负责把任务发送给远端 Agent 的 `CallbackUrl`。这是一个关键集成点，因为它要同时满足安全性、连通性和可诊断性三个目标。

### 双头鉴权

请求体由 `JsonContent.Create` 生成，请求头同时写入：

| Header | 值 | 目的 |
|---|---|---|
| `Authorization` | Bearer 令牌 | 符合常见网关鉴权格式。 |
| `X-AgentDock-Token` | 原始令牌 | 作为服务端内部鉴权头，降低因网关过滤造成的单头丢失问题。 |

测试用例确认两条鉴权头都会被传递，并且任务成功后远端会把 Hub 中的任务 `Result` 更新为远端提供的完成信息。这是端到端验证“令牌 → 远端 → Hub → 轮询”闭环的方式。

### 连接异常与 HTTP 状态码处理

| 情形 | 返回值或事件 |
|---|---|
| 正常响应 | 返回 `null`，表示派发成功，进入回调等待分支。 |
| `HttpRequestException`、`TaskCanceledException` 或其他连接异常 | 返回“无法连接 Agent 回调端点”的错误提示。 |
| `IsSuccessStatusCode` 为 false | 读取响应正文后，返回带 HTTP 状态码及详细内容的失败消息。 |
| 成功但超时未回报 | 由轮询阶段产出固定的超时失败消息。 |

异常处理策略是把底层 IO 异常包装为人类可读文本，而不是向上抛出。这样做的好处是：如果服务器配置了防火墙、反向代理、证书错误或域名不可解析，上层仍能得到一条可直接展示的失败原因。对于 5xx 类错误，响应体会被一起携带出来，便于运维核对远端连接器日志。

```mermaid
sequenceDiagram
    participant Caller as "调用者"
    participant Adapter as "RemoteAgentAdapter"
    participant Hub as "AgentHub"
    participant Connector as "远端连接器"
    participant Service as "AgentDock Service"

    Caller->>Adapter: ExecuteAsync(context)
    Adapter-->>Caller: Started
    Adapter->>Connector: POST CallbackUrl<br/>Bearer + X-AgentDock-Token
    Connector-->>Adapter: HTTP 200 或失败响应
    alt 派发成功
        Adapter->>Caller: Progress：等待明确回报
        loop 轮询至 deadline
            Adapter->>Hub: GetTask(taskId)
            Hub-->>Adapter: DockTask
        end
        opt 远端更新 complete
            Connector->>Service: POST /tasks/{id}/complete
            Service->>Hub: UpdateTask(Result)
        end
        Adapter-->>Caller: Completed
    else 派发失败且无 launchSpec
        Adapter-->>Caller: Failed：回调失败详情
    else 派发失败但有 launchSpec
        Adapter-->>Caller: Progress：回退到离线执行
    end
```

**图示来源**
- [RemoteAgentAdapter.cs:127-185](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L127-L185)
- [RemoteAgentAdapterTests.cs:13-84](file://tests/AgentDock.Tests/RemoteAgentAdapterTests.cs#L13-L84)

**章节来源**
- [RemoteAgentAdapter.cs:127-185](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L127-L185)
- [RemoteAgentAdapterTests.cs:13-84](file://tests/AgentDock.Tests/RemoteAgentAdapterTests.cs#L13-L84)

## 回调轮询、超时与离线重试

`WaitForCallbackCompletionAsync` 是一个基于 Hub 状态的轮询器。它的输入是 `AgentExecutionContext`，输出仍是事件流。

### 截止时间与轮询节奏

轮询起点是“当前时间加执行超时”。循环每 200 毫秒最多检查一次任务状态。每次迭代先调用 `cancellationToken.ThrowIfCancellationRequested()`，再查 Hub 中是否存在该任务。

### 任务消失与状态映射

| Hub 状态 | 产出事件 |
|---|---|
| 不存在任务 | 立即 `Failed`：“任务在等待远程结果时被移除”。 |
| `Result` 非空 | `Completed`，使用 `task.Result` 作为总结。 |
| `Failed`、`Cancelled`、`NoChanges`、`InvalidCompletion` | `Failed`，优先使用 `task.Error`，否则用通用远程失败提示。 |
| 其他运行中状态 | 继续延迟轮询。 |

### 超时退化为 AgentLaunchRunner.RunAsync

如果轮询耗尽 `deadline` 仍没有收到明确结果，适配器会返回常量 `CallbackTimeoutMessage`。这个结果会被 `ExecuteAsync` 捕获，然后判断：

1. 是否没有 `launchSpec`。
2. 失败文本是否等于 `CallbackTimeoutMessage`。

只有同时满足“存在 launchSpec”且“失败原因是回调超时”时，才会进入离线一次性任务路径。这样既保留了普通失败的清晰语义，也把“连接器失联但机器上有脚本”的可恢复场景转化为自动化重试。

离线路径最终调用 `AgentLaunchRunner.RunAsync`，并把 `payload`、`launchSpec`、`_executionTimeout` 和原 `cancellationToken` 一并传入。该实现把 `payload` 序列化后写入标准输入，然后按行解析 JSON 型输出：

- `progress` 转为 `Progress`。
- `completed` 转为 `Completed`。
- `failed`、`error` 转为 `Failed`。
- 无法解析的行转为 `Output`。

此外，离线执行还有独立保护：到达 `timeout` 后会杀死进程树，并把 `timedOut` 标记写入失败消息；退出码非零或缺少完成总结同样会返回 `Failed`。

```mermaid
flowchart TD
    Entry["WaitForCallbackCompletionAsync"] --> Deadline["设置截止时间"]
    Deadline --> CheckDeadline{"超过截止时间？"}
    CheckDeadline -->|是| FailTimeout["产出超时失败"]
    CheckDeadline -->|否| CancelCheck{"取消请求？"}
    CancelCheck -->|是| ThrowCancel["抛出取消异常"]
    CancelCheck -->|否| GetTask["Hub.GetTask"]
    GetTask --> TaskNull{"任务不存在？"}
    TaskNull -->|是| FailRemoved["产出任务已移除的失败"]
    TaskNull -->|否| HasResult{"Result 非空？"}
    HasResult -->|是| EmitCompleted["产出 Completed"]
    HasResult -->|否| Terminal{"失败、取消、无变更或无效完成？"}
    Terminal -->|是| EmitFailed["产出 Failed"]
    Terminal -->|否| Delay["延迟 200 毫秒"]
    Delay --> CheckDeadline
```

**图示来源**
- [RemoteAgentAdapter.cs:187-221](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L187-L221)
- [AgentLaunchRunner.cs:15-149](file://src/AgentDock.Core/AgentLaunchRunner.cs#L15-L149)

**章节来源**
- [RemoteAgentAdapter.cs:127-221](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L127-L221)
- [AgentLaunchRunner.cs:15-149](file://src/AgentDock.Core/AgentLaunchRunner.cs#L15-L149)

## 任务输出、退出码与非空完成约束

`CliAgentAdapterBase` 和 `AgentLaunchRunner` 都实现了同样的完成契约：进程可以正常退出，但若无显式 `completed` 事件，仍被视为失败。

### 本地 CLI 适配器约束

本地 CLI 适配器的执行流程：

1. 查找可执行程序。
2. 通过 `ValidateExecutableAsync` 做真实性探测，默认执行 `--version`。
3. 准备并启动子进程。
4. 边读标准输出，一边尝试 `ParseLine`。
5. 等待进程结束。
6. 若非零退出码，报告失败。
7. 若没有输出、未出现 `Completed` 或完成摘要为空，报告失败。
8. 否则产出 `Completed`。

这意味着：**退出码为 0 并不保证成功**。任务必须至少提供一行能被解析为 `Completed` 的结果文本。

### 离线一次性任务约束

`AgentLaunchRunner` 在同一任务上下文中做了更完整的保护：

- 总捕获量上限为 262144 字符。
- 超时定时器只在首次触发时杀死进程树。
- 退出码非零即失败。
- 已有 `failure` 时不再追加超时失败。
- 退出码为 0 但缺少完成摘要也失败。
- `finally` 块保证进程在失败、超时或正常结束时都被清理。

### 失败消息语义汇总

| 场景 | 结果事件 |
|---|---|
| 回调端点不可达 | `Failed`：无法连接 Agent 回调端点。 |
| 回调端点返回 5xx | `Failed`：携带 HTTP 状态码和响应体。 |
| 回调超时且无 launchSpec | `Failed`：携带回调超时消息。 |
| 回调超时且有 launchSpec | 先 `Progress` 告知退路，再走离线路径。 |
| 无 launchSpec 且离线 | `Failed`：提示打开连接器完成挂载。 |
| 离线执行超时 | `Failed`：已保存的 Agent 启动规格执行超时。 |
| 离线执行退出码非零 | `Failed`：附带 stderr。 |
| 离线执行缺少完成事件 | `Failed`：提示退出码 0 但没有明确完成结果。 |

**章节来源**
- [CliAgentAdapterBase.cs:46-144](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L46-L144)
- [AgentLaunchRunner.cs:15-149](file://src/AgentDock.Core/AgentLaunchRunner.cs#L15-L149)

## 典型调用示例

以下示例仅描述调用步骤和期望状态变化，不嵌入代码内容。

### 第一步：注册回调 Agent

远端连接器调用服务端注册 API，提交：

| 配置项 | 建议值 | 作用 |
|---|---|---|
| `Agent.Id` | 小写字母数字开头，长度 2–64 | 适配器唯一标识。 |
| `Agent.DisplayName` | 不超过 80 个字符 | 界面展示名。 |
| `CallbackUrl` | 本机回环的 HTTP/S 地址 | 任务派发目的地。 |
| `ExecutionTimeoutSeconds` | 30–86400 秒 | 同时控制轮询截止时间与离线单次任务超时。 |
| `Launch` | 可选的 `Command` 加参数 | 离线降级的备用执行方式。 |
| `HeartbeatSeconds` | 5–300 秒 | 心跳间隔。 |

注册成功后，服务端持久化 `AgentRegistration`，包括 `CallbackUrl`、`ExecutionTimeoutSeconds`、`LastHeartbeat` 和可选的 `Launch`。

### 第二步：Orchestrator 执行任务

应用层通常通过 `AgentOrchestrator.SubmitTaskAsync` 或 `DelegateTaskAsync` 创建任务。Orchestrator 会创建工作区、写入 Hub、创建 `DockTask`，然后调用 `RunTaskAsync`，由任务编排逻辑选择适配器并调用 `ExecuteAsync`。

### 第三步：回调超时后用 launch.command 重试

当远端回调返回 5xx，或心跳缺失导致 `_isAvailable` 为假，或轮询超过 `deadline`，适配器应尝试使用保存的 `launch.command`。典型行为是：

1. 先输出一条 `Progress`，说明在线回调不可用或超时。
2. 检查 `_launchSpec` 是否为空。
3. 若非空，调用 `AgentLaunchRunner.RunAsync`。
4. 将进程的 `progress` 和 `completed` 透传给用户。
5. 退出码非零或没有完成摘要则输出 `Failed`。

### 第四步：验证结果

消费者遍历 `ExecuteAsync` 返回的 `IAsyncEnumerable<AgentRuntimeEvent>`，关注：

- 是否至少出现 `Started`。
- 是否出现 `Completed`，其 `Text` 为任务总结。
- 如未出现 `Completed`，应检查最近的 `Failed` 文本，区分“回调超时”“回调失败”“离线超时”“缺少完成结果”。

单元测试展示了这一流程的验证方式：模拟处理器读取请求体、确认 `Authorization` 和 `X-AgentDock-Token`、写入 Hub 中的任务结果、并断言事件流中包含 `Completed`。

**章节来源**
- [RemoteAgentAdapterTests.cs:13-129](file://tests/AgentDock.Tests/RemoteAgentAdapterTests.cs#L13-L129)
- [AgentRegistration.cs:1-126](file://src/AgentDock.Core/AgentRegistration.cs#L1-L126)
- [AgentOrchestrator.cs:32-105](file://src/AgentDock.Core/AgentOrchestrator.cs#L32-L105)

## 依赖关系分析

适配器层主要依赖四类组件：

| 依赖 | 方向 | 责任 |
|---|---|---|
| `AgentInfo` | 适配器向外暴露 | 稳定描述与能力标记。 |
| `AgentRegistration` | 构造期输入 | 持久化的注册快照。 |
| `RemoteTaskPayload` | 序列化到远端 | 任务路由数据和回调地址集合。 |
| `AgentHub` | 等待远端结果 | 读写任务状态、总结和错误。 |
| `AgentLaunchRunner` | 离线路径 | 启动外部进程并规范化 JSON 输出。 |
| `AgentOrchestrator` | 上层调度 | 注册、刷新可用性、分发任务。 |

```mermaid
graph TB
    Orchestrator["AgentOrchestrator"]
    Registry["AgentRegistration"]
    Model["AgentModels"]
    Adapter["IAgentAdapter"]
    Remote["RemoteAgentAdapter"]
    Hub["AgentHub"]
    Runner["AgentLaunchRunner"]

    Orchestrator --> Adapter
    Orchestrator --> Registry
    Registry --> Model
    Remote --> Adapter
    Remote --> Model
    Remote --> Hub
    Remote --> Runner
    Runner --> Model
```

**图示来源**
- [AgentOrchestrator.cs:1-24](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L24)
- [RemoteAgentAdapter.cs:1-12](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L1-L12)
- [AgentRegistration.cs:1-16](file://src/AgentDock.Core/AgentRegistration.cs#L1-L16)
- [AgentModels.cs:1-113](file://src/AgentDock.Core/AgentModels.cs#L1-L113)
- [AgentLaunchRunner.cs:1-8](file://src/AgentDock.Core/AgentLaunchRunner.cs#L1-L8)

**章节来源**
- [AgentOrchestrator.cs:32-105](file://src/AgentDock.Core/AgentOrchestrator.cs#L32-L105)
- [RemoteAgentAdapter.cs:63-185](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L63-L185)

## 性能注意事项

- `ExecuteAsync` 返回流而不是单一任务，意味着调用方应尽早枚举完毕，否则会持有适配器资源。
- 回调轮询周期固定为 200 毫秒。长时间运行的任务可能累积较多 Hub 查询，但查询是简单字典或内存对象访问。
- 超时截止时间基于 `DateTimeOffset.UtcNow + _executionTimeout`，每次循环比较时间戳，成本很低。
- 离线路径使用一次性进程，不会复用进程池；因此不适合高频微任务调用。
- 标准输入会在发送完整 JSON 后立即关闭，避免远端等待。
- 标准输出捕获最多 262144 字符，避免长任务输出占满堆。
- `AgentLaunchRunner` 通过 `Interlocked.Exchange(ref timedOut, 1) == 0` 保证杀死操作只执行一次。
- `CliAgentAdapterBase` 在 finally 块中总是释放进程并清理进程字典，减少孤儿进程风险。
- `Executor` 侧使用 `ConfigureAwait(false)` 降低同步上下文压力，适合在服务端环境运行。

[本节为通用指导，不引用具体代码行]

## 故障排查指南

### 回调地址不可解析

**现象**：适配器直接产出 `Failed`，文本包含“无法连接 Agent 回调端点”。

**检查重点**：

1. `registration.CallbackUrl` 是否为空。
2. `RemoteAgentAdapter` 构造函数是否把空白字符串视作 `null`。
3. 远端是否在重启前清除了自己的监听端口。
4. 系统防火墙是否拦截了回环监听。

`RegisterAdapter` 本身不会抛解析异常，因为空值被安全地设置为 `null`；但若 URL 不合法，实际应在注册或服务端校验阶段失败。

### Token 未通过

**现象**：远端返回 401 或自定义认证失败响应，`Failed` 消息中包含对应 HTTP 状态码和响应正文。

**检查重点**：

1. 构造 `RemoteAgentAdapter` 时传入的 `token` 是否与注册服务时的授权令牌一致。
2. `Authorization` 头是否以 Bearer 前缀发送。
3. `X-AgentDock-Token` 是否同时设置。
4. 远端连接器是否正确读取并比对两个头部。
5. 反向代理是否把自定义头部转发到上游服务。

测试覆盖了这两条头的传递和 5xx 情况下的失败事件判定。

### HTTP 5xx

**现象**：适配器不认为派发成功，`TryDispatchCallbackAsync` 返回包含状态码和详细内容的字符串。

**检查重点**：

1. 远端连接器服务是否崩溃或正在重启。
2. 数据库连接、文件权限、MCP 启动等后端依赖是否正常。
3. 响应体是否包含业务错误而非 HTML 错误页面。
4. 是否误把 `ConnectionClosed` 等连接异常当作普通响应。

此时若适配器保存了 `launchSpec`，会自动输出过渡性进度消息并切换到离线路径。

### 轮询截止时间被占满

**现象**：任务在较长时间内没有任何新事件，随后输出“远程 Agent 在执行超时内没有明确回报完成结果”。

**检查重点**：

1. `ExecutionTimeoutSeconds` 是否小于任务预期执行时间。
2. 远端是否在回调端点成功之后忘记调用 `/complete`。
3. Hub 中任务是否被其他模块删除。
4. `cancellationToken` 是否被提前取消。
5. 轮询 200 毫秒延迟是否不足以反映慢任务进度。
6. 是否在超时后才期望看到任务结果。

### launchSpec 缺失

**现象**：在线回调不可用或未提供 launchSpec 时，适配器输出“Agent 当前离线，且没有保存可用的启动规格”。

**检查重点**：

1. 注册时是否同时提供了 `CallbackUrl` 或 `Launch`。
2. 服务端的注册策略是否允许两者都为空。
3. 启动规格中 `Command` 是否为空。
4. 参数数量、空格分布和总长度是否符合校验限制。
5. `Mode` 是否为 `stdin-json`。
6. `RequireAdapter` 是否会因为既不可用也无离线能力而提前抛错。

### 退出码 0 但仍缺少 completed 事件

**现象**：进程正常结束，但适配器产出 `Failed`，说明没有非空的明确完成结果。

**检查重点**：

1. 命令是否真的输出了可识别的 `completed` 事件。
2. JSON 的 `type`、`status`、`event` 是否拼写正确。
3. 文本字段是否使用了 `summary`、`text`、`message`、`error` 之一。
4. 首行是否被吞掉。
5. 编码是否正确，尤其是 Windows 环境下是否需要 UTF-8。
6. 输出是否超过 262144 字节而被截断。

### 任务在回调等待过程中被移除

**现象**：轮询时发现 `GetTask(taskId)` 返回 null，事件变为“任务在等待远程结果时被移除”。

**检查重点**：

1. Hub 生命周期是否短于适配器轮询截止时间。
2. 是否有并发任务重用了相同 `taskId`。
3. 任务是否被上层取消。
4. 回调成功后 Hub 是否被其他逻辑清除。

**章节来源**
- [RemoteAgentAdapter.cs:127-221](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L127-L221)
- [AgentRegistration.cs:71-126](file://src/AgentDock.Core/AgentRegistration.cs#L71-L126)
- [AgentLaunchRunner.cs:15-149](file://src/AgentDock.Core/AgentLaunchRunner.cs#L15-L149)
- [RemoteAgentAdapterTests.cs:85-129](file://tests/AgentDock.Tests/RemoteAgentAdapterTests.cs#L85-L129)

## 结论

`IAgentAdapter` 用一个最小但完整的契约统一了在线委派与本地执行。`RemoteAgentAdapter` 在此基础上增加了三层保障：

- 构造期从注册快照建立回调地址、离线命令和超时。
- 派发期使用双头鉴权和健壮的连接异常转换。
- 等待期以截止时间为核心的 Hub 轮询，失败时退化为一次性进程执行。

这种分层使得 Orchestrator 不必了解 HTTP、JSON 或进程生命周期，只需要订阅 `IAsyncEnumerable<AgentRuntimeEvent>`。只要远端回调端点可靠，任务就能走快速通道；一旦网络、令牌或远端服务出问题，适配器会在保留原始失败信息的同时，尽量利用已有的 `launch.command` 完成兜底。

对外部开发者的核心建议是：

1. 始终提供至少一项：回调地址或离线启动规格。
2. 始终在命令输出中产生非空完成事件，不要只依赖退出码。
3. 把 `ExecutionTimeoutSeconds` 设为大于预期最长执行时间的值，并监控回调是否真的报告完成。
4. 调试远端问题时同时查看 HTTP 状态码、响应体和 Hub 任务总结。