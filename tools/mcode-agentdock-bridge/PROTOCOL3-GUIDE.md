# AgentDock 协议 3 接入指南（MiniMax Code 视角）

本文件记录 **协议 3**（当前 AgentDock 版本）的契约变化、我方连接器的实现取舍，以及每条结论的实测证据。
同目录的 `PROTOCOL2-GUIDE.md` 是协议 2 时代的文档，仍保留用于对照；
`REGISTRATION-GUIDE.md` 是工程方留下的告示。

本轮改动全部落在 `tools/mcode-agentdock-bridge/`，`src/`、`docs/`、`tests/`、`connector/` 只读未改。

## 1. 协议 3 相对协议 2 变了什么

| 变化点 | 协议 2 | 协议 3 |
|---|---|---|
| MCP 工具数 | 12 | **13**，新增 `agentdock_detach` |
| 注册契约 | 必须给 `callbackUrl` | `callbackUrl` 可空，但 **必须**给 `launch` 之一 |
| AgentInfo 字段 | `isAvailable` / `lastSeenAt` | 增加 **`canLaunchOffline`** |
| 下线动作 | `unregister`（删记录） | 新增 `detach`（离线但**保留挂载历史**） |
| 离线可接任务 | 否 | **可以**：有启动规格的 Agent 离线时也能接任务 |
| 一次性执行器 | 无 | `src/AgentDock.Core/AgentLaunchRunner.cs` |
| 官方连接器运行时 | 无 | 工程自带 `connector/`（index.mjs + adapters） |

关键源码位置：

- `src/AgentDock.Core/AgentRegistration.cs`：`AgentLaunchSpec` 与 `AgentRegistrationRequest(Launch)`
- `src/AgentDock.Core/AgentLaunchRunner.cs`：拉起一次性 worker，stdin 收 `RemoteTaskPayload`，
  stdout 逐行输出 `{"type":"progress|completed|failed",...}`；退出码 0 但没有非空 completed 记为失败
- `src/AgentDock.Core/RemoteAgentAdapter.cs`：在线回调 → 回调超时/不可达 → 回退启动规格
- `src/AgentDock.Core/AgentOrchestrator.cs`：`RequireAgent` 放行 `IsAvailable == false && CanLaunchOffline == true`
- `src/AgentDock.Service/AgentRegistry.cs`：注册表、`detach`/`unregister`、心跳超时（`max(30, 3×heartbeat)`）标离线

**退出语义变了**：官方运行时的 `stop()` 现在调 `detach`，不再是 `unregister`。
所以「连接器退出后注册记录应该消失」是协议 2 的旧预期，协议 3 下正确预期是
「记录仍在，但 `isAvailable=false`、挂载历史保留」。

## 2. 字段名契约（最容易踩的一处）

| 场景 | 正确的字段 |
|---|---|
| HTTP `POST /api/agents` | `launch`（对象） |
| MCP `agentdock_register` | `launchCommand` / `launchArgsJson` / `launchWorkingDirectory` / `launchMode` |

`launchSpec` **不是**服务端的字段名：ASP.NET 会静默忽略未知字段，
于是「看起来注册成功了，`canLaunchOffline` 却永远是 false」，离线唤醒永久失效。

我在协议 3 首轮审查时实测到过这个错配（HTTP 注册带 `launchSpec` 键 → 400；
带 `callbackUrl` 时不报错但启动规格被丢弃），当时的规避办法是用 MCP `agentdock_register` 补登记。
当前 `connector/index.mjs` 的注册体已经是 `launch` 字段，
所以我方连接器里的 MCP 补登记现在只作为**双保险**保留（见 §4）。

## 3. 离线唤醒的完整链路（实测通过）

```
连接器注册（带 launch 规格） → detach（离线，历史保留）
    → 建任务派给它（协议 3 允许离线 Agent 接任务）
    → 服务端用保存的启动规格拉起一次性 worker
    → worker 从 stdin 读 RemoteTaskPayload，跑 runner，stdout 输出 completed
    → 服务端合并产物回仓库，任务 Completed
```

实测证据见 `selftest-offline.mjs`（11 项断言全过），其中关键两条断言：

- `rawOutput` 含「历史挂载启动规格」→ 证明走的是离线回退分支，不是在线回调；
- 仓库里出现 `selftest-offline.txt` → 证明 worker 的产物真的合并回去了。

## 4. 我方连接器（`server.mjs`，版本 3.1.0）

定位是**薄适配**：注册、心跳、回调、回报、离线 worker 这些机制全部复用官方运行时
`connector/index.mjs`，我方只补三件运行时还没替调用方解决的事：

