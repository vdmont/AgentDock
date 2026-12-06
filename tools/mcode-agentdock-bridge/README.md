# mcode-agentdock-bridge

MiniMax Code 接入本机 AgentDock 调度中枢（协议 3）的连接器与自检脚本。

## 组成

| 文件 | 作用 |
|---|---|
| `server.mjs` | 连接器本体：stdio MCP 桥接 + 回环任务回调 + 启动规格补登记 |
| `agentdock.connector.json` | 生产清单（Agent ID `mcode-agentdock`），宿主 MCP 配置指向它 |
| `handoff.connector.json` | 交接自检专用清单（独立 Agent ID 与 inbox） |
| `selftest.connector.json` | 离线唤醒自检清单（runner 型，带启动规格） |
| `e2e.connector.json` | 多 Agent 协同端到端清单 |
| `selftest-offline.mjs` | **协议 3 离线唤醒端到端自检**（新增） |
| `two-instance-check.mjs` | **同一 Agent ID 双实例并发 + 在途任务跨重新登记周期自检**（新增） |
| `selftest.mjs` / `peer-check.mjs` / `demo-coordination.mjs` / `handoff-check.mjs` | 其余自检脚本 |
| `validate-manifest.mjs` | 清单校验（官方 schema + 注册策略） |
| `inspect-tools.mjs` | 工具面诊断（应为 17 个、无重名） |
| `PROTOCOL3-GUIDE.md` | **协议 3 接入指南（当前版本）** |
| `PROTOCOL2-GUIDE.md` | 协议 2 时代的指南，留作对照 |
| `logs/` | 守护实例的运行日志 |

## 运行形态

```powershell
# 宿主会话（默认）：stdio MCP server，收到 MCP 请求后开始连接器
node server.mjs

# 纯连接器：启动即注册并心跳
node server.mjs --connector --manifest .\handoff.connector.json

# 守护实例：stdin 关闭后继续注册、心跳、监听回调
node server.mjs --daemon

# 一次性 worker（由服务端按启动规格拉起，不要手工跑）
node server.mjs --worker --agent <agentId> --manifest <manifestPath>
```

## 自检

```powershell
node validate-manifest.mjs            # 清单合规
node inspect-tools.mjs                # 工具面（17 个，无重名）
node selftest-offline.mjs             # 协议 3 离线唤醒端到端
node two-instance-check.mjs           # 双实例并发与在途任务自愈
node handoff-check.mjs                # 宿主会话交接
node demo-coordination.mjs            # 多 Agent 协同
node selftest.mjs                     # 工程方维护的协议自检
node peer-check.mjs                   # 对端消息
```

细节见 `PROTOCOL3-GUIDE.md`。
