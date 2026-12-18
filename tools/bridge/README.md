# AgentDock 通用桥（magpie 式）

所有 Agent 共用**这一个实现**；每接入一个 Agent，只是在 `agents/` 里加一份纯配置 JSON，不写任何代码。

## 目录

```
tools/bridge/
  server.mjs                    唯一的代码：注册 / 心跳 / 图标自动提取 / 任务收发 / MCP 工具面
  agents/
    codex.json                  Codex（codex 适配器直跑）
    minimax-code.json           MiniMax Code（收件箱 + 会话认领）
    deepseek-harness.json       DeepSeek Harness（收件箱 + 会话认领）
    qoder.json                  Qoder（收件箱 + 会话认领）
    zcode.json                  ZCode（收件箱 + 会话认领）
  launch-codex.cmd              Codex config.toml 的兼容入口
  README.md
```

## Agent 配置契约（agents/*.json）

| 字段 | 说明 |
| --- | --- |
| `agent.id / displayName / kind / version / description` | 身份，id 必须匹配 `^[a-z0-9][a-z0-9._-]{1,63}$` |
| `capabilities` | canLead / canCode / canReview / canUseTools / supportsStreaming / supportsApproval |
| `callback.url / heartbeatSeconds / executionTimeoutSeconds` | 回环回调与心跳（url 端口写 0 = 系统分配） |
| `connection.type` | `inbox`（任务落收件箱，会话认领）/ `runner`（连接器直接跑 command）/ `codex`（Codex CLI 适配器） |
| `connection.runner.command` | runner 模式的启动命令 |
| `metadata.avatarGlyph / accentHex` | 无图标时的字母头像与强调色 |
| `metadata.iconKeywords` | 在卸载表/开始菜单定位宿主软件的关键词，桥自动提取**真实图标**（256px） |
| `metadata.iconUrl` | 显式覆盖（exe/png/ico/http 皆可；exe 会提取图标资源） |
| `metadata.callbackPort` | `ephemeral`（默认）或固定端口 |

图标原则：**只用宿主软件本身的图标，禁止手绘/生成**。提取失败就不传，塔台回退字母头像。

## 宿主会话怎么挂

stdio MCP 指向 `server.mjs`，用 `AGENTDOCK_AGENTS` 过滤本会话关心的 Agent：

- DeepSeek Harness：`dsh/agentdock-mcp-bundle/` 已配好（`AGENTDOCK_AGENTS=dsh-agentdock`）。
- Codex：`launch-codex.cmd`（内部已设 `AGENTDOCK_AGENTS=codex`），config.toml 指向它。
- MiniMax Code：同样方式，`AGENTDOCK_AGENTS=mcode-agentdock`。
- Qoder：MCP 连接器指向 `server.mjs`，`cwd=tools/bridge`、`AGENTDOCK_AGENTS=qoder-agentdock`（本机用户级配置，不进仓库）。
- ZCode：工作区级 MCP 配置 `<仓库>/.zcode/config.json` → `mcp.servers.agentdock`，指向 `server.mjs`，
  `cwd=tools/bridge`、`AGENTDOCK_AGENTS=zcode-agentdock`（ZCode 配置不展开模板变量，只能写本机绝对路径，
  该文件已加进 `.gitignore`）。

没设 `AGENTDOCK_AGENTS` 时，桥会把 `agents/` 下的**全部** Agent 都注册上去——塔台里它们都会显示在线，
但只有宿主真正会话的那个在听。请每个宿主都设过滤。

接好以后可以跑一次收件箱回路自检（建任务 → 认领 → 进展 → 完成 → 邮件收发，用临时仓库）：
`node tests/e2e/inbox-roundtrip.mjs`（默认 `zcode-agentdock`，可用 `AGENTDOCK_AGENT` 换）。

工具面：`agentdock_*` 原样转发自 AgentDock 服务；`bridge_status` / `bridge_pending_tasks` / `bridge_claim_task` / `bridge_progress` / `bridge_complete` / `bridge_fail` 用于认领塔台派发的任务并回报（认领过的任务回报时自动路由，不必重复传 agentId）。

## 离线唤醒

桥启动时给每个 Agent 登记了离线启动规格（`server.mjs --worker --agent <id>`）。Agent 离线时塔台可直接唤醒 worker：inbox 型落收件箱，runner/codex 型直接执行。
