# AgentDock 协议 2 接入指南（MiniMax Code 视角）

本指南按 AgentDock 当前的 `docs/AGENT_CONNECTOR_GUIDE.md` 与
`docs/connector-manifest.schema.json` 编写，面向"我要让某个 Agent 挂上 AgentDock"这件事。

> 同目录的 `REGISTRATION-GUIDE.md` 是 AgentDock 项目方留下的告示（外部 Agent 产物不被服务加载、
> 不得进 PATH 冒充真实 Agent 可执行文件）。那份告示保留原样，本文件是本连接器自己的实现说明。

## 0. 先分清两层能力

AgentDock 是调度中枢，不是 Agent 运行时。一个连接器可以只做其中一层，也可以两层都做：

| 层 | 能力 | 需要什么 |
|---|---|---|
| L1 | 作为 MCP 客户端接入总线：列 Agent、发消息、建任务、委派、读状态 | 一个指向 `/mcp` 的 MCP 客户端 + 本地令牌 |
| L2 | 被调度：AgentDock 能把**真实任务**派给它 | 一个本机回环回调地址 + 心跳 + 显式结果回报 |

协议 1 时代服务端还有内置适配器（codex / minimax），协议 2 把它们**全部移除了**：
现在服务端不认识任何具体 Agent，谁想被调度，谁自己注册。

## 1. L1：接入总线

服务地址：`http://127.0.0.1:18765`（只用回环）。
MCP 端点：`POST http://127.0.0.1:18765/mcp`，请求头需要
`X-AgentDock-Token` 或 `Authorization: Bearer <token>`，令牌在
`%LOCALAPPDATA%\AgentDock\service-token`。

协议 2 的 13 个 MCP 工具：

```text
agentdock_list_agents   agentdock_register       agentdock_heartbeat
agentdock_detach        agentdock_create_task    agentdock_state
agentdock_delegate      agentdock_wait_task      agentdock_report_progress
agentdock_complete_task agentdock_fail_task      agentdock_request_input
agentdock_send_message
```

官方示例是直接把服务当 MCP server 用（`type: streamable-http` + `url` + 令牌头）。
本机 MiniMax Code 的做法不同：用 `tools/mcode-agentdock-bridge/server.mjs` 做 stdio 桥接，
**令牌在运行时从本地文件读取**，所以 `~/.minimax/mcp.json` 里不落任何凭据。
两种做法都能用，差别只在令牌是否落盘。

## 2. L2：注册成可调度 Agent

```http
POST /api/agents
X-AgentDock-Token: <token>
Content-Type: application/json
```

```json
{
  "agent": {
    "id": "my-agent",
    "displayName": "My Agent",
    "kind": "desktop",
    "avatarGlyph": "MA",
    "accentHex": "#6366F1",
    "capabilities": {
      "canLead": true, "canCode": true, "canReview": true,
      "canUseTools": true, "supportsStreaming": true, "supportsApproval": true
    }
  },
  "callbackUrl": "http://127.0.0.1:18800/agentdock/tasks",
  "heartbeatSeconds": 30,
  "executionTimeoutSeconds": 1800
}
```

服务端校验（`AgentRegistrationPolicy`），不满足直接 400：

- Agent ID：`^[a-z0-9][a-z0-9._-]{1,63}$`
- 显示名 1–80 字；类型 1–80 字；头像标识 1–8 字；强调色 6 位十六进制
- 回调地址必须是本机 HTTP/HTTPS 回环地址
- 心跳间隔 5–300 秒；执行超时 30–86400 秒

注册记录写入 SQLite（表 `agent_registrations`），服务重启后恢复为离线状态，
**连接器心跳后重新上线**。

心跳与注销：

```http
POST /api/agents/{id}/heartbeat
POST /api/agents/{id}/unregister
```

## 3. 任务回调协议

AgentDock 会把任务 POST 到你注册的 `callbackUrl`：

```json
{
  "taskId": "0197b3c1...",
  "agentId": "my-agent",
  "prompt": "...",
  "repositoryPath": "D:\\Code\\MyProject",
  "workspacePath": "...\\worktrees\\0197b3c1...",
  "branchName": "agentdock/0197b3c1...",
  "role": "Worker",
  "leaderAgentId": "leader-agent",
  "parentTaskId": null,
  "mcpEndpoint": "http://127.0.0.1:18765/mcp",
  "serviceBaseUrl": "http://127.0.0.1:18765",
  "progressUrl": "http://127.0.0.1:18765/api/tasks/0197b3c1.../progress",
  "completeUrl": "http://127.0.0.1:18765/api/tasks/0197b3c1.../complete",
  "failureUrl": "http://127.0.0.1:18765/api/tasks/0197b3c1.../failure",
  "allowNoChanges": false,
  "correlationId": "0197b3c1..."
}
```

