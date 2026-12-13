![DeepSeek Harness 会话通过 stdio MCP 桥接入 AgentDock 塔台](preview.svg)

把本机 AgentDock 塔台挂进 DeepSeek Harness：会话内出现 `mcp__agentdock__*` 工具，会话以 `dsh-agentdock` 身份注册进塔台并自动认领派发的任务。

- 桥接器：仓库 `tools/dsh-agentdock-bridge/`（协议 3，与 mcode 桥同构）
- 前提：AgentDock 服务运行中（托盘驻留），本机 `node` ≥ 18
- 工具：`agentdock_*` 原样转发（list_agents / create_task / delegate / state / wait_task…）；`dsh_agentdock_pending_tasks` / `claim_task` / `progress` / `complete` / `fail` 用于认领与回报
