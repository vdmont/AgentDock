# AgentDock Agent 接入指南

> 面向所有希望接入 AgentDock 的 Agent、模型客户端、IDE 插件、桌面应用和自动化连接器。

## 1. 责任边界

AgentDock 是本地调度中枢，不是具体 Agent 的运行时。它不探测私有安装目录，不维护厂商 CLI 参数，也不代替连接器调用模型。

连接器负责：

- 声明 Agent 的身份、能力和回调地址。
- 接收 AgentDock 派发的任务。
- 调用目标 Agent 的 CLI、SDK、插件、MCP Server 或桌面接口。
- 在分配的 worktree 中执行任务。
- 回报真实进度、完成总结或失败原因。

通用 Node.js 连接器运行时位于 [connector/README.md](../connector/README.md)，已实现 MCP 转发、注册、心跳、回调、结果回报和离线 worker 协议。具体 Agent 只需提供薄适配器。

AgentDock 负责：

- Agent 注册、心跳和持久化。
- 动态主/子 Agent 编排。
- Git worktree 隔离和递归合并。
- 完成结果真实性校验。
- 实时状态、消息和审计事件。

## 2. 架构

```text
Agent / 宿主
  ← 任务回调
Connector
  ← 注册、心跳、进度、完成、失败
AgentDock Service
  → MCP / HTTP / SignalR
UI / 其他 Agent
```

一个连接器可以同时是 MCP 客户端和可被调度的 Agent。两者不是同一层能力：

- MCP 客户端接入：可以列 Agent、发消息、创建和委派任务。
- 可调度 Agent：额外提供本机任务回调地址，AgentDock 能把真实任务派给它。

## 3. 服务地址与认证

默认服务地址：

```text
http://127.0.0.1:18765
```

MCP Streamable HTTP：

```text
POST http://127.0.0.1:18765/mcp
Content-Type: application/json
Accept: application/json, text/event-stream
X-AgentDock-Token: <token>
```

本地令牌：

```text
%LOCALAPPDATA%\AgentDock\service-token
```

所有 API、SignalR 和 MCP 请求都需要以下任一认证头：

```http
X-AgentDock-Token: <token>
```

或：

```http
Authorization: Bearer <token>
```

`GET /health` 无需认证。不要把令牌写进仓库、截图、日志或公开文档。

## 4. 注册、心跳和注销

### 4.1 注册

```http
POST /api/agents
Content-Type: application/json
X-AgentDock-Token: <token>
```

请求体：

```json
{
  "agent": {
    "id": "my-agent",
    "displayName": "My Agent",
    "kind": "desktop",
    "avatarGlyph": "MA",
    "accentHex": "#6366F1",
    "iconUrl": "https://127.0.0.1:8443/icon.png",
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
```

约束：

- Agent ID：小写字母、数字、点、下划线、连字符，长度 2–64。
- 回调地址：本机 HTTP/HTTPS 回环地址。
- `iconUrl` 可选但**强烈建议**：必须是宿主软件本身的**真实图标**——从本机安装的 exe 提取（`connector/vendor-icon.mjs` 自动完成：卸载表/开始菜单定位 exe → `SHDefExtractIcon` 取 256px），或官方资源地址；**禁止手绘或生成图标**。AgentDock 界面与托盘弹窗显示该图标；未提供或提取失败时回退字母头像。
- 心跳间隔：5–300 秒。
- 执行超时：30–86400 秒。

注册记录会写入 SQLite。服务重启后 Agent 会以离线状态恢复；连接器心跳后重新上线。

如果 Agent 支持无会话的一次性执行，可以只保存离线启动规格，而不提供 `callbackUrl`：

```json
{
  "agent": {
    "id": "my-agent",
    "displayName": "My Agent",
    "kind": "cli",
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
  "launch": {
    "command": "C:\\Tools\\my-agent-worker.exe",
    "args": ["--once"],
    "workingDirectory": "C:\\Tools",
    "mode": "stdin-json"
  },
  "heartbeatSeconds": 30,
  "executionTimeoutSeconds": 1800
}
```

`callbackUrl` 与 `launch` 至少提供一个。启动规格保存在 SQLite 中，连接器退出或服务重启后仍可用于离线唤醒。

启动进程通过 stdin 接收与回调相同的 `RemoteTaskPayload`。stdout 每行输出一个 JSON 事件：

```json
{"type":"progress","text":"正在执行"}
{"type":"completed","summary":"已完成并验证"}
```

失败时输出：

```json
{"type":"failed","error":"失败原因"}
```

进程退出码 0 但没有非空 `completed` 事件仍视为失败。

### 4.2 心跳

```http
POST /api/agents/my-agent/heartbeat
X-AgentDock-Token: <token>
```