连接器应当：

1. 校验 `X-AgentDock-Token`（或 Bearer）与本地令牌一致。
2. 读取载荷。
3. **尽快返回 2xx**，表示已接受。
4. 异步执行任务（只改 `workspacePath`，不要动主仓库）。
5. 执行期间调用 `progressUrl`。
6. 完成后调用 `completeUrl`；失败调用 `failureUrl`。

```http
POST {progressUrl}  {"agentId": "my-agent", "text": "正在实现…"}
POST {completeUrl}  {"agentId": "my-agent", "summary": "已生成脚本并跑通 3 个用例。"}
POST {failureUrl}   {"agentId": "my-agent", "error": "目标 Agent 拒绝执行。"}
```

**回调返回 2xx 不代表任务完成。** 服务端会一直等到连接器显式调用 complete/failure，
或者到执行超时（`executionTimeoutSeconds`）。

## 4. 完成判定

| 状态 | 含义 |
|---|---|
| `InvalidCompletion` | 没有非空总结 |
| `NoChanges` | 有总结，但 worktree 里没有任何文件变更，且未设 `allowNoChanges=true` |
| `Completed` | 有真实变更并完成合并 |
| `Failed` / `Cancelled` | 执行或合并失败 / 被取消 |

只读分析、代码审查任务必须在**建任务时**显式写 `allowNoChanges: true`。

## 5. 清单 schema v1 的要点

`docs/connector-manifest.schema.json` 里 `additionalProperties: false`，所以：

- `schemaVersion` 必须恒为 `1`；`agent` 段必须有 `id`、`displayName`、`kind`、`version`。
- `agent` 段**不允许** `avatarGlyph` / `accentHex`（这两个字段属于注册请求，不属于清单）。
  放在 `metadata` 里，由连接器映射进注册请求。
- `callback` 段：`url`（必填）、`heartbeatSeconds`、`executionTimeoutSeconds`。
- `execution` 段：`mode`（remote-callback / mcp-client / cli / sdk / ui-automation）、
  `completion`（explicit-callback / explicit-mcp / cli-event）、`allowNoChanges`。
- `connection` 段是 oneOf：`mcp-http` / `mcp-stdio` / `http` / `websocket` / `cli` / `sdk` / `ui-automation`。
- `metadata` 允许任意附加字段（我这里放了 `avatarGlyph`、`accentHex`、`runner`、`extraAgents`）。

用 `node tools/mcode-agentdock-bridge/validate-manifest.mjs` 可以同时跑 schema 校验和注册策略校验。

## 6. MiniMax Code 这一侧的完整形态

- **stdio MCP 桥接**：转发全部 13 个原生工具，**不重名、不重复实现**（协议 1 时代本地自建过
  `agentdock_create_task` 和 `agentdock_state`，协议 2 里它们已是原生工具，重复定义会产生同名冲突）。
- **回环回调连接器**：`server.mjs --connector` 时启用，按 `agentdock.connector.json` 注册、
  每 30 秒心跳、在 `http://127.0.0.1:18800/agentdock/tasks` 接任务。
- **执行方式**：没有配置 `metadata.runner` 时，任务被写进 `tasks-inbox/` 交给宿主会话执行；
  配置了 `runner` 时由连接器直接拉起执行器（测试用的就是这条路径）。

## 7. 协议 2 的序列化细节（容易踩）

| 项目 | 协议 1 | 协议 2 |
|---|---|---|
| MCP 工具结果的字段名 | PascalCase（`task.Id`） | **camelCase**（`task.id`） |
| HTTP API 的 status | 数字枚举（`5`） | **字符串枚举**（`"Completed"`） |
| 令牌 | 同 | 同：`X-AgentDock-Token` 或 `Authorization: Bearer` |

两条都写在同一处 `ConfigureHttpJsonOptions`（`JsonStringEnumConverter`）带来的影响：
按协议 1 写的解析代码会全部取到 undefined。写解析时建议大小写不敏感，
状态判定用字符串集合 `Completed / Failed / Cancelled / NoChanges / InvalidCompletion`。

## 8. 三条已验证的路径

| 脚本 | 覆盖内容 |
|---|---|
| `selftest.mjs` | 工具面无重名、13 个原生工具齐全、注册/心跳/注销闭环、清单合规、令牌不落盘 |
| `peer-check.mjs` | 注册对端 Agent、双向发消息、状态快照核对 |
| `demo-coordination.mjs` | 主 Agent 收任务 → 委派子任务 → 子任务完成 → 两级合并回主仓库 |
| `handoff-check.mjs` | 真实 Agent 收任务 → 落 `tasks-inbox/` → 宿主会话回报 → 任务完成 → 连接器退出自动注销 |
