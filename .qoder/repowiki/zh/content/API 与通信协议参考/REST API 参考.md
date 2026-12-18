# REST API 参考

<cite>
**本文档引用的文件**
- [Program.cs](file://src/AgentDock.Service/Program.cs)
- [LocalSecurity.cs](file://src/AgentDock.Service/LocalSecurity.cs)
- [AgentHub.cs](file://src/AgentDock.Core/AgentHub.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [AgentRegistration.cs](file://src/AgentDock.Core/AgentRegistration.cs)
- [MailStore.cs](file://src/AgentDock.Service/MailStore.cs)
- [EventStore.cs](file://src/AgentDock.Service/EventStore.cs)
- [AgentRegistry.cs](file://src/AgentDock.Service/AgentRegistry.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
</cite>

## 目录

1. [服务绑定地址与请求入口](#服务绑定地址与请求入口)
2. [通用认证](#通用认证)
3. [健康检查与状态接口](#健康检查与状态接口)
4. [代理注册与生命周期接口](#代理注册与生命周期接口)
5. [任务管理接口](#任务管理接口)
6. [阻塞唤醒接口](#阻塞唤醒接口)
7. [常见业务错误与处理建议](#常见业务错误与处理建议)
8. [安全限制与公网暴露警告](#安全限制与公网暴露警告)
9. [HTTP 响应约定](#http-响应约定)

## 服务绑定地址与请求入口

AgentDock Service 使用 `ASP.NET Core` WebApplicationBuilder 创建托管应用，并通过 `UseUrls` 将监听地址固定为回环地址：

- 基础地址：`http://127.0.0.1:{AgentDock:Port}`
- 默认端口：`18765`
- 端口取值来源：配置键 `AgentDock:Port`，未配置时回退到整数 `18765`

所有业务端点通过 `MapGet`、`MapPost` 以及 SignalR Hub、MCP HTTP 传输进行注册。当前源码中按注册顺序的关键路由为：

| 序号 | 方法与路径 | 用途 |
|---|---|---|
| 1 | `GET /health` | 健康检查 |
| 2 | `GET /api/mail/wait?agent=&timeout=` | 邮件长轮询 |
| 3 | `GET /api/tasks/wait?agent=&timeout=` | 任务事件长轮询 |
| 4 | `GET /api/state` | Agent、State、Task、Message 快照 |
| 5 | `GET /api/agents` | 已注册 Agent 列表 |
| 6 | `POST /api/agents` | 注册 Agent（等价于 `/register`） |
| 7 | `POST /api/agents/register` | 注册 Agent |
| 8 | `POST /api/agents/{agentId}/heartbeat` | 更新心跳并恢复可用 |
| 9 | `POST /api/agents/{agentId}/detach` | 主动断开连接 |
| 10 | `POST /api/agents/{agentId}/unregister` | 注销记录 |
| 11 | `GET /api/tasks/{taskId}` | 查询单个任务 |
| 12 | `POST /api/tasks` | 提交根任务 |
| 13 | `POST /api/tasks/{taskId}/progress` | 上报进展 |
| 14 | `POST /api/tasks/{taskId}/complete` | 报告完成 |
| 15 | `POST /api/tasks/{taskId}/failure` | 报告失败 |

此外还有两个基础设施入口：SignalR Hub `/hubs/agentdock` 与 MCP 工具端点 `/mcp`。它们不在此 REST API 文档范围内，但同样受 `/health` 之外的本地令牌鉴权保护。

```mermaid
flowchart TD
    Client["调用方"] --> Bind["ASP.NET Core 绑定地址<br/>http://127.0.0.1:{AgentDock:Port}"]
    Bind --> HealthCheck["GET /health"]
    Bind --> TokenAuth["通用鉴权中间件"]
    TokenAuth --> MailWait["GET /api/mail/wait"]
    TokenAuth --> TaskWait["GET /api/tasks/wait"]
    TokenAuth --> State["GET /api/state"]
    TokenAuth --> AgentsList["GET /api/agents"]
    TokenAuth --> AgentRegister["POST /api/agents<br/>POST /api/agents/register"]
    TokenAuth --> AgentLifecycle["Agent 心跳、离线、注销"]
    TokenAuth --> TaskApi["GET/POST /api/tasks*"]
    TokenAuth --> Mcp["/mcp"]
    TokenAuth --> Signalr["/hubs/agentdock"]
```

**图表来源**
- [Program.cs:20-22](file://src/AgentDock.Service/Program.cs#L20-L22)
- [Program.cs:77-175](file://src/AgentDock.Service/Program.cs#L77-L175)
- [Program.cs:180-184](file://src/AgentDock.Service/Program.cs#L180-L184)

**本节来源**
- [Program.cs:1-24](file://src/AgentDock.Service/Program.cs#L1-L24)
- [Program.cs:77-184](file://src/AgentDock.Service/Program.cs#L77-L184)

## 通用认证

### 鉴权流程

服务在构建完成后安装一个全局中间件，对每个非 `/health` 请求执行本地令牌校验。

1. 中间件从依赖注入容器获取 `LocalSecurity` 实例。
2. 若 `IsAuthorized` 返回 `false`，立即写入：
   - HTTP 状态码 `401 Unauthorized`
   - JSON 响应体 `{ "error": "Unauthorized" }`
3. 校验通过后继续进入对应路由处理器。

`/health` 路径被显式放行：

- 直接比较 URL 前缀 `/health`
- 不检查 `X-AgentDock-Token`
- 不检查 `Authorization`

### 令牌来源

`LocalSecurity` 构造时确定令牌位置：

- 根目录：`%LOCALAPPDATA%\AgentDock`
- 令牌路径：配置键 `AgentDock:TokenPath`
- 默认令牌路径：`%LOCALAPPDATA%\AgentDock\service-token`
- 若该文件不存在，则生成 32 字节的随机 Base64 令牌并写入
- 若令牌为空或空白，重新生成并写入

因此，`X-AgentDock-Token` 与 `Authorization: Bearer <token>` 中的 token 内容都必须等于该文件中的当前文本；每次启动不会自动轮换旧文件，除非删除文件或再次写入空值后再重启。

### 头部格式

| 头部名称 | 示例 | 说明 |
|---|---|---|
| `X-AgentDock-Token` | `c2VydmljZS10b2tlbi1leGFtcGxl` | 直接与文件内容做时间不变比较 |
| `Authorization` | `Bearer c2VydmljZS10b2tlbi1leGFtcGxl` | 忽略大小写地解析前缀后剩余部分 |

两者取第一个匹配项进行判断，因此优先检测 `X-AgentDock-Token`。

### 时序安全实现

令牌比较没有直接使用语言层的字符串相等函数，而是：

1. 分别转换为 UTF-8 字节数组
2. 要求长度相同
3. 使用加密库的 `FixedTimeEquals` 进行比较

这样做可以避免基于先返回结果的时间差异侧信道攻击。即使客户端传入不同长度的令牌，`FixedEquals` 也能在较短分支上避免提前短路。

### 401 响应行为

除 `/health` 之外，任何缺失或错误的令牌都会使中间件提前返回：

- 状态码：`401`
- `Content-Type`：JSON
- 主体：`{ "error": "Unauthorized" }`

该中间件比具体路由更早执行，因此找不到任务等 404 不会被误返回给未认证请求。

```mermaid
flowchart TD
    Request["HTTP 请求进入中间件"] --> IsHealth{"路径是否以 /health 开头？"}
    IsHealth -->|是| Allow["允许通过"]
    IsHealth -->|否| HasTokenHeader{"是否存在 X-AgentDock-Token？"}
    HasTokenHeader -->|是| CompareHeader["字节级固定时间比较"]
    HasTokenHeader -->|否| ParseAuth["读取 Authorization 头并解析 Bearer 前缀"]
    ParseAuth --> CompareAuth["字节级固定时间比较"]
    CompareHeader --> Match{"是否与 service-token 文件一致？"}
    CompareAuth --> Match
    Match -->|是| Allow
    Match -->|否| Deny["返回 401 与 { error: \"Unauthorized\" }"]
```

**图表来源**
- [LocalSecurity.cs:28-55](file://src/AgentDock.Service/LocalSecurity.cs#L28-L55)
- [Program.cs:65-76](file://src/AgentDock.Service/Program.cs#L65-L76)

**本节来源**
- [LocalSecurity.cs:1-57](file://src/AgentDock.Service/LocalSecurity.cs#L1-L57)
- [Program.cs:63-77](file://src/AgentDock.Service/Program.cs#L63-L77)

## 健康检查与状态接口

### GET /health

- 作用：进程和 Web 主机存活检查
- 鉴权：跳过
- 成功响应：`200 OK`，包含 `{ "status": "ok" }`

#### curl 示例

```bash
curl --include http://127.0.0.1:18765/health
```

### GET /api/state

- 作用：一次性导出当前内存视图
- 鉴权：需要令牌
- 响应结构：

| 字段 | 类型 | 含义 |
|---|---|---|
| `agents` | 对象数组 | `hub.Agents` 排序后的 Agent 信息 |
| `states` | 对象数组 | `hub.States` 排序后的 Agent 状态 |
| `tasks` | 对象数组 | `hub.Tasks`，最近创建的任务排在前 |
| `messages` | 对象数组 | 最近消息队列，最多保留 500 条 |

这些集合来自 `AgentHub` 内部的并发字典和消息队列，不是数据库瞬时快照。因此：

- `agents` 表示已注册的远程 Adapter
- `states` 表示 Agent 运行状态及当前任务
- `tasks` 表示调度器维护的任务图
- `messages` 是最近广播的消息，超出长度后会丢弃最早条目

#### curl 示例

```bash
curl --include \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  http://127.0.0.1:18765/api/state
```

### GET /api/agents

- 作用：获取已注册 Agent 列表
- 鉴权：需要令牌
- 响应：`Hub.Agents`，即 AgentInfo 数组
- 排序：按显示名称升序

这与 `/api/state` 中的 `agents` 字段同源。

#### curl 示例

```bash
curl --include \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  http://127.0.0.1:18765/api/agents
```

**本节来源**
- [Program.cs:77-97](file://src/AgentDock.Service/Program.cs#L77-L97)
- [AgentHub.cs:63-76](file://src/AgentDock.Core/AgentHub.cs#L63-L76)
- [AgentHub.cs:175-191](file://src/AgentDock.Core/AgentHub.cs#L175-L191)
- [AgentModels.cs:33-52](file://src/AgentDock.Core/AgentModels.cs#L33-L52)

## 代理注册与生命周期接口

### POST /api/agents 与 POST /api/agents/register

两个路径完全等价，都接收 `AgentRegistrationRequest`。

#### 请求体字段

| 字段 | 类型 | 必填 | 校验规则 |
|---|---|---|---|
| `agent.id` | 字符串 | 是 | 必须匹配 `^[a-z0-9][a-z0-9._-]{1,63}$` |
| `agent.displayName` | 字符串 | 是 | 非空且不超过 80 字符 |
| `agent.kind` | 字符串 | 是 | 非空且不超过 80 字符 |
| `agent.avatarGlyph` | 字符串 | 是 | 非空且不超过 8 字符 |
| `agent.accentHex` | 字符串 | 是 | 必须是六位数十六进制颜色 |
| `agent.iconUrl` | 字符串 | 否 | 合法绝对 URI，scheme 必须是 `http`、`https` 或 `file` |
| `agent.capabilities` | 对象 | 否 | 可设置代码、审查、工具、流式、审批等能力 |
| `callbackUrl` | 字符串 | 二选一 | 必须为绝对 `http`/`https` 回环地址，且不能有 userinfo |
| `executionTimeoutSeconds` | 整数 | 否 | 默认 `1800`；必须在 `30–86400` |
| `heartbeatSeconds` | 整数 | 否 | 默认 `30`；必须在 `5–300` |
| `launch` | 对象 | 二选一 | 离线启动规格，命令非空、模式只接受 `stdin-json` |

其中 `callbackUrl` 与 `launch` 是二选一关系：都不提供时报错；提供 `callbackUrl` 时必须满足本机构造校验。

`agent.id` 的正则要求首字符是小写字母或数字，其后 1–63 个字符来自小写字母、数字、点、下划线、连字符。因此 ID 总长度为 2–64。

#### 重复注册行为

注册实现不是“插入即报错”，而是用写入锁保护后的字典赋值覆盖现有注册项，随后同步到 `AgentOrchestrator`、`AgentHub` 和持久化存储。因此：

- 同名 Agent 再次注册会刷新元数据
- 心跳时间戳更新为当前 UTC 时间
- `IsAvailable` 变为 `true`
- 适配器重新注入编排层

调用方应把“注册”视为幂等重建，而不是首次创建契约。

#### 成功响应

- 状态码：`200 OK`
- 响应体：`AgentInfo`，不含 `CallbackUrl`、`HeartbeatSeconds`、`ExecutionTimeoutSeconds`、`Launch`、`LastSeenAt` 等元信息
- 响应体中的 `IsAvailable` 为 `true`

#### 参数非法行为

注册校验抛出 `InvalidOperationException`，由路由捕获后返回：

- 状态码：`400 Bad Request`
- 响应体：`{ "error": "<异常消息>" }`

常见消息包括：

- `Agent ID 只能包含小写字母、数字、点、下划线和连字符，长度须为 2–64。`
- `Agent 显示名称不能为空且不能超过 80 个字符。`
- `Agent 图标必须是 http(s) 或 file 绝对地址。`
- `任务回调地址必须是本机 HTTP/HTTPS 回环地址。`
- `注册时必须提供任务回调地址或离线启动规格。`
- `心跳间隔必须在 5–300 秒之间。`
- `执行超时必须在 30–86400 秒之间。`

#### curl 示例

```bash
TOKEN="$(cat $env:LOCALAPPDATA/AgentDock/service-token)"

curl --include --location --request POST http://127.0.0.1:18765/api/agents \
  --header "X-AgentDock-Token: $TOKEN" \
  --header "Content-Type: application/json" \
  --data '{
    "agent": {
      "id": "code-reviewer",
      "displayName": "Code Review Agent",
      "kind": "code-review",
      "avatarGlyph": ":review:",
      "accentHex": "#007acc",
      "capabilities": {
        "canLead": true,
        "canCode": false,
        "canReview": true,
        "canUseTools": true,
        "supportsStreaming": false,
        "supportsApproval": true
      },
      "iconUrl": "https://example.com/icon.png"
    },
    "callbackUrl": "http://127.0.0.1:18765/hubs/agentdock",
    "heartbeatSeconds": 60,
    "executionTimeoutSeconds": 3600
  }'
```

### GET /api/agents

见[健康检查与状态接口](#get-apia gents)。

### DELETE /api/agents/{agentId}

源码中没有定义 `DELETE /api/agents/{agentId}` 路由。要移除 Agent，应改用：

`POST /api/agents/{agentId}/unregister`

| 对比项 | `DELETE /api/agents/{agentId}` | `POST /api/agents/{agentId}/unregister` |
|---|---|---|
| 是否可用 | 不可用 | 可用 |
| 实际效果 | 无对应处理器 | 注销内存记录、Adapter、Hub 视图与持久记录 |
| 成功响应 | N/A | `{ "ok": true }` |
| 未注册 Agent | ASP.NET Core 默认路径不匹配 | 返回 `404 NotFound` 及异常消息 |

如果使用其他框架或未来新增该路径，其行为不在当前源码保证范围内。推荐始终使用 `unregister`。

### POST /api/agents/{agentId}/heartbeat

| 项目 | 说明 |
|---|---|
| 作用 | 重置心跳时间并声明 Agent 在线 |
| 成功响应 | `200 OK`：`{ "ok": true }` |
| 未注册 | `404 NotFound`：`{ "error": "Agent 未注册：<agentId>" }` |
| 内部副作用 | 心跳时间设为当前 UTC；`LastMountAt` 重置；`IsAvailable` 置 `true`；Hub 同步 `RegisterAgent(agent, true)`；持久化更新 |
| 幂等性 | 同一 Agent 多次调用是安全的 |
| 副作用语义 | 该调用会“重新唤醒”该 Agent，使其不再处于离线降级状态 |

#### curl 示例

```bash
curl --include --request POST \
  http://127.0.0.1:18765/api/agents/code-reviewer/heartbeat \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)"
```

### POST /api/agents/{agentId}/detach

| 项目 | 说明 |
|---|---|
| 作用 | 显式标记 Agent 离线，但不删除注册记录 |
| 成功响应 | `200 OK`：`{ "ok": true }` |
| 未注册 | `404 NotFound`：`{ "error": "Agent 未注册：<agentId>" }` |
| 内部副作用 | `IsAvailable` 设为 `false`；`LastSeenAt` 仍保持上次心跳时间；Hub 同步离线状态；保留持久记录 |
| 日志 | 写出包含 Agent ID 的离线日志 |
| 适用场景 | 外部系统知道 Agent 已被卸载或即将长时间不可用时通知服务 |

#### curl 示例

```bash
curl --include --request POST \
  http://127.0.0.1:18765/api/agents/code-reviewer/detach \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)"
```

### POST /api/agents/{agentId}/unregister

| 项目 | 说明 |
|---|---|
| 作用 | 彻底移除 Agent 注册信息 |
| 成功响应 | `200 OK`：`{ "ok": true }` |
| 未注册 | `404 NotFound`：`{ "error": "Agent 未注册：<agentId>" }` |
| 内部副作用 | 从本地注册表移除；从 `AgentOrchestrator` 注销 Adapter；从 `AgentHub` 删除 Agent 与其状态；从 SQLite 删除 `agent_registrations` 行 |
| 恢复语义 | 服务重启后不会恢复到已注销状态 |

#### curl 示例

```bash
curl --include --request POST \
  http://127.0.0.1:18765/api/agents/code-reviewer/unregister \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)"
```

### Agent 注册校验决策流程

```mermaid
flowchart TD
    Start["收到 AgentRegistrationRequest"] --> NullCheck["校验请求与 agent 不为空"]
    NullCheck --> IdRegex{"agent.id 是否符合正则？"}
    IdRegex -->|否| ErrorId["抛出无效 Agent ID 异常"]
    IdRegex --> DisplayName{"显示名称合法？"}
    DisplayName -->|否| ErrorDisplay["抛出显示名称异常"]
    DisplayName --> Kind{"agent.kind 合法？"}
    Kind -->|否| ErrorKind["抛出 kind 异常"]
    Kind --> Glyph{"头像标识合法？"}
    Glyph -->|否| ErrorGlyph["抛出头像标识异常"]
    Glyph --> Color{"强调色是六位十六进制？"}
    Color -->|否| ErrorColor["抛出颜色异常"]
    Color --> IconUrl{"iconUrl 是否为合法的 http、https、file？"}
    IconUrl -->|否| ErrorIcon["抛出图标地址异常"]
    IconUrl --> CallbackOrLaunch{"是否提供了 callbackUrl 或 launch？"}
    CallbackOrLaunch -->|否| ErrorMode["抛出注册模式异常"]
    CallbackOrLaunch --> CallbackUrl{"callbackUrl 是否为本机 http/https 回环？"}
    CallbackUrl -->|否| ErrorCallback["抛出回调地址异常"]
    CallbackUrl --> LaunchSpec{"launch 命令与参数有效？"}
    LaunchSpec -->|否| ErrorLaunch["抛出不支持的模式或过长参数异常"]
    LaunchSpec --> Heartbeat{"heartbeatSeconds 是否在 5–300？"}
    Heartbeat -->|否| ErrorHeartbeat["抛出心跳间隔异常"]
    Heartbeat --> Execution{"executionTimeoutSeconds 是否在 30–86400？"}
    Execution -->|否| ErrorExecution["抛出执行超时异常"]
    Execution --> Register["写入内存、Hub、编排器和数据库"]
    ErrorId --> Return400["返回 400 与 error 消息"]
    ErrorDisplay --> Return400
    ErrorKind --> Return400
    ErrorGlyph --> Return400
    ErrorColor --> Return400
    ErrorIcon --> Return400
    ErrorMode --> Return400
    ErrorCallback --> Return400
    ErrorLaunch --> Return400
    ErrorHeartbeat --> Return400
    ErrorExecution --> Return400
```

**图表来源**
- [AgentRegistration.cs:80-125](file://src/AgentDock.Core/AgentRegistration.cs#L80-L125)
- [Program.cs:98-112](file://src/AgentDock.Service/Program.cs#L98-L112)
- [Program.cs:113-122](file://src/AgentDock.Service/Program.cs#L113-L122)

**本节来源**
- [Program.cs:98-153](file://src/AgentDock.Service/Program.cs#L98-L153)
- [AgentRegistration.cs:1-126](file://src/AgentDock.Core/AgentRegistration.cs#L1-L126)
- [AgentRegistry.cs:71-143](file://src/AgentDock.Service/AgentRegistry.cs#L71-L143)

## 任务管理接口

### 任务模型字段

`DockTask` 是任务的核心数据结构，主要字段如下：

| 字段 | 类型 | 含义 |
|---|---|---|
| `id` | 字符串 | GUID 形式的任务 ID |
| `title` | 字符串 | 人类可读标题 |
| `prompt` | 字符串 | 原始提示词 |
| `leaderAgentId` | 字符串 | 发起任务的 Leader Agent ID |
| `assignedAgentId` | 字符串 | 执行该任务的 Worker Agent ID |
| `repositoryPath` | 字符串 | 目标仓库路径 |
| `workspacePath` | 字符串 | 本次任务的工作树路径 |
| `branchName` | 字符串 | 任务临时分支名 |
| `status` | 枚举 | `Queued`、`Running`、`WaitingForInput`、`WaitingForApproval`、`Merging`、`Completed`、`Failed`、`Cancelled`、`NoChanges`、`InvalidCompletion` |
| `parentTaskId` | 字符串 | 父任务 ID，根任务为空 |
| `createdAt` | 时间戳 | 任务创建时间 |
| `startedAt` | 时间戳 | 开始时间 |
| `completedAt` | 时间戳 | 结束时间 |
| `result` | 字符串 | 总结输出 |
| `error` | 字符串 | 失败或等待原因 |
| `allowNoChanges` | 布尔 | 是否允许无变更完成 |
| `completionMode` | 枚举 | `FileChanges`、`SummaryOnly`、`LeaderConfirmed` |
| `outputsJson` | 字符串 | 仅记录的原始产物摘要 |
| `selfCheck` | 字符串 | 仅记录的自检结果 |
| `mergeSummary` | 字符串 | 合并结果摘要 |

### GET /api/tasks/{taskId}

| 项目 | 说明 |
|---|---|
| 作用 | 根据任务 ID 查询任务 |
| 成功响应 | `200 OK`：`DockTask` 对象 |
| 未找到 | `404 NotFound`：无额外 JSON 主题 |
| 鉴权 | 需要令牌 |

注意：任务在 `AgentHub` 中以任务 ID 为键保存，空任务是合法的空引用返回。

#### curl 示例

```bash
curl --include --location \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  "http://127.0.0.1:18765/api/tasks/$(curl -s https://random.example.com/noop 2>/dev/null || echo dummy-task-id)"
```

### POST /api/tasks

这是提交根任务的入口。它不接收 `agentId`、`taskId`、`branchName`、`parentTaskId` 等底层字段，而是由服务自动生成。

#### SubmitTaskRequest 字段

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `leaderAgentId` | 字符串 | 是 | 必须由具备 `CanLead` 能力的已注册 Agent 提供 |
| `prompt` | 字符串 | 是 | 任务提示词，会作为 Agent 主 Prompt |
| `repositoryPath` | 字符串 | 是 | 目标仓库路径 |
| `title` | 字符串 | 否 | 未指定时用提示词生成标题 |
| `allowNoChanges` | 布尔 | 否 | 默认 `false`；允许无文件变更完成 |
| `completionMode` | 枚举 | 否 | 默认 `FileChanges` |
| `outputsJson` | 字符串 | 否 | 下游记录和回放使用，不参与调度 |
| `selfCheck` | 字符串 | 否 | 下游记录和回放使用，不参与调度 |

#### 关键语义

- `leaderAgentId` 决定谁承担任务所有权；如果该 Agent 不具备 `CanLead`，提交失败
- 服务会为任务创建独立工作树与分支
- 返回的 `DockTask` 包含服务生成的 `taskId`、`branchName`、`workspacePath`、`leaderAgentId`、`assignedAgentId`、`createdAt` 等全部信息
- 任务创建后立即进入 `Queued`，由编排器异步转为 `Running`
- 如果工作区创建失败，返回 `400` 和错误消息

#### 成功响应

- 状态码：`200 OK`
- 响应体：完整 `DockTask`

#### 参数或工作区错误

- 状态码：`400 Bad Request`
- 响应体：`{ "error": "<消息>" }`

#### curl 示例

```bash
curl --include --location --request POST http://127.0.0.1:18765/api/tasks \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  --header "Content-Type: application/json" \
  --data '{
    "leaderAgentId": "code-reviewer",
    "prompt": "分析本仓库当前修改并提交总结",
    "repositoryPath": ".\\worktree-repo",
    "completionMode": "summaryOnly",
    "allowNoChanges": false
  }'
```

### POST /api/tasks/{taskId}/progress

| 项目 | 说明 |
|---|---|
| 作用 | 让 Agent 向用户报告执行进展 |
| 成功响应 | `200 OK`：`{ "ok": true }` |
| 失败条件 | 找不到 Agent 分配任务或进展文本为空 |
| 内部副作用 | 设置 Agent 状态为 `Working`，活动信息为上报文本 |
| 任务状态 | 不会改变任务完成状态，只是更新活动和进展消息 |

#### TaskProgressRequest 字段

| 字段 | 类型 | 必填 |
|---|---|---|
| `agentId` | 字符串 | 是 |
| `text` | 字符串 | 是 |

#### curl 示例

```bash
curl --include --location --request POST \
  http://127.0.0.1:18765/api/tasks/task-xyz/progress \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  --header "Content-Type: application/json" \
  --data '{ "agentId": "code-reviewer", "text": "正在扫描变更文件" }'
```

### POST /api/tasks/{taskId}/complete

| 项目 | 说明 |
|---|---|
| 作用 | Agent 报告任务已完成，并提交最终总结 |
| 成功响应 | `200 OK`：最新 `DockTask` |
| 前置校验 | 总结和任务分配有效 |
| 终止状态约束 | 任务已是终止状态时抛出异常 |
| 后续行为 | 写入 result、可选 outputsJson 和 selfCheck；发送进度消息；`ReportCompletion` 不会直接调用 `CompletionPolicy.Evaluate` |
| 完成判定时机 | 默认由任务执行上下文在后续阶段决定是否真正结束、进入 `WaitingForApproval` 或尝试合并 |
| 幂等风险 | API 层会在调用前检测终止状态，但如果调用方在并发重试中使用弱一致性缓存，可能出现“看似已完成却再次调用”的情况；服务当前对此抛出错误而非静默忽略 |

#### TaskCompletionRequest 字段

| 字段 | 类型 | 必填 |
|---|---|---|
| `agentId` | 字符串 | 是 |
| `summary` | 字符串 | 是 |
| `outputsJson` | 字符串 | 否 |
| `selfCheck` | 字符串 | 否 |

#### completionMode 的影响

| mode | 非空 summary 后的行为 |
|---|---|
| `FileChanges` | 服务检查是否有真实文件变更；无变更则可能回到 `NoChanges`，根任务可能进入 `Merging` |
| `SummaryOnly` | 非空总结即可推进完成逻辑，不强制探测变更 |
| `LeaderConfirmed` | 非空总结只表示“可以确认”，任务通常进入 `WaitingForApproval` |

#### curl 示例

```bash
curl --include --location --request POST \
  http://127.0.0.1:18765/api/tasks/task-xyz/complete \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  --header "Content-Type: application/json" \
  --data '{
    "agentId": "code-reviewer",
    "summary": "发现两处命名不一致并已修正，其余审查通过"
  }'
```

### POST /api/tasks/{taskId}/failure

| 项目 | 说明 |
|---|---|
| 作用 | Agent 报告任务失败 |
| 成功响应 | `200 OK`：最新的 `DockTask` |
| 任务状态 | 改为 `Failed`，填充 error 和 completedAt |
| Agent 状态 | 改为 `Error` |
| 失败原因为空 | 抛出异常并返回 `400` |
| 任务已完成仍调用 | 当前实现先通过 `RequireAssignedTask` 验证任务存在并分配给调用者，但没有像 `ReportCompletion` 那样单独拒绝终止状态；因此幂等调用失败仍可返回 `Failed` 任务 |

#### TaskFailureRequest 字段

| 字段 | 类型 | 必填 |
|---|---|---|
| `agentId` | 字符串 | 是 |
| `error` | 字符串 | 是 |

#### curl 示例

```bash
curl --include --location --request POST \
  http://127.0.0.1:18765/api/tasks/task-xyz/failure \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  --header "Content-Type: application/json" \
  --data '{ "agentId": "code-reviewer", "error": "无法访问远端 Git 服务器" }'
 ```

### ReportCompletion 与 ReportFailure 的状态语义

`ReportCompletion` 明确拒绝已终止任务：

- 总结为空 → 抛出无效完成异常
- 任务状态是 `Completed`、`Failed`、`Cancelled`、`NoChanges`、`InvalidCompletion` 等 → 抛出异常

`ReportFailure` 没有同样的一层“任务已结束”校验，但任务失败后会写入 `CompletedAt`、`Status=Failed` 与 `Error`。

这意味着：

- `complete` 不适合被任意幂等重试
- 调用方应在本地缓存“已 complete”结果，避免重复调用
- `failure` 可用于恢复错误语义，但仍需确保只在任务未真正进入终态前可靠使用

```mermaid
sequenceDiagram
    participant Caller as "调用方 Agent"
    participant Api as "REST API"
    participant Orchestrator as "AgentOrchestrator"
    participant Hub as "AgentHub"
    participant Policy as "CompletionPolicy"
    participant Workspace as "WorkspaceManager"

    Caller->>Api: POST /api/tasks
    Api->>Orchestrator: SubmitTaskAsync
    Orchestrator->>Workspace: CreateWorktreeAsync
    Workspace-->>Orchestrator: workspace 信息
    Orchestrator->>Hub: CreateTask
    Hub-->>Orchestrator: DockTask
    Orchestrator-->>Api: 200 + 任务
    Api-->>Caller: 200 + task

    Caller->>Api: POST /api/tasks/{taskId}/progress
    Api->>Orchestrator: ReportProgress
    Orchestrator->>Hub: SetState Working

    Caller->>Api: POST /api/tasks/{taskId}/complete
    Api->>Orchestrator: ReportCompletion
    Orchestrator->>Hub: UpdateTask
    Hub-->>Orchestrator: 最新任务
    Orchestrator->>Policy: Evaluate(mode, summary, changes, allowNoChanges)
    Policy-->>Orchestrator: Completed / NoChanges / AwaitLeaderConfirmation
    Orchestrator-->>Api: 最新任务
    Api-->>Caller: 200 + task
```

**图表来源**
- [Program.cs:154-175](file://src/AgentDock.Service/Program.cs#L154-L175)
- [AgentOrchestrator.cs:44-84](file://src/AgentDock.Core/AgentOrchestrator.cs#L44-L84)
- [AgentOrchestrator.cs:141-195](file://src/AgentDock.Core/AgentOrchestrator.cs#L141-L195)
- [CompletionPolicy.cs:20-41](file://src/AgentDock.Core/CompletionPolicy.cs#L20-L41)

**本节来源**
- [Program.cs:154-175](file://src/AgentDock.Service/Program.cs#L154-L175)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [AgentRegistration.cs:16-58](file://src/AgentDock.Core/AgentRegistration.cs#L16-L58)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [AgentOrchestrator.cs:44-84](file://src/AgentDock.Core/AgentOrchestrator.cs#L44-L84)
- [AgentOrchestrator.cs:141-233](file://src/AgentDock.Core/AgentOrchestrator.cs#L141-L233)

## 阻塞唤醒接口

### 设计动机

如果没有阻塞唤醒，Agent 必须不断轮询新任务或新邮件，造成不必要的 CPU 和 HTTP 开销。这两个接口在服务端挂起，直到有事件到达或超时。

### GET /api/mail/wait

| 项目 | 说明 |
|---|---|
| 作用 | 等待指定 Agent 的新邮件 |
| 查询参数 | `agent`、`timeout` |
| 成功响应 | `200 OK` |
| 响应字段 | `agent`、`count`、`messages` |
| timeout 默认值 | 无参时为 `25` |
| timeout 钳制范围 | `Math.Clamp(timeout ?? 25, 1, 55)` |
| 超时返回 | 仍然返回 `200`，`messages` 为空列表，`count` 为 `0` |
| 鉴权 | 需要令牌 |

#### mail.wait 响应字段

| 字段 | 类型 | 含义 |
|---|---|---|
| `agent` | 字符串 | 透传的 agent 参数 |
| `count` | 整数 | 本次返回的邮件数量 |
| `messages` | 对象数组 | 邮件对象数组 |

邮件事件来自 `MailReceived`，其典型载荷包括：

- `id`
- `from`
- `to`
- `subject`
- `commitSha`

调用方必须在被唤醒后立即拉取实际邮箱内容，例如通过 `MailStore.ListAsync` 或直接查询底层 Git 邮箱分支。这是因为服务端只阻塞到有事件或超时，并不承诺返回的内容一定会变化；同时已有旧邮件可能一直存在。

#### curl 示例

```bash
curl --include --location \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  "http://127.0.0.1:18765/api/mail/wait?agent=worker-1&timeout=30"
```

### GET /api/tasks/wait

| 项目 | 说明 |
|---|---|
| 作用 | 阻塞等待分配给某 Agent 的新任务事件 |
| 查询参数 | `agent`、`timeout` |
| 成功响应 | `200 OK` |
| 超时返回 | `200 OK`，`signaled=false`，`count=0`，`tasks=[]` |
| 鉴权 | 需要令牌 |

#### tasks.wait 响应字段

| 字段 | 类型 | 含义 |
|---|---|---|
| `agent` | 字符串 | 透传参数 |
| `signaled` | 布尔 | 是否在超时前触发了 `task.created` 事件 |
| `count` | 整数 | 当前符合分配条件且未完成的待处理任务数 |
| `tasks` | 对象数组 | 当前分配给该 Agent 的待处理任务列表 |

`tasks` 来源于 `AgentHub.Tasks` 中的筛选结果，条件是：

- `AssignedAgentId` 与调用方 agent 忽略大小写相等
- `Status` 属于 `Queued`、`Running`、`WaitingForInput`、`WaitingForApproval`

因此：

- 已完成、失败或取消的任务不会出现在列表中
- `signaled` 只代表“至少有一个新创建的 task 事件被分发到该 Agent”
- `count` 是瞬时计数
- `tasks` 是查询时刻的任务列表快照

#### 为什么必须立刻重新查询现状

阻塞唤醒只解决“如何减少空闲轮询”，不代表服务端能长期持有完整任务清单。调用方在信号回来或超时后应该：

1. 立刻读取 `count` 与 `tasks`
2. 按需拉取 `GET /api/tasks/{taskId}`
3. 对已存在但尚未落库的任务进行幂等去重
4. 如果 `signaled` 为 `false` 而 `tasks` 仍有残留，也要检查任务是否已在其它进程中被消费

这样可以把长轮询变成可靠的“事件提示 + 确定性现状拉取”组合。

#### curl 示例

```bash
curl --include --location \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  "http://127.0.0.1:18765/api/tasks/wait?agent=worker-1&timeout=20"
```

### 阻塞唤醒内部流程

```mermaid
flowchart TD
    Start["GET /api/tasks/wait?agent=&timeout="] --> Clamp["将 timeout 钳制到 1–55 秒"]
    Clamp --> Wait["在 Hub 上等待 task.created 事件"]
    Wait --> Timeout{"事件是否在超时前到达？"}
    Timeout -->|是| MarkSignaled["signaled = true"]
    Timeout -->|否| ClearSignaled["signaled = false"]
    MarkSignaled --> Scan["遍历 AgentHub.Tasks"]
    ClearSignaled --> Scan
    Scan --> Filter{"是否分配给该 agent 且未完成？"}
    Filter -->|是| AddTask["加入 tasks 列表"]
    Filter -->|否| Skip["跳过"]
    AddTask --> Count["计算 count"]
    Skip --> Count
    Count --> Reply["返回 agent、signaled、count、tasks"]
```

**图表来源**
- [Program.cs:79-97](file://src/AgentDock.Service/Program.cs#L79-L97)
- [AgentHub.cs:26-56](file://src/AgentDock.Core/AgentHub.cs#L26-L56)

**本节来源**
- [Program.cs:79-97](file://src/AgentDock.Service/Program.cs#L79-L97)
- [AgentHub.cs:26-56](file://src/AgentDock.Core/AgentHub.cs#L26-L56)
- [MailStore.cs:103-119](file://src/AgentDock.Service/MailStore.cs#L103-L119)

## 常见业务错误与处理建议

### Token 缺失或错误

**症状**：除 `/health` 外所有端点返回 `401 Unauthorized`，响应体为 `{ "error": "Unauthorized" }`。

**原因**：

- 没有携带 `X-AgentDock-Token`
- `Authorization` 不是 `Bearer` 前缀
- 两者内容与 `%LOCALAPPDATA%\AgentDock\service-token` 不符

**处理建议**：

- 从 `$env:LOCALAPPDATA\AgentDock\service-token` 读取当前令牌
- 不要用历史环境变量或硬编码文本
- 如果启用了进程隔离或沙箱环境，确认该文件对运行账户可见
- 不要通过日志或 URL 打印 token

### 找不到 Agent

**症状**：心跳、离线、注销返回 `404 NotFound`，错误形如 `Agent 未注册：<agentId>`。

**原因**：

- Agent 从未注册
- Agent 被 `unregister` 删除
- Agent ID 大小写或拼写不一致

**处理建议**：

- 先在 `POST /api/agents` 或 `POST /api/agents/register` 重建注册
- 使用统一的小写字母加数字、点、下划线、连字符 ID 生成策略
- 不要把 Agent 生命周期操作放在高并发分支里直接假设注册一定成功
- 对 `unregister` 也应当允许 404，因为它可能已经不存在

### 找不到任务

**症状**：`GET /api/tasks/{taskId}` 返回 `404 NotFound`。

**原因**：

- 任务 ID 不存在
- 任务已经被清理或客户端使用了过期 ID

**处理建议**：

- 优先使用 `POST /api/tasks` 返回的任务 ID
- 通过 `GET /api/tasks/wait` 获取分配给自己的任务，而不是猜测 ID
- 重试时记录任务生命周期事件，避免重复创建子任务

### 任务已完成却再次 complete

**症状**：`POST /api/tasks/{taskId}/complete` 返回 `400 Bad Request`。

**原因**：

- `ReportCompletion` 检测到任务已经是终止状态
- 异常消息指出任务已经结束，不能再提交完成结果

**处理建议**：

- 在客户端用任务 ID 建立“已 complete”缓存
- 幂等调用时应先读取任务状态再决定
- 对网络重试增加有限次数，不要无限循环
- 如果任务已经在服务端完成，应以查询到的 `Completed` 任务为准

### 回调地址不可达导致离线降级

**症状**：Agent 心跳超过阈值后被标记为不可用，最终可能被离线处理。

**原因**：

- 注册时提供的 `callbackUrl` 指向本机服务
- Agent 长时间不发送心跳
- 注册监控器认为 Agent 失效
- `DetachAsync` 会把 Agent 标记为离线并保留历史记录

**处理建议**：

- 心跳周期应在 `5–300` 秒内合理选择，不要太接近过期阈值
- 服务心跳过期策略使用 `max(30, heartbeatSeconds × 3)`，因此心跳过短也会导致相对较快的过期窗口
- 对外部 Agent 调用失败时记录日志，并在恢复后重新发送心跳
- 不要永久关闭 Agent；使用 detach 控制离线语义
- 任务执行失败时使用 `failure` 接口明确失败语义，便于上层调度器重放或降级

### 重复提交子任务

**症状**：出现多个相同的父子任务，或者子任务合并冲突。

**原因**：

- 子任务由编排器或上级 Agent 通过委派逻辑创建
- 并发重试或缺少任务 ID 幂等键导致重复提交
- 任务状态未持久到足够强的存储之前重试

**处理建议**：

- 复用父任务的 `ParentTaskId`
- 为子任务调用提供稳定的关联 ID 或 correlationId
- 合并路径由工作区变更驱动，重复子任务会产生重复分支与工作区，应尽量避免
- 在重试前检查 `GET /api/tasks/{parentId}` 是否已有同类子任务

### worktree 脏工作区拒绝合并

**症状**：根任务或子任务合并阶段失败，任务最终变成 `Failed` 或 `Merging` 后失败。

**原因**：

- 合并前必须先提交工作区变更
- `MergeTaskAsync` 使用 `CommitChangesAsync` 与 `MergeWorktreeAsync`
- `HasChangesAsync` 用于判断是否真的存在变更
- 上游 commit 失败会设置 `Failed` 和错误消息

**处理建议**：

- 不要让工作区停留在未提交状态
- 失败后查看任务的 `error` 与 `mergeSummary`
- 如果工作区有本地改动，应先提交或使用干净的工作区重试
- 多任务合并时要按 `CreatedAt` 顺序串行提交子任务，避免并发修改同仓库

### 参数非法

常见 400 响应包括：

| 触发点 | 典型错误消息 | 处理方式 |
|---|---|---|
| Agent ID | `Agent ID 只能包含小写字母、数字、点、下划线和连字符，长度须为 2–64。` | 使用统一的 ID 生成器 |
| 显示名称 | `Agent 显示名称不能为空且不能超过 80 个字符。` | 截断或生成可读短名 |
| 图标地址 | `Agent 图标必须是 http(s) 或 file 绝对地址。` | 使用 `http`、`https`、`file` 绝对 URI |
| 回调地址 | `任务回调地址必须是本机 HTTP/HTTPS 回环地址。` | 使用 `http://127.0.0.1:` 或 `https://127.0.0.1:` |
| 心跳间隔 | `心跳间隔必须在 5–300 秒之间。` | 落在合法区间 |
| 执行超时 | `执行超时必须在 30–86400 秒之间。` | 反映任务最大预期耗时 |
| 总结为空 | `完成总结不能为空。` | 无论结果如何都应生成摘要 |
| 失败原因为空 | `失败原因不能为空。` | 失败也必须给出具体原因 |

#### curl 示例：故意触发 400

```bash
curl --include --location --request POST http://127.0.0.1:18765/api/agents \
  --header "X-AgentDock-Token: $(cat $env:LOCALAPPDATA/AgentDock/service-token)" \
  --header "Content-Type: application/json" \
  --data '{
    "agent": {
      "id": "INVALID UPPER_ID",
      "displayName": "",
      "kind": "test",
      "avatarGlyph": ":x:",
      "accentHex": "red"
    }
  }'
```

**本节来源**
- [AgentRegistration.cs:80-125](file://src/AgentDock.Core/AgentRegistration.cs#L80-L125)
- [AgentRegistry.cs:71-171](file://src/AgentDock.Service/AgentRegistry.cs#L71-L171)
- [Program.cs:98-153](file://src/AgentDock.Service/Program.cs#L98-L153)
- [AgentOrchestrator.cs:141-233](file://src/AgentDock.Core/AgentOrchestrator.cs#L141-L233)
- [AgentOrchestrator.cs:463-563](file://src/AgentDock.Core/AgentOrchestrator.cs#L463-L563)

## 安全限制与公网暴露警告

AgentDock Service 的安全模型建立在“本机进程信任”之上，不包含账号体系、IP 白名单、请求签名或证书校验。因此：

1. **不要将服务暴露到公网。** 监听地址被固定为 `127.0.0.1`，但如果有人能访问该地址，就能获得完整本地令牌权限。
2. **令牌就是本地权限凭证。** `%LOCALAPPDATA%\AgentDock\service-token` 中的内容是二进制安全的随机值，不应放入配置文件、日志、URL、CI Secrets 或浏览器调试信息。
3. **鉴权只对 /health 放行。** `/health` 确实方便探针探测进程存活，但它会向任何可达 IP 返回存活信号。生产部署时应将其限制在 localhost 防火墙之后。
4. **API 返回大量运行时视图。** `/api/state` 暴露 Agent、状态、任务和消息；虽然不直接包含密钥，但可能泄露内部地址、仓库路径、任务内容和 Agent 拓扑。
5. **回调地址是本机限制。** `callbackUrl` 必须为本机 `http` 或 `https` 回环地址，这降低了被远程利用的风险，但并不能阻止具有本机访问权限的其他本地程序调用服务。
6. **令牌文件写入路径固定。** 当 `AgentDock:TokenPath` 不存在时，服务会自动创建并写入该文件。若运行账户对其它用户路径可写，应避免以服务账户以外的身份写入敏感目录。

推荐的边界防护方式是把 REST API 放在可信的本地反向代理之后，并严格限制进程访问，而不是依赖本接口实现零信任身份验证。

**本节来源**
- [Program.cs:20-22](file://src/AgentDock.Service/Program.cs#L20-L22)
- [LocalSecurity.cs:8-55](file://src/AgentDock.Service/LocalSecurity.cs#L8-L55)
- [AgentRegistration.cs:102-113](file://src/AgentDock.Core/AgentRegistration.cs#L102-L113)
- [Program.cs:77-97](file://src/AgentDock.Service/Program.cs#L77-L97)

## HTTP 响应约定

| 状态码 | 触发场景 | 主体 |
|---|---|---|
| `200 OK` | 健康检查成功 | `{ "status": "ok" }` |
| `200 OK` | Agent 注册、心跳、离线、注销成功 | 相应任务或 `{ "ok": true }` |
| `200 OK` | 任务查询、任务等待、邮件等待、状态快照 | 对应数据模型 |
| `400 Bad Request` | 注册参数非法、任务提交失败、任务工作区创建失败、总结或错误为空 | `{ "error": "<消息>" }` |
| `401 Unauthorized` | 非 `/health` 请求缺少或错误令牌 | `{ "error": "Unauthorized" }` |
| `404 NotFound` | Agent 未注册或任务不存在 | 任务为无响应体；Agent 相关为 `{ "error": "Agent 未注册：<agentId>" }` |

ASP.NET Core 的 Model Binding 会把 `application/json` 请求体反序列化为记录类型，并将查询参数绑定到方法参数。因此：

- `agent` 和 `timeout` 是 URL 查询参数
- `Content-Type: application/json` 适用于注册和任务正文
- 枚举使用 `JsonStringEnumConverter` 序列化
- 未定义的扩展字段不会被当作错误，但也没有保障兼容未来的字段

由于 `/api/state` 返回的是内存副本，调用方不应把它当成事务型数据源。适合用于 UI 刷新、诊断和问题回溯；对于强一致性需求，应逐项调用具体任务接口并结合任务事件流。

**本节来源**
- [Program.cs:24-26](file://src/AgentDock.Service/Program.cs#L24-L26)
- [Program.cs:63-97](file://src/AgentDock.Service/Program.cs#L63-L97)
- [Program.cs:154-175](file://src/AgentDock.Service/Program.cs#L154-L175)
- [AgentHub.cs:63-76](file://src/AgentDock.Core/AgentHub.cs#L63-L76)