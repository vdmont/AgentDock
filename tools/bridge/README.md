# AgentDock 通用桥（magpie 式）

所有 Agent 共用**这一个实现**；每接入一个 Agent，只是在 `agents/` 里加一份纯配置 JSON，不写任何代码。

## 目录

```
tools/bridge/
  server.mjs                    桥的实现：注册 / 心跳 / 图标自动提取 / 任务收发 / MCP 工具面
  inbox.mjs                     收件箱的落盘扫描与认领
  install.mjs                   宿主安装器：把桥写进本机各宿主的 MCP 配置（默认只预览）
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
| `host.app / detect` | 宿主软件的名字，以及判断「装没装」的路径（支持 `${HOME}`），安装器用 |
| `host.mcp.format / path` | 宿主 MCP 配置的格式与文件位置：`mcpServers` / `zcode` / `codex-toml` / `dsh-bundle` |

图标原则：**只用宿主软件本身的图标，禁止手绘/生成**。提取失败就不传，塔台回退字母头像。

接入一个新宿主：复制一份 JSON，改 `agent` 段（身份、图标关键词）和 `host` 段（配置在哪、什么格式），再跑安装器。

## 宿主会话怎么挂

先用安装器。它按各 Agent JSON 的 `host` 段找到本机宿主的 MCP 配置，把桥写进去，`AGENTDOCK_AGENTS` 过滤自动带上：

```powershell
node tools/bridge/install.mjs                    # 预览：每个宿主是 已挂 / 需更新 / 未挂 / 未安装
node tools/bridge/install.mjs --apply            # 写入；宿主重启（或重连 MCP）后生效
node tools/bridge/install.mjs --apply --remove   # 卸载（只删 agentdock 这一项）
```

- 默认只预览，`--apply` 才写。写之前把原文件备份成 `<文件>.agentdock-bak-<时间>`；只动 `agentdock` 这一项，
  其余内容和缩进、换行原样保留；文件不是合法 JSON 就报错不写。
- 认得三种形状：`mcpServers`（Qoder CN、MiniMax Code）、`zcode`（`mcp.servers`）、`codex-toml`
  （`[mcp_servers.agentdock]`，只在缺表时追加，表已在就不代改）。DeepSeek Harness 走 bundle 机制，只检测不代写。
- 桥的启动命令写的是 node 的绝对路径，不依赖宿主应用的 PATH。
- 退出码：0 = 无事可做；2 = 预览发现待写入；1 = 有失败。`--agent <id>[,<id>]` 只处理指定宿主，`--json` 给机器读。
- 没验过的两处：Codex 的 TOML 写入只有单元测试（本机没装 Codex CLI）；国际版 Qoder 的配置路径未核实。

安装器不认识的宿主，或者想手动配——stdio MCP 指向 `server.mjs`，用 `AGENTDOCK_AGENTS` 过滤本会话关心的 Agent：

- DeepSeek Harness：`dsh/agentdock-mcp-bundle/` 已配好（`AGENTDOCK_AGENTS=dsh-agentdock`）。
- Codex：`launch-codex.cmd`（内部已设 `AGENTDOCK_AGENTS=codex`），config.toml 指向它；安装器写的是等价的
  node + env 形式。
- MiniMax Code：`~/.minimax/mcp.json` → `mcpServers.agentdock`，`AGENTDOCK_AGENTS=mcode-agentdock`。
- Qoder CN：`~/.qoder-cn/settings.json` → `mcpServers.agentdock`，`cwd=tools/bridge`、`AGENTDOCK_AGENTS=qoder-agentdock`。
- ZCode：用户级 `~/.zcode/cli/config.json` → `mcp.servers.agentdock`（对全部工作区生效，安装器写的是这个），
  或工作区级 `<仓库>/.zcode/config.json`；指向 `server.mjs`，`AGENTDOCK_AGENTS=zcode-agentdock`
  （ZCode 配置不展开模板变量，只能写本机绝对路径；工作区级那个文件已加进 `.gitignore`）。

没设 `AGENTDOCK_AGENTS` 时，桥会把 `agents/` 下的**全部** Agent 都注册上去——塔台里它们都会显示在线，
但只有宿主真正会话的那个在听。请每个宿主都设过滤。

接好以后可以跑一次收件箱回路自检（建任务 → 认领 → 进展 → 完成 → 邮件收发，用临时仓库）：
`node tests/e2e/inbox-roundtrip.mjs`（默认 `zcode-agentdock`，可用 `AGENTDOCK_AGENT` 换）。

工具面：`agentdock_*` 原样转发自 AgentDock 服务；`bridge_status` / `bridge_pending_tasks` / `bridge_claim_task` / `bridge_progress` / `bridge_complete` / `bridge_fail` 用于认领塔台派发的任务并回报（认领过的任务回报时自动路由，不必重复传 agentId）。

## 离线唤醒

桥启动时给每个 Agent 登记了离线启动规格（`server.mjs --worker --agent <id>`）。Agent 离线时塔台可直接唤醒 worker：inbox 型落收件箱，runner/codex 型直接执行。