1. **临时端口**：回调地址端口固定为 0，由系统分配。
   固定端口在「上一个实例还没退出」时会 EADDRINUSE，表现为注册静默失败、回调地址指向死端口。
2. **周期性重新登记**：每 30 秒用 MCP `agentdock_register` 重新登记一次。
   一是保证启动规格用正确的字段名落库，二是保证服务端保存的回调地址**一定指向一个活着的实例** ——
   同一个 Agent ID 即使有多个实例在跑（宿主会话实例 + 守护实例），落库地址也不会变成死端口。
3. **inbox 扫描**：`tasks-inbox/` 是共享目录，扫描它就能列出并认领由别的实例收下的任务，
   这样「回调端口归另一个实例」时宿主会话依然能接手任务。

四种启动形态：

| 参数 | 用途 |
|---|---|
| （无参数） | 宿主会话的 stdio MCP server；收到 initialize/tools 请求后开始连接器 |
| `--connector` | 纯连接器：启动即注册并心跳，不等 MCP 请求（历史脚本用的形态） |
| `--daemon` | 守护实例：stdin 关闭后不退出，持续保持注册、心跳与回调监听 |
| `--worker --agent <id> --manifest <path>` | 一次性 worker：被服务端用启动规格拉起 |

> 守护实例要手工收尾时，先 `POST /api/agents/{id}/detach` 再杀进程：
> Windows 上 `kill` 不会触发优雅退出，`detach` 才是干净的下线方式。

## 5. 清单

| 清单 | Agent ID | 用途 |
|---|---|---|
| `agentdock.connector.json` | `mcode-agentdock` | 生产注册（宿主 MCP 配置指向它） |
| `handoff.connector.json` | `mcode-handoff-agent` | 交接自检，独立 inbox，不碰生产注册 |
| `selftest.connector.json` | `mcode-selftest-agent` | runner 型，带启动规格，验证离线唤醒 |
| `e2e.connector.json` | `mcode-e2e` + `mcode-e2e-reviewer` | 多 Agent 协同端到端 |

四份清单都通过 `node validate-manifest.mjs <清单路径>`（官方 schema + 注册策略双重校验）。
注意 `agent` 段不允许 `avatarGlyph`/`accentHex`，这两个字段放在 `metadata` 里由连接器映射进注册请求。

## 6. 自检脚本与最近一次结果

| 脚本 | 覆盖内容 | 结果 |
|---|---|---|
| `selftest-offline.mjs` | 协议 3 离线唤醒端到端 | **11/11 PASS** |
| `two-instance-check.mjs` | 同一 Agent ID 双实例并发 + 在途任务跨重新登记周期 | **7/7 PASS** |
| `handoff-check.mjs` | 收单 → 宿主认领 → 显式回报 → detach 语义 | **11/11 PASS** |
| `demo-coordination.mjs` | 主 Agent 收任务 → 委派 → 子任务完成 → 两级合并 | **12/12 PASS** |
| `selftest.mjs` | 工具面无重名、13 个原生工具齐全、注册/心跳/注销闭环、清单合规、令牌不落盘 | **15/15 PASS** |
| `peer-check.mjs` | 注册对端、双向消息、状态快照 | **6/6 PASS** |
| `inspect-tools.mjs` | 工具面清单 | 17 个，**无重名** |
| `validate-manifest.mjs` | 四份清单 | 全部 VALID |

`selftest.mjs` 与 `PROTOCOL2-GUIDE.md` 是工程方 agent 在并行改的文件，本轮只读不改；
需要新增验证时另起文件名（本轮新增 `selftest-offline.mjs`、`handoff.connector.json`）。

## 7. 给工程方的两条事实（只上报，未改工程方文件）

1. `connector/index.mjs` 的注册体字段名必须是 `launch`；写成 `launchSpec` 会被静默忽略，
   表现为「注册成功但 `canLaunchOffline` 永远 false」，离线唤醒失效。当前文件已经是 `launch`。
2. `connector/index.mjs` 的 `stop()` 走 `detach`（保留挂载历史）。
   下游脚本若还按协议 2 断言「退出后注册消失」，需要改成断言「离线但记录保留」。

## 8. 工具面（协议 3，17 个）

```
agentdock_list_agents   agentdock_register       agentdock_detach
agentdock_heartbeat     agentdock_create_task    agentdock_state
agentdock_delegate      agentdock_wait_task      agentdock_report_progress
agentdock_complete_task agentdock_fail_task      agentdock_request_input
agentdock_send_message
agentdock_connector_status                          （运行时自带）
mcode_agentdock_connector_status  mcode_agentdock_pending_tasks  mcode_agentdock_claim_task
```

13 个原生工具原样转发（不重复实现，避免同名冲突），3 个 `mcode_*` 是本连接器自己的本地工具。
