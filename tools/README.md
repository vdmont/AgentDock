# Agent 桥接（magpie 式：一个实现 + 每个Agent一份配置）

`tools/bridge/` 是所有 Agent 接入塔台的**唯一桥接实现**；每接入一个 Agent，只是在 `tools/bridge/agents/` 里加一份纯配置 JSON。这里不存放实验脚本、协议笔记或手绘图标——协议逻辑在 `connector/`，接入规范在 `docs/`。

## 当前接入的 Agent

| 配置文件 | Agent | 执行方式 | 图标来源 |
| --- | --- | --- | --- |
| `bridge/agents/codex.json` | Codex | `codex` 适配器直跑 | 自动提取 Codex/ChatGPT/OpenAI 安装图标，失败回退字母 |
| `bridge/agents/minimax-code.json` | MiniMax Code | 收件箱 + 宿主会话认领 | 自动提取本机 MiniMax Code（256px） |
| `bridge/agents/deepseek-harness.json` | DeepSeek Harness | 收件箱 + 会话认领 | 自动提取本机 DeepSeek Harness（256px） |

## 契约

- 配置字段见 `tools/bridge/README.md`；接入规范：`docs/AGENT_CONNECTOR_GUIDE.md`、`docs/connector-manifest.schema.json`。
- 图标原则：**只用宿主软件本身的图标**（自动提取），禁止手绘或生成。
- 实验与自检脚本一律不放本目录；确需保留的放 `tests/`。
- 宿主会话通过 `AGENTDOCK_AGENTS=<id>` 只加载自己关心的 Agent。

## 宿主接入

| 宿主 | 入口 |
| --- | --- |
| DeepSeek Harness | `dsh/agentdock-mcp-bundle/`（stdio MCP，已设 `AGENTDOCK_AGENTS=dsh-agentdock`） |
| Codex | `tools/bridge/launch-codex.cmd`（config.toml 指向它） |
| MiniMax Code | MCP 配置指向 `tools/bridge/server.mjs`，env `AGENTDOCK_AGENTS=mcode-agentdock` |
