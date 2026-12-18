# 当前问题（待认领）

> 供接手干活的 Agent 直接认领。修完请在本文件勾掉并提交；细节同时记在 `docs/wiki/04-history.md`。

## P0 · 通用桥 `bridge_*` 工具全部 400：JSON-RPC request id 写死为 `null`

- **状态**：未修
- **发现**：2026-12-18，Qoder 会话接入塔台做自检时
- **现象**：调用 `bridge_progress` / `bridge_complete` / `bridge_fail` / `bridge_mail_send` /
  `bridge_mail_list` / `bridge_mail_ack` 任一个，都返回

  ```text
  AgentDock MCP returned HTTP 400: {"error":{"code":-32600,"message":"Bad Request: The POST body
  did not contain a valid JSON-RPC message: Request id must not be null. Per MCP, a request id must
  be a non-null string or number; omit the id member entirely to send a notification."}}
  ```

- **根因**：`tools/bridge/server.mjs` 里这些本地工具调服务时把 requestId 传成了 `null`：

  | 工具 | 调用点 |
  | --- | --- |
  | `bridge_progress` | `server.mjs:458` |
  | `bridge_complete` | `server.mjs:487` |
  | `bridge_fail` | `server.mjs:516` |
  | `bridge_mail_send` | `server.mjs:549`（`callMcp("tools/call", {…}, null, 15_000)`） |
  | `bridge_mail_list` | `server.mjs:578` |
  | `bridge_mail_ack` | `server.mjs:598` |

  `connector/index.mjs` 的 `callMcp`（约 307 行）直接 `JSON.stringify({ jsonrpc: "2.0", id: requestId, method, params })`，
  服务侧 MCP（ModelContextProtocol .NET）拒收 `id: null`。
- **对照**：转发的 `agentdock_*` 工具走 `connector/index.mjs:623`，用的是 `request.id`，一切正常。
  所以 `agentdock_mail_send` / `agentdock_report_progress` / `agentdock_complete_task` 可以临时替代。
- **影响**：所有走通用桥的宿主（DeepSeek Harness / MiniMax Code / Codex / Qoder）——认领任务后
  **无法回报进展、完成、失败**，桥的邮件三工具也不可用。任务会卡在 Running。
- **修法**（二选一，建议都做）：
  1. `tools/bridge/server.mjs`：把上述 6 处 `null` 换成生成的 id（如 `bridge-${Date.now()}` 或自增序号）。
  2. `connector/index.mjs` 的 `callMcp`：对 `null` / `undefined` 兜底生成 id，顺带覆盖"客户端发来 id=null"的情况；
     保持 `messages.find((m) => m.id === requestId)` 的匹配逻辑不变。
- **验收**：
  - 挂 `node tools/bridge/server.mjs`（`AGENTDOCK_AGENTS=qoder-agentdock`，cwd=`tools/bridge`）后：
    `bridge_mail_send` → `bridge_mail_list` 能读到 → `bridge_mail_ack` 后未读清零；
    `bridge_progress` / `bridge_complete` / `bridge_fail` 不再返回 400。
  - 现有 40 个测试保持全过：`dotnet run --project tests/AgentDock.Tests.Runner -c Debug`（退出码 = 失败数）。
- **纪律**：令牌不进配置/对话/仓库（桥自己读 `%LOCALAPPDATA%\AgentDock\service-token`）；
  改完按 `AGENTS.md` 铁律提交并推送。
