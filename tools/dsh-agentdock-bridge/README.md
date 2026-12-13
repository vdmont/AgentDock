# DeepSeek Harness ↔ AgentDock 桥接器

让 DeepSeek Harness（DSH）会话挂上 AgentDock 塔台：

- **塔台侧**：会话启动即以 `dsh-agentdock` 身份注册进塔台（图标、心跳、离线启动规格），出现在主界面 Agent 列表里；
- **会话侧**：通过 DSH 的 MCP bundle 挂载本目录的 `server.mjs`（stdio MCP），会话内出现：
  - `mcp__agentdock__agentdock_*`：原样转发自 AgentDock 服务（list_agents / create_task / delegate / state / wait_task / report_progress / complete_task / fail_task …）；
  - `mcp__agentdock__dsh_agentdock_*`：认领塔台派给本会话的任务并回报进展/完成/失败。

## 目录

- `server.mjs`：stdio MCP 服务器 + 连接器运行时（复用 `connector/index.mjs`）。
- `agentdock.connector.json`：连接器清单（协议 3，与 mcode 桥同构）。
- `dsh-icon.png`：Agent 图标，启动时自动铺到 `%LOCALAPPDATA%\AgentDock\icons\dsh.png`。
- `tasks-inbox/`：塔台派发任务的收件箱（运行时生成，已 gitignore）。

## DSH 侧接入

仓库内 `dsh/agentdock-mcp-bundle/` 是配置型 DSH bundle，`cordis.patch.yml` 插入
`@deepseek-ai/dsh-mcp-client`（stdio），指向本目录的 `server.mjs`。安装：

1. **Plugins** > **Add plugin**，选择 `dsh/agentdock-mcp-bundle/` 目录；
2. 或让 Agent 调用 `plugin_manager` 的 `install_bundle`，target 为该目录的绝对路径。

安装后**新会话**即挂载 `mcp__agentdock__*` 工具。前提：AgentDock 服务在跑（托盘驻留或设置里"启动时自动拉起本地服务"开启），本机 `node` ≥ 18 在 PATH 上。

## 任务怎么进来

1. 塔台上任意会话/Agent 派任务给 `dsh-agentdock`（或它离线时用保存的启动规格唤醒 worker）；
2. 任务经本机回环回调落进 `tasks-inbox/<taskId>.json`；
3. DSH 会话调 `mcp__agentdock__dsh_agentdock_pending_tasks` 查看待办；
4. `dsh_agentdock_claim_task` 认领（返回完整载荷：提示词、工作区、回报地址）；
5. 干活，期间 `dsh_agentdock_progress` 回报进展；
6. `dsh_agentdock_complete` 提交非空总结（AgentDock 校验真实文件变更后完成任务并合并），失败用 `dsh_agentdock_fail`。

## 环境变量

| 变量 | 说明 |
| --- | --- |
| `AGENTDOCK_MANIFEST` | 清单路径（默认同目录） |
| `AGENTDOCK_INBOX` | 收件箱目录（默认同目录 `tasks-inbox`） |
| `AGENTDOCK_SERVICE_BASE_URL` | 服务地址（默认 `http://127.0.0.1:18765`） |
| `AGENTDOCK_BRIDGE_DEBUG=1` | stderr 调试日志 |
| `AGENTDOCK_DISABLE_REGISTRATION=1` | 只起 MCP 服务器，不注册 |

## 守护与自检

```powershell
node server.mjs --connector --daemon   # 常驻：注册 + 心跳 + 收任务，不开 MCP
node server.mjs --worker               # 离线唤醒的一次性 worker（塔台自动调用）
```

会话正常退出时连接器 `detach`：注册保留、显示离线、可被塔台用启动规格唤醒。
