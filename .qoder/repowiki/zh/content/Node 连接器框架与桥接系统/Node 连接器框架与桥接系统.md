# Node 连接器框架与桥接系统

<cite>
**本文引用的文件**
- [connector/index.mjs](file://connector/index.mjs)
- [connector/package.json](file://connector/package.json)
- [connector/selftest.mjs](file://connector/selftest.mjs)
- [connector/adapters/runner.mjs](file://connector/adapters/runner.mjs)
- [connector/adapters/manual-inbox.mjs](file://connector/adapters/manual-inbox.mjs)
- [connector/adapters/codex.mjs](file://connector/adapters/codex.mjs)
- [connector/vendor-icon.mjs](file://connector/vendor-icon.mjs)
- [tools/bridge/server.mjs](file://tools/bridge/server.mjs)
- [tools/README.md](file://tools/README.md)
- [dsh/agentdock-mcp-bundle/package.json](file://dsh/agentdock-mcp-bundle/package.json)
- [dsh/agentdock-mcp-bundle/cordis.patch.yml](file://dsh/agentdock-mcp-bundle/cordis.patch.yml)
- [docs/AGENT_CONNECTOR_GUIDE.md](file://docs/AGENT_CONNECTOR_GUIDE.md)
- [docs/connector-manifest.schema.json](file://docs/connector-manifest.schema.json)
- [docs/examples/agentdock.connector.json](file://docs/examples/agentdock.connector.json)
- [docs/examples/offline-launch.json](file://docs/examples/offline-launch.json)
- [docs/examples/registration-request.json](file://docs/examples/registration-request.json)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [详细组件分析](#详细组件分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能与边界](#性能与边界)
8. [故障排查指南](#故障排查指南)
9. [最小样板实现](#最小样板实现)
10. [结论](#结论)

## 引言

本仓库把“AgentDock 本地调度服务”与多种宿主 Agent 之间的协议差异收敛到一条可复用的连接链路中：`connector/` 是通用运行时，提供注册、心跳、任务回调、离线 worker 和 MCP 转发；`tools/bridge/` 用 magpie 式设计让多个 Agent 共享 `server.mjs`，只新增 JSON 配置；`dsh/agentdock-mcp-bundle/` 把 DeepSeek Harness 集成到同一链条。

对于不具备 Node.js 背景的读者，可以把这套体系理解成三层：

- **塔台层（AgentDock 服务）**：保存 Agent 注册记录、分配工作区、派发任务、收进度与完成总结。
- **连接器层**：一个长驻 Node 进程，向塔台注册自己，接收任务并委托给具体适配器。
- **适配器层**：真正执行命令行、收件箱文件或外部 CLI，并向连接器事件流报告结果。

## 项目结构

整体职责分为四块：

| 层次 | 关键位置 | 主要职责 |
|---|---|---|
| 连接器运行时 | [connector/index.mjs](file://connector/index.mjs) | Agent 生命周期、服务令牌、HTTP 回环验证、心跳、MCP 转发、worker 协议 |
| 内置适配器 | [connector/adapters/runner.mjs](file://connector/adapters/runner.mjs)、[connector/adapters/manual-inbox.mjs](file://connector/adapters/manual-inbox.mjs)、[connector/adapters/codex.mjs](file://connector/adapters/codex.mjs) | 命令子进程、收件箱落盘、Codex CLI 约定交互 |
| 图标工具 | [connector/vendor-icon.mjs](file://connector/vendor-icon.mjs)、[connector/vendor-icon.ps1](file://connector/vendor-icon.ps1) | 从本机安装项或 exe 提取真实图标并缓存 PNG |
| Bridge 多 Agent 控制器 | [tools/bridge/server.mjs](file://tools/bridge/server.mjs) | 加载 `agents/*.json`、启动多个连接器、路由认领任务、封装本地 MCP 工具 |
| 宿主打包 | [dsh/agentdock-mcp-bundle/package.json](file://dsh/agentdock-mcp-bundle/package.json)、[dsh/agentdock-mcp-bundle/cordis.patch.yml](file://dsh/agentdock-mcp-bundle/cordis.patch.yml) | 声明 patch 入口、stdio stdio MCP 客户端及启动参数 |

```mermaid
graph TB
    Service["AgentDock Service<br/>注册、心跳、任务派发"]
    ConnectorIndex["connector/index.mjs<br/>AgentDockConnector"]
    RunnerAdapter["connector/adapters/runner.mjs"]
    InboxAdapter["connector/adapters/manual-inbox.mjs"]
    CodexAdapter["connector/adapters/codex.mjs"]
    IconUtil["connector/vendor-icon.mjs"]
    BridgeServer["tools/bridge/server.mjs"]
    DSHBundle["dsh/agentdock-mcp-bundle/cordis.patch.yml"]
    InboxDir["tasks-inbox/<agentId>/*.json"]

    DSHBundle --> BridgeServer
    BridgeServer --> ConnectorIndex
    BridgeServer --> RunnerAdapter
    BridgeServer --> InboxAdapter
    BridgeServer --> CodexAdapter
    ConnectorIndex --> Service
    RunnerAdapter --> InboxDir
    InboxAdapter --> InboxDir
    IconUtil --> Service
```

**图表来源**
- [connector/index.mjs:201-400](file://connector/index.mjs#L201-L400)
- [tools/bridge/server.mjs:1-200](file://tools/bridge/server.mjs#L1-L200)
- [connector/adapters/runner.mjs:1-79](file://connector/adapters/runner.mjs#L1-L79)
- [connector/adapters/manual-inbox.mjs:1-32](file://connector/adapters/manual-inbox.mjs#L1-L32)
- [connector/adapters/codex.mjs:1-125](file://connector/adapters/codex.mjs#L1-L125)
- [connector/vendor-icon.mjs:1-136](file://connector/vendor-icon.mjs#L1-L136)

**本节源**
- [connector/index.mjs:1-200](file://connector/index.mjs#L1-L200)
- [connector/package.json:1-14](file://connector/package.json#L1-L14)
- [tools/README.md:1-26](file://tools/README.md#L1-L26)

## 核心组件

### connector/index.mjs 导出边界

该模块既是 Node 程序内部使用的对象模型，也是 bridge 的公共入口。

| 名称 | 可见性 | 作用 |
|---|---|---|
| `isLoopbackUrl` | 导出函数 | 校验 URL 是否为允许协议的回环地址 |
| `defaultTokenPath` | 导出函数 | 返回 `%LOCALAPPDATA%\\AgentDock\\service-token` |
| `parseSseMessages` | 导出函数 | 解析 `/mcp` SSE 事件的 data 行 |
| `AgentDockConnector` | 导出类 | 构造函数、生命周期、任务处理、状态查询 |
| `textResult` | 导出函数 | 构造 MCP text result 文本结果 |
| `runStdioMcpServer` | 导出函数 | stdio JSON-RPC MCP 服务器与工具表合并 |
| `runWorker` | 导出函数 | 从 stdin 读取 `RemoteTaskPayload` 后驱动适配器 |

`AgentDockConnector` 构造参数的典型语义如下：

| 参数 | 默认值 | 约束与行为 |
|---|---|---|
| `agent.id` | 必填 | 不存在时直接抛错 |
| `adapter.execute` | 必填 | 必须为函数，否则会抛出错误 |
| `tokenPath` | `defaultTokenPath()` | 用于每次请求前刷新 `X-AgentDock-Token` |
| `serviceBaseUrl` | `http://127.0.0.1:18765` | 末尾斜杠被规范化 |
| `callbackPath` | `/agentdock/tasks` | 仅按路径匹配回调请求 |
| `heartbeatSeconds` | `30` | 限制在 5–300 秒 |
| `executionTimeoutSeconds` | `1800` | 限制在 30–86400 秒 |
| `launchSpec` | `null` | 保存到后端，用作离线唤醒规格 |
| `version` | `0.1.0` | 随注册与 status 上报 |
| `logger` | `() => {}` | 失败不会中断正常流程 |

**本节源**
- [connector/index.mjs:1-200](file://connector/index.mjs#L1-L200)

### manifest 与 schema 边界

`docs/connector-manifest.schema.json` 要求顶层字段包括 `schemaVersion`、`agent`、`capabilities`、`connection`，且禁用额外属性。`schemaVersion` 当前使用字面常量 `1`，因此新的 manifest 必须显式写入该值。

| 类别 | 关键字段 | 规则 |
|---|---|---|
| agent | `id`、`displayName`、`kind`、`version` | id 必须小写开头，长度与字符集受模式限制 |
| agent.iconKeywords | 字符串数组 | 至少一项，用于定位本机已安装 exe |
| callback | `url` 必填 | `heartbeatSeconds` 范围 5–300；`executionTimeoutSeconds` 范围 30–86400 |
| launch | `command` 必填 | `mode` 目前枚举为 `stdin-json` |
| connection | 见 oneOf | 支持 MCP HTTP/stdio、http、websocket、cli、sdk、ui-automation |
| metadata | 自由扩展 | Bridge 将 `iconKeywords` 等元数据透传给适配器与注册过程 |

`docs/examples/agentdock.connector.json` 展示完整的 manifest 视图；`docs/examples/offline-launch.json` 重点展示无回调的离线启动规格；`docs/examples/registration-request.json` 对应运行时注册的 JSON 外形。

**本节源**
- [docs/connector-manifest.schema.json:1-224](file://docs/connector-manifest.schema.json#L1-L224)
- [docs/examples/agentdock.connector.json:1-55](file://docs/examples/agentdock.connector.json#L1-L55)
- [docs/examples/offline-launch.json:1-25](file://docs/examples/offline-launch.json#L1-L25)
- [docs/examples/registration-request.json:1-21](file://docs/examples/registration-request.json#L1-L21)

## 架构总览

连接器运行时承担了 Bridge 和自定义 adapter 的共同契约。

```mermaid
sequenceDiagram
    participant Host as "宿主或 Bridge"
    participant Index as "connector/index.mjs"
    participant Adapter as "适配器 execute"
    participant Service as "AgentDock Service"
    participant Inbox as "inbox 磁盘文件"

    Host->>Index: start()
    Index->>Service: POST /api/agents
    Service-->>Index: 注册成功
    Index->>Index: 启动本地回调 HTTP 服务器
    Index->>Service: 定期 POST 心跳

    Service->>Index: POST /agentdock/tasks
    Index->>Index: 校验 taskId、agentId、回环 URL
    alt runner 或 codex
        Index->>Adapter: * 迭代输出 progress/completed/failed
        Adapter-->>Service: progress/complete/failure
    else manual-inbox
        Index->>Inbox: 写入 taskId.json
        Inbox-->>Host: 由宿主认领桥接 task
        Host->>Index: claimTask(taskId)
        Index->>Adapter: 可选 claimTask 钩子
    end

    Index->>Service: 提交完成摘要或失败原因
    Host->>Index: runWorker 模式读入 RemoteTaskPayload
    Index->>Adapter: 通过事件流输出结果
```

**图表来源**
- [connector/index.mjs:201-400](file://connector/index.mjs#L201-L400)
- [connector/index.mjs:450-690](file://connector/index.mjs#L450-L690)
- [connector/adapters/manual-inbox.mjs:1-32](file://connector/adapters/manual-inbox.mjs#L1-L32)
- [tools/bridge/server.mjs:375-625](file://tools/bridge/server.mjs#L375-L625)

## 详细组件分析

### 连接器运行时：RegisterAsync、HeartbeatAsync、OnTaskAsync、DisconnectAsync 语义

运行时没有用同名方法暴露这些概念，而是将它们组织成内部流程。下表说明代码行为与文档目标的对应关系。

| 后端约定 | 运行时实现位置 | 实际行为 |
|---|---|---|
| RegisterAsync | `_start()` → `_registerOrHeartbeat()` → `_register()` | 创建本地回环回调服务器后注册 `/api/agents`，并把 `launch` 规格一起提交 |
| HeartbeatAsync | `_maintain()` → `_registerOrHeartbeat()` → `_heartbeat()` | 每 `heartbeatSeconds` 调用一次 `/api/agents/:id/heartbeat` |
| OnTaskAsync | `_handleCallback()` → `_validateTask()` → `_executeTask()` | 校验任务字段、运行适配器并投递 progress/complete/failure |
| DisconnectAsync | `_stop()` | 调用 `/api/agents/:id/detach`，关闭定时器、中止任务和 HTTP 服务器 |

`_registerOrHeartbeat()` 先尝试心跳；如果心跳失败则降级重新注册。这个顺序使服务短暂不可用时能够自愈，也保证回调 URL 始终指向存活实例。

任务到达回调时的保护逻辑非常重要：

1. 方法必须是 `POST`，URL 精确匹配 `callbackPath`。
2. `taskId`、`agentId`、`prompt`、`repositoryPath`、`workspacePath`、`branchName`、`serviceBaseUrl`、`mcpEndpoint`、`progressUrl`、`completeUrl`、`failureUrl` 必须存在且为非空字符串。
3. 任务的 `agentId` 必须等于连接器初始化时传入的 `agent.id`。
4. `serviceBaseUrl`、`mcpEndpoint`、`progressUrl`、`completeUrl`、`failureUrl` 必须全部通过 `isLoopbackUrl`。
5. 回调体大小超过 `MAX_CALLBACK_BODY_BYTES` 会立即抛出“回调负载过大”。

执行阶段的关键点是：只要适配器输出 `completed` 或 `failed` 事件，任务即进入终态；如果生成器提前结束而没有终端事件，任务会被视为“等待宿主会话回报”，状态回到 `pending`。这一点正是手动收件箱、GUI 代理和离线 worker 的协作基础。

```mermaid
flowchart TD
    Start(["收到 POST /agentdock/tasks"]) --> CheckMethod["校验方法和路径"]
    CheckMethod --> Body{"任务载荷是对象？"}
    Body -->|否| ReturnInvalid["返回缺失字段错误"]
    Body -->|是| CheckFields["校验必填字符串字段"]
    CheckFields --> CheckAgent{"agentId 匹配？"}
    CheckAgent -->|否| ReturnMismatch["返回 agentId 不匹配"]
    CheckAgent -->|是| ValidateUrls["逐个检查回环 URL"]
    ValidateUrls --> Exec["进入 _executeTask"]
    Exec --> Stream["迭代 adapter.execute 事件流"]
    Stream --> IsProgress{"type = progress？"}
    IsProgress -->|是| PostProgress["发送 progress"]
    IsProgress -->|否| IsCompleted{"type = completed？"}
    IsCompleted -->|是| PostComplete["发送完成摘要"]
    IsCompleted -->|否| IsFailed{"type = failed/error？"}
    IsFailed -->|是| PostFailure["发送失败原因"]
    IsFailed -->|否| EndStream["生成器结束但非终端"]
    PostProgress --> Stream
    PostComplete --> Done(["任务完成"])
    PostFailure --> Done
    EndStream --> Pending(["任务保持 pending"])
```

**图表来源**
- [connector/index.mjs:450-690](file://connector/index.mjs#L450-L690)

**本节源**
- [connector/index.mjs:201-400](file://connector/index.mjs#L201-L400)
- [connector/index.mjs:450-690](file://connector/index.mjs#L450-L690)
- [docs/AGENT_CONNECTOR_GUIDE.md:120-200](file://docs/AGENT_CONNECTOR_GUIDE.md#L120-L200)

### offline worker 协议与 bridge 中的 taskId 路由

`runWorker({ connector })` 是离线唤醒通道：它一次性读完 `process.stdin`，解析为 JSON，用 `executionTimeoutSeconds` 作为信号超时，把适配器事件逐行以 JSON 字符串打印到标准输出。若整个执行抛出异常，则以 `failed` 事件退出并将进程码设为 1。

Bridge 在执行 `createConnector(spec)` 时为每个 agent 注入：

```json
{
  "command": "node",
  "args": ["<server.mjs>", "--worker", "--agent", "<agentId>"],
  "mode": "stdin-json"
}
```

因此后端可以再次拉起同一个 bridge，把相同的任务载荷交给相同适配器。多 agent 场景下，bridge 还会维护 `claimedRoute`，把已经认领的任务映射到其实际所属 agent：

- 调用 `bridge_claim_task` 时优先调用具体 connector 的内存 `claimTask`，再尝试落盘认领。
- 成功后把 `taskId` 加入 `claimedRoute`。
- 回报进度、完成或失败时，`routeFor(taskId, agentId)` 按“显式 agentId → 认领历史 → primary connector”选择目标。

如果宿主会话认领任务时未携带 `taskId`，或者清理了内存映射，回报可能退回到 primary agent。因此，跨 worker 或多 agent 流程应始终尽量显式传递 `taskId`；`bridge_progress`、`bridge_complete`、`bridge_fail` 都接受可选 `agentId` 配合此映射。

**本节源**
- [connector/index.mjs:650-690](file://connector/index.mjs#L650-L690)
- [tools/bridge/server.mjs:260-340](file://tools/bridge/server.mjs#L260-L340)
- [tools/bridge/server.mjs:375-480](file://tools/bridge/server.mjs#L375-L480)

### runner.mjs：命令、工作目录、标准 I/O 截断与时序

`createRunnerAdapter` 的职责是把一个 shell 命令转换为适配器事件流。

| 字段 | 处理规则 |
|---|---|
| `command` | 必须是非空数组，否则构造时抛错 |
| `timeoutMs` | 默认 30 分钟；不是 `executorTimeoutSeconds`，而是命令级超时 |
| `cwd` | 来自 `payload.workspacePath` |
| `stdin` | `"ignore"`，不向子进程写入任务 |
| `stdout` / `stderr` | 管道读取，各自截断到 `256 KiB` |
| `windowsHide` | 设置为 true |
| 环境变量 | 传播 `AGENTDOCK_*` 系列任务信息 |
| 取消 | 监听外部 `AbortSignal` 并 `kill` 子进程 |
| 超时 | 创建计时器并在 close/error 后清理 |

命令完成后按以下顺序判定结果：

1. 如果 `signal` 已 abort，报告“执行超时或被取消”。
2. 否则判断子进程 error 或退出码是否不为 0；此时取截断后的 stderr，最后回退为退出码消息。
3. 将 stdout 按回车分割，去空行，取最后一行作为“完成总结”。
4. 如果没有有效总结，报告“没有输出非空的完成总结”。
5. 最终截取最长 4000 个字符的 summary 上报。

注意这里的细节：`command` 用 `spawn(command[0], command.slice(1))` 展开；`workingDirectory` 来自 workspace，而不是 adapter 配置；`stdin` 未被使用，所以 stdin-json worker 无法直接通过管道输入任务——真正的 `RemoteTaskPayload` 是通过环境变量和环境变量透传的服务基地址、MCP endpoint 等信息。

**本节源**
- [connector/adapters/runner.mjs:1-79](file://connector/adapters/runner.mjs#L1-L79)

### manual-inbox.mjs：任务落盘、认领与回收

`createManualInboxAdapter` 实现了最适合人工确认场景的最小协议：

1. `execute(payload)` 会递归创建 inbox 目录。
2. 把 payload 加上 `receivedAt` 和初始 `claimed: false` 写成 `<inboxDir>/<taskId>.json`。
3. 返回 progress 事件，提示任务已进入待认领状态。
4. `claimTask(taskId)` 必须被宿主或 bridge 调用后才会标记 `claimed: true` 并写入 `claimedAt`。

Bridge 对收件箱做两件事：

- `scanInbox(spec)` 扫描 `<INBOX_ROOT>/<agentId>/*.json`，跳过已认领文件和坏 JSON。
- `claimInboxTask(spec, taskId)` 读取文件、标记 claimed，并用 `fs/promises.writeFile` 覆盖持久化。

这里有一个需要注意的实现差异：`readFile` 与 `writeFile` 的 `path` 参数来源不同，前者使用 `fileFor(taskId)`，后者直接使用局部变量 `file`。即使两者理论上等价，生产使用中建议统一为 `path.join(spec.inboxDir, taskId + ".json")`，避免重复计算带来的拼写漂移。

回收方面，当前实现没有定时删除逻辑。任务文件会一直保留，直到被宿主会话或删除。这符合“邮件式持久归档”的预期，但若 inbox 长期增长，应由宿主会话定期迁移或清理已认领记录。

**本节源**
- [connector/adapters/manual-inbox.mjs:1-32](file://connector/adapters/manual-inbox.mjs#L1-L32)
- [tools/bridge/server.mjs:200-240](file://tools/bridge/server.mjs#L200-L240)

### codex.mjs：约定式交互边界

Codex 适配器是一个约定驱动的 CLI 适配示例。它并不实现通用的 request-response，而是按下列契约与进程约定：

1. 查找 `executable`：依次读 `CODEX_EXECUTABLE`、`CODEX_APP_RUNTIME_CLI_PATH`，最后回退 `codex`。
2. 拼接 `exec --ephemeral --json -s workspace-write --cd <workspace>`。
3. 写入 approval policy 和 `mcp_servers.agentdock_direct` 配置。
4. 把增强后的 prompt 追加为最后一个位置参数。
5. 设置 `AGENTDOCK_TOKEN`，并尽可能复用 `.codex` 用户目录。
6. 只监听 stdout 的 JSON 行和 stderr。
7. 从 `item.completed` + `item.type === "agent_message"` 提取最终总结。
8. 失败情形包含：取消、非 0 退出码、stderr、以及完全没有最终摘要。

这意味着 Codex 任务必须以 agent_message 结尾，并通过 `--json` 输出结构化内容；中间的命令执行聚合结果会进入运行时 logger，而不是主任务摘要。这种“结构化输出 + 最后一行摘要”的设计适合需要同时保留机器可读事件和人类可读结论的场景。

**本节源**
- [connector/adapters/codex.mjs:1-125](file://connector/adapters/codex.mjs#L1-L125)

### vendor-icon.mjs：卸载表、开始菜单、SHDefExtractIcon 与字母头像回退

该模块的目标是只使用目标软件自身的真实图标，禁止手绘或生成。对外暴露三个能力：

| 函数 | 输入 | 输出 |
|---|---|---|
| `agentIconsDirectory` | 无 | `%LOCALAPPDATA%\\AgentDock\\icons` |
| `iconFileUrl` | 本地路径 | 标准化的 `file:///` 绝对 URL |
| `extractVendorIcon` | `agentId`、`keywords`、`force`、`logger` | PNG 路径或 `null` |
| `extractExeIcon` | `agentId`、`exePath`、`iconIndex`、`force`、`logger` | PNG 路径或 `null` |

`extractVendorIcon` 的流程如下：

```mermaid
flowchart TD
    Validate["校验 agentId 合法"] --> Keywords["拼接关键词并过滤空值"]
    Keywords --> Ready{"keywords 是否存在？"}
    Ready -->|否| FallbackNull["返回 null<br/>UI 回退字母头像"]
    Ready -->|是| Mkdir["创建 icons 目录"]
    Mkdir --> CacheCheck{"PNG 存在且不超过 7 天？"}
    CacheCheck -->|是| ServeCache["直接返回缓存 PNG"]
    CacheCheck -->|否| PowerShell["启动 PowerShell 提取脚本"]
    PowerShell --> Timeout{"30 秒内完成？"}
    Timeout -->|否| FailTimeout["记录 timeout 失败"]
    Timeout -->|是| TryPwsh{"pwsh.exe 可用？"}
    TryPwsh -->|否| TryPowerShell["回退 powershell.exe"]
    TryPowerShell --> Success{"退出码 0 且 PNG 存在？"}
    Success -->|是| LogSource["记录 source 并返回 PNG"]
    Success -->|否| LogNotFound["记录未找到或错误"]
    LogNotFound --> FallbackNull
```

**图表来源**
- [connector/vendor-icon.mjs:1-136](file://connector/vendor-icon.mjs#L1-L136)

关键行为包括：

- `agentId` 必须匹配 `/^[a-z0-9._-]+$/i`，否则构造期抛错。
- `keywords` 为空时直接返回 `null`，不调用 PowerShell。
- 缓存周期为 7 天，允许传入 `force: true` 强制重提取。
- 优先 `pwsh.exe`；`ENOENT` 时回退到 `powershell.exe`。
- PowerShell 脚本执行有 30 秒超时。
- 脚本退出码非 0 表示没有找到候选图标，不需要切换到另一外壳重试。
- 提取成功后，桥接端会将其转为 `file:///` URL；完全失败则由上层 UI 回退字母头像。

Bridge 中的 `resolveAgentIcon` 还支持 `metadata.iconUrl` 显式覆盖：如果是 exe，则走 `extractExeIcon`；其他 http(s)/file 地址直接返回；未指定时退回 `iconKeywords` 自动提取。

**本节源**
- [connector/vendor-icon.mjs:1-136](file://connector/vendor-icon.mjs#L1-L136)
- [tools/bridge/server.mjs:90-145](file://tools/bridge/server.mjs#L90-L145)

### tools/bridge/server.mjs：--daemon、--connector、--worker、--agent 四种模式

`server.mjs` 是本项目的通用 Bridge 实现。它的核心哲学是：所有 Agent 共用同一份代码，差异只在 `agents/*.json`。

| 参数 | 生效范围 | 行为 |
|---|---|---|
| `--daemon` | 全局 | stdin 关闭后不停止 connector 的心跳和注册 |
| `--connector` | 全局 | 不开启本地 bridge 功能，只启动 connector |
| `--worker` | 全局 | 不注册 connector，仅以 worker 模式消费 stdin 载荷 |
| `--agent <agentId>` | 紧随 worker | 挑选指定 agent；缺省时取第一个 |

除全局模式外，它还响应多个环境变量：

| 环境变量 | 默认值 | 说明 |
|---|---|---|
| `AGENTDOCK_AGENTS` | 空 | 逗号分隔，过滤只加载哪些 agent |
| `AGENTDOCK_BRIDGE_DIR` | 脚本所在目录 | Bridge 根目录 |
| `AGENTDOCK_INBOX` | `<BRIDGE_DIR>/tasks-inbox` | 手动收件箱根目录 |
| `AGENTDOCK_SERVICE_BASE_URL` | `http://127.0.0.1:18765` | 服务地址 |
| `AGENTDOCK_BRIDGE_DEBUG` | 空 | 值为 `1` 时写入调试日志 |
| `AGENTDOCK_DISABLE_REGISTRATION` | 空 | 值为 `1` 时关闭自动注册 |

#### agents/*.json 配置驱动

`loadAgentSpecs()` 会：

1. 列出 `AGENTS_DIR` 下的文件。
2. 逐一解析 `.json`。
3. 跳过缺少 `agent.id` 的文件。
4. 应用 `AGENTDOCK_AGENTS` 过滤。
5. 补全 `avatarGlyph`、`accentHex`、`capabilities`、`callbackUrl`、`callbackPath` 和 `inboxDir`。
6. 调用 `resolveAgentIcon` 解析头像。
7. 若最终没有可用 spec 则抛错。

`adapterFor(spec)` 按 `connection.type` 分派：

- `runner`：需要从 `connection.runner.command` 取命令，否则抛错。
- `codex`：直接创建 Codex 适配器。
- 其他或未配置：回退到 `manual-inbox`。

`createConnector(spec)` 会把 spec 转换成 `AgentDockConnector`，并附带 `launchSpec`。这个 launchSpec 会让服务端下次仍能以 `--worker --agent <agentId>` 方式重启当前 bridge，形成闭环。

#### MCP tool 转发与桥接收件箱分配

Bridge 启动 composite connector，并为本地 MCP server 注册一组 `bridge_*` 工具。同时，所有非本地工具会原样转交给底层 `connector.callMcp("tools/call", ...)`。

| 工具名 | 参数 | 作用 |
|---|---|---|
| `bridge_status` | 无 | 显示桥、connector、服务 Agent 列表 |
| `bridge_pending_tasks` | 可选 `agentId` | 合并内存待办和磁盘收件箱 |
| `bridge_claim_task` | `taskId`、可选 `agentId` | 认领任务，返回完整载荷 |
| `bridge_progress` | `taskId`、`text`、可选 `agentId` | 转发到 `agentdock_report_progress` |
| `bridge_complete` | `taskId`、`summary`、可选 `agentId` | 转发到 `agentdock_complete_task` |
| `bridge_fail` | `taskId`、`error`、可选 `agentId` | 转发到 `agentdock_fail_task` |
| `bridge_mail_send/list/ack` | 邮件相关参数 | 转发到 `agentdock_mail_*` |

`routeFor(taskId, agentId)` 负责认领后的自动路由。`bridge_complete` 和 `bridge_fail` 使用 `null` 作为 requestId 进行异步转发，因此它们不应阻塞调用方过长时间；其网络超时分 15 秒至 30 秒不等。

```mermaid
sequenceDiagram
    participant Caller as "MCP 调用方"
    participant Bridge as "tools/bridge/server.mjs"
    participant Composite as "复合 connector"
    participant Local as "bridge_* 本地工具"
    participant Runtime as "connector/index.mjs"
    participant Service as "AgentDock Service"

    Caller->>Bridge: tools/call bridge_claim_task
    Bridge->>Composite: claimTask(agentId, taskId)
    Composite->>Runtime: 内存 claimTask
    Composite->>Composite: claimInboxTask 持久化
    Composite-->>Bridge: 认领结果
    Bridge-->>Caller: bridge_claim_task result

    Caller->>Bridge: tools/call bridge_complete
    Bridge->>Composite: routeFor(taskId, agentId)
    Composite->>Runtime: callMcp tools/call agentdock_complete_task
    Runtime->>Service: POST completeUrl
    Service-->>Runtime: 完成任务
```

**图表来源**
- [tools/bridge/server.mjs:375-625](file://tools/bridge/server.mjs#L375-L625)
- [connector/index.mjs:275-315](file://connector/index.mjs#L275-L315)
- [connector/index.mjs:600-650](file://connector/index.mjs#L600-L650)

**本节源**
- [tools/bridge/server.mjs:1-200](file://tools/bridge/server.mjs#L1-L200)
- [tools/bridge/server.mjs:200-375](file://tools/bridge/server.mjs#L200-L375)
- [tools/bridge/server.mjs:375-625](file://tools/bridge/server.mjs#L375-L625)

### dsh/agentdock-mcp-bundle：插件重载、stdio 环境变量脱敏与命名

DeepSeek Harness 的集成入口是 `package.json` 的 `dsh.bundle.patch`，指向 `cordis.patch.yml`。patch 的核心是插入一个名为 `agentdock-mcp` 的 stdio MCP 客户端：

| 字段 | 值 |
|---|---|
| `name` | `@deepseek-ai/dsh-mcp-client` |
| `config.serverName` | `agentdock` |
| `config.transport` | `stdio` |
| `config.command` | `node` |
| `config.args` | 完整路径指向 `tools/bridge/server.mjs` |
| `config.cwd` | `tools/bridge` |
| `config.env.AGENTDOCK_AGENTS` | `dsh-agentdock` |
| `failOnStartupError` | `true` |
| `startupTimeoutMs` | `30000` |

`package.json` 还定义 name、版本、exports、files 和 dsh bundle patch 指向，因此包管理器只需复制 `cordis.patch.yml`、locale、docs 和 icon.svg，而不打包源码。

关于“stdio 环境变量脱敏”，该补丁本身没有修改令牌传输；安全边界体现在连接器侧：

1. 令牌通过 `%LOCALAPPDATA%\\AgentDock\\service-token` 文件读取。
2. 所有后端请求添加 `X-AgentDock-Token`。
3. `callMcp`、`_serviceHttp`、`postJson`、`getJson` 统一读取 token。
4. `docs/AGENT_CONNECTOR_GUIDE.md` 明确警告不要把令牌写入仓库、截图、日志或公开文档。
5. bridge 使用说明同样强调“服务令牌由本地文件读取，不进配置、不进对话”。

MCP 工具命名遵循两层划分：

- `agentdock_*`：通过 `connector.callMcp` 原样转发到后端 services。
- `bridge_*`：在本地实现的 AgentDock 任务控制工具。
- 启动时 `tools/list` 会将远端工具与本地工具合并，并以本地工具名优先级去重 `statusTool.name`，保证 `agentdock_connector_status` 不被远端同名工具覆盖。

**本节源**
- [dsh/agentdock-mcp-bundle/package.json:1-10](file://dsh/agentdock-mcp-bundle/package.json#L1-L10)
- [dsh/agentdock-mcp-bundle/cordis.patch.yml:1-14](file://dsh/agentdock-mcp-bundle/cordis.patch.yml#L1-L14)
- [tools/bridge/server.mjs:600-625](file://tools/bridge/server.mjs#L600-L625)
- [connector/index.mjs:570-650](file://connector/index.mjs#L570-L650)

## 依赖关系分析

```mermaid
graph LR
    Package["@agentdock/connector/package.json"]
    Index["connector/index.mjs"]
    Runner["adapters/runner.mjs"]
    Inbox["adapters/manual-inbox.mjs"]
    Codex["adapters/codex.mjs"]
    Icon["vendor-icon.mjs"]
    Selftest["connector/selftest.mjs"]
    Bridge["tools/bridge/server.mjs"]

    Package --> Runner
    Package --> Inbox
    Package --> Codex
    Selftest --> Index
    Bridge --> Index
    Bridge --> Runner
    Bridge --> Inbox
    Bridge --> Codex
    Bridge --> Icon
    Icon --> IconScript["connector/vendor-icon.ps1"]
```

**图表来源**
- [connector/package.json:1-14](file://connector/package.json#L1-L14)
- [connector/selftest.mjs:1-30](file://connector/selftest.mjs#L1-L30)
- [tools/bridge/server.mjs:1-25](file://tools/bridge/server.mjs#L1-L25)

模块耦合呈现清晰的分层：

- `connector/index.mjs` 是唯一同时依赖 Node 运行时 API、后端 HTTP、MCP 和 worker 协议的核心模块。
- Bridge 对 index 的使用以对象形参为主，降低了运行时对象与启动脚本之间的耦合。
- 适配器不反向导入 connector，因此 runner、inbox、codex 可以被独立测试。
- `vendor-icon.mjs` 通过相对路径 `../connector/vendor-icon.ps1` 定位 PowerShell 脚本，属于运行时依赖而非模块依赖。
- `selftest.mjs` 通过 `defaultTokenPath` 和 `AgentDockConnector` 端到端验证注册、挂载、任务流转和停止状态。

**本节源**
- [connector/package.json:1-14](file://connector/package.json#L1-L14)
- [connector/selftest.mjs:1-30](file://connector/selftest.mjs#L1-L30)
- [tools/bridge/server.mjs:1-25](file://tools/bridge/server.mjs#L1-L25)

## 性能与边界

| 场景 | 限制 | 影响 |
|---|---|---|
| 回调体大小 | 2 MiB | 超大任务或大附件应在 workspace 中引用 |
| 默认超时 | 30 秒 | 普通 MCP 调用默认超时 |
| wait task 超时 | 650 秒 | `agentdock_wait_task` 允许更长时间等待任务完成 |
| heartbeat 间隔 | 5–300 秒 | 超出范围将被裁剪 |
| 执行超时 | 30–86400 秒 | runner/codex 由 connector 级别统一限制 |
| stdout/stderr | 各 256 KiB | runner 和 codex 仅保留最近尾部内容 |
| 完成摘要 | 最多 4000 字符 | runner 主动截断 |
| 最大任务跟踪 | 200 | `_executeTask` 结束时清理最老条目 |
| 图标提取 | 30 秒 | PowerShell 失败或找不到资源时快速失败 |
| 图标缓存 | 7 天 | 换版后可延迟刷新，必要时用 `force: true` |

优化建议：

1. 对长任务尽量输出多个 `progress`，避免长时间无任何事件导致连接被视为空闲。
2. runner 适配器应避免把大日志直接喂给 stdout；把诊断信息写进 workspace，只输出摘要。
3. 使用 `AGENTDOCK_BRIDGE_DEBUG=1` 时不要在生产容器或公网进程中开启，因为 stderr 可能打印调试上下文。
4. 对频繁调用的 `bridge_pending_tasks` 建议在宿主侧做短时间缓存。
5. 多 agent bridge 中尽量固定 `agentId`，减少对 `claimedRoute` 的依赖。

## 故障排查指南

### 启动参数拼写错误

症状：bridge 报错缺少 `connection.runner.command`，或启动后没有加载任何 agent，或 daemon/connector/worker 行为不符合预期。

步骤：

1. 确认参数拼写为 `--daemon`、`--connector`、`--worker`、`--agent`。
2. `--agent` 必须紧跟 `<agentId>`，否则 `workerAgentIndex + 1` 会读到下一个无关参数。
3. 如果使用了 `--connector`，检查 `AGENTDOCK_DISABLE_REGISTRATION` 是否误设为 `1`。
4. 用 `bridge_status` 或 `agentdock_connector_status` 查看当前加载的 agent 列表。
5. 将 `AGENTDOCK_BRIDGE_DEBUG=1` 添加到当前进程环境，确认 argv 解析结果。
6. 若希望只加载特定 agent，请使用 `AGENTDOCK_AGENTS=dsh-agentdock`，而不是依赖命令行参数位置。

**本节源**
- [tools/bridge/server.mjs:1-30](file://tools/bridge/server.mjs#L1-L30)
- [tools/bridge/server.mjs:375-410](file://tools/bridge/server.mjs#L375-L410)

### manifest 中 schemaVersion 不匹配

症状：manifest 不被 schema 验证接受，或服务端拒绝未知结构。

步骤：

1. 在顶层加入 `"schemaVersion": 1`。
2. 删除 schema 未定义的字段。
3. 确认 `agent.id` 以小写字母开头且符合 `[a-z0-9][a-z0-9._-]{1,63}$`。
4. 确保 `callback.url` 是有效的回环 URL。
5. `heartbeatSeconds` 应在 5–300 之间；`executionTimeoutSeconds` 应在 30–86400 之间。
6. 参考 [docs/examples/agentdock.connector.json](file://docs/examples/agentdock.connector.json#L1-L55) 核对完整字段。

**本节源**
- [docs/connector-manifest.schema.json:1-100](file://docs/connector-manifest.schema.json#L1-L100)

### iconKeywords 找不到 exe

症状：`bridge_status` 中的图标 URL 为空，UI 显示字母头像。

步骤：

1. 确认 `agent.id` 是小写字母、数字、点、下划线、连字符组成的合法值。
2. 检查 `iconKeywords` 是否是非空字符串数组。
3. 若已通过 `metadata.iconUrl` 指定 exe，请确保路径真实存在、以 `.exe` 结尾且不包含多余引号。
4. 使用 `force: true` 排除旧缓存干扰。
5. 检查是否安装了 `pwsh.exe`；没有时会回退到 `powershell.exe`。
6. 观察 `logger` 或 bridge debug 日志中的错误；常见原因是 Windows 卸载表和开始菜单中没有匹配的 display name 或 exe 没有内嵌图标资源。
7. 若确定 exe 路径正确但仍失败，可改用 `metadata.iconUrl` 直接指向 PNG。

**本节源**
- [connector/vendor-icon.mjs:1-136](file://connector/vendor-icon.mjs#L1-L136)
- [tools/bridge/server.mjs:90-145](file://tools/bridge/server.mjs#L90-L145)

### stdout 无效 JSON 或没有完成总结

症状：runner 或 codex 任务报“完成总结为空”“没有非空的完成总结”，或最终结果不稳定。

runner 问题排查：

1. 确认命令最终以标准退出码 0 结束。
2. 确认 stdout 至少有一行非空白文字，最后一行即被视为总结。
3. 避免只向 stderr 输出结论；runner 会优先使用 stderr 作为失败原因，而不是完成总结。
4. 如果进程很快退出但没有 event，连接器认为它是“宿主汇报型”适配器。
5. 若超时发生在 30 分钟内，检查 `timeoutMs` 与 connector `executionTimeoutSeconds`。

codex 问题排查：

1. 确认调用的是支持 `--json` 输出的可执行文件。
2. 确认最后输出包含 `item.completed` 且 `item.type` 为 `agent_message`。
3. 确认 `item.text` 去除空白后非空。
4. 非 JSON 的中间输出会被忽略，但这不会让任务自动完成。
5. 如果使用 `CODEX_EXECUTABLE` 或 `CODEX_APP_RUNTIME_CLI_PATH`，确认环境变量在当前工作环境中存在。

**本节源**
- [connector/adapters/runner.mjs:25-79](file://connector/adapters/runner.mjs#L25-L79)
- [connector/adapters/codex.mjs:20-125](file://connector/adapters/codex.mjs#L20-L125)

### worker 模式丢失 taskId

症状：离线 worker 被重新拉起，但后续进展或完成没有关联到正确任务。

步骤：

1. 检查后端是否保存了 `launch` 启动规格，尤其是 `mode: "stdin-json"`。
2. 确认 `createConnector(spec)` 生成的 args 中包含 `--worker` 和 `--agent <agentId>`。
3. 在多 agent bridge 中，确认认领阶段记录了 `taskId` 到 `claimedRoute`。
4. 调用 `bridge_progress`、`bridge_complete`、`bridge_fail` 时尽量显式传入 `taskId`。
5. 如果 memory route 已被释放，`routeFor` 会退回到 primary agent，造成任务归属偏差。
6. 通过 `bridge_pending_tasks` 和 `agentdock_connector_status` 检查 pending 队列是否残留。

**本节源**
- [tools/bridge/server.mjs:260-340](file://tools/bridge/server.mjs#L260-L340)
- [connector/index.mjs:650-690](file://connector/index.mjs#L650-L690)

## 最小样板实现

### 新连接器

创建一个适配器，实现 `{ id, async *execute(payload, { signal, logger, token }) }`：

1. 在 `connector/package.json` 的 exports 中添加路径，例如 `"./adapters/my": "./adapters/my.mjs"`。
2. 适配器必须产出 `type: "progress"`、`type: "completed"` 或 `type: "failed"` 事件。
3. 不要在适配器内部发起注册、心跳或任务上报；所有业务副作用应放在适配器，网络上报由运行时处理。
4. 可通过 `payload` 访问 `taskId`、`workspacePath`、`mcpEndpoint`、`serviceBaseUrl` 等任务上下文。
5. 使用 `signal` 取消外部操作。
6. 如果需要长期驻留并接入 MCP，直接 import `AgentDockConnector` 并调用 `start()`。

参考 [connector/selftest.mjs](file://connector/selftest.mjs#L1-L110) 中的适配器写法，它是一个无需外部二进制文件的端到端验证用例。

### 自定义 adapter

| 需求 | 推荐适配器 |
|---|---|
| 跑一个命令行 | [connector/adapters/runner.mjs](file://connector/adapters/runner.mjs) |
| 人确认后在文件系统里继续 | [connector/adapters/manual-inbox.mjs](file://connector/adapters/manual-inbox.mjs) |
| 调用带 JSON 流的桌面 CLI | [connector/adapters/codex.mjs](file://connector/adapters/codex.mjs) |
| 只做注册、心跳和工具转发 | 使用 bridge 的 `--connector` 模式 |

编写新 adapter 时，应遵循现有三要素：

1. `id` 唯一且简短。
2. `execute` 是可异步生成器。
3. 事件必须包含标准化 `type`，`completed` 必须包含 `summary`。

### 自动注册

connector 手册给出的最佳实践是：

- manifest 中设置 `registration.autoRegister`。
- 使用 `registration.manifestPath` 指向持久化的配置文件。
- 运行时提供 `agent`、`capabilities`、`callbackUrl` 或 `launch`。
- 服务断开时用 `detach` 而不是 `unregister`，保留 mount、callback 和 launch 规格。

参考 [docs/AGENT_CONNECTOR_GUIDE.md](file://docs/AGENT_CONNECTOR_GUIDE.md#L120-200) 和 [docs/examples/offline-launch.json](file://docs/examples/offline-launch.json#L1-L25)。

### bridge worker

最小接入方式是：

1. 新建 `tools/bridge/agents/<agent>.json`，填入 `schemaVersion`、`agent`、`capabilities`、`connection`。
2. 如果希望命令行执行，把 `connection.type` 设为 `runner`，并提供 `runner.command`。
3. 如果希望 GUI 或宿主确认，使用默认的 `inbox`。
4. 通过 `AGENTDOCK_AGENTS=<agentId>` 在特定宿主中只加载该配置。
5. 通过 `dsh/agentdock-mcp-bundle/cordis.patch.yml` 中的 `env.AGENTDOCK_AGENTS` 限定 DeepSeek Harness 看到的 agent。

**本节源**
- [connector/selftest.mjs:1-110](file://connector/selftest.mjs#L1-L110)
- [connector/adapters/runner.mjs:1-79](file://connector/adapters/runner.mjs#L1-L79)
- [connector/adapters/manual-inbox.mjs:1-32](file://connector/adapters/manual-inbox.mjs#L1-L32)
- [connector/adapters/codex.mjs:1-125](file://connector/adapters/codex.mjs#L1-L125)
- [docs/AGENT_CONNECTOR_GUIDE.md:120-200](file://docs/AGENT_CONNECTOR_GUIDE.md#L120-L200)
- [tools/bridge/server.mjs:250-340](file://tools/bridge/server.mjs#L250-L340)

## 结论

Node 连接器框架把“协议一致性”与“Agent 差异化”拆得很清楚：`connector/index.mjs` 管理生命周期、认证、回调校验、心跳、离线 worker 和 MCP 转发；`connector/adapters/*` 只关心目标系统的执行边界；`connector/vendor-icon.mjs` 把“真实图标”这一用户体验诉求封装成本机搜索、抽取和 7 天缓存；`tools/bridge/server.mjs` 再用一份代码承载任意多个 Agent 配置。

对于使用者而言，最重要的契约有三条：

1. adapter 只产出不含后端 URL 的业务事件。
2. 完成总结必须非空，并且不能只依赖 stderr。
3. 多 agent、offline worker 和多轮认领流程中，taskId 应尽量显式传递，避免隐式路由退化到 primary agent。

对于集成者而言，DeepSeek Harness 只需要新增一份 `cordis.patch.yml` 中的 stdio 客户端，并保持 token 留在本地文件中。这样既能复用统一的注册、心跳、任务回调和工具转发，又能避免把敏感令牌放入宿主配置、包清单或对话历史。