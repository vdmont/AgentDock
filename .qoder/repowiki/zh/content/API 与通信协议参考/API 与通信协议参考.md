# API 与通信协议参考

<cite>
**本文引用的文件**
- [Program.cs](file://src/AgentDock.Service/Program.cs)
- [LocalSecurity.cs](file://src/AgentDock.Service/LocalSecurity.cs)
- [HubBroadcaster.cs](file://src/AgentDock.Service/HubBroadcaster.cs)
- [AgentDockTools.cs](file://src/AgentDock.Service/AgentDockTools.cs)
- [AgentHub.cs](file://src/AgentDock.Core/AgentHub.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [RemoteAgentAdapter.cs](file://src/AgentDock.Core/RemoteAgentAdapter.cs)
- [03-protocols.md](file://docs/wiki/03-protocols.md)
- [registration-request.json](file://docs/examples/registration-request.json)
- [remote-task.json](file://docs/examples/remote-task.json)
</cite>

## 目录

1. [介绍](#介绍)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构概览](#架构概览)
5. [详细协议参考](#详细协议参考)
6. [依赖关系分析](#依赖关系分析)
7. [性能注意事项](#性能注意事项)
8. [故障排查](#故障排查)
9. [结论](#结论)

## 介绍

AgentDock 是一个在单台 Windows 机器上运行 AgentDock Service（ASP.NET Core + SignalR + MCP）、可选 WinUI 托盘应用以及若干本地 Agent Connector 的编排中心。本文聚焦对外公开的四种接口面：

- **REST API**：由 ASP.NET Core 提供，默认绑定 `http://127.0.0.1:18765`。
- **SignalR 实时推送**：路径 `/hubs/agentdock`，用于 Agent 在线状态、任务变更和消息推送。
- **MCP Streamable HTTP**：路径 `/mcp`，以 `agentdock_*` 工具集形式暴露全部操作能力。
- **离线 worker stdin-json 子进程协议**：connector 通过标准输入输出与 service 完成一次性任务执行。

所有文档中的类型、URL 和行为都来自当前仓库代码，不包含推断性扩展。需要重点理解的是：**本机回环假设贯穿整个系统**——回调地址必须是回环地址，服务监听只绑定 `127.0.0.1`，远程机器无法直接访问这些端点。认证通过共享 Token 实现，Token 位于 `%LOCALAPPDATA%\AgentDock\service-token`，并通过环境变量 `AGENTDOCK_TOKEN` 注入给 connector 侧进程。

## 项目结构

对外协议相关的主要源文件分布在三个工程层：

```mermaid
graph TB
    subgraph "Service 进程"
        Program["Program.cs<br/>Web 启动、路由、安全中间件"]
        Security["LocalSecurity.cs<br/>Token 生成与请求授权"]
        Hub["AgentHub.cs<br/>事件总线、任务与 Agent 表"]
        Tools["AgentDockTools.cs<br/>MCP tool 层"]
        Broadcaster["HubBroadcaster.cs<br/>SignalR 广播与调用链回放"]
    end

    subgraph "Core 模型"
        Models["AgentModels.cs<br/>AgentInfo/State/Message"]
        TaskModel["DockTask.cs<br/>任务状态与请求记录"]
        Policy["CompletionPolicy.cs<br/>完成判定纯函数"]
        Adapter["RemoteAgentAdapter.cs<br/>HTTP 回调与离线执行"]
    end

    Program --> Security
    Program --> Hub
    Program --> Tools
    Program --> Broadcaster
    Broadcaster --> Hub
    Tools --> Hub
    Tools --> Policy
    Adapter --> Hub
    Adapter --> TaskModel
```

**图示来源**
- [Program.cs:1-190](file://src/AgentDock.Service/Program.cs#L1-L190)
- [LocalSecurity.cs:1-57](file://src/AgentDock.Service/LocalSecurity.cs#L1-L57)
- [HubBroadcaster.cs:1-120](file://src/AgentDock.Service/HubBroadcaster.cs#L1-L120)
- [AgentHub.cs:1-219](file://src/AgentDock.Core/AgentHub.cs#L1-L219)

**本节引用来源**
- [Program.cs:1-190](file://src/AgentDock.Service/Program.cs#L1-L190)
- [LocalSecurity.cs:1-57](file://src/AgentDock.Service/LocalSecurity.cs#L1-L57)
- [AgentHub.cs:1-219](file://src/AgentDock.Core/AgentHub.cs#L1-L219)

## 核心组件

### REST 安全网关

所有带身份保护的 REST 端点都会经过统一中间件：先判断是否允许匿名健康检查，再按优先级匹配 `X-AgentDock-Token` 或 `Authorization: Bearer <token>`；失败时立即返回 `401 Unauthorized`，响应体为 `{"error":"Unauthorized"}`。健康检查端点 `GET /health` 不受认证保护。

令牌生命周期要点：

| 配置 | 值 |
|---|---|
| 默认端口 | `AgentDock:Port`，缺省 `18765` |
| 监听地址 | `http://127.0.0.1:{port}` |
| 令牌文件 | `AgentDock:TokenPath`，缺省 `%LOCALAPPDATA%\AgentDock\service-token` |
| 首次缺失时 | 用 32 字节随机数生成 Base64 Token 并写盘 |
| 空令牌保护 | 再次重新生成并覆盖 |
| 进程内可用变量 | `AGENTDOCK_TOKEN` |
| 超时策略 | HTTP 回调客户端固定 30 秒 |
| JSON 枚举 | 使用字符串序列化 |

**本节引用来源**
- [LocalSecurity.cs:1-57](file://src/AgentDock.Service/LocalSecurity.cs#L1-L57)
- [Program.cs:12-70](file://src/AgentDock.Service/Program.cs#L12-L70)

### 事件总线 AgentHub

`AgentHub` 是内存型事件中枢：

- `_agents`、`_states`、`_tasks`、`_messages` 分别保存注册信息、状态快照、任务树和消息队列。
- `_events` 是无需限制但单消费者模式的 Channel，`Events` 只读暴露给外部循环。
- `WaitForEventAsync(kind, match, timeout)` 支持阻塞等待匹配事件，超时返回 null，取消时自动清理等待者。
- `Publish` 会把事件写入通道，并按 `Type + Match` 分发给已登记等待者，等待成功一次即被移除。

**本节引用来源**
- [AgentHub.cs:1-219](file://src/AgentDock.Core/AgentHub.cs#L1-L219)

## 架构概览

AgentDock 的请求处理分为“注册 → 心跳 → 提交/委派 → 派发 → 回调回报 → 完成判定”这条主线，同时 SignalR 与 MCP 只是不同消费方。

```mermaid
sequenceDiagram
    participant Caller as "调用方/Connector"
    participant API as "REST API"
    participant Orchestrator as "AgentOrchestrator"
    participant Hub as "AgentHub"
    participant Adapter as "RemoteAgentAdapter"
    participant Worker as "本地或远程 Agent"
    participant SignalR as "SignalR Hub"
    participant MCP as "MCP Streamable HTTP"

    Caller->>API: POST /api/agents
    API->>Orchestrator: RegisterAsync(request)
    Orchestrator-->>API: AgentRegistrationResult
    API-->>Caller: 200 OK

    Caller->>API: POST /api/tasks
    API->>Orchestrator: SubmitTaskAsync
    Orchestrator->>Hub: CreateTask(task)
    Hub-->>SignalR: agent.registered/task.created
    Hub-->>MCP: 同样事件

    Orchestrator->>Adapter: ExecuteAsync(context)
    alt 在线且回调可达
        Adapter->>Worker: POST callbackUrl(Bearer + X-AgentDock-Token)
        Worker->>Adapter: progress/complete/failure 回调
    else 回调不可达或无回调
        Adapter->>Worker: stdin-json 一次性子进程
        Worker-->>Adapter: stdout JSON 事件行
    end

    Adapter-->>Orchestrator: Completed/Failed 事件
    Orchestrator->>Hub: UpdateTask(...)
    Hub-->>SignalR: task.updated/message
    Hub-->>MCP: 同样事件
```

**图示来源**
- [Program.cs:71-180](file://src/AgentDock.Service/Program.cs#L71-L180)
- [RemoteAgentAdapter.cs:1-200](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L1-L200)
- [HubBroadcaster.cs:60-120](file://src/AgentDock.Service/HubBroadcaster.cs#L60-L120)

## 详细协议参考

### REST API

服务默认端口 `18765`，基址为 `http://127.0.0.1:18765`。除 `GET /health` 外，其他端点都需要 `X-AgentDock-Token` 或 `Authorization: Bearer <token>`。

#### 认证方式对比

| 头字段 | 格式 | 说明 |
|---|---|---|
| `X-AgentDock-Token` | 明文 Base64 字符串 | 优先匹配，适合跨语言脚本 |
| `Authorization` | `Bearer <token>` | 符合常见 OAuth/Bearer 习惯 |
| 两者同时存在 | 以 `X-AgentDock-Token` 为准 | 因为方法中先检测该头 |

令牌的物理来源是本机文件 `AgentDock:TokenPath`，默认 `%LOCALAPPDATA%\AgentDock\service-token`；启动后也设置到环境 `AGENTDOCK_TOKEN`。连接器通常从该文件或环境变量读取。

**本节引用来源**
- [LocalSecurity.cs:20-55](file://src/AgentDock.Service/LocalSecurity.cs#L20-L55)
- [Program.cs:160-190](file://src/AgentDock.Service/Program.cs#L160-L190)

#### 通用错误约定

| HTTP 状态 | 响应体 | 触发条件 |
|---|---|---|
| `401 Unauthorized` | `{"error":"Unauthorized"}` | 缺少合法 Token |
| `400 BadRequest` | `{"error":异常消息}` | 参数校验失败、注册策略不通过、提交任务失败 |
| `404 NotFound` | `{"error":KeyNotFound消息}` | agentId 不存在，或对注销/心跳等端点查找失败 |
| `404 NotFound` | 空 body | GET `/api/tasks/{taskId}` 找不到任务 |
| `200 OK` | 业务对象或 `{ok:true}` | 正常成功 |

#### POST /api/agents

注册新 Agent 或刷新已有 Agent 的自描述与启动规格。

| 项目 | 值 |
|---|---|
| 方法 | `POST` |
| URL | `http://127.0.0.1:18765/api/agents` |
| 认证 | `X-AgentDock-Token` 或 `Authorization: Bearer` |
| 内容类型 | `application/json` |
| 对应兼容路由 | `/api/agents/register` |

请求体使用 `AgentRegistrationRequest`：

| 字段 | 类型 | 必填 | 语义 |
|---|---|---|---|
| `agent.id` | string | 是 | 稳定小写 ID |
| `agent.displayName` | string | 是 | 界面显示名称 |
| `agent.kind` | string | 是 | 例如 `desktop`、`cli`、`ide-plugin` |
| `agent.avatarGlyph` | string | 否 | 头像文字标识 |
| `agent.accentHex` | string | 否 | 六位十六进制强调色 |
| `agent.iconUrl` | string | 否 | `http/https/file` 绝对地址，必须指向真实图标 |
| `agent.capabilities.canLead` | bool | 否 | 可担任主 Agent |
| `agent.capabilities.canCode` | bool | 否 | 可编写代码 |
| `agent.capabilities.canReview` | bool | 否 | 可审查代码 |
| `agent.capabilities.canUseTools` | bool | 否 | 可使用工具 |
| `agent.capabilities.supportsStreaming` | bool | 否 | 支持流式进展 |
| `agent.capabilities.supportsApproval` | bool | 否 | 支持审批 |
| `callbackUrl` | string | 否 | 本机回环任务的回调地址 |
| `heartbeatSeconds` | int | 否 | 心跳间隔，校验范围通常为 5–300 |
| `executionTimeoutSeconds` | int | 否 | 任务执行超时，校验范围通常为 30–86400 |
| `launch.command` | string | 否 | 离线启动命令 |
| `launch.args` | string[] | 否 | 启动参数数组 |
| `launch.mode` | string | 否 | 目前仅支持 `stdin-json` |

示例见 `docs/examples/registration-request.json`。校验失败时，返回 `400 BadRequest`，`error` 字段包含具体违反的策略规则。

```mermaid
flowchart TD
    Start(["POST /api/agents"]) --> Auth["检查 X-AgentDock-Token 或 Authorization"]
    Auth -->|失败| Unauthorized["返回 401 Unauthorized"]
    Auth -->|成功| Validate["AgentRegistrationPolicy.Validate"]
    Validate --> Valid{"合法？"}
    Valid -->|否| BadRequest["返回 400 BadRequest<br/>含 error 字段"]
    Valid -->|是| Register["AgentRegistry.RegisterAsync"]
    Register --> Success["返回 200 OK<br/>注册结果"]
```

**图示来源**
- [Program.cs:96-112](file://src/AgentDock.Service/Program.cs#L96-L112)
- [LocalSecurity.cs:20-55](file://src/AgentDock.Service/LocalSecurity.cs#L20-L55)

**本节引用来源**
- [Program.cs:96-112](file://src/AgentDock.Service/Program.cs#L96-L112)
- [registration-request.json:1-21](file://docs/examples/registration-request.json#L1-L21)
- [03-protocols.md:1-30](file://docs/wiki/03-protocols.md#L1-L30)

#### GET /api/agents

列出所有已注册 Agent 的 `AgentInfo` 集合，包含 `id`、`displayName`、`kind`、`avatarGlyph`、`accentHex`、`capabilities`、`iconUrl`、`isAvailable`、`canLaunchOffline`、`lastSeenAt`。

| 项目 | 值 |
|---|---|
| 方法 | `GET` |
| URL | `http://127.0.0.1:18765/api/agents` |
| 成功响应 | `[AgentInfo, ...]` |
| 认证 | 同上 |

**本节引用来源**
- [Program.cs:86-86](file://src/AgentDock.Service/Program.cs#L86-L86)
- [AgentModels.cs:24-50](file://src/AgentDock.Core/AgentModels.cs#L24-L50)

#### DELETE /api/agents/{id}

本仓库未定义该端点。真正存在的删除入口是：

| 用途 | 方法 | URL |
|---|---|---|
| 彻底删除注册 | `POST` | `/api/agents/{agentId}/unregister` |
| 离线保留注册 | `POST` | `/api/agents/{agentId}/detach` |

两者对不存在的 agentId 均返回 `404 NotFound`，响应体携带 `KeyNotFoundException` 的消息。

**本节引用来源**
- [Program.cs:130-159](file://src/AgentDock.Service/Program.cs#L130-L159)
- [03-protocols.md:8-12](file://docs/wiki/03-protocols.md#L8-L12)

#### POST /api/agents/{agentId}/heartbeat

刷新心跳并保持 Agent 在线。成功返回 `{"ok":true}`；未找到时返回 `404`。

| 项目 | 值 |
|---|---|
| 方法 | `POST` |
| URL 模板 | `http://127.0.0.1:18765/api/agents/{agentId}/heartbeat` |
| 请求体 | 无 |
| 成功响应 | `{"ok":true}` |
| 失败状态码 | `404`，`{"error":"..."}` |

建议按注册时的 `heartbeatSeconds` 周期发送，默认示例为 30 秒。

**本节引用来源**
- [Program.cs:122-136](file://src/AgentDock.Service/Program.cs#L122-L136)

#### POST /api/agents/{agentId}/detach

将 Agent 标记为离线但不删除注册，从而保留挂载历史并在下次启动时可唤醒。成功返回 `{"ok":true}`。

**本节引用来源**
- [Program.cs:137-151](file://src/AgentDock.Service/Program.cs#L137-L151)
- [03-protocols.md:10-12](file://docs/wiki/03-protocols.md#L10-L12)

#### POST /api/agents/{agentId}/unregister

彻底删除注册记录。成功返回 `{"ok":true}`；不存在时返回 `404`。

**本节引用来源**
- [Program.cs:152-163](file://src/AgentDock.Service/Program.cs#L152-L163)

#### POST /api/tasks

提交根任务。

| 项目 | 值 |
|---|---|
| 方法 | `POST` |
| URL | `http://127.0.0.1:18765/api/tasks` |
| 请求体 | `SubmitTaskRequest` |
| 成功响应 | `DockTask` |
| 失败状态码 | `400`，`{"error":异常消息}` |

`SubmitTaskRequest` 字段：

| 字段 | 类型 | 必填 | 语义 |
|---|---|---|---|
| `leaderAgentId` | string | 是 | 主 Agent |
| `prompt` | string | 是 | 任务描述 |
| `repositoryPath` | string | 是 | Git 仓库路径 |
| `title` | string | 否 | 可选标题 |
| `allowNoChanges` | bool | 否 | 允许不产生文件变更 |
| `completionMode` | string | 否 | `fileChanges`、`summaryOnly`、`leaderConfirmed` |
| `outputsJson` | string | 否 | 不解析的产出声明 |
| `selfCheck` | string | 否 | 自检文本 |

**本节引用来源**
- [Program.cs:164-177](file://src/AgentDock.Service/Program.cs#L164-L177)
- [DockTask.cs:33-44](file://src/AgentDock.Core/DockTask.cs#L33-L44)
- [CompletionPolicy.cs:27-52](file://src/AgentDock.Core/CompletionPolicy.cs#L27-L52)

#### GET /api/tasks/{taskId}

| 项目 | 值 |
|---|---|
| 方法 | `GET` |
| URL 模板 | `http://127.0.0.1:18765/api/tasks/{taskId}` |
| 成功响应 | `DockTask` |
| 找不到 | `404 NotFound` |

`DockTask` 关键字段包括 `id`、`title`、`prompt`、`leaderAgentId`、`assignedAgentId`、`repositoryPath`、`workspacePath`、`branchName`、`status`、`createdAt`、`startedAt`、`completedAt`、`result`、`error`、`rawOutput`、`mergeSummary`、`completionMode`、`outputsJson`、`selfCheck`、`parentTaskId`。

状态枚举：`Queued`、`Running`、`WaitingForInput`、`WaitingForApproval`、`Merging`、`Completed`、`Failed`、`Cancelled`、`NoChanges`、`InvalidCompletion`。

**本节引用来源**
- [Program.cs:164-177](file://src/AgentDock.Service/Program.cs#L164-L177)
- [DockTask.cs:1-32](file://src/AgentDock.Core/DockTask.cs#L1-L32)

#### POST /api/tasks/{taskId}/delegate

此端点在 Program.cs 中没有对应的 MapPost。委派能力只能通过 MCP 的 `agentdock_delegate` 完成：它内部构造 `DelegateTaskRequest`，把 `fromAgentId`、`toAgentId`、`parentTaskId` 等传给 `AgentOrchestrator.DelegateTaskAsync`，并返回 `task.Id`。

| MCP 工具 | 返回值 |
|---|---|
| `agentdock_delegate` | `string`（子任务 ID） |

**本节引用来源**
- [AgentDockTools.cs:131-158](file://src/AgentDock.Service/AgentDockTools.cs#L131-L158)

#### POST /api/tasks/{taskId}/progress

| 项目 | 值 |
|---|---|
| 方法 | `POST` |
| URL 模板 | `http://127.0.0.1:18765/api/tasks/{taskId}/progress` |
| 请求体 | `TaskProgressRequest` |
| 成功响应 | `{"ok":true}` |

推荐请求体：

| 字段 | 类型 | 语义 |
|---|---|---|
| `agentId` | string | 当前报告者 |
| `text` | string | 人类可读进展说明 |

注意：处理器直接使用 `request.AgentId`，因此请求体需包含 Agent ID，否则后续凭 AgentId 查询可能拿不到上下文。

**本节引用来源**
- [Program.cs:178-183](file://src/AgentDock.Service/Program.cs#L178-L183)

#### POST /api/tasks/{taskId}/complete

提交最终总结及可选产出声明、自检结果。返回完整 `DockTask`，服务端随后执行完成判定：

| `completionMode` | `summary` 为空 | `hasChanges=true` | `hasChanges=false` |
|---|---|---|---|
| `fileChanges`（默认） | `InvalidCompletion` | `Completed` | `NoChanges` |
| `summaryOnly` | `InvalidCompletion` | `Completed` | `Completed` |
| `leaderConfirmed` | `InvalidCompletion` | `AwaitLeaderConfirmation` | `AwaitLeaderConfirmation` |

| 请求字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `agentId` | string | 是 | 报告完成者 |
| `summary` | string | 是 | 非空才可能成功 |
| `outputsJson` | string | 否 | 自由 JSON，仅保存 |
| `selfCheck` | string | 否 | 自由文本，仅保存 |

**本节引用来源**
- [Program.cs:184-190](file://src/AgentDock.Service/Program.cs#L184-L190)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)

#### POST /api/tasks/{taskId}/failure

注意：当前实现的 URL 是 `/api/tasks/{taskId}/failure`，不是 `fail`。

| 项目 | 值 |
|---|---|
| 方法 | `POST` |
| URL 模板 | `http://127.0.0.1:18765/api/tasks/{taskId}/failure` |
| 请求体 | `TaskFailureRequest` |
| 成功响应 | `DockTask` |

| 请求字段 | 类型 | 语义 |
|---|---|---|
| `agentId` | string | 报告失败者 |
| `error` | string | 失败原因 |

远程 worker 实际使用的 URL 拼接为 `.../{taskId}/failure`，与实现一致。

**本节引用来源**
- [Program.cs:190-197](file://src/AgentDock.Service/Program.cs#L190-L197)
- [RemoteAgentAdapter.cs:160-190](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L160-L190)

#### GET /api/tasks/wait

长轮询等待分配给指定 Agent 的新任务。

| 项目 | 值 |
|---|---|
| 方法 | `GET` |
| URL | `http://127.0.0.1:18765/api/tasks/wait?agent=<id>&timeout=<1-55>` |
| 默认 timeout | 25 秒 |
| 有任务时 | 立即返回现有 Pending 任务 |
| 无任务时 | 挂起到超时返回空列表 |
| 成功响应 | `{agent,count,tasks,signaled}` |

`signaled` 表示本次请求确实触发了事件分发。客户端拿到任务后应再查一次 `/api/tasks/{taskId}`，避免恰好落在事件缝隙。

**本节引用来源**
- [Program.cs:71-84](file://src/AgentDock.Service/Program.cs#L71-L84)
- [AgentHub.cs:24-62](file://src/AgentDock.Core/AgentHub.cs#L24-L62)

#### GET /api/mail/wait

| 项目 | 值 |
|---|---|
| 方法 | `GET` |
| URL | `http://127.0.0.1:18765/api/mail/wait?agent=<id>&timeout=<1-55>` |
| 成功响应 | `{agent,count,messages}` |
| 超时 | 返回空 messages 列表 |

**本节引用来源**
- [Program.cs:71-84](file://src/AgentDock.Service/Program.cs#L71-L84)

#### GET /api/state

返回 Agent、AgentState、任务和消息四段快照，适合调试和仪表盘。

| 响应字段 | 含义 |
|---|---|
| `agents` | 全部 AgentInfo |
| `states` | AgentState 集合 |
| `tasks` | DockTask 集合 |
| `messages` | AgentMessage 集合 |

**本节引用来源**
- [Program.cs:84-95](file://src/AgentDock.Service/Program.cs#L84-L95)
- [AgentHub.cs:1-219](file://src/AgentDock.Core/AgentHub.cs#L1-L219)

#### GET /health

公开的健康检查端点，不需要 Token。

| 项目 | 值 |
|---|---|
| 方法 | `GET` |
| URL | `http://127.0.0.1:18765/health` |
| 成功响应 | `{"status":"ok"}` |
| 认证 | 豁免 |

**本节引用来源**
- [Program.cs:66-67](file://src/AgentDock.Service/Program.cs#L66-L67)
- [LocalSecurity.cs:24-27](file://src/AgentDock.Service/LocalSecurity.cs#L24-L27)

#### curl 与 PowerShell 示例

以下示例假定：

- 服务运行在默认 `18765`；
- Token 来自本机 Token 文件或 `AGENTDOCK_TOKEN` 环境变量；
- 所有调用都在本机发起。

**PowerShell 读取 Token 并发出请求：**

```powershell
$token = (Get-Content "$env:LOCALAPPDATA\AgentDock\service-token").Trim()
$headers = @{ "X-AgentDock-Token" = $token }
curl -Headers $headers "http://127.0.0.1:18765/health"
```

**使用 Bearer 头：**

```powershell
curl -Headers @{"Authorization"="Bearer $token"} "http://127.0.0.1:18765/api/agents"
```

**注册 Agent：**

```powershell
$body = @"
{
  "agent": {
    "id": "my-agent",
    "displayName": "My Agent",
    "kind": "desktop",
    "avatarGlyph": "MA",
    "accentHex": "#6366F1",
    "capabilities": {
      "canLead": true,
      "canCode": true,
      "canReview": true,
      "canUseTools": true,
      "supportsStreaming": true,
      "supportsApproval": true
    }
  },
  "callbackUrl": "http://127.0.0.1:18800/agentdock/tasks",
  "heartbeatSeconds": 30,
  "executionTimeoutSeconds": 1800
}
"@
curl -Method POST -ContentType "application/json" -Body $body -Headers $headers "http://127.0.0.1:18765/api/agents"
```

**Heartbeat、Detach、Unregister：**

```powershell
curl -Method POST -Headers $headers "http://127.0.0.1:18765/api/agents/my-agent/heartbeat"
curl -Method POST -Headers $headers "http://127.0.0.1:18765/api/agents/my-agent/detach"
curl -Method POST -Headers $headers "http://127.0.0.1:18765/api/agents/my-agent/unregister"
```

**提交任务：**

```powershell
$postBody = '{"leaderAgentId":"my-agent","prompt":"排序脚本","repositoryPath":"D:\\Code\\MyProject"}'
curl -Method POST -ContentType "application/json" -Body $postBody -Headers $headers "http://127.0.0.1:18765/api/tasks"
```

**进度、完成、失败：**

```powershell
$id = "要替换的任务ID"
curl -Method POST -ContentType "application/json" -Body "{agentId:'my-agent',text:'已完成第一阶段'}" -Headers $headers "http://127.0.0.1:18765/api/tasks/$id/progress"

curl -Method POST -ContentType "application/json" -Body "{agentId:'my-agent',summary:'最终结论',outputsJson:'{}',selfCheck:''}" -Headers $headers "http://127.0.0.1:18765/api/tasks/$id/complete"

curl -Method POST -ContentType "application/json" -Body "{agentId:'my-agent',error:'权限不足'}" -Headers $headers "http://127.0.0.1:18765/api/tasks/$id/failure"
```

**长轮询任务：**

```powershell
$response = curl -Headers $headers "http://127.0.0.1:18765/api/tasks/wait?agent=my-agent&timeout=25"
$json = ConvertFrom-Json $response.Content
$json.tasks
```

**获取状态与单个任务：**

```powershell
curl -Headers $headers "http://127.0.0.1:18765/api/state"
curl -Headers $headers "http://127.0.0.1:18765/api/tasks/$id"
```

**本节引用来源**
- [Program.cs:66-197](file://src/AgentDock.Service/Program.cs#L66-L197)
- [registration-request.json:1-21](file://docs/examples/registration-request.json#L1-L21)

### SignalR

服务端在 `Program.cs` 中注册 `AddSignalR()`，并映射 `/hubs/agentdock`，Hub 类型为 `AgentDockSignalRHub`。Hub 本身是空的，所有逻辑由 `HubBroadcaster` 后台服务驱动。

**连接与订阅**

| 项目 | 值 |
|---|---|
| URL | `ws://127.0.0.1:18765/hubs/agentdock` |
| 认证方式 | 由 HTTP 中间件先行拒绝，实际 WebSocket 建立前应视为受同源+本机限制保护 |
| 接收事件 | `ReceiveEvent` |
| 事件载荷 | `{ type, payload }` |

**事件类型与含义**

| `hubEvent.Type` | Payload 类型 | 触发时机 |
|---|---|---|
| `agent.registered` | `AgentInfo` | Agent 成功注册，初始 `available` 参数决定在线标志 |
| `agent.availability` | `AgentInfo` | Agent 在线/离线切换 |
| `agent.state` | `AgentState` | 状态改变，如 Idle、Working、WaitingForInput、AwaitingApproval、Completed、Error |
| `agent.unregistered` | `AgentInfo` | Agent 被移除 |
| `task.created` | `DockTask` | 根任务委派或创建 |
| `task.updated` | `DockTask` | 任何字段更新 |
| `message` | `AgentMessage` | 新增消息，最多保留 500 条 |

**信号量与等待者机制**

`AgentHub.Publish` 把事件写入 Channel，然后按 `Kind == Type && Match(payload)` 唤醒 `WaitForEventAsync` 注册的等待者。每个等待者在第一次成功匹配后被移除，因此单次等待不会被重复通知。

`HubBroadcaster.ExecuteAsync` 遍历该 Channel，对每个事件：

1. `Clients.All.SendAsync("ReceiveEvent", hubEvent)`；
2. `EventStore.SaveAsync` 持久化；
3. `AppendCallLogAsync` 派生调用链记录。

日志写入失败不会中断广播流程，只记录警告。

**本节引用来源**
- [Program.cs:31-37](file://src/AgentDock.Service/Program.cs#L31-L37)
- [Program.cs:181-183](file://src/AgentDock.Service/Program.cs#L181-L183)
- [HubBroadcaster.cs:1-120](file://src/AgentDock.Service/HubBroadcaster.cs#L1-L120)
- [AgentHub.cs:1-219](file://src/AgentDock.Core/AgentHub.cs#L1-L219)
- [AgentModels.cs:52-113](file://src/AgentDock.Core/AgentModels.cs#L52-L113)

### MCP

MCP 使用 `WithHttpTransport(options => options.Stateless = true)`，并以 `WithTools<AgentDockTools>()` 注册全部工具，最后通过 `app.MapMcp("/mcp")` 暴露 Streamable HTTP 入口。默认行为是“每次请求独立处理”，因此调用方无需长期保持 MCP 会话。

| 项目 | 值 |
|---|---|
| URL | `http://127.0.0.1:18765/mcp` |
| 传输 | Streamable HTTP |
| Stateless | 是 |
| 工具命名空间 | `agentdock_*` |
| 调用前仍会经过统一鉴权中间件 | 是 |

**工具清单**

| 工具名 | 返回值 | 关键参数 | 说明 |
|---|---|---|---|
| `agentdock_list_agents` | `object[]` | 无 | 返回所有 `AgentInfo` |
| `agentdock_register` | `object` | `agentId`、`displayName`、`kind`、`avatarGlyph`、`accentHex`、`iconUrl`、`callbackUrl`、`canLead`、`canCode`、`canReview`、`canUseTools`、`supportsStreaming`、`supportsApproval`、`heartbeatSeconds`、`executionTimeoutSeconds`、`launchCommand`、`launchArgsJson`、`launchWorkingDirectory`、`launchMode` | 注册当前 Agent |
| `agentdock_detach` | `object` | `agentId` | 标记离线、保留注册 |
| `agentdock_heartbeat` | `object` | `agentId` | 刷新心跳 |
| `agentdock_create_task` | `object` | `leaderAgentId`、`prompt`、`repositoryPath`、`title`、`allowNoChanges`、`completionMode`、`outputsJson`、`selfCheck` | 创建根任务 |
| `agentdock_state` | `object` | 无 | 同 `GET /api/state` |
| `agentdock_delegate` | `string` | `fromAgentId`、`parentTaskId`、`toAgentId`、`prompt`、`title`、`allowNoChanges`、`completionMode`、`outputsJson`、`selfCheck` | 返回子任务 ID |
| `agentdock_wait_task` | `object?` | `taskId`、`timeoutSeconds` | 最长 600 秒，找不到完成态返回 null |
| `agentdock_report_progress` | `void` | `agentId`、`taskId`、`text` | 汇报进展 |
| `agentdock_complete_task` | `object` | `agentId`、`taskId`、`summary`、`outputsJson`、`selfCheck` | 提交最终总结并触发完成判定 |
| `agentdock_confirm_completion` | `object` | `confirmerAgentId`、`taskId`、`note` | `leaderConfirmed` 模式下确认完成 |
| `agentdock_fail_task` | `object` | `agentId`、`taskId`、`error` | 明确失败 |
| `agentdock_request_input` | `void` | `agentId`、`taskId`、`question` | 向用户提问 |
| `agentdock_mail_send` | `object` | `fromAgentId`、`toAgentId`、`subject`、`body`、`inReplyTo` | 投递邮件 |
| `agentdock_mail_list` | `object` | `agentId`、`includeAcked` | 默认只返回未读 |
| `agentdock_mail_ack` | `object` | `agentId`、`upToCommit` | 推进游标，返回 `cursor` 与剩余数量 |
| `agentdock_mail_wait` | `object` | `agentId`、`timeoutSeconds` | 默认 20 秒，限制 1–55 |
| `agentdock_tasks_wait` | `object` | `agentId`、`timeoutSeconds` | 默认 20 秒，限制 1–55 |
| `agentdock_call_log` | `object` | `kind`、`agentId`、`limit` | 默认 limit 50，限制 1–200 |
| `agentdock_send_message` | `object` | `fromAgentId`、`toAgentId`、`content`、`taskId` | 发消息 |

**同步 blocking 与异步版本的区别**

- MCP 的 `agentdock_wait_task`、`agentdock_mail_wait`、`agentdock_tasks_wait`、`agentdock_call_log` 都是 async 方法，其 `timeoutSeconds` 直接控制最大挂起时间，属于“阻塞等待”。
- REST 的 `GET /api/tasks/wait` 与 `GET /api/mail/wait` 则是 HTTP 层面的长轮询：没有事件时服务端挂起，超时后返回空容器，由框架释放请求。
- `agentdock_wait_task` 返回的是单个 `DockTask` 片段，而 `/api/tasks/wait` 返回的是 `count`、`tasks`、`signaled`；前者是“直到完成”，后者是“有新任务时唤醒”。

**MCP 调用示例（概念步骤）**

1. 初始化 MCP 会话并指定 `http://127.0.0.1:18765/mcp`。
2. 使用 `agentdock_list_agents` 核对目标 Agent。
3. 用 `agentdock_create_task` 提交任务。
4. 调用 `agentdock_report_progress` 上报过程。
5. 用 `agentdock_complete_task` 提交总结，或由 `agentdock_confirm_completion` 完成审批流。
6. 若需长时间等待，调用 `agentdock_wait_task`；否则直接 `GET /api/tasks/{taskId}` 查询最终状态。

**本节引用来源**
- [AgentDockTools.cs:1-321](file://src/AgentDock.Service/AgentDockTools.cs#L1-L321)
- [Program.cs:37-41](file://src/AgentDock.Service/Program.cs#L37-L41)
- [Program.cs:187-188](file://src/AgentDock.Service/Program.cs#L187-L188)

### 离线 worker：stdin-json 子进程协议

当 Agent 当前不可用、或者在线回调失败/超时、且注册时提供了 `launch.command` 与 `mode=stdin-json`，服务就会改用 `RemoteAgentAdapter` 的离线分支。

#### 启动规范

| 字段 | 语义 |
|---|---|
| `launch.command` | 要运行的程序，例如 `node`、`pwsh.exe` |
| `launch.args` | 命令行参数数组，典型形如 `["server.mjs","--worker","--agent","<id>"]` |
| `launch.workingDirectory` | 子进程工作目录 |
| `launch.mode` | 目前仅支持 `stdin-json` |
| `executionTimeoutSeconds` | 整体执行超时，缺省示例 1800 |

#### RemoteTaskPayload 结构

由 `RemoteAgentAdapter.CreatePayload` 生成，字段与 `docs/examples/remote-task.json` 一致：

| 字段 | 类型 | 语义 |
|---|---|---|
| `taskId` | string | 任务唯一 ID |
| `agentId` | string | 目标 Agent |
| `prompt` | string | 任务提示 |
| `repositoryPath` | string | 原仓库 |
| `workspacePath` | string | 副本工作区 |
| `branchName` | string | 临时分支 |
| `role` | string | `Worker` 或 `Leader` |
| `leaderAgentId` | string | 主 Agent |
| `parentTaskId` | string? | 父任务 ID |
| `mcpEndpoint` | string | `http://.../mcp` |
| `serviceBaseUrl` | string | 不带尾斜杠的服务基址 |
| `progressUrl` | string | 进度回调 |
| `completeUrl` | string | 完成回调 |
| `failureUrl` | string | 失败回调 |
| `allowNoChanges` | bool | 是否允许无变更 |
| `correlationId` | string? | 关联 ID |

#### 标准输入

子进程从标准输入读取一个完整的 JSON 对象，就是上述 `RemoteTaskPayload`。它是整行 JSON，而不是逐行流式读取。

#### 标准输出

子进程应按事件行输出 JSON，每行一条。事件语义包括：

| 事件语义 | 典型表现 | 处理结果 |
|---|---|---|
| 启动 | `Started` | 开始计时 |
| 进展 | `Progress` | 通过 `/api/tasks/{taskId}/progress` 上报 |
| 输出/问题/审批 | `Output`/`Question`/`ApprovalRequired` | 转换为 runtime event 或消息 |
| 完成 | `Completed` | 最终总结进入 `/api/tasks/{taskId}/complete` |
| 失败 | `Failed` | 最终进入 `/api/tasks/{taskId}/failure` |

如果子进程结束但没有发出完成事件，适配器会根据 `executionTimeoutSeconds` 判定为超时，并生成失败事件。此时 `Text` 为固定的中文超时消息；远程 Agent 分支收到该消息时会尝试走已保存的历史 launch 规格进行重试。

#### 退出码与失败判定

| 情形 | 判定 |
|---|---|
| 显式 complete 回调 | 进入完成判定 |
| 显式 failure 回调 | 进入失败状态 |
| 到达 `executionTimeoutSeconds` 仍未回报 | 按任务未完成判定 |
| 子进程提前退出且没有完成事件 | 视为未能完成任务，进入失败分支 |
| 无 `launchSpec` | 直接失败，提示“Agent 离线且没有可用的启动规格” |

#### 回调头约定

连接器在向服务上报 progress、complete、failure 时必须同时携带两种认证头：

| 头部 | 值来源 |
|---|---|
| `Authorization` | `Bearer <token>` |
| `X-AgentDock-Token` | 明文 `<token>` |

这是双重保险：服务中间件优先接受 `X-AgentDock-Token`，但也完全兼容 `Authorization: Bearer`。

**本节引用来源**
- [RemoteAgentAdapter.cs:1-200](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L1-L200)
- [remote-task.json:1-18](file://docs/examples/remote-task.json#L1-L18)
- [03-protocols.md:1-12](file://docs/wiki/03-protocols.md#L1-L12)

## 依赖关系分析

```mermaid
classDiagram
    class LocalSecurity {
        +string Token
        +string TokenPath
        +IsAuthorized(context) bool
    }

    class AgentHub {
        +Agents
        +States
        +Tasks
        +Messages
        +RegisterAgent(agent,available)
        +CreateTask(task)
        +UpdateTask(task)
        +WaitForEventAsync(kind,match,timeout,ct)
        +Publish(event)
    }

    class AgentDockTools {
        +ListAgents()
        +RegisterAgentAsync(...)
        +CreateTaskAsync(...)
        +CompleteTask(...)
        +MailWaitAsync(...)
        +TasksWaitAsync(...)
    }

    class HubBroadcaster {
        +ExecuteAsync(ct)
        +AppendCallLogAsync(...)
    }

    class AgentDockSignalRHub {
    }

    class RemoteAgentAdapter {
        +ExecuteAsync(context)
        +TryDispatchCallbackAsync(payload,ct)
    }

    HubBroadcaster --> AgentHub : "读取事件"
    HubBroadcaster --> AgentDockSignalRHub : "All.SendAsync"
    AgentDockTools --> AgentHub : "查询与等待"
    AgentDockTools --> RemoteAgentAdapter : "通过 Orchestrator 间接使用"
    RemoteAgentAdapter --> AgentHub : "查询任务状态"
    LocalSecurity --> AgentDockSignalRHub : "HTTP 前置鉴权"
```

**图示来源**
- [LocalSecurity.cs:1-57](file://src/AgentDock.Service/LocalSecurity.cs#L1-L57)
- [AgentHub.cs:1-219](file://src/AgentDock.Core/AgentHub.cs#L1-L219)
- [AgentDockTools.cs:1-321](file://src/AgentDock.Service/AgentDockTools.cs#L1-L321)
- [HubBroadcaster.cs:1-120](file://src/AgentDock.Service/HubBroadcaster.cs#L1-L120)
- [RemoteAgentAdapter.cs:1-200](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L1-L200)

### 关键依赖与耦合

- **Program.cs 耦合最多**：它集中绑定端口、JSON 选项、HttpClient 超时、SignalR、MCP、所有 REST 路由、Token 环境变量和后台初始化。扩展端点时应在附近添加路由，不要散落到其他文件。
- **AgentHub 是内存事实来源**：所有 REST、SignalR、MCP 长轮询最终都读取它的字典。只要不在外部线程修改内部字典，就不会出现并发读取问题。
- **HubBroadcaster 是唯一广播出口**：新增事件类型时，务必同时补全 `AppendCallLogAsync` 的派发分支，否则调用链回放会丢失该事件。
- **LocalSecurity 是横向切面**：新增公开 HTTP 端点时，如果不应匿名访问，就不要再单独绕开鉴权。
- **RemoteAgentAdapter 负责两类执行路径**：它根据 `isAvailable + callbackUri` 决定走 HTTP 回调还是离线子进程，并且对超时与连接失败做了降级和回退。

**本节引用来源**
- [Program.cs:1-190](file://src/AgentDock.Service/Program.cs#L1-L190)
- [HubBroadcaster.cs:60-120](file://src/AgentDock.Service/HubBroadcaster.cs#L60-L120)
- [RemoteAgentAdapter.cs:60-140](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L60-L140)

## 性能注意事项

| 关注点 | 现状与建议 |
|---|---|
| 回调超时 | `AgentDockCallback` HttpClient 固定 30 秒；Agent 侧应确保回调响应尽快返回 2xx，把耗时工作放到内部异步处理 |
| 任务超时 | `executionTimeoutSeconds` 用于计算回调等待 deadline，缺省示例 1800 秒，可通过注册或 MCP 参数调整 |
| 长轮询上限 | `/api/tasks/wait`、`/api/mail/wait`、`agentdock_tasks_wait`、`agentdock_mail_wait` 都用 `Math.Clamp` 把超时限制在 1–55 秒之间 |
| 消息缓存 | `AgentHub` 只保留最近 500 条消息，旧消息会被丢弃 |
| 事件队列 | `Channel` 使用无界模式，但 `SingleReader = false` 允许多消费者读取，`AllowSynchronousContinuations` 关闭，避免背压堆积成无限增长 |
| 完成判定 | `CompletionPolicy.Evaluate` 是纯函数，不与 Git 工作区耦合，便于测试 |
| 调用链回放 | `call_log` 索引建立在 `ts` 与 `agent` 上，查询时使用 `agentId` 过滤更高效 |
| 超时重试 | 在线回调失败时，如果存在 `launchSpec`，会使用历史挂载启动一次性子进程，可作为断网容错手段 |

[本节为通用指导，不直接分析具体代码片段，因此不附加引用来源]

## 故障排查

### 超时与重复提交

**症状：** 提交任务后立即看到任务仍在排队，或多次提交得到多个相同任务的副产物。

| 问题 | 处理方式 |
|---|---|
| Agent 回调 30 秒内未回应 | `RemoteAgentAdapter` 会认为回调失败，如果存在 `launchSpec`，改为离线一次性任务 |
| `executionTimeoutSeconds` 到期 | 回调等待超过截止时间就终止并失败 |
| 客户端网络抖动导致重发 | 由上层幂等保障；任务 ID 由服务器生成，不应让调用方自行决定 |
| 长时间看不到任务 | 改用 `GET /api/tasks/wait` 长轮询，比每秒空轮询更节省资源 |

**本节引用来源**
- [Program.cs:37-41](file://src/AgentDock.Service/Program.cs#L37-L41)
- [RemoteAgentAdapter.cs:60-140](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L60-L140)

### Token 错误

**症状：** 所有 REST 请求返回 `401 Unauthorized`，响应体为 `{"error":"Unauthorized"}`。

排查顺序：

1. 确认请求不是发往 `127.0.0.1`。
2. 检查 `X-AgentDock-Token` 与 `Authorization: Bearer` 的取值是否与文件内容完全一致。
3. 如果 Token 文件丢失或内容为空白，服务会在启动阶段重新生成，之后必须重启才能生效。
4. 确认请求头没有被代理层改写或截断。

**本节引用来源**
- [LocalSecurity.cs:20-55](file://src/AgentDock.Service/LocalSecurity.cs#L20-L55)
- [Program.cs:51-65](file://src/AgentDock.Service/Program.cs#L51-L65)

### 回调不可达

**症状：** Agent 能收到派发，但服务没有收到 progress/complete/failure。

`TryDispatchCallbackAsync` 会把异常分为三类：

1. 连接失败或取消：返回“无法连接 Agent 回调端点：...”；
2. 非 2xx：返回“Agent 回调端点返回 HTTP 状态码：...”;
3. 成功：返回 null。

当检测到回调失败且有 `launchSpec` 时，适配器会改走 `AgentLaunchRunner.RunAsync`，使用历史挂载执行离线一次性任务；没有 `launchSpec` 则直接失败。

**本节引用来源**
- [RemoteAgentAdapter.cs:140-200](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L140-L200)

### 任务不存在

**症状：** 查询任务报 `404 NotFound`。

可能原因：

- `taskId` 写错；
- 服务端重启导致内存 `AgentHub._tasks` 丢失，尚未被持久化恢复；
- 任务已被彻底清理或从未成功提交。

对于 REST 查询，返回裸 `404`；对于 heartbeat/detach/unregister，返回 `{"error":KeyNotFound消息}`。

**本节引用来源**
- [Program.cs:122-163](file://src/AgentDock.Service/Program.cs#L122-L163)
- [AgentHub.cs:100-115](file://src/AgentDock.Core/AgentHub.cs#L100-L115)

### 回调时序丢失

**症状：** 调用 `/api/tasks/wait` 后返回 `signaled=true`，但没有 `tasks`。

这是因为唤醒和读取之间存在微小窗口。官方推荐的顺序是：

1. 先注册等待者或发起 wait 请求；
2. 成功后立刻再查一次 `/api/tasks` 现状；
3. 用拿到的任务 ID 查询详细信息。

`AgentHub.WaitForEventAsync` 的 finally 会保证取消或超时时删除等待者，不会出现泄漏的注册。

**本节引用来源**
- [Program.cs:71-84](file://src/AgentDock.Service/Program.cs#L71-L84)
- [AgentHub.cs:24-62](file://src/AgentDock.Core/AgentHub.cs#L24-L62)
- [03-protocols.md:120-140](file://docs/wiki/03-protocols.md#L120-L140)

### 完成判定不符合预期

| 现象 | 原因 |
|---|---|
| 提交了总结但仍然 `NoChanges` | 默认 `fileChanges` 模式需要真实文件变更 |
| 想只做分析任务 | 设置 `allowNoChanges` 或使用 `summaryOnly` |
| 需要人工确认 | 使用 `leaderConfirmed` 并调用 `agentdock_confirm_completion` |
| 总结为空 | 一律 `InvalidCompletion` |

**本节引用来源**
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)

## 结论

AgentDock 的公开协议可以简化为四类：

1. **REST** 提供面向运维和管理员的人类可读 API，以 `X-AgentDock-Token` 或 `Authorization: Bearer` 鉴权，默认仅监听本机回环。
2. **SignalR** 通过 `ReceiveEvent` 单一事件通道推送 `agent.*`、`task.*`、`message`，适合 UI 和监控。
3. **MCP** 以 `agentdock_*` 工具把 REST 的能力封装给宿主 LLM 调用，并提供更强的阻塞等待、邮箱与调用链回放能力。
4. **离线 worker** 通过 `stdin-json` 负载 + `stdout` JSON 事件行完成“无常驻会话”的任务，配合 `executionTimeoutSeconds` 做兜底。

选择协议的实用规则：

- 初次注册、心跳、查看状态、提交/查询任务，首选 REST。
- 构建浏览器或桌面 UI 时，连接 `ws://127.0.0.1:18765/hubs/agentdock`。
- 让宿主模型直接操作 AgentDock 时，使用 `/mcp`。
- 需要离线自愈或不想维护常驻回调进程时，配置 `launch` 并使用 `stdin-json` 模式。

[本节为全文总结，不直接分析具体文件，因此不附加引用来源]