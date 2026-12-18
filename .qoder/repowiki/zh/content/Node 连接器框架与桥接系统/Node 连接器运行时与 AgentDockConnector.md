# Node 连接器运行时与 AgentDockConnector

<cite>
**本文档引用的文件**
- [connector/package.json](file://connector/package.json)
- [connector/index.mjs](file://connector/index.mjs)
- [connector/README.md](file://connector/README.md)
- [connector/adapters/codex.mjs](file://connector/adapters/codex.mjs)
- [connector/adapters/manual-inbox.mjs](file://connector/adapters/manual-inbox.mjs)
- [connector/adapters/runner.mjs](file://connector/adapters/runner.mjs)
- [tools/bridge/server.mjs](file://tools/bridge/server.mjs)
- [docs/AGENT_CONNECTOR_GUIDE.md](file://docs/AGENT_CONNECTOR_GUIDE.md)
</cite>

## 目录

1. [概述](#概述)
2. [包结构导出边界](#包结构导出边界)
3. [AgentDockConnector 构造参数说明](#agentdockconnector-构造参数说明)
4. [核心方法与安全校验](#核心方法与安全校验)
5. [生命周期与任务语义](#生命周期与任务语义)
6. [桥接服务引用与适配器关系](#桥接服务引用与适配器关系)
7. [使用方式示例](#使用方式示例)
8. [依赖分析](#依赖分析)
9. [性能考虑](#性能考虑)
10. [故障排查指南](#故障排查指南)
11. [结论](#结论)

## 概述

`@agentdock/connector` 是 AgentDock 的通用 Node 连接器运行时。它把注册、本地令牌读取、心跳、本机回调服务器、SSE/MCP 协议转换、任务派发、超时控制和离线启动规格保存集中在单一模块中；具体 Agent 只需要提供实现 `execute` 方法的薄适配器。

文档重点关注四个主题：

1. `package.json` 中的模块类型、入口和 export 表如何决定上层可导入路径。
2. `AgentDockConnector` 类及其构造参数、认证边界和定时器状态。
3. 任务从 `RegisterAsync`、`HeartbeatAsync`、`OnTaskAsync`、`DisconnectAsync` 到实际执行的生命周期。
4. 常见 Token、URL、manifest 和执行问题的定位方法。

需要说明的是，该运行时以 HTTP 调用和服务端请求处理为主要控制流。文档后续按这些 HTTP 行为组织 `RegisterAsync`、`HeartbeatAsync`、`OnTaskAsync`、`DisconnectAsync` 等调用序列，并明确其由服务端触发还是由上层 JavaScript 代码触发。

## 包结构导出边界

### 模块类型和入口

`connector/package.json` 使用 `"type": "module"`，使 `.mjs` 文件默认按 ESM 语法处理。`"main": "index.mjs"` 提供传统 require 场景的主入口，而 `"exports"` 字段精确声明允许的外部路径。

`exports` 当前定义以下导出映射：

| 导出键 | 解析文件 | 主要用途 |
|---|---|---|
| `.` | `connector/index.mjs` | `AgentDockConnector`、MCP 服务器和 worker 运行器 |
| `./adapters/codex` | `connector/adapters/codex.mjs` | Codex CLI 适配器工厂 |
| `./adapters/manual-inbox` | `connector/adapters/manual-inbox.mjs` | 人工会话待办适配器工厂 |
| `./adapters/runner` | `connector/adapters/runner.mjs` | 命令 runner 适配器工厂 |

这意味着相对包名的 ESM import 不会隐式读取任意子路径。新增 adapter 时，必须同时在 `exports` 中添加新键；否则外部项目可能无法通过包名导入该适配器。

**本节来源**

- [connector/package.json:1-14](file://connector/package.json#L1-L14)

### 桥接服务中的导入方式

`tools/bridge/server.mjs` 直接按文件路径引入连接器实现和三个适配器工厂：

```mermaid
flowchart LR
    Bridge["tools/bridge/server.mjs"] --> ConnectorIndex["connector/index.mjs"]
    Bridge --> CodexAdapter["connector/adapters/codex.mjs"]
    Bridge --> ManualInboxAdapter["connector/adapters/manual-inbox.mjs"]
    Bridge --> RunnerAdapter["connector/adapters/runner.mjs"]
    Bridge --> VendorIcon["connector/vendor-icon.mjs"]
```

**图表来源**

- [tools/bridge/server.mjs:1-9](file://tools/bridge/server.mjs#L1-L9)

桥接脚本根据 manifest 中 `connection.type` 选择适配器：

| 配置值 | 行为 | 适配器位置 |
|---|---|---|
| `runner` | 使用 `connection.runner.command` 执行进程 | `adapters/runner.mjs` |
| `codex` | 调用 Codex CLI | `adapters/codex.mjs` |
| 其他或未设置 | 把任务落盘为 JSON 文件 | `adapters/manual-inbox.mjs` |

如果新增 adapter 类型，必须同时修改 `adapterFor` 分支和 `connector/package.json` 的导出表。

**本节来源**

- [tools/bridge/server.mjs:186-199](file://tools/bridge/server.mjs#L186-L199)
- [connector/adapters/codex.mjs:15-17](file://connector/adapters/codex.mjs#L15-L17)
- [connector/adapters/manual-inbox.mjs:1-7](file://connector/adapters/manual-inbox.mjs#L1-L7)
- [connector/adapters/runner.mjs:8-12](file://connector/adapters/runner.mjs#L8-L12)

## AgentDockConnector 构造参数说明

构造函数采用单个对象参数，所有字段在赋值前会做存在性校验，随后进入规范化流程。

### 参数对照表

| 参数 | 是否必填 | 默认值 | 作用与约束 |
|---|---:|---|---|
| `tokenPath` | 否 | `defaultTokenPath()` | 本地服务 Token 文件路径 |
| `serviceBaseUrl` | 否 | `http://127.0.0.1:18765` | 去掉尾部 `/` 的服务地址 |
| `agent` | 是 | 无 | 必须包含 `id` |
| `adapter` | 是 | 无 | 必须实现 `execute` |
| `callbackPath` | 否 | `/agentdock/tasks` | 任务回调路径 |
| `callbackUrl` | 否 | `null` | 如未提供，运行时监听回环端口并生成地址 |
| `heartbeatSeconds` | 否 | `30` | 被裁剪到 `[5, 300]` |
| `executionTimeoutSeconds` | 否 | `1800` | 被裁剪到 `[30, 86400]` |
| `launchSpec` | 否 | `null` | 离线唤醒的启动规格 |
| `registrationEnabled` | 否 | `true` | 为 `false` 时 `start` 仅返回状态 |
| `version` | 否 | `0.1.0` | `status()` 对外版本信息 |
| `logger` | 否 | 空函数 | 记录调试信息 |

### 构造函数校验逻辑

构造阶段立即失败的条件如下：

1. `agent.id` 为空。
2. `adapter.execute` 不是函数。
3. `tokenPath` 指向的文件不存在、内容为空或不可读发生在 `_readToken` 中。
4. 心跳间隔不在 `[5, 300]`。
5. 执行超时不在 `[30, 86400]`。

心跳和执行超时使用最小值和最大值进行裁剪，而不是抛出错误。这样上层可以传入较小或较大值而不中断初始化，但超期行为仍受安全上限保护。

| 输入 | 最终行为 |
|---|---|
| `heartbeatSeconds < 5` | 使用 `5` |
| `heartbeatSeconds > 300` | 使用 `300` |
| `executionTimeoutSeconds < 30` | 使用 `30` |
| `executionTimeoutSeconds > 86400` | 使用 `86400` |

### Token 文件位置

`defaultTokenPath()` 优先读取 `LOCALAPPDATA`；未设置时使用操作系统主页下的 `AppData/Local/AgentDock/service-token`。连接恢复过程中 `_readToken` 还会用文件的 `mtimeMs` 作为缓存标识，避免每次请求都重新读取磁盘。

**本节来源**

- [connector/index.mjs:36-44](file://connector/index.mjs#L36-L44)
- [connector/index.mjs:55-100](file://connector/index.mjs#L55-L100)

## 核心方法与安全校验

### isLoopbackUrl

该方法检查字符串是否为合法的本地回环 URL。只有协议在允许列表中、主机名为 `127.0.0.1`、`::1` 或 `localhost`，且不含用户名和密码时，才返回 `true`。

此方法用于防止任务载荷中的 `serviceBaseUrl`、`mcpEndpoint`、`progressUrl`、`completeUrl`、`failureUrl` 被重定向到远程机器。URL 构造异常时会安全地返回 `false`。

| 测试场景 | 预期结果 |
|---|---|
| `http://127.0.0.1:18800/path` | 合法 |
| `https://localhost/agentdock/tasks` | 合法 |
| `http://10.0.0.5/callback` | 非法 |
| `https://agent.example.com/result` | 非法 |
| `http://user:pass@localhost/x` | 非法 |
| `ftp://...` | 非法 |
| 无效字符串 | 非法 |

### parseSseMessages

`parseSseMessages` 将 HTTP response text 按 `\r\n` 或 `\n` 拆行，并把每段 `data:` 行拼接为完整数据块。遇到空行时提交已收集的 `data`；最后再次提交剩余部分。

每条 `data` 会通过 `JSON.parse` 解析，解析失败的任务事件不应影响整批消息拆分。当前实现中 `JSON.parse` 抛出的异常会向上传播，因此调用方需要在 SSE 消费路径中做错误防护。

该方法负责 MCP Streamable HTTP 中多消息流的解码，避免上层对 event-stream 文本手工分片。

### readRequestBody、postJson 与 getJson

| 辅助函数 | 安全边界 |
|---|---|
| `readRequestBody` | 累加字节数超过 `MAX_CALLBACK_BODY_BYTES`，即 2 MB 后立即抛出错误，阻止内存无限增长 |
| `postJson` | 使用 `POST application/json`、`X-AgentDock-Token` 头、默认 30 秒超时 |
| `getJson` | 使用 `GET` 与相同认证头，默认 30 秒超时 |

回调载荷限制适用于服务器收到的任务 payload，因此阻塞等待 `WAIT_TASK_TIMEOUT_MS=650000` 的大体外任务不应通过该回调接口上传超大附件。若需要上传大文件，应由上层设计专用协议或将工件放到持久化存储。

### 任务载荷校验

任务回调到达后，连接器会验证以下字段存在且为非空白字符串：

- `taskId`
- `agentId`
- `prompt`
- `repositoryPath`
- `workspacePath`
- `branchName`
- `serviceBaseUrl`
- `mcpEndpoint`
- `progressUrl`
- `completeUrl`
- `failureUrl`

此外，`payload.agentId` 必须等于当前连接的 `agent.id`。URL 字段还必须通过 `isLoopbackUrl`。任一校验失败都会返回 `400`，并带上缺失字段或非法 URL 名称。

```mermaid
flowchart TD
    Callback["收到 POST /agentdock/tasks"] --> MethodCheck["检查方法与回调路径"]
    MethodCheck -->|不匹配| NotFound["返回 404"]
    MethodCheck --> Auth["校验 X-AgentDock-Token 或 Bearer Token"]
    Auth -->|不匹配| Unauthorized["返回 401"]
    Auth --> ParseBody["读 body 并限制 2 MB"]
    ParseBody -->|超限或解析失败| BadRequest["返回 400"]
    BadRequest --> ValidatePayload["校验必填字段"]
    ValidatePayload --> ValidateAgentId["校验 agentId 是否属于本连接器"]
    ValidateAgentId --> ValidateUrls["校验 URL 必须是本地回环地址"]
    ValidateUrls --> DuplicateCheck{"task 已存在？"}
    DuplicateCheck -->|是| Accepted202Duplicate["返回 202 duplicate=true"]
    DuplicateCheck -->|否| Accept["保存任务并返回 202"]
    Accept --> ExecuteTask["异步执行任务"]
```

**图表来源**

- [connector/index.mjs:522-625](file://connector/index.mjs#L522-L625)

**本节来源**

- [connector/index.mjs:16-24](file://connector/index.mjs#L16-L24)
- [connector/index.mjs:26-34](file://connector/index.mjs#L26-L34)
- [connector/index.mjs:46-64](file://connector/index.mjs#L46-L64)
- [connector/index.mjs:66-96](file://connector/index.mjs#L66-L96)
- [connector/index.mjs:450-520](file://connector/index.mjs#L450-L520)

## 生命周期与任务语义

### 状态字段

构造函数初始化的关键内部字段包括：

| 字段 | 含义 |
|---|---|
| `_tasks` | 内存任务 Map，以 `taskId` 为键 |
| `_registered` | 是否已向服务注册 |
| `_maintenanceTimer` | 注册/心跳间隔定时器 |
| `_stopping` | 是否正在关闭 |
| `_lastError` | 最近一次错误消息 |
| `_lastHeartbeatAt` | 最后一次心跳时间 |
| `_server` | 本地回调 HTTP 服务器 |
| `_startPromise`、`_stopPromise` | 防止重复启动和关闭 |

### start 与 stop

`start()` 在 `registrationEnabled` 为 `false` 时跳过网络通信，直接返回当前状态。首次启动会创建本地 HTTP 服务器，绑定 `127.0.0.1`；如提供 `callbackUrl`，则使用该端口，否则监听随机空闲端口。

`_start()` 完成后会计算实际 `_callbackUrl`，然后调用 `_registerOrHeartbeat()`，并安排维护定时器。

`stop()` 会在关闭期间停止定时器，等待维护作业结束，取消所有任务的控制器，调用服务端 `/detach`，清空 `_registered`，并关闭服务器。多次调用 `stop()` 会被合并为同一个 Promise。

### RegisterAsync、HeartbeatAsync、OnTaskAsync、DisconnectAsync

由于 Node 连接器暴露的是 JavaScript 对象而非 .NET 方法，这些 API 的行为映射为连接器内部的 `_register()`、`_heartbeat()`、`_handleCallback()` 和 `_stop()`。

| 概念 API | 实际实现 | 行为 |
|---|---|---|
| `RegisterAsync` | `_register()` 和 `_registerOrHeartbeat()` | 首次注册后设置 `_registered=true`；心跳失败后尝试重新注册 |
| `HeartbeatAsync` | `_heartbeat()` | 发送心跳并保持 `_registered=true`，最大 10 秒超时 |
| `OnTaskAsync` | `_handleCallback(request, response)` | 校验、去重、入队、返回 202 |
| `DisconnectAsync` | `_stop()` | detach 服务、关闭回调服务器 |

```mermaid
sequenceDiagram
    participant Service as "AgentDock 服务"
    participant Connector as "AgentDockConnector"
    participant Adapter as "适配器 execute"
    participant Server as "本机回调服务器"

    Service->>Connector: "HTTP 注册"
    Connector->>Server: "启动 127.0.0.1 回调监听"
    Connector-->>Service: "返回注册结果"
    Note over Connector: "_registered=true"

    Service->>Connector: "周期性 Heartbeat"
    Connector-->>Service: "心跳成功"

    Service->>Server: "POST /agentdock/tasks"
    Server->>Connector: "_handleCallback"
    Connector-->>Service: "202 accepted"
    Connector->>Adapter: "execute(payload)"
    Adapter-->>Connector: "progress / completed / failed"
    Connector->>Service: "上报进度、完成或失败"

    Service->>Connector: "Disconnect"
    Connector->>Service: "POST detach"
    Connector-->>Service: "断开完成"
```

**图表来源**

- [connector/index.mjs:200-315](file://connector/index.mjs#L200-L315)
- [connector/index.mjs:496-520](file://connector/index.mjs#L496-L520)
- [connector/index.mjs:522-600](file://connector/index.mjs#L522-L600)

### claimTask、status、pendingTasks 与 pendingTaskDetails

| 方法 | 语义 |
|---|---|
| `claimTask(taskId)` | 在任务处于 `pending` 状态时置为认领，并尝试调用 `adapter.claimTask` |
| `status()` | 返回连接器、Agent、注册、回调、心跳、超时、启动规格和活跃任务信息 |
| `pendingTasks()` | 返回 `pending` 任务的简化列表，含 `taskId`、`agentId`、`role`、`workspacePath` 和 `claimed` |
| `pendingTaskDetails()` | 返回 `pending` 任务的完整 payload 副本及 `claimed` 标记 |

`status().activeTaskIds` 只列出非 `pending` 的任务 ID，因此已完成、失败、已取消的任务也会出现在活跃集合中。这与“pending task”的概念不同：pending 表示任务已接受但执行器尚未产出 terminal 事件。

```mermaid
flowchart TD
    Claim["claimTask(taskId)"] --> Find["在 _tasks 查找任务"]
    Find --> ExistsAndPending{"任务存在且 status=pending？"}
    ExistsAndPending -->|否| ReturnFalse["返回 false"]
    ExistsAndPending -->|是| SetClaimed["设置 claimed=true"]
    SetClaimed --> HasAdapterClaim{"适配器是否实现 claimTask？"}
    HasAdapterClaim -->|是| CallAdapter["异步调用 adapter.claimTask"]
    HasAdapterClaim -->|否| ReturnTrue["返回 true"]
    CallAdapter --> ReturnTrue
```

**图表来源**

- [connector/index.mjs:118-147](file://connector/index.mjs#L118-L147)

### _tasks 内存任务生命周期

任务从回调进入时状态为 `accepted`，执行开始后设为 `running`，然后根据适配器产出：

| 产出 | 最终状态 |
|---|---|
| `completed` | `completed` |
| `failed` 或 `error` | `failed` |
| 执行异常且发生超时 | `failed` |
| 执行异常且信号被中止 | `cancelled` |
| 执行器没有产出 terminal 事件 | `pending` |

每个任务都会创建一个 `AbortController`，并通过 `setTimeout(executionTimeoutSeconds)` 触发超时。当 `_tasks.size` 超过 200 个任务时，连接器会删除最早的任务键。这个清理发生在 `finally` 分支，因此即使回报失败也会释放资源。

任务认领语义的关键点是：只有在状态仍为 `pending` 时 `claimTask` 才会成功。Codex 和 runner 适配器通常会直接输出 terminal 事件，因此在大多数自动执行模式下，`pending` 只会在适配器不产出 `completed` 或 `failed` 时出现。手动收件箱适配器显式把初始任务标记为 `pending`，并让宿主会话通过 `adapter.claimTask` 更新 `claimed`。

```mermaid
stateDiagram-v2
    [*] --> Accepted : "OnTaskAsync"
    Accepted --> Running : "适配器开始执行"
    Running --> Completed : "completed"
    Running --> Failed : "failed / error"
    Running --> Cancelled : "信号中止"
    Running --> Pending : "无终端事件"
    Pending --> Completed : "宿主会话完成"
    Pending --> Failed : "宿主会话失败"
    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
```

[此图为概念状态图，不直接映射到单一文件片段，因此不附图表来源]

**本节来源**

- [connector/index.mjs:149-240](file://connector/index.mjs#L149-L240)
- [connector/index.mjs:602-690](file://connector/index.mjs#L602-L690)
- [connector/adapters/manual-inbox.mjs:8-31](file://connector/adapters/manual-inbox.mjs#L8-L31)

## 桥接服务引用与适配器关系

`tools/bridge/server.mjs` 承担唯一的业务控制逻辑：加载 manifest、解析头像、按类型构建适配器和连接器、启动 MCP 服务器。

### 连接器创建过程

`createConnector` 会把 manifest 字段映射为 `AgentDockConnector` 构造参数：

| Manifest 字段 | 连接器参数 |
|---|---|
| `agents/*.json` 中的 `agent.*` | `agent` |
| `agents/*.json` 中的 `iconUrl` 或提取图标 | `agent.iconUrl` |
| `agents/*.json` 中的 `capabilities` | `agent.capabilities` |
| `connection.type` | 选择适配器 |
| `callback.url` | `callbackPath` 和可能的固定回调端口 |
| `callback.heartbeatSeconds` | `heartbeatSeconds` |
| `callback.executionTimeoutSeconds` | `executionTimeoutSeconds` |
| `connection.runner.command` | runner 适配器命令 |
| `version` | `version` |

这种结构使新增一个普通 Agent 只需添加 manifest 文件，不需要改动桥接脚本。

### manifest 加载

`loadAgentSpecs` 遍历 `agents/*.json`，解析 JSON，要求 `manifest.agent.id` 存在，并按名称排序。它还支持通过环境变量 `AGENTDOCK_AGENTS` 过滤只加载指定 id。如果没有任何可加载配置，会抛出错误。

manifest schema 中的 `schemaVersion` 由桥层之外的 schema 校验组件管理。连接器本身只读取 `agent`、`metadata`、`callback`、`connection` 和 `version` 等字段，因此 schema version 不匹配的报错通常来自 manifest 解析或 schema 校验层，而不是 `AgentDockConnector` 构造函数。

```mermaid
flowchart LR
    AgentsDir["agents/*.json"] --> LoadSpecs["loadAgentSpecs"]
    LoadSpecs --> Filter["按 AGENTDOCK_AGENTS 过滤"]
    Filter --> BuildSpec["组装 spec"]
    BuildSpec --> AdapterFor["adapterFor"]
    AdapterFor --> CreateRunner["runner 适配器"]
    AdapterFor --> CreateCodex["codex 适配器"]
    AdapterFor --> CreateManual["manual-inbox 适配器"]
    BuildSpec --> CreateConnector["createConnector"]
    CreateConnector --> AgentDockConnector["AgentDockConnector"]
```

**图表来源**

- [tools/bridge/server.mjs:121-185](file://tools/bridge/server.mjs#L121-L185)
- [tools/bridge/server.mjs:186-230](file://tools/bridge/server.mjs#L186-L230)

**本节来源**

- [tools/bridge/server.mjs:121-230](file://tools/bridge/server.mjs#L121-L230)

## 使用方式示例

### 通过绝对路径或 ESM 引用

最小可运行注册流程可以分为四步：

1. 创建 adapter 对象，实现 `execute`。
2. 实例化 `AgentDockConnector`，传入 `agent.id` 和 `adapter`。
3. 调用 `connector.start()`。
4. 在退出时调用 `connector.stop()`。

本地开发可直接从仓库中的文件引用：

- 连接器：`../../connector/index.mjs`
- 适配器：`../../connector/adapters/codex.mjs`
- 适配器：`../../connector/adapters/manual-inbox.mjs`
- 适配器：`../../connector/adapters/runner.mjs`

桥接脚本就是这条链路的集成点。它先加载 manifest，再创建适配器，最后创建连接器。

### 通过 npm link 或包名引用

对于独立发布的 connector 包，安装后可按 `exports` 导入：

| 用途 | 推荐导入目标 |
|---|---|
| 连接器核心 | `@agentdock/connector` |
| Codex 适配器 | `@agentdock/connector/adapters/codex` |
| 手动收件箱适配器 | `@agentdock/connector/adapters/manual-inbox` |
| runner 适配器 | `@agentdock/connector/adapters/runner` |

如果使用 npm 工作空间发布包，应确保 `connector/package.json` 的 `name` 与发布名称一致，并且在 `exports` 中同步新增适配器键。

### 带自定义 logger 的示例结构

建议使用结构化日志对象，至少保留 message、timestamp、level、agentId、taskId 等上下文。`logger` 签名接收字符串消息，不阻塞事件循环：

1. 把 logger 作为顶层配置传入 `AgentDockConnector`。
2. 不要 await 日志操作。
3. 把高频 progress 日志与失败信息分开记录。
4. 不要把完整 Token、长 prompt 或敏感 workspace 路径写入公开日志。

**本节来源**

- [connector/README.md:34-90](file://connector/README.md#L34-L90)
- [tools/bridge/server.mjs:231-260](file://tools/bridge/server.mjs#L231-L260)

## 依赖分析

```mermaid
graph TB
    ConnectorModule["connector/index.mjs"]
    ConnectorPackage["connector/package.json"]
    Codex["connector/adapters/codex.mjs"]
    ManualInbox["connector/adapters/manual-inbox.mjs"]
    Runner["connector/adapters/runner.mjs"]
    Bridge["tools/bridge/server.mjs"]
    Guide["docs/AGENT_CONNECTOR_GUIDE.md"]

    ConnectorPackage --> ConnectorModule
    Guide --> ConnectorModule
    Bridge --> ConnectorModule
    Bridge --> Codex
    Bridge --> ManualInbox
    Bridge --> Runner
    ConnectorModule --> Codex
    ConnectorModule --> ManualInbox
    ConnectorModule --> Runner
```

**图表来源**

- [connector/package.json:1-14](file://connector/package.json#L1-L14)
- [connector/index.mjs:1-10](file://connector/index.mjs#L1-L10)
- [tools/bridge/server.mjs:1-9](file://tools/bridge/server.mjs#L1-L9)

### 直接依赖

- Node 内置模块：`node:crypto`、`node:fs/promises`、`node:http`、`node:os`、`node:path`、`node:readline`。
- 上层桥接层：`tools/bridge/server.mjs`。
- 适配器模块：`codex`、`manual-inbox`、`runner`。
- 文档约定：`docs/AGENT_CONNECTOR_GUIDE.md`。

### 耦合特征

连接器与适配器之间只通过 `execute` 和可选的 `claimTask` 契约交互，符合“通用运行时 + 薄适配器”的设计。真正的执行细节，例如 spawn、child process、stdio 解析、命令行参数等都在适配器内，降低了主类的复杂度和安全风险。

需要注意的是，`tools/bridge/server.mjs` 通过绝对文件路径引入 `connector/*`，而不是 `@agentdock/connector`。这是仓库内部桥接脚本的实现方式；生产发布的 connector 包应以 package name 形式引用。

**本节来源**

- [connector/index.mjs:1-10](file://connector/index.mjs#L1-L10)
- [tools/bridge/server.mjs:1-9](file://tools/bridge/server.mjs#L1-L9)

## 性能考虑

- 回调载荷最大为 2 MB。大文件或二进制流不应走 `POST /agentdock/tasks`。
- 任务内存上限为 200 条。超出后会删除最早任务；因此长时间积压大量 `pending` 任务时，应在上游协调取消或重试策略。
- 心跳定时器使用 `setInterval`，并在停止时 `clearInterval`。
- 任务超时定时器使用 `unref()`，不会阻止进程退出。
- `_registerOrHeartbeat` 有失败回退：心跳失败后会把 `_registered` 置回 `false` 并重新注册。
- SSE/MCP 响应使用默认 30 秒超时；`wait_task` 工具使用 `WAIT_TASK_TIMEOUT_MS=650000` 的更长超时；心跳使用 10 秒。
- 回调报告失败不会阻断任务主流程；`_postFailure` 使用 `try/catch` 并记录日志。
- stdout/stderr 捕获限制为 256 KB，避免进程产生超长输出时耗尽内存。

**本节来源**

- [connector/index.mjs:602-690](file://connector/index.mjs#L602-L690)
- [connector/adapters/codex.mjs:1-9](file://connector/adapters/codex.mjs#L1-L9)
- [connector/adapters/runner.mjs:1-5](file://connector/adapters/runner.mjs#L1-L5)

## 故障排查指南

### Token 未找到或服务 Token 为空

现象：

- 启动时报找不到 token 文件。
- `_readToken` 抛出 `AgentDock service token is empty.`
- 心跳或注册返回认证错误。

排查步骤：

1. 确认 `tokenPath` 是否存在，默认位于 `%LOCALAPPDATA%\AgentDock\service-token`。
2. 确认文件内容非空且可读。
3. 确认 `serviceBaseUrl` 是 AgentDock 服务真实地址。
4. 如果是容器或沙箱环境，注意 `LOCALAPPDATA` 和用户配置文件目录差异。
5. 查看 `_lastError` 和日志输出中的 HTTP 状态码。

### 回调 URL 非回环

现象：

- 任务回调返回 `400 Task payload field is not a loopback URL: ...`。
- MCP 调用的回调地址拒绝远程主机。

排查步骤：

1. 确认 `serviceBaseUrl`、`mcpEndpoint`、`progressUrl`、`completeUrl`、`failureUrl` 全部是本地回环 URL。
2. 确认 URL 不包含用户名和密码。
3. 确认协议是 `http:` 或 `https:`。
4. 如果部署在代理之外，不要在任务 payload 中填写公网地址。

### manifest schemaVersion 不匹配

连接器构造函数不会校验 `schemaVersion`。该问题通常发生在 manifest 加载阶段或外部 schema 校验层。

排查步骤：

1. 确认 `agents/*.json` 中 manifest 能被正常 `JSON.parse`。
2. 确认 `manifest.agent.id` 存在。
3. 确认 schema 校验器期望的版本与 manifest 中声明的版本一致。
4. 如果加载脚本跳过文件，优先检查文件名结尾是否为 `.json`。

### 重复注册

现象：

- 同一个 `agent.id` 被多次注册。
- 回调服务器端口冲突或回调路径变化。

排查步骤：

1. 保证每个 Agent 使用唯一 `agent.id`。
2. 确认 `registrationEnabled` 配置符合预期。
3. 正常退出时应调用 `stop()`，使其调用 `/api/agents/{id}/detach`。
4. 不要同时运行两个同名 Agent。

### 离线 launchSpec 丢失

连接器保存 `launchSpec` 到服务端注册记录。Connector 退出不会删除记录，只有显式 `unregister` 才删除。

排查步骤：

1. 确认 `launchSpec` 在构造时传入，而不是只在 `start()` 之后才设置。
2. 确认 `registrationEnabled` 为 `true`。
3. 检查 `_register()` 是否真的成功。
4. 离线唤醒应由服务使用保存的 `launch` 配置拉起进程，再通过 stdin 发送任务负载。

### stdout 或 SSE 无法解析

现象：

- 适配器输出非 JSON 时，`JSON.parse` 抛错。
- SSE 多条消息解析异常。
- MCP 返回 `AgentDock MCP returned no response payload.`

排查步骤：

1. 适配器 `execute` 应逐行输出完整 JSON。
2. Codex adapter 对非 JSON stdout 做了宽松捕获，但仍需确保有效事件字段。
3. runner adapter 以最后一行非空文本作为完成总结；没有有效文本时视为失败。
4. 检查 MCP 响应 content-type 是否包含 `text/event-stream`。
5. 查看 `_postProgress` 和 `_postFailure` 的网络失败日志，因为它们不会阻断执行。

### 回调载荷过大

`readRequestBody` 在总字节数超过 2 MB 时立即抛出错误。

排查步骤：

1. 不要通过任务回调传输大文件。
2. 改用共享目录、对象存储或专用上传接口。
3. 如需超大附件，让上层在回调之外另行调度，并把链接放进 payload。

### 阻塞等待超时

`WAIT_TASK_TIMEOUT_MS=650000` 仅用于 `agentdock_wait_task` 工具调用。它不代表整个任务的最大寿命，也不代表回调载荷大小上限。上层需要协调：

- 外层 UI 或父任务是否允许最长约 10.8 分钟的主动查询阻塞。
- 执行超时由 `executionTimeoutSeconds` 控制。
- SSE/MCP 工具默认超时为 30 秒。
- 心跳失败会导致重新注册。

**本节来源**

- [connector/index.mjs:46-96](file://connector/index.mjs#L46-L96)
- [connector/index.mjs:450-520](file://connector/index.mjs#L450-L520)
- [connector/index.mjs:602-690](file://connector/index.mjs#L602-L690)
- [connector/adapters/codex.mjs:60-95](file://connector/adapters/codex.mjs#L60-L95)
- [connector/adapters/runner.mjs:20-79](file://connector/adapters/runner.mjs#L20-L79)

## 结论

`AgentDockConnector` 的核心价值在于统一了 Agent 接入所需的安全边界和连接协议：

- `package.json` 的 `type`、`main` 和 `exports` 决定了连接器只能以受控的 ESM 路径被导入。
- `AgentDockConnector` 构造函数强制要求 `agent.id` 与 `adapter.execute`，并对心跳、超时、回调路径、服务和 Token 文件做防御性处理。
- `isLoopbackUrl`、`MAX_CALLBACK_BODY_BYTES`、`DEFAULT_TIMEOUT_MS`、`WAIT_TASK_TIMEOUT_MS`、任务内存上限以及 SSE/MCP 超时共同构成安全防护网。
- 任务语义由 `_tasks Map`、认领标记、超时控制器和 terminal 事件类型构成；`pending` 表示尚未产生最终结果，适合人工会话模式。
- 新增适配器时必须同步更新 `exports` 表和 `adapterFor` 选择逻辑。
- Token、URL 合法性、manifest schema、重复注册、离线 launchSpec 和 stdout/SSE 解析是最常见的六类问题，应按顺序检查文件系统、URL 校验、manifest 字段和网络协议。

连接器并不替代上层系统的协调职责。回调载荷大小、阻塞等待超时和大规模任务排队应由调用方结合 `status()`、`pendingTasks()` 和日志信息共同治理。