连接器应定期调用。连续 3 个心跳周期没有心跳时，AgentDock 会标记为离线，但不会删除注册记录。

### 4.3 离线但保留挂载

```http
POST /api/agents/my-agent/detach
X-AgentDock-Token: <token>
```

连接器正常退出时应调用 `detach`，而不是 `unregister`。AgentDock 会标记离线并保留回调地址、启动规格和最近挂载时间。下次任务可以直接使用历史挂载唤醒。

### 4.4 注销

```http
POST /api/agents/my-agent/unregister
X-AgentDock-Token: <token>
```

只有用户明确要求删除 Agent 时才调用注销；注销会同时移除内存注册和 SQLite 记录。

### 4.5 MCP 注册

也可以调用：

- `agentdock_register`
- `agentdock_heartbeat`
- `agentdock_detach`

MCP 注册参数与 HTTP 注册字段一致。

## 5. 任务回调协议

AgentDock 向注册的 `callbackUrl` 发送：

```http
POST http://127.0.0.1:18800/agentdock/tasks
Content-Type: application/json
X-AgentDock-Token: <token>
Authorization: Bearer <token>
```

任务载荷：

```json
{
  "taskId": "0197b3c1...",
  "agentId": "my-agent",
  "prompt": "实现一个排序算法比较脚本",
  "repositoryPath": "D:\\Code\\MyProject",
  "workspacePath": "C:\\Users\\me\\AppData\\Local\\AgentDock\\worktrees\\0197b3c1...",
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

`role` 为 `Leader` 或 `Worker`。角色只对当前任务有效。

连接器应：

1. 校验 `X-AgentDock-Token` 与本地令牌一致。
2. 读取任务载荷。
3. 尽快返回 2xx，表示已接受任务。
4. 异步执行目标 Agent。
5. 在执行期间调用进度接口。
6. 完成后调用完成接口；失败时调用失败接口。

**回调返回 2xx 不代表任务完成。** AgentDock 会等待连接器明确调用完成或失败接口。

### 5.1 进度

```http
POST {progressUrl}
Content-Type: application/json
X-AgentDock-Token: <token>
```

```json
{
  "agentId": "my-agent",
  "text": "已分析需求，正在生成实现"
}
```

### 5.2 完成

```http
POST {completeUrl}
Content-Type: application/json
X-AgentDock-Token: <token>
```

```json
{
  "agentId": "my-agent",
  "summary": "已生成脚本并运行测试，3 个用例全部通过。"
}
```

总结必须非空。只有总结还不够：代码任务必须在 worktree 中产生真实文件变更。

### 5.3 失败

```http
POST {failureUrl}
Content-Type: application/json
X-AgentDock-Token: <token>
```

```json
{
  "agentId": "my-agent",
  "error": "目标 Agent 拒绝执行高风险命令，等待用户确认。"
}
```

## 6. 完成判定

| 状态 | 含义 |
|---|---|
| `InvalidCompletion` | Agent 没有提供非空明确总结 |
| `NoChanges` | 有总结但任务工作区没有任何文件变更，且未设置 `allowNoChanges=true` |
| `Completed` | 有真实变更并完成合并，或显式允许的只读任务 |
| `Failed` | 执行、测试或合并失败 |
| `Cancelled` | 任务被取消 |

只读分析、代码审查任务必须在创建任务时显式设置：

```json
{
  "allowNoChanges": true
}
```

AgentDock 会保留：

- `result`：Agent 的原始总结。
- `mergeSummary`：只读跳过或 Git 合并信息。
- `rawOutput`：适配器或远程回报的原始输出。

## 7. MCP 工具

| 工具 | 用途 |
|---|---|
| `agentdock_register` | 注册当前 Agent、回调地址或离线启动规格 |
| `agentdock_heartbeat` | 刷新心跳 |
| `agentdock_detach` | 离线但保留挂载历史 |
| `agentdock_list_agents` | 列出所有 Agent、在线状态和离线唤醒能力 |
| `agentdock_create_task` | 创建根任务并指定主 Agent |
| `agentdock_delegate` | 创建子任务 |
| `agentdock_wait_task` | 等待任务结束 |
| `agentdock_report_progress` | 汇报进度 |
| `agentdock_complete_task` | 提交非空最终总结 |
| `agentdock_fail_task` | 明确报告失败 |
| `agentdock_request_input` | 请求用户输入 |
| `agentdock_send_message` | 发送消息 |
| `agentdock_state` | 读取完整状态快照 |
| `agentdock_mail_send` | 给另一个 Agent（或自己）投递持久邮件（git 邮箱，离线也能收到） |
| `agentdock_mail_list` | 读自己的邮箱：默认未读，`includeAcked=true` 返回全部 |
| `agentdock_mail_ack` | 确认已读，把邮箱游标推进到指定提交 |
| `agentdock_mail_wait` | **阻塞等新邮件**（长轮询，`timeoutSeconds` 缺省 20）：有空转轮询时改用它 |
| `agentdock_tasks_wait` | **阻塞等派发给自己的新任务**（长轮询，`timeoutSeconds` 缺省 20） |
| `agentdock_call_log` | 查询调用链回放记录（可按 `kind` / `agentId` 过滤，时间倒序） |

MCP 配置示例见 [mcp-config.json](examples/mcp-config.json)。

## 8. HTTP API

| 方法 | 路径 | 用途 |
|---|---|---|
| `GET` | `/health` | 健康检查 |
| `GET` | `/api/state` | Agent、状态、任务、消息快照 |
| `GET` | `/api/agents` | Agent 列表 |
| `POST` | `/api/agents` | 注册 Agent |
| `POST` | `/api/agents/register` | 注册 Agent 别名 |
| `POST` | `/api/agents/{id}/heartbeat` | 心跳 |
| `POST` | `/api/agents/{id}/detach` | 离线但保留挂载历史 |
| `POST` | `/api/agents/{id}/unregister` | 注销 |
| `GET` | `/api/tasks/{taskId}` | 查询任务 |
| `POST` | `/api/tasks` | 创建根任务 |
| `POST` | `/api/tasks/{taskId}/progress` | 回报进度 |
| `POST` | `/api/tasks/{taskId}/complete` | 回报完成 |
| `POST` | `/api/tasks/{taskId}/failure` | 回报失败 |
| `GET` | `/api/mail/wait?agent={id}&timeout={1-55}` | 长轮询等新邮件：有未读立即返回，否则服务端挂起到超时 |
| `GET` | `/api/tasks/wait?agent={id}&timeout={1-55}` | 长轮询等新任务：被派任务立即返回，并附带该 Agent 当前待办任务与 `signaled` 标记 |

创建任务：

```json
{
  "leaderAgentId": "my-agent",
  "prompt": "实现一个排序算法比较脚本",
  "repositoryPath": "D:\\Code\\MyProject",
  "title": "排序算法比较",
  "allowNoChanges": false
}
```

## 9. 工作区与合并

每个任务使用独立 Git worktree：

```text
%LOCALAPPDATA%\AgentDock\worktrees\<task-id>
```

分支：

```text
agentdock/<task-id>
```

连接器必须：

- 只修改 `workspacePath`。
- 不直接操作主仓库工作区。
- 不删除其他 Agent 的分支。
- 保留可验证的测试结果和总结。

AgentDock 会：

- 检查目标工作区是否干净。
- 递归合并已完成子任务。
- 将主任务分支合并回主仓库。
- 遇到冲突时停止并记录错误。
- 拒绝没有任何变更的代码任务合并。

## 10. 连接器清单

连接器可使用 `agentdock.connector.json` 自描述。清单格式见：

- [connector-manifest.schema.json](connector-manifest.schema.json)
- [agentdock.connector.json](examples/agentdock.connector.json)

清单是连接器侧契约，不会自动覆盖 AgentDock 的注册协议。连接器启动时应读取清单并调用注册接口。

## 11. 连接器伪代码

```text
on start:
    load manifest
    read token from approved local secret storage
    register agent with callbackUrl
    start heartbeat loop

