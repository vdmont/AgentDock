# MCP 工具面参考

<cite>
**本文档引用的文件**
- [AgentDockTools.cs](file://src/AgentDock.Service/AgentDockTools.cs)
- [Program.cs](file://src/AgentDock.Service/Program.cs)
- [AgentRegistry.cs](file://src/AgentDock.Service/AgentRegistry.cs)
- [MailStore.cs](file://src/AgentDock.Service/MailStore.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [AgentHub.cs](file://src/AgentDock.Core/AgentHub.cs)
- [server.mjs](file://tools/bridge/server.mjs)
- [deepseek-harness.json](file://tools/bridge/agents/deepseek-harness.json)
- [index.mjs](file://connector/index.mjs)
- [WaitAndCallLogTests.cs](file://tests/AgentDock.Tests/WaitAndCallLogTests.cs)
</cite>

## 目录

1. [简介](#简介)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构概览](#架构概览)
5. [工具详细参考](#工具详细参考)
6. [调用链路分析](#调用链路分析)
7. [深度依赖关系](#深度依赖关系)
8. [性能与阻塞特性](#性能与阻塞特性)
9. [curl 示例](#curl-示例)
10. [常见问题处理](#常见问题处理)
11. [结论](#结论)

## 简介

AgentDock 在 `http://127.0.0.1` 的本地端口上提供 Model Context Protocol 服务，暴露名为 `agentdock_*` 的工具组。这些工具是 Agent、宿主应用和塔台服务之间的主要编排界面：注册身份、创建和委派任务、汇报进展、完成或失败任务、读取 git 持久邮箱、等待任务和回放调用日志。

本次参考聚焦 Streamable HTTP 传输方式：请求通过 `POST /mcp` 进入服务端；`WithHttpTransport(options => options.Stateless = true)` 使每次 MCP 调用独立路由，不再依赖进程内长会话。因此客户端应在会话级协商并缓存工具清单；对于任务派发和结果查询，应在需要时保持必要的 HTTP 上下文或令牌引用。

`AgentDockTools` 使用 `[McpServerTool]` 属性标注方法并以类型注入到 MCP 服务器。桥接器 `tools/bridge/server.mjs` 会在 Node 侧通过 `stdio` 或 worker 模式复用同一套 `agentdock_register`、`agentdock_mail_send` 等工具名称，并在需要认领、进度、完成流程时附加自己的 `bridge_*` 工具。

## 项目结构

MCP 工具面位于 .NET 服务项目中，数据与协作能力由核心模块提供，Node 桥层负责 DeepSeek Harness 等多 Agent 接入。

```mermaid
graph TB
    Client["MCP 客户端"]
    HttpTransport["Streamable HTTP<br/>POST /mcp"]
    Tools["AgentDockTools"]
    Registry["AgentRegistry"]
    Orchestrator["AgentOrchestrator"]
    Hub["AgentHub"]
    Mail["MailStore"]
    Bridge["桥接器 server.mjs"]
    Dsh["DeepSeek Harness agent 配置"]

    Client --> HttpTransport
    HttpTransport --> Tools
    Tools --> Registry
    Tools --> Orchestrator
    Tools --> Hub
    Tools --> Mail
    Bridge --> Tools
    Dsh --> Bridge
```

**图表来源**
- [Program.cs:68-73](file://src/AgentDock.Service/Program.cs#L68-L73)
- [AgentDockTools.cs:6-17](file://src/AgentDock.Service/AgentDockTools.cs#L6-L17)
- [server.mjs:124-154](file://tools/bridge/server.mjs#L124-L154)
- [deepseek-harness.json:1-33](file://tools/bridge/agents/deepseek-harness.json#L1-L33)

**章节来源**
- [Program.cs:1-190](file://src/AgentDock.Service/Program.cs#L1-L190)
- [AgentDockTools.cs:1-321](file://src/AgentDock.Service/AgentDockTools.cs#L1-L321)

## 核心组件

| 组件 | 职责 | 被哪个工具直接使用 |
|---|---|---|
| `AgentHub` | 保存 Agent、状态、任务和消息，并提供带过滤的事件等待队列 | `agentdock_state`、`agentdock_tasks_wait`、`agentdock_send_message` |
| `AgentRegistry` | 写入注册表、心跳、离线、注销和恢复已保存记录 | `agentdock_register`、`agentdock_detach`、`agentdock_heartbeat` |
| `AgentOrchestrator` | 创建根任务、委派、等待、汇报进展、完成、失败、确认完成 | 任务相关工具 |
| `MailStore` | 把邮件写入 git 邮箱分支、列出、确认和阻塞等待 | `agentdock_mail_*` |
| `EventStore` | 可选记录调用链摘要 | `agentdock_call_log` |

`AgentDockTools` 同时持有这四个依赖。构造器接收 `AgentHub`、`AgentOrchestrator`、`AgentRegistry`、`MailStore` 和可选 `EventStore`；每个标记为 `[McpServerTool]` 的方法会成为一个独立的 MCP 工具条目。

```mermaid
classDiagram
    class AgentDockTools {
        - AgentHub _hub
        - AgentOrchestrator _orchestrator
        - AgentRegistry _registry
        - MailStore _mail
        - EventStore _callLog
        + ListAgents()
        + RegisterAgentAsync(agentId, displayName, kind)
        + DetachAsync(agentId)
        + HeartbeatAsync(agentId)
        + CreateTaskAsync(leaderAgentId, prompt, repositoryPath)
        + DelegateTaskAsync(fromAgentId, parentTaskId, toAgentId, prompt)
        + WaitTaskAsync(taskId, timeoutSeconds)
        + ReportProgress(agentId, taskId, text)
        + CompleteTask(agentId, taskId, summary)
        + FailTask(agentId, taskId, error)
        + RequestInput(agentId, taskId, question)
        + ConfirmCompletionAsync(confirmerAgentId, taskId)
        + MailSendAsync(fromAgentId, toAgentId, subject, body)
        + MailListAsync(agentId, includeAcked)
        + MailAckAsync(agentId, upToCommit)
        + MailWaitAsync(agentId, timeoutSeconds)
        + TasksWaitAsync(agentId, timeoutSeconds)
        + CallLogAsync(kind, agentId, limit)
        + SendMessage(fromAgentId, toAgentId, content, taskId)
        + State()
    }
```

**图表来源**
- [AgentDockTools.cs:6-17](file://src/AgentDock.Service/AgentDockTools.cs#L6-L17)
- [AgentDockTools.cs:22-318](file://src/AgentDock.Service/AgentDockTools.cs#L22-L318)

**章节来源**
- [AgentDockTools.cs:6-21](file://src/AgentDock.Service/AgentDockTools.cs#L6-L21)
- [Program.cs:60-73](file://src/AgentDock.Service/Program.cs#L60-L73)

## 架构概览

Streamable HTTP 模式下，MCP 服务器将 `AgentDockTools` 暴露为一组命名工具。`POST /mcp` 请求不绑定进程内会话；协议层在服务端找到工具名后，按 MCP payload 反序列化成参数并执行方法。

```mermaid
sequenceDiagram
    participant Client as "MCP 客户端"
    participant Server as "Streamable HTTP 传输"
    participant Resolver as "MCP 工具解析"
    participant Tools as "AgentDockTools"
    participant Registry as "AgentRegistry"
    participant Orchestrator as "AgentOrchestrator"
    participant Hub as "AgentHub"

    Client->>Server: "POST /mcp，list tools"
    Server->>Resolver: "枚举 McpServerToolType"
    Resolver-->>Client: "返回 agentdock_* 工具列表"

    Client->>Server: "POST /mcp，调用 agentdock_create_task"
    Server->>Tools: "CreateTaskAsync(payload)"
    Tools->>Orchestrator: "SubmitTaskAsync"
    Orchestrator->>Hub: "CreateTask"
    Hub-->>Orchestrator: "DockTask"
    Orchestrator-->>Tools: "DockTask"
    Tools-->>Server: "toolResult"
    Server-->>Client: "MCP result"
```

**图表来源**
- [Program.cs:68-73](file://src/AgentDock.Service/Program.cs#L68-L73)
- [Program.cs:189-189](file://src/AgentDock.Service/Program.cs#L189-L189)
- [AgentDockTools.cs:130-153](file://src/AgentDock.Service/AgentDockTools.cs#L130-L153)
- [AgentOrchestrator.cs:38-83](file://src/AgentDock.Core/AgentOrchestrator.cs#L38-L83)
- [AgentHub.cs:163-167](file://src/AgentDock.Core/AgentHub.cs#L163-L167)

**章节来源**
- [Program.cs:68-73](file://src/AgentDock.Service/Program.cs#L68-L73)
- [Program.cs:170-190](file://src/AgentDock.Service/Program.cs#L170-L190)

## 工具详细参考

### 身份与注册

#### agentdock_register

| 项目 | 说明 |
|---|---|
| 作用 | 提交 Agent 自描述信息、回调地址或离线启动规格并完成注册 |
| 可阻塞 | 否，仅网络调用和服务端登记 |
| 异常路径 | 注册失败由 `AgentRegistry.RegisterAsync` 抛出；MCP 框架将包装为错误响应 |

**输入对象**

| 字段 | 类型 | 是否必需 | 语义 |
|---|---|---:|---|
| `agentId` | string | 是 | 稳定且小写的 Agent ID |
| `displayName` | string | 是 | 显示名称 |
| `kind` | string | 是 | 例如 `desktop`、`cli`、`ide-plugin`、`harness` |
| `avatarGlyph` | string | 是 | 头像文字标识 |
| `accentHex` | string | 是 | 六位十六进制强调色 |
| `iconUrl` | string | 否 | `http`、`https`、`file` 绝对地址 |
| `callbackUrl` | string | 否 | 本机回环任务回调地址 |
| `canLead` | boolean | 否 | 默认 `true`，是否可以担任主 Agent |
| `canCode` | boolean | 否 | 默认 `true` |
| `canReview` | boolean | 否 | 默认 `true` |
| `canUseTools` | boolean | 否 | 默认 `true` |
| `supportsStreaming` | boolean | 否 | 默认 `true` |
| `supportsApproval` | boolean | 否 | 默认 `true` |
| `heartbeatSeconds` | int | 否 | 默认 30 |
| `executionTimeoutSeconds` | int | 否 | 默认 1800 |
| `launchCommand` | string | 否 | 离线一次性命令 |
| `launchArgsJson` | string | 否 | JSON 数组字符串 |
| `launchWorkingDirectory` | string | 否 | 启动工作目录 |
| `launchMode` | string | 否 | 当前以 `stdin-json` 为主 |

**返回值**

返回注册后的 `AgentInfo` 对象。

**调用链路**

`AgentDockTools.RegisterAgentAsync` → `AgentRegistry.RegisterAsync` → 写持久注册表 → 注册适配器 → 更新 `AgentHub`。

**章节来源**
- [AgentDockTools.cs:23-76](file://src/AgentDock.Service/AgentDockTools.cs#L23-L76)
- [AgentRegistry.cs:68-104](file://src/AgentDock.Service/AgentRegistry.cs#L68-L104)

#### agentdock_list_agents

| 项目 | 说明 |
|---|---|
| 作用 | 返回所有已注册 Agent 及其在线状态 |
| 可阻塞 | 否 |
| 返回值 | `object[]`，元素来自 `AgentHub.Agents` |

**章节来源**
- [AgentDockTools.cs:18-21](file://src/AgentDock.Service/AgentDockTools.cs#L18-L21)
- [AgentHub.cs:81-82](file://src/AgentDock.Core/AgentHub.cs#L81-L82)

#### agentdock_detach

| 项目 | 说明 |
|---|---|
| 作用 | 将 Agent 标记为离线，但保留挂载历史和注册记录 |
| 可阻塞 | 否 |
| 返回值 | `{ ok: true }` |
| 常见异常 | 目标未注册时返回 `KeyNotFound` 语义错误 |

**章节来源**
- [AgentDockTools.cs:78-86](file://src/AgentDock.Service/AgentDockTools.cs#L78-L86)
- [AgentRegistry.cs:142-166](file://src/AgentDock.Service/AgentRegistry.cs#L142-L166)

#### agentdock_heartbeat

| 项目 | 说明 |
|---|---|
| 作用 | 刷新最近心跳，重新声明 Agent 可用 |
| 可阻塞 | 否 |
| 返回值 | `{ ok: true }` |
| 常见异常 | 未注册的 Agent 会被识别为无效 ID |

**章节来源**
- [AgentDockTools.cs:88-96](file://src/AgentDock.Service/AgentDockTools.cs#L88-L96)
- [AgentRegistry.cs:106-140](file://src/AgentDock.Service/AgentRegistry.cs#L106-L140)

### 任务编排

#### agentdock_create_task

| 项目 | 说明 |
|---|---|
| 作用 | 创建根任务，并把指定 Agent 设置为主 Agent |
| 可阻塞 | 否 |
| 返回值 | 完整的 `DockTask` 对象 |

**输入对象**

| 字段 | 类型 | 是否必需 | 语义 |
|---|---|---:|---|
| `leaderAgentId` | string | 是 | 主 Agent ID |
| `prompt` | string | 是 | 任务提示词 |
| `repositoryPath` | string | 是 | Git 仓库路径 |
| `title` | string | 否 | 可选标题 |
| `allowNoChanges` | boolean | 否 | 允许不产生文件变更 |
| `completionMode` | string | 否 | `fileChanges`、`summaryOnly`、`leaderConfirmed` |
| `outputsJson` | string | 否 | 自由 JSON 字符串 |
| `selfCheck` | string | 否 | 自检文本 |

**异常路径**

- 主 Agent 不具备 `canLead` 能力时会抛出操作异常。
- 创建工作区失败时抛出包含错误信息的异常。
- MCP 框架将统一转换为 toolResult/error。

**调用链路**

`AgentDockTools.CreateTaskAsync` → `AgentOrchestrator.SubmitTaskAsync` → 创建工作区 → `AgentHub.CreateTask` → 异步调度执行。

**章节来源**
- [AgentDockTools.cs:98-126](file://src/AgentDock.Service/AgentDockTools.cs#L98-L126)
- [AgentOrchestrator.cs:38-83](file://src/AgentDock.Core/AgentOrchestrator.cs#L38-L83)

#### agentdock_delegate

| 项目 | 说明 |
|---|---|
| 作用 | 把独立子任务交给另一个 Agent |
| 可阻塞 | 否 |
| 返回值 | 子任务 ID 字符串 |

父任务必须存在；若不存在则抛出无效操作异常。委派任务会携带父任务引用，供后续合并与回放。

**章节来源**
- [AgentDockTools.cs:155-187](file://src/AgentDock.Service/AgentDockTools.cs#L155-L187)
- [AgentOrchestrator.cs:85-122](file://src/AgentDock.Core/AgentOrchestrator.cs#L85-L122)

#### agentdock_wait_task

| 项目 | 说明 |
|---|---|
| 作用 | 一直等待直到任务进入终态，或达到超时 |
| 可阻塞 | 是 |
| 输入 | `taskId`、`timeoutSeconds`（默认 120） |
| 返回值 | 任务快照，含状态、结果、原始输出、工作区和分支 |
| 超时行为 | 到达超时后返回任务当前状态，可能仍非终态 |

参数会被钳制到 1–600 秒范围。实现采用轮询式循环：最多每约 150 毫秒读取一次任务状态，直到终态或超时。

**调用链路**

`AgentDockTools.WaitTaskAsync` → `AgentOrchestrator.WaitForTaskAsync` → `AgentHub.GetTask` → 根据 `IsTerminal` 判断结束。

**章节来源**
- [AgentDockTools.cs:189-210](file://src/AgentDock.Service/AgentDockTools.cs#L189-L210)
- [AgentOrchestrator.cs:124-139](file://src/AgentDock.Core/AgentOrchestrator.cs#L124-L139)

#### agentdock_report_progress

| 项目 | 说明 |
|---|---|
| 作用 | 向活动流报告当前任务进展 |
| 可阻塞 | 否 |
| 输入 | `agentId`、`taskId`、`text` |
| 返回值 | MCP 成功结果；无显式对象 |
| 异常 | `text` 为空时抛出无效操作异常 |

此工具适合在任务执行过程中持续上报工作摘要。桥层的 `bridge_progress` 会通过同名 `agentdock_report_progress` 工具转发实际进度。

**章节来源**
- [AgentDockTools.cs:212-220](file://src/AgentDock.Service/AgentDockTools.cs#L212-L220)
- [server.mjs:389-416](file://tools/bridge/server.mjs#L389-L416)

#### agentdock_complete_task

| 项目 | 说明 |
|---|---|
| 作用 | 提交非空最终总结；服务会按 `completionMode` 校验后再完成 |
| 可阻塞 | 否 |
| 输入 | `agentId`、`taskId`、`summary`、`outputsJson`、`selfCheck` |
| 返回值 | `{ id, status, result, completionMode, outputsJson, selfCheck }` |
| 异常 | `summary` 为空时报错；任务已在终态时不允许重复完成 |

**章节来源**
- [AgentDockTools.cs:222-238](file://src/AgentDock.Service/AgentDockTools.cs#L222-L238)
- [AgentOrchestrator.cs:174-199](file://src/AgentDock.Core/AgentOrchestrator.cs#L174-L199)

#### agentdock_fail_task

| 项目 | 说明 |
|---|---|
| 作用 | 明确报告任务失败 |
| 可阻塞 | 否 |
| 输入 | `agentId`、`taskId`、`error` |
| 返回值 | `{ id, status, error }` |
| 异常 | `error` 为空时报错 |

**章节来源**
- [AgentDockTools.cs:203-211](file://src/AgentDock.Service/AgentDockTools.cs#L203-L211)
- [AgentOrchestrator.cs:220-240](file://src/AgentDock.Core/AgentOrchestrator.cs#L220-L240)

#### agentdock_request_input

| 项目 | 说明 |
|---|---|
| 作用 | 当任务需要用户补充信息或决策时挂起任务 |
| 可阻塞 | 否，但会使对应任务变为“等待输入” |
| 输入 | `agentId`、`taskId`、`question` |
| 异常 | `question` 为空时报错 |

`agentdock_confirm_completion` 可与 `leaderConfirmed` 模式配合，由主 Agent 或用户在审批状态中确认任务完成。

**章节来源**
- [AgentDockTools.cs:205-211](file://src/AgentDock.Service/AgentDockTools.cs#L205-L211)
- [AgentDockTools.cs:201-208](file://src/AgentDock.Service/AgentDockTools.cs#L201-L208)
- [AgentOrchestrator.cs:141-172](file://src/AgentDock.Core/AgentOrchestrator.cs#L141-L172)
- [AgentOrchestrator.cs:201-219](file://src/AgentDock.Core/AgentOrchestrator.cs#L201-L219)

### 邮件

#### agentdock_mail_send

| 项目 | 说明 |
|---|---|
| 作用 | 投递持久邮件；收件人离线也可取，在线收到 `mail.received` 事件 |
| 可阻塞 | 否 |
| 输入 | `fromAgentId`、`toAgentId`、`subject`、`body`、`inReplyTo` |
| 返回值 | `{ id, commitSha, from, to, subject }` |
| 常见异常 | 发件人/收件人格式非法，或主题为空 |

**章节来源**
- [AgentDockTools.cs:240-263](file://src/AgentDock.Service/AgentDockTools.cs#L240-L263)
- [MailStore.cs:96-180](file://src/AgentDock.Service/MailStore.cs#L96-L180)

#### agentdock_mail_list

| 项目 | 说明 |
|---|---|
| 作用 | 读取某 Agent 的邮箱 |
| 可阻塞 | 否 |
| 输入 | `agentId`、`includeAcked`（默认 `false`） |
| 返回值 | `{ agentId, count, messages }` |

默认只返回游标之后的未读邮件；设置为 `true` 则返回全部并提交已读标记。

**章节来源**
- [AgentDockTools.cs:265-279](file://src/AgentDock.Service/AgentDockTools.cs#L265-L279)
- [MailStore.cs:182-254](file://src/AgentDock.Service/MailStore.cs#L182-L254)

#### agentdock_mail_ack

| 项目 | 说明 |
|---|---|
| 作用 | 推进邮件游标 |
| 可阻塞 | 否 |
| 输入 | `agentId`、`upToCommit`（默认最新提交） |
| 返回值 | `{ agentId, cursor, remaining }` |

确认后，默认 `agentdock_mail_list` 不再返回这些邮件。

**章节来源**
- [AgentDockTools.cs:281-295](file://src/AgentDock.Service/AgentDockTools.cs#L281-L295)

#### agentdock_mail_wait

| 项目 | 说明 |
|---|---|
| 作用 | 阻塞等待本 Agent 的邮箱收到新邮件 |
| 可阻塞 | 是 |
| 输入 | `agentId`、`timeoutSeconds`（默认 20） |
| 返回值 | `{ agentId, count, messages }` |
| 超时行为 | 没有新邮件时返回空列表 |

`timeoutSeconds` 会被钳制到 1–55 秒。它替代频繁空轮询，有助于节省 MCP token 和网络调用次数。

**章节来源**
- [AgentDockTools.cs:297-311](file://src/AgentDock.Service/AgentDockTools.cs#L297-L311)
- [MailStore.cs:256-340](file://src/AgentDock.Service/MailStore.cs#L256-L340)

### 回放与状态

#### agentdock_state

| 项目 | 说明 |
|---|---|
| 作用 | 一次性拉取 Agent、状态、任务和消息快照 |
| 可阻塞 | 否 |
| 返回值 | `{ agents, states, tasks, messages }` |

这是调试与看板最常用的轻量快照入口。它不建立长连接，但每次调用都会从 `AgentHub` 内部集合生成新数组。

**章节来源**
- [AgentDockTools.cs:128-142](file://src/AgentDock.Service/AgentDockTools.cs#L128-L142)
- [AgentHub.cs:81-82](file://src/AgentDock.Core/AgentHub.cs#L81-L82)

#### agentdock_tasks_wait

| 项目 | 说明 |
|---|---|
| 作用 | 阻塞等待派发给本 Agent 的新任务 |
| 可阻塞 | 是 |
| 输入 | `agentId`、`timeoutSeconds`（默认 20） |
| 返回值 | `{ agentId, count, tasks }` |
| 超时行为 | 没有匹配任务时返回空的 pending 列表 |

该工具在内部订阅 `task.created` 事件，并按 `AssignedAgentId` 做大小写不敏感匹配；等待完成后汇总排队、运行、等待输入和等待审批的任务。

**章节来源**
- [AgentDockTools.cs:313-329](file://src/AgentDock.Service/AgentDockTools.cs#L313-L329)
- [AgentHub.cs:29-55](file://src/AgentDock.Core/AgentHub.cs#L29-L55)

#### agentdock_call_log

| 项目 | 说明 |
|---|---|
| 作用 | 查询调用链回放记录 |
| 可阻塞 | 否 |
| 输入 | `kind`、`agentId`、`limit`（默认 50） |
| 返回值 | `{ count, entries }` |

**过滤字段**

| 字段 | 类型 | 说明 |
|---|---|---|
| `kind` | string | 支持 `task.submit`、`task.delegate`、`task.complete`、`task.fail`、`mail.send` 等 |
| `agentId` | string | 任一发起方或接收方匹配即命中 |
| `limit` | int | 取值范围为 1–200 |

若 `EventStore` 未注入，调用不会报错，而是返回 `count` 为 0 的空 `entries`。当前 `mail.send` 发送成功后会写入 `mail.send` 类型记录，并把收发双方与主题/正文截断摘要保存到 `EventStore`。

```mermaid
flowchart TD
    Start(["CallLogAsync"]) --> CheckStore{"EventStore 是否存在?"}
    CheckStore -->|"否"| Empty["返回空 entries"]
    CheckStore -->|"是"| ParseLimit["limit 钳制到 1–200"]
    ParseLimit --> Query["QueryCallLogAsync"]
    Query --> Result["返回 count 和 entries"]
    Empty --> End(["结束"])
    Result --> End
```

**图表来源**
- [AgentDockTools.cs:331-348](file://src/AgentDock.Service/AgentDockTools.cs#L331-L348)
- [MailStore.cs:150-180](file://src/AgentDock.Service/MailStore.cs#L150-L180)
- [WaitAndCallLogTests.cs:93-129](file://tests/AgentDock.Tests/WaitAndCallLogTests.cs#L93-L129)

**章节来源**
- [AgentDockTools.cs:313-348](file://src/AgentDock.Service/AgentDockTools.cs#L313-L348)

### 名称约定与 DeepSeek Harness 差异

| 场景 | 工具前缀 | 说明 |
|---|---|---|
| 直接面向 Streamable HTTP | `agentdock_*` | 工具直接实现于 `AgentDockTools` |
| DeepSeek Harness stdio 桥 | `mcp__agentdock__agentdock_*` | 由 Connector 经 `tools/call` 调用的远程 `agentdock_*` 工具 |
| DeepSeek Harness stdio 桥 | `mcp__agentdock__bridge_*` | 桥层实现的本地辅助工具 |
| 多 Agent Node 桥 | `bridge_status`、`bridge_pending_tasks`、`bridge_claim_task`、`bridge_progress`、`bridge_complete`、`bridge_fail`、`bridge_mail_*` | 用于认领任务、回报进度和结果 |

在桥层中，`agentdock_*` 通过 `callMcp("tools/call", { name: "agentdock_xxx", arguments })` 被原样转发到服务端的 `AgentDockTools`。`bridge_*` 工具则在 Node 层完成认领、路由、邮箱扫描和本地聚合后再调用对应的 `agentdock_*` 工具。

`deepseek-harness.json` 把自身注册为 `kind` 为 `harness` 的 Agent；桥层加载该清单后生成连接器，并通过周期性的 `agentdock_register` 重同步启动规格、回调地址和心跳间隔。这样即使实例重启或端口变化，也能自愈注册。

**章节来源**
- [server.mjs:124-154](file://tools/bridge/server.mjs#L124-L154)
- [server.mjs:200-240](file://tools/bridge/server.mjs#L200-L240)
- [server.mjs:300-389](file://tools/bridge/server.mjs#L300-L389)
- [deepseek-harness.json:1-33](file://tools/bridge/agents/deepseek-harness.json#L1-L33)

### 工具分组总览

| 分组 | 工具 | 底层依赖 | 可阻塞 |
|---|---|---|---|
| 身份与注册 | `agentdock_register`、`agentdock_list_agents`、`agentdock_detach`、`agentdock_heartbeat` | `AgentRegistry`、`AgentHub` | 否 |
| 任务编排 | `agentdock_create_task`、`agentdock_delegate`、`agentdock_wait_task`、`agentdock_report_progress`、`agentdock_complete_task`、`agentdock_fail_task`、`agentdock_request_input` | `AgentOrchestrator`、`AgentHub` | `wait_task` 是 |
| 邮件 | `agentdock_mail_send`、`agentdock_mail_list`、`agentdock_mail_ack`、`agentdock_mail_wait` | `MailStore`、`EventStore` | `mail_wait` 是 |
| 回放与状态 | `agentdock_state`、`agentdock_tasks_wait`、`agentdock_call_log` | `AgentHub`、`EventStore` | `tasks_wait` 是 |
| 额外工具 | `agentdock_confirm_completion`、`agentdock_send_message` | `AgentOrchestrator`、`AgentHub` | 否 |

## 调用链路分析

### 身份类链路

```mermaid
sequenceDiagram
    participant Client as "MCP 客户端"
    participant Tools as "AgentDockTools"
    participant Registry as "AgentRegistry"
    participant Hub as "AgentHub"

    Client->>Tools: "RegisterAgentAsync(...)"
    Tools->>Registry: "RegisterAsync(request)"
    Registry->>Hub: "RegisterAgent(...)"
    Hub-->>Registry: "状态已更新"
    Registry-->>Tools: "AgentInfo"
    Tools-->>Client: "toolResult"
```

**图表来源**
- [AgentDockTools.cs:23-76](file://src/AgentDock.Service/AgentDockTools.cs#L23-L76)
- [AgentRegistry.cs:68-104](file://src/AgentDock.Service/AgentRegistry.cs#L68-L104)
- [AgentHub.cs:84-117](file://src/AgentDock.Core/AgentHub.cs#L84-L117)

### 任务委派链路

```mermaid
sequenceDiagram
    participant Client as "MCP 客户端"
    participant Tools as "AgentDockTools"
    participant Orchestrator as "AgentOrchestrator"
    participant Hub as "AgentHub"
    participant Adapter as "AgentAdapter"

    Client->>Tools: "DelegateTaskAsync(...)"
    Tools->>Orchestrator: "DelegateTaskAsync"
    Orchestrator->>Hub: "CreateTask(DockTask)"
    Orchestrator->>Adapter: "ExecuteAsync(context)"
    Adapter-->>Orchestrator: "Progress / Question / Completion"
    Orchestrator-->>Tools: "子任务 ID"
    Tools-->>Client: "toolResult"
```

**图表来源**
- [AgentDockTools.cs:155-187](file://src/AgentDock.Service/AgentDockTools.cs#L155-L187)
- [AgentOrchestrator.cs:85-122](file://src/AgentDock.Core/AgentOrchestrator.cs#L85-L122)
- [AgentHub.cs:163-172](file://src/AgentDock.Core/AgentHub.cs#L163-L172)

### 任务等待算法

```mermaid
flowchart TD
    Entry(["WaitTaskAsync"]) --> Clamp["timeoutSeconds 钳制到 1–600"]
    Clamp --> Loop{"是否到达截止时间?"}
    Loop -->|"是"| ReadTask["读取任务"]
    ReadTask --> Terminal{"任务是终态或不存在?"}
    Terminal -->|"是"| ReturnTask["返回任务"]
    Terminal -->|"否"| Delay["延迟约 150 毫秒"]
    Delay --> Loop
    Loop -->|"否"| FinalRead["返回最后一次任务快照"]
```

**图表来源**
- [AgentDockTools.cs:189-210](file://src/AgentDock.Service/AgentDockTools.cs#L189-L210)
- [AgentOrchestrator.cs:124-139](file://src/AgentDock.Core/AgentOrchestrator.cs#L124-L139)

### 邮件回放链路

```mermaid
flowchart TD
    Call(["MailSendAsync"]) --> Validate["校验 Agent ID 和主题"]
    Validate --> WriteCommit["写入 git 邮箱提交"]
    WriteCommit --> Publish["广播 mail.received 事件"]
    Publish --> LogOptional{"EventStore 可用?"}
    LogOptional -->|"否"| Done(["返回邮件对象"])
    LogOptional -->|"是"| Append["追加 call log"]
    Append --> Done
```

**图表来源**
- [AgentDockTools.cs:240-263](file://src/AgentDock.Service/AgentDockTools.cs#L240-L263)
- [MailStore.cs:96-180](file://src/AgentDock.Service/MailStore.cs#L96-L180)

## 深度依赖关系

`AgentDockTools` 是 MCP 工具面的唯一公开方法入口，但它不是业务数据的主拥有者。真正的状态集中在 `AgentHub`，而 `AgentRegistry` 负责持久化 Agent 生命周期；`AgentOrchestrator` 负责工作区、状态迁移和任务策略；`MailStore` 负责 git 邮箱持久化。

```mermaid
graph LR
    Tools["AgentDockTools"]
    Reg["AgentRegistry"]
    Orche["AgentOrchestrator"]
    Hub["AgentHub"]
    Mail["MailStore"]
    Events["EventStore"]
    Sec["LocalSecurity"]

    Tools --> Reg
    Tools --> Orche
    Tools --> Hub
    Tools --> Mail
    Reg --> Orche
    Reg --> Hub
    Reg --> Sec
    Orche --> Hub
    Mail --> Hub
    Mail --> Events
```

**图表来源**
- [AgentDockTools.cs:6-17](file://src/AgentDock.Service/AgentDockTools.cs#L6-L17)
- [AgentRegistry.cs:1-25](file://src/AgentDock.Service/AgentRegistry.cs#L1-L25)
- [AgentOrchestrator.cs:1-15](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L15)
- [MailStore.cs:40-66](file://src/AgentDock.Service/MailStore.cs#L40-L66)
- [Program.cs:35-53](file://src/AgentDock.Service/Program.cs#L35-L53)

**章节来源**
- [AgentDockTools.cs:6-17](file://src/AgentDock.Service/AgentDockTools.cs#L6-L17)
- [Program.cs:35-73](file://src/AgentDock.Service/Program.cs#L35-L73)

## 性能与阻塞特性

| 特性 | 影响 |
|---|---|
| `Stateless = true` | 每次调用独立路由，不建议在单次高延迟 RPC 外长时间维持 MCP 会话 |
| `agentdock_wait_task` | 轮询时间约 150 毫秒，上限 600 秒 |
| `agentdock_mail_wait` | 最长 55 秒 |
| `agentdock_tasks_wait` | 最长 55 秒 |
| `agentdock_call_log.limit` | 1–200，过大请求会返回受限条数 |
| `agentdock_state` | 每次都重新遍历 Agent、状态、任务和消息集合 |
| `MailStore` | 写入走单锁和 git plumbing，避免多写冲突 |
| `AgentRegistry` | 用并发字典加细粒度写锁 |

建议优先使用长轮询工具代替高频空轮询；对批量回放应限制 `limit`；对长时间任务不要用 HTTP 调用级别超时覆盖 `timeoutSeconds`。

## curl 示例

下面说明如何通过 `POST /mcp` 获取工具清单并执行 `agentdock_list_agents`。由于 Streamable HTTP 的具体 MCP 帧布局依赖协议版本，调用时应先观察服务返回，再把工具名和参数放进正确的 MCP payload。

```text
curl --location --request POST 'http://127.0.0.1:18765/mcp' \
     --header 'Content-Type: application/json' \
     --data '{
       "jsonrpc": "2.0",
       "id": 1,
       "method": "tools/list",
       "params": {}
     }'
```

拿到工具清单后，用其中的 `agentdock_list_agents` 作为方法名调用：

```text
curl --location --request POST 'http://127.0.0.1:18765/mcp' \
     --header 'Content-Type: application/json' \
     --data '{
       "jsonrpc": "2.0",
       "id": 2,
       "method": "tools/call",
       "params": {
         "name": "agentdock_list_agents",
         "arguments": {}
       }
     }'
```

如果需要通过桥层，则使用 `mcp__agentdock__agentdock_list_agents`；如果需要桥层代理认领，则使用 `mcp__agentdock__bridge_claim_task`。

**章节来源**
- [Program.cs:68-73](file://src/AgentDock.Service/Program.cs#L68-L73)
- [Program.cs:189-189](file://src/AgentDock.Service/Program.cs#L189-L189)
- [server.mjs:548-602](file://tools/bridge/server.mjs#L548-L602)

## 常见问题处理

| 问题 | 可能原因 | 处理方式 |
|---|---|---|
| 超时 | 客户端 HTTP 超时过短，或被桥层调用超时限制 | 检查 `wait_task` 的 `timeoutSeconds`、`mail_wait` 的 55 秒上限以及 Connector 中的默认超时 |
| 无效工具名 | 工具名拼写错误或选择了错误的桥模式 | 先调 `tools/list` 或在 `mcp__agentdock__` 前缀下查找 |
| 未授权 | 中间服务拦截了请求，或未传合法令牌 | `Program.cs` 中的安全中间件会返回 401；Connector 会从令牌文件读取并注入 `X-AgentDock-Token` |
| 任务不存在 | 委派使用了错误的父任务，或 `wait_task` 读到已回收引用 | 先用 `agentdock_state` 确认 `tasks`，再重试 |
| Token 文件缺失或过期 | Connector 使用 `AGENTDOCK_TOKEN_PATH`，默认为 `AppData\Local\AgentDock\service-token` | 确保服务启动时能读取该文件；Bridge 会周期性尝试重新注册 |
| `call_log` 为空 | `EventStore` 未注入，或没有相关调用 | 返回空 `entries`；发送任务、委派、完成、失败和发邮件会产生记录 |
| 工具描述不一致 | `Description` 描述了新增字段，但 schema 没有更新 | 修改方法时必须同步维护 `[Description]`，保证 MCP schema 与文档一致 |

`Program.cs` 中设置了本地安全校验，未授权请求直接返回 401 及错误 JSON。Connector 通过静态安全比较和令牌文件读取访问服务，因此令牌权限不足也会体现在 HTTP 返回码上。

**章节来源**
- [Program.cs:75-87](file://src/AgentDock.Service/Program.cs#L75-L87)
- [index.mjs:21-65](file://connector/index.mjs#L21-L65)
- [index.mjs:67-103](file://connector/index.mjs#L67-L103)
- [AgentDockTools.cs:331-348](file://src/AgentDock.Service/AgentDockTools.cs#L331-L348)

## 结论

`AgentDockTools` 把 AgentDock 的身份、任务、邮件和回放能力收敛为统一的 MCP 工具组。Streamable HTTP 的无状态设计让每次工具调用都独立路由，有利于可靠性；但客户端必须在会话层面缓存工具元数据，并在需要时正确处理令牌、任务 ID 与 Agent 上下文。

使用时应记住以下关键点：

1. 入口是 `POST /mcp`。
2. `Stateless = true` 表示无状态连接，每次调用独立路由。
3. 工具名由 `[McpServerTool(Name = "...")]` 决定，`agentdock_*` 表示原生服务工具。
4. DeepSeek Harness 的 `mcp__agentdock__agentdock_*` 是桥转发，`mcp__agentdock__bridge_*` 是桥的本地辅助工具。
5. `wait_task`、`mail_wait`、`tasks_wait` 可以阻塞，其他工具不阻塞。
6. `agentdock_call_log` 支持 `kind`、`agentId` 和 1–200 的 `limit`。
7. 新增参数时，务必同步更新方法的描述字符串，确保 schema 与实际文档保持一致。

**章节来源**
- [Program.cs:68-73](file://src/AgentDock.Service/Program.cs#L68-L73)
- [AgentDockTools.cs:18-348](file://src/AgentDock.Service/AgentDockTools.cs#L18-L348)
- [server.mjs:548-602](file://tools/bridge/server.mjs#L548-L602)