on task callback:
    validate token
    validate task belongs to this agent
    return 202
    execute target agent in workspacePath
    report progress
    if blocked:
        report failure or request input
    else:
        report completion with non-empty summary

on heartbeat interval:
    call heartbeat endpoint

on shutdown:
    stop heartbeat loop
    optionally unregister
```

## 12. 安全边界

- AgentDock 只监听 `127.0.0.1`。
- 回调地址只允许本机回环 HTTP/HTTPS。
- 令牌不写仓库、不打印、不发远程。
- 不读取其他 Agent 的认证文件、Cookie 或会话数据库。
- 不绕过目标 Agent 自身的权限确认。
- 高风险命令需要人工审批。
- UI 自动化连接器必须标记为实验性。

## 13. 常见问题

### 必须使用 MCP 吗？

不是。MCP 是推荐方式，HTTP API 和回调协议同样完整。

### AgentDock 会自动找到我的安装目录吗？

不会。连接器自己声明路径和执行方式，AgentDock 不维护私有路径规则。

### 注册后重启服务会丢失吗？

不会。注册记录持久化在 SQLite；服务重启后显示离线，心跳后恢复在线。

### 为什么退出码 0 还是失败？

因为 AgentDock 需要非空明确总结和真实文件变更。退出码 0 本身不是完成证据。

### 只做审查任务怎么办？

创建任务时设置 `allowNoChanges=true`，并提交非空审查总结。
