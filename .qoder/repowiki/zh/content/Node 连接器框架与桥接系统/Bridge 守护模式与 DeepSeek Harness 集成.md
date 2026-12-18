# Bridge 守护模式与 DeepSeek Harness 集成

<cite>
**本文引用的文件**   
- [server.mjs](file://tools/bridge/server.mjs)
- [connector/index.mjs](file://connector/index.mjs)
- [deepseek-harness.json](file://tools/bridge/agents/deepseek-harness.json)
- [codex.json](file://tools/bridge/agents/codex.json)
- [minimax-code.json](file://tools/bridge/agents/minimax-code.json)
- [cordis.patch.yml](file://dsh/agentdock-mcp-bundle/cordis.patch.yml)
- [package.json](file://dsh/agentdock-mcp-bundle/package.json)
</cite>

## 目录

1. [简介](#简介)
2. [项目结构与设计目标](#项目结构与设计目标)
3. [命令行参数启动矩阵](#命令行参数启动矩阵)
4. [环境变量生效范围与调试用途](#环境变量生效范围与调试用途)
5. [agents 清单加载规范](#agents-清单加载规范)
6. [图标解析与桥接接收件箱语义](#图标解析与桥接接收件箱语义)
7. [Connector 创建与离线唤醒机制](#connector-创建与离线唤醒机制)
8. [MCP 工具面与服务端职责边界](#mcp-工具面与服务端职责边界)
9. [DeepSeek Harness 插件配置逐项说明](#deepseek-harness-插件配置逐项说明)
10. [运维命令示例与常见故障排查](#运维命令示例与常见故障排查)
11. [性能注意事项与容量控制](#性能注意事项与容量控制)
12. [结论](#结论)

## 简介

`tools/bridge/server.mjs` 是 AgentDock 的 magpie 式通用桥实现：它只有一份可执行代码，把多个 `agents/*.json` 配置文件转成多个 connector。每个 Agent 的标识、图标、回调、心跳、执行超时和连接方式全部来自 JSON；调用方通过 MCP stdio 暴露的工具完成 agent 注册维护、任务认领、进度回报、任务完成和邮件收发。

这个设计把“程序逻辑”和“Agent 接入差异”彻底分开。新增 Agent 通常只需新增或修改一个 JSON 清单，而不需要编译或重写核心桥逻辑。DeepSeek Harness 通过 `dsh/agentdock-mcp-bundle` 的 cordis patch 以 `transport: stdio` 的形式接入塔台，并把 `AGENTDOCK_AGENTS` 限定为自身实例。

## 项目结构与设计目标

```mermaid
graph TB
    Cordis["Cordis 调度器"]
    Bridge["tools/bridge/server.mjs<br/>magpie 通用桥"]
    ConnectorIndex["connector/index.mjs<br/>Connector 与 MCP Server"]
    AgentsDir["tools/bridge/agents/*.json"]
    InboxRoot["AGENTDOCK_INBOX/<br/>tasks-inbox"]
    Service["AgentDock 服务<br/>/api/agents 与 /mcp"]
    Runner["adapterFor 适配器"]
    IconResolver["vendor-icon.mjs<br/>图标解析"]

    Cordis -->|"stdio MCP"| Bridge
    Bridge -->|"读取并过滤"| AgentsDir
    Bridge -->|"实例化"| ConnectorIndex
    ConnectorIndex -->|"HTTP 回调"| Service
    ConnectorIndex -->|"执行任务"| Runner
    Runner -->|"inbox 类型写入"| InboxRoot
    Bridge -->|"解析 iconUrl/iconKeywords"| IconResolver
```

**图表来源**
- [server.mjs:1-200](file://tools/bridge/server.mjs#L1-L200)
- [connector/index.mjs:1-200](file://connector/index.mjs#L1-L200)
- [connector/index.mjs:200-550](file://connector/index.mjs#L200-L550)
- [deepseek-harness.json:1-33](file://tools/bridge/agents/deepseek-harness.json#L1-L33)

Bridge 的核心职责包括：

| 职责 | 实现位置 | 说明 |
|---|---|---|
| 参数解析 | [server.mjs:41-66](file://tools/bridge/server.mjs#L41-L66) | 识别 daemon、connector、worker 及 worker agent 索引 |
| 清单扫描 | [server.mjs:132-190](file://tools/bridge/server.mjs#L132-L190) | 读取 agents 目录、跳过无效 manifest、应用 AGENTDOCK_AGENTS 过滤 |
| 连接器装配 | [server.mjs:192-236](file://tools/bridge/server.mjs#L192-L236) | adapterFor + AgentDockConnector + launchSpec |
| 适配器选择 | [server.mjs:192-206](file://tools/bridge/server.mjs#L192-L206) | inbox、runner、codex 三种连接策略 |
| 任务认领 | [server.mjs:201-236](file://tools/bridge/server.mjs#L201-L236)、[server.mjs:396-425](file://tools/bridge/server.mjs#L396-L425) | 内存 Map 与 tasks-inbox 磁盘标记双写 |
| 维护重登记 | [server.mjs:238-277](file://tools/bridge/server.mjs#L238-L277) | 定期通过 MCP 修复 callbackUrl 与 launchSpec |
| MCP 工具面 | [server.mjs:428-625](file://tools/bridge/server.mjs#L428-L625) | bridge_* 本地操作，agentdock_* 转发到服务端 |

**本节来源**
- [server.mjs:1-236](file://tools/bridge/server.mjs#L1-L236)
- [connector/index.mjs:1-200](file://connector/index.mjs#L1-L200)

## 命令行参数启动矩阵

```mermaid
flowchart TD
    Start(["进程启动"]) --> Parse["解析 argv"]
    Parse --> Worker{"--worker ?"}
    Worker -->|"是"| LoadOne["loadAgentSpecs"]
    LoadOne --> Select{"有 --agent id ?"}
    Select -->|"有"| Pick["按 id 取指定清单<br/>找不到则回退 specs[0]"]
    Select -->|"无"| Default["使用 specs[0]"]
    Pick --> RunWorker["runWorker(connector)<br/>registrationEnabled=false"]
    Default --> RunWorker
    Worker -->|"否"| LoadAll["loadAgentSpecs 加载全部"]
    LoadAll --> Filters{"AGENTDOCK_DISABLE_REGISTRATION=1 ?"}
    Filters -->|"是"| NoRegister["connectors 仅 start<br/>不调用 register"]
    Filters -->|"否"| RegisterAll["connectors.start 注册并心跳"]
    RegisterAll --> StartStdio["runStdioMcpServer"]
    NoRegister --> StartStdio
    StartStdio --> Mode{"DAEMON 或 CONNECTOR_ONLY ?"}
    Mode -->|"是"| Background["异步 connector.start"]
    Mode -->|"否"| Foreground["同步 connector.start 后阻塞"]
```

**图表来源**
- [server.mjs:41-66](file://tools/bridge/server.mjs#L41-L66)
- [server.mjs:279-301](file://tools/bridge/server.mjs#L279-L301)
- [server.mjs:595-625](file://tools/bridge/server.mjs#L595-L625)

| 入口形态 | 判断条件 | --startPromise 行为 | MCP server | stdio worker | 典型用途 |
|---|---|---|---|---|---|
| 隐式 daemon | 未提供参数 | connectors.start 在 DAEMON/CONNECTOR_ONLY 分支中异步运行 | 始终启用 | 不直接运行 worker | 常驻节点注册、收心跳、持续处理回调 |
| `--daemon` | argv 含 `--daemon` | 同上 | 始终启用 | 不直接运行 worker | 明确要求守护进程语义的脚本包装层 |
| `--connector` | argv 含 `--connector` | 同上 | 始终启用 | 不直接运行 worker | 纯连接器模式，不开启离线启动引导以外的 MCP 流程语义 |
| `--worker` | argv 含 `--worker` | 立即 loadAgentSpecs，并构造单个 registrationEnabled=false connector | 不启用 runStdioMcpServer | 立即调用 runWorker | 离线唤醒或一次性任务执行 |
| `--worker --agent <id>` | 同时出现两者 | 由 workerAgentIndex 定位 CLI 参数 | 不启用 runStdioMcpServer | 优先使用指定 id 清单，找不到再回退 specs[0] | 塔台唤醒时精确复用同一 Agent 的配置 |

`--startPromise` 的实际效果集中在两处：

1. `AgentDockConnector.start()` 会返回 `_startPromise`；重复调用返回同一个 Promise，失败时记录 `_lastError` 并进入维护周期，而不会抛出阻塞上层启动。
2. `server.mjs` 在非 worker 模式下通过 `composite.start()` 统一触发所有 connector 启动，并在 DAEMON 或 CONNECTOR_ONLY 时改为 `.catch(...)` 的后台启动。

**本节来源**
- [server.mjs:41-66](file://tools/bridge/server.mjs#L41-L66)
- [server.mjs:279-301](file://tools/bridge/server.mjs#L279-L301)
- [server.mjs:595-625](file://tools/bridge/server.mjs#L595-L625)
- [connector/index.mjs:200-240](file://connector/index.mjs#L200-L240)

## 环境变量生效范围与调试用途

| 环境变量 | 生效阶段 | 默认值或判定规则 | 主要用途 |
|---|---|---|---|
| `AGENTDOCK_BRIDGE_DIR` | 模块初始化 | 不存在时使用 `scriptPath` 所在目录 | 指定 bridge 根目录，避免相对路径依赖工作目录 |
| `AGENTDOCK_INBOX` | 模块初始化 | `BRIDGE_DIR/tasks-inbox` | 覆盖所有 inbox type Agent 的任务落盘根目录 |
| `AGENTDOCK_SERVICE_BASE_URL` | 模块初始化 | `http://127.0.0.1:18765`，尾斜杠被归一化 | 指向当前进程使用的 AgentDock 服务地址 |
| `AGENTDOCK_AGENTS` | 清单加载与工作区路由 | 空字符串表示不限制 | 逗号分隔 Agent id，过滤不在列表中的 manifest |
| `AGENTDOCK_BRIDGE_DEBUG` | 全局日志 | 严格等于 `"1"` 时启用 stderr 前缀输出 | 查看 skipped manifest、re-registered 等关键动作 |
| `AGENTDOCK_DISABLE_REGISTRATION` | connector 构建 | 严格等于 `"1"` 时设为 false | 只起 MCP server，不向 `/api/agents` 注册 |
| `AGENTDOCK_TOKEN_PATH` | connector 运行时 | connector 内 `defaultTokenPath()` | 自定义令牌位置，避免泄露到对话文本 |
| `LOCALAPPDATA` | token 计算期 | 用户本地目录 | 缺省令牌路径父目录 |
| `HOME` 等价位置 | token 计算期 | AppData Local 不可用时的回退 | connector 内 defaultTokenPath 兼容非 Windows 环境 |

注意：`AGENTDOCK_BRIDGE_DEBUG` 是字符串匹配，其他数字型变量如 `callbackPort`、`heartbeatSeconds`、`executionTimeoutSeconds` 由各自解析器转换后再校验。

`AGENTDOCK_BRIDGE_DIR` 决定 AGENTS_DIR 与默认 INBOX_ROOT；`AGENTDOCK_SERVICE_BASE_URL` 影响所有 `/api/agents*`、detach、heartbeat、/mcp 请求；`AGENTDOCK_TOKEN_PATH` 影响 connector 每次读取令牌的 IO 源，并通过状态接口对外暴露。

**本节来源**
- [server.mjs:20-41](file://tools/bridge/server.mjs#L20-L41)
- [connector/index.mjs:15-40](file://connector/index.mjs#L15-L40)
- [connector/index.mjs:420-470](file://connector/index.mjs#L420-L470)

## agents 清单加载规范

`loadAgentSpecs` 的行为不是简单 readdir + JSON.parse，而是带明确拒绝语义的装配流水线：

```mermaid
flowchart TD
    ReadDir["读取 AGENTS_DIR"] --> DirError{"目录可读？"}
    DirError -->|"否"| ThrowAgents["抛出 agents 目录不可读异常"]
    DirError -->|"是"| CollectJson["收集 *.json 并按文件名排序"]
    CollectJson --> Iterate{"遍历清单"}
    Iterate --> ParseError{"JSON 语法有效？"}
    ParseError -->|"否"| SkipSyntax["stderr 记录并跳过"]
    ParseError -->|"是"| HasId{"manifest.agent.id 存在？"}
    HasId -->|"否"| SkipId["stderr 记录并跳过"]
    HasId -->|"是"| Wanted{"AGENTDOCK_AGENTS 为空或被包含？"}
    Wanted -->|"否"| SkipFilter["静默跳过该清单"]
    Wanted -->|"是"| BuildSpec["构建 spec 对象"]
    BuildSpec --> Glyph["avatarGlyph = metadata.avatarGlyph 或 id 前两个大写字符"]
    Glyph --> Capabilities["capabilities = manifest.capabilities || defaultCapabilities"]
    Capabilities --> Callback["callbackUrl = fixedCallbackPort 合法时使用固定端口"]
    Callback --> Inbox["inboxDir = AGENTDOCK_INBOX/id"]
    Inbox --> ResolveIcon["resolveAgentIcon(spec)"]
    ResolveIcon --> Append["加入 specs"]
    Append --> More{"还有清单？"}
    More -->|"是"| Iterate
    More -->|"否"| Count{"specs 长度大于 0？"}
    Count -->|"否"| ThrowEmpty["抛出没有可加载 Agent 配置异常"]
    Count -->|"是"| Return["返回 specs 数组"]
```

**图表来源**
- [server.mjs:132-190](file://tools/bridge/server.mjs#L132-L190)
- [server.mjs:192-206](file://tools/bridge/server.mjs#L192-L206)

#### 字段处理顺序与优先级

1. **读取清单**：仅接受以 `.json` 结尾的文件，并按文件名排序保证确定性。
2. **解析 manifest**：解析失败只记录到调试日志，继续尝试下一个文件。
3. **强制保留 `agent.id`**：缺失 `agent.id` 的 manifest 被丢弃。
4. **AGENTDOCK_AGENTS 过滤**：过滤发生在 spec 构建之前，因此不存在的 id 不会被报错，只是从结果中消失。
5. **基础 spec 合并**：先展开 `manifest.agent`，随后填充 avatarGlyph、accentHex、iconUrl、iconKeywords、metadata、capabilities、callbackUrl、callbackPath、connection、callback、inboxDir。
6. **avatarGlyph 推断**：显式 `metadata.avatarGlyph` 优先；否则取 `agent.id` 的前两个字符的大写形式。
7. **capabilities 合并**：清单中的 capabilities 完全覆盖内置默认值，而不是逐字段 merge。
8. **callback.url 解析**：`fixedCallbackPort` 失败时返回 null；合法端口才会生成 `callbackUrl`，否则桥仍可用但无法作为 inbound task source。
9. **inboxDir**：始终以 `AGENTDOCK_INBOX/id` 作为 inbox Agent 的目录名。
10. **iconUrl 计算**：最后对完整 spec 调用 `resolveAgentIcon`，使 iconUrl 可能引用 inboxDir 下的图标文件。
11. **空结果保护**：全部清单被跳过、无效或被 AGENTDOCK_AGENTS 过滤掉时，抛出“没有可加载 Agent 配置”异常。

#### 默认能力

| 能力 | 默认值 | 说明 |
|---|---:|---|
| canLead | true | 允许发起会话引导类任务 |
| canCode | true | 允许代码类任务 |
| canReview | true | 允许评审相关任务 |
| canUseTools | true | 可使用 MCP 工具面 |
| supportsStreaming | true | 支持流式进展 |
| supportsApproval | true | 支持需要人工审批的工作流 |

#### 三个已有清单的差异

| 清单 | agent.id | connection.type | 典型收件人 |
|---|---|---|---|
| deepseek-harness.json | dsh-agentdock | inbox | DeepSeek Harness 宿主会话认领 |
| codex.json | codex | codex | Codex CLI 适配器 |
| minimax-code.json | mcode-agentdock | inbox | MiniMax Code 宿主会话认领 |

**本节来源**
- [server.mjs:110-130](file://tools/bridge/server.mjs#L110-L130)
- [server.mjs:132-190](file://tools/bridge/server.mjs#L132-L190)
- [deepseek-harness.json:1-33](file://tools/bridge/agents/deepseek-harness.json#L1-L33)
- [codex.json:1-33](file://tools/bridge/agents/codex.json#L1-L33)
- [minimax-code.json:1-33](file://tools/bridge/agents/minimax-code.json#L1-L33)

## 图标解析与桥接接收件箱语义

### resolveIconUrl

`resolveIconUrl` 负责把 metadata.iconUrl 扩展为绝对 file URL 或原始 URI：

| 输入形态 | 输出 |
|---|---|
| 空值 | null |
| `%VAR%` | 替换 process.env[VAR]；值为空时会得到 `file:///` |
| 已带协议且符合 `a-z:/` 前导格式 | 原样返回 |
| 相对路径或绝对路径 | 转换为小写 `file://` 加平台路径正斜杠规范化结果 |

因此配置应优先写成绝对路径或明确协议 URL；只有 `%` 形式的显式扩展变量才真正参与 shell 环境变量替换。

### resolveAgentIcon

```mermaid
flowchart TD
    Spec["spec.metadata.iconUrl"] --> Exists{"是否存在？"}
    Exists -->|"是"| IsExe{"exe 路径？"}
    IsExe -->|"是"| ExtractExe["extractExeIcon(agentId, exePath)"]
    ExtractExe --> ExePng{"找到 PNG？"}
    ExePng -->|"是"| FilePng["转为 file URL"]
    ExePng -->|"否"| NullExe["返回 null"]
    IsExe -->|"否"| ReturnRaw["返回原始 URL"]
    Exists -->|"否"| Keywords["keywords = iconKeywords 或 [displayName]"]
    Keywords --> Vendor["extractVendorIcon"]
    Vendor --> Found{"找到资源？"}
    Found -->|"是"| VendorUrl["转为 file URL"]
    Found -->|"否"| NoIcon["不上传头像，由塔台显示字母头像"]
```

**图表来源**
- [server.mjs:68-108](file://tools/bridge/server.mjs#L68-L108)

图标解析采用“真实软件图标”原则：

1. 显式 `metadata.iconUrl` 最高优先。
2. 若指向 exe，则提取其内置图标资源。
3. 否则按 `metadata.iconKeywords` 搜索本机安装软件；当元数据为空时使用 `agent.displayName`。
4. 全部失败时返回 null，让上游服务显示默认头像。

### 桥接接收件箱文件分配语义

inbox type 的 connector 会把派发的任务序列化为 `<taskId>.json`，并存入 `spec.inboxDir`。具体职责如下：

| 步骤 | 责任方 | 关键字段 |
|---|---|---|
| 任务到达 | connector._handleCallback | taskId、agentId、prompt、repositoryPath、workspacePath、branchName、serviceBaseUrl、mcpEndpoint、progressUrl、completeUrl、failureUrl |
| 内存待办 | connector._tasks | status=accepted，claimed=false |
| 执行驱动 | adapter.execute | progress、completed、failed、question、approval |
| 任务未完成 | adapter 未产出终态 | 内存 status 回退为 pending |
| 用户认领 | bridge_claim_task | 设置 claimed=true、claimedAt |
| 磁盘认领 | claimInboxTask | 写入 `inboxDir/<taskId>.json.claimed` 与 claimedAt ISO 时间戳 |
| 汇报进展 | bridge_progress | 调用 agentdock_report_progress |
| 完成任务 | bridge_complete | 校验 summary 非空，调用 agentdock_complete_task |
| 报告失败 | bridge_fail | 调用 agentdock_fail_task |

```mermaid
sequenceDiagram
    participant Service as "AgentDock 服务"
    participant Connector as "connector/index.mjs"
    participant Adapter as "ManualInboxAdapter"
    participant Bridge as "server.mjs bridge_claim_task"

    Service->>Connector: POST callbackPath
    Connector->>Connector: _validatePayload
    Connector->>Adapter: execute(task.payload)
    Note over Adapter: 未产出 completed/failed 时回退 pending
    Connector-->>Service: 202 accepted
    Service->>Bridge: bridge_claim_task(taskId)
    Bridge->>Connector: claimTask(taskId)
    Connector->>Adapter: claimTask? (可选)
    Bridge->>Bridge: claimInboxTask(inboxDir/taskId.json)
    Bridge-->>Service: 认领结果及待办详情
```

**图表来源**
- [server.mjs:201-236](file://tools/bridge/server.mjs#L201-L236)
- [server.mjs:396-425](file://tools/bridge/server.mjs#L396-L425)
- [connector/index.mjs:470-550](file://connector/index.mjs#L470-L550)

重要约束：

- 同一个 taskId 重复回调会返回 `202 accepted duplicate=true`，不会覆盖既有任务。
- `_tasks` 超过 200 项时会删除最早项，防止内存无限增长。
- inbox 认领只改变 in-memory 与 on-disk 状态，不自动汇报完成；完成必须由 host 会话显式调用 completion。

**本节来源**
- [server.mjs:68-108](file://tools/bridge/server.mjs#L68-L108)
- [server.mjs:201-236](file://tools/bridge/server.mjs#L201-L236)
- [server.mjs:396-425](file://tools/bridge/server.mjs#L396-L425)
- [connector/index.mjs:470-550](file://connector/index.mjs#L470-L550)

## Connector 创建与离线唤醒机制

```mermaid
flowchart LR
    Spec["Agent 清单"] --> CreateConnector["createConnector(spec)"]
    CreateConnector --> Token["tokenPath=AGENTDOCK_TOKEN_PATH"]
    CreateConnector --> Base["SERVICE_BASE"]
    CreateConnector --> Meta["agent 元信息"]
    CreateConnector --> Adapters["adapterFor(spec)"]
    CreateConnector --> LaunchSpec["launchSpec.command/process.execPath"]
    CreateConnector --> Args["args=[process.execPath,<br/>server.mjs,--worker,<br/>--agent,id]"]
    CreateConnector --> Mode["mode=stdin-json"]
    Adapters --> Runner{"connection.type"}
    Runner -->|"inbox"| ManualInbox["manual-inbox.mjs"]
    Runner -->|"runner"| RunnerAdapter["runner.mjs"]
    Runner -->|"codex"| CodexAdapter["codex.mjs"]
    LaunchSpec --> OfflineWake["离线唤醒重新进入同一路径"]
```

**图表来源**
- [server.mjs:192-236](file://tools/bridge/server.mjs#L192-L236)

`createConnector` 传递的关键配置包括：

| 字段 | 来源 | 作用 |
|---|---|---|
| `tokenPath` | `AGENTDOCK_TOKEN_PATH` | connector 读取服务令牌的本地路径 |
| `serviceBaseUrl` | `AGENTDOCK_SERVICE_BASE_URL` | `/api/agents`、`/mcp`、detach、heartbeat 的目标 |
| `agent` | manifest.agent+metadata | displayName、kind、avatarGlyph、accentHex、iconUrl、capabilities |
| `adapter` | adapterFor | 根据 connection.type 确定实际执行方式 |
| `callbackPath` | callback.url 的路径部分 | HTTP 回调匹配必须一致 |
| `callbackUrl` | `http://127.0.0.1:<port>/agentdock/tasks` | 仅当 fixedCallbackPort 成功时写入 |
| `heartbeatSeconds` | callback.heartbeatSeconds，默认 30 | 注册与维护间隔 |
| `executionTimeoutSeconds` | callback.executionTimeoutSeconds，默认 1800 | 任务超时与失败通知 |
| `launchSpec` | 本桥静态构造 | 让服务保存离线拉起参数 |
| `launchSpec.mode` | 硬编码 `stdin-json` | 约定离线唤醒载荷以标准输入 JSON 形式传入 |
| `registrationEnabled` | AGENTDOCK_DISABLE_REGISTRATION | 是否调用 /api/agents 注册 |
| `version` | spec.version 或 BRIDGE_VERSION | 用于 status 展示 |

### 为什么离线唤醒能回到同一代码路径

1. 服务端的注册请求携带 launch.command、launch.args、launch.workingDirectory、launch.mode。
2. launch.command 总是 `process.execPath`，即 Node.js 解释器。
3. args 的第一个元素是 server.mjs 的实际文件路径，其余参数为 `--worker --agent <id>`。
4. 新进程启动后，再次执行顶层参数解析。
5. WORKER 分支立即调用 loadAgentSpecs 并创建 registrationEnabled=false connector。
6. 之后进入 runWorker，使用同一 adapter 消费 stdin-json 载荷。

这种“用解释器 + 自身源码 + 同一入口参数”的方式保证了离线唤醒不需要维护外部二进制映射。

**本节来源**
- [server.mjs:192-236](file://tools/bridge/server.mjs#L192-L236)
- [server.mjs:279-301](file://tools/bridge/server.mjs#L279-L301)

## MCP 工具面与服务端职责边界

```mermaid
graph LR
    Caller["MCP Client 或 Host Session"] --> Stdio["runStdioMcpServer"]
    Stdio --> Local["bridge_* 本地工具"]
    Stdio --> Remote["agentdock_* 工具"]
    Local --> Composite["composite adapter/status/routeFor"]
    Local --> Service["Connector.callMcp"]
    Remote --> Connector["connector/index.mjs"]
    Connector --> McpEndpoint["/mcp JSON-RPC"]
    McpEndpoint --> ServerTools["服务侧 create_task / wait_task / mail / complete 等"]
```

**图表来源**
- [server.mjs:428-625](file://tools/bridge/server.mjs#L428-L625)
- [connector/index.mjs:420-500](file://connector/index.mjs#L420-L500)

### 本地 bridge 工具

| 工具 | 主要输入 | 主要输出 | 服务交互 |
|---|---|---|---|
| bridge_status | 无 | 桥版本、loaded agent、connectors.status、pendingTasks、serviceView | 查询 `/api/agents` |
| bridge_pending_tasks | 可选 agentId | pending 任务数组 | 无 |
| bridge_claim_task | 必需 taskId，可选 agentId | 认领结果及完整待办载荷 | 无 |
| bridge_progress | 必需 taskId、text，可选 agentId | `{ ok: true }` | agentdock_report_progress |
| bridge_complete | 必需 taskId、summary，可选 agentId | `{ ok: true }` | agentdock_complete_task |
| bridge_fail | 必需 taskId、error，可选 agentId | `{ ok: true }` | agentdock_fail_task |
| bridge_mail_send | toAgentId、subject、body，可选 inReplyTo、agentId | 服务端邮件封装结果 | agentdock_mail_send |
| bridge_mail_list | 可选 agentId、includeAcked | 收件箱消息 | agentdock_mail_list |
| bridge_mail_ack | 可选 agentId、upToCommit | 服务端 ack 结果 | agentdock_mail_ack |

### 路由与认领优化

多 Agent 桥中，bridge_progress、bridge_complete、bridge_fail 会先查 `args.agentId`，再用 `claimedRoute.get(taskId)`，最终回退 primary connector。这样已认领任务可以在多次 MCP 调用之间保持路由记忆。

### 服务端工具契约

bridge_* 工具通过 `callMcp("tools/call", { name: "agentdock_..." })` 调用服务端能力。读者需对照 `connector/index.mjs` 的 callMcp 实现补充 endpoint 规范：

- 请求路径：`${serviceBaseUrl}/mcp`。
- 方法：POST。
- 请求头：
  - `Content-Type: application/json`
  - `Accept: application/json, text/event-stream`
  - `X-AgentDock-Token`
- 请求体：`{ jsonrpc: "2.0", id, method: "tools/call", params }`。
- 响应类型：JSON 或 SSE；JSON-RPC 成功后从响应消息中找出与 requestId 匹配的 result。
- 失败传播：response.ok 为 false 或直接携带 error 都会抛出 Error，错误信息会被 compactError 压缩为字符串。

此外，connector 还承担以下与服务端的职责：

| 端点 | 用途 | 错误行为 |
|---|---|---|
| POST `/api/agents` | 初次注册或重新注册 | HTTP 非 2xx 抛错 |
| POST `/api/agents/{id}/heartbeat` | 存活心跳 | 失败时将 registered 置为 false 并回退到注册 |
| POST `/api/agents/{id}/detach` | 停止时分离 | 捕获异常并记日志 |
| POST `/mcp` | tools/call 工具桥 | 空响应或 no payload 时报错 |
| GET/POST 回调路径 | 接收 task payload | 路径不匹配返回 404；认证失败返回 401 |

**本节来源**
- [server.mjs:428-625](file://tools/bridge/server.mjs#L428-L625)
- [connector/index.mjs:420-550](file://connector/index.mjs#L420-L550)

## DeepSeek Harness 插件配置逐项说明

`cordis.patch.yml` 定义了一个名为 agentdock-mcp 的 Cordis 插件。

| 配置键 | 取值 | 作用 |
|---|---|---|
| insert.id | agentdock-mcp | 插件唯一 id |
| name | @deepseek-ai/dsh-mcp-client | 描述该插件所属 npm 包 |
| config.serverName | agentdock | 注册到的 MCP server 名称 |
| config.transport | stdio | 使用标准输入输出通信，无需独立网络端口 |
| config.command | node | 启动子进程的 executable |
| config.args | tools/bridge/server.mjs | 桥源码入口 |
| config.cwd | tools/bridge | 子进程工作目录，使相对 agents 路径稳定 |
| config.env.AGENTDOCK_AGENTS | dsh-agentdock | 只加载 DeepSeek Harness 清单 |
| failOnStartupError | true | 启动失败时直接暴露给上层 |
| startupTimeoutMs | 30000 | 启动等待上限，避免永久挂起 |

package.json 的 dsh.bundle.patch 指向同一 cordis.patch.yml，因此打包时 Cordis 会用该 patch 注入 stdio MCP 客户端。

```mermaid
graph LR
    DSH["DeepSeek Harness 会话"]
    Patch["cordis.patch.yml"]
    Node["node"]
    Bridge["tools/bridge/server.mjs"]
    Manifest["tools/bridge/agents/deepseek-harness.json"]
    Inbox["tasks-inbox/dsh-agentdock"]
    Tower["AgentDock 塔台"]

    DSH -->|"调度"| Patch
    Patch -->|"spawn"| Node
    Node --> Bridge
    Bridge --> Manifest
    Bridge -->|"inbox 写入任务"| Inbox
    Bridge -->|"register/heartbeat/mcp"| Tower
```

**图表来源**
- [cordis.patch.yml:1-14](file://dsh/agentdock-mcp-bundle/cordis.patch.yml#L1-L14)
- [package.json:1-10](file://dsh/agentdock-mcp-bundle/package.json#L1-L10)
- [deepseek-harness.json:1-33](file://tools/bridge/agents/deepseek-harness.json#L1-L33)

### 插件重载注意事项

由于 transport 是 stdio，插件生命周期与实际 node 进程生命周期绑定。重载时应确认：

1. 旧的 server.mjs 进程是否已被终止。
2. cwd 是否仍指向 `tools/bridge`，否则 agents 目录与 inbox 目录可能相对出错。
3. `AGENTDOCK_AGENTS=dsh-agentdock` 是否在新环境中仍然正确，否则会加载全部 agents 或在单实例场景下创建多个 connector。
4. startupTimeoutMs 能否容纳首次启动、图标提取、token 读取以及服务可达性检测。

### stdio 环境变量脱敏

`x-agentdock-token` 通过环境变量传至子进程，属于敏感内容。应避免以下做法：

- 把 AGENTDOCK_TOKEN_PATH 的内容粘贴到聊天提示词或日志。
- 在 bridge_status 或 connector status 之外暴露 token 明文。
- 使用 shell echo 或脚本打印 argv/env。
- 把桥的 stderr 输出保存到全局共享日志。

当前实现中，令牌读取位于 connector 内部，且 `callMcp`、`_serviceHttp`、回调校验都围绕同一 token 做安全比较。不过 bridge_localTools 本身不应把 token 放进返回值；扩展新工具时应沿用这一约定。

### MCP 工具命名冲突处理

server.mjs 把本地 bridge_* 工具与服务端 agentdock_* 工具一起交给 MCP 服务器。如果服务侧也注册同名 tool，调度的唯一键和行为将取决于底层 transport 和服务端实现。安全做法：

- 使用 bridge_ 前缀声明桥本地操作。
- 使用 agentdock_ 前缀声明需要转发到服务端的 AgentDock 原生能力。
- 新增本地能力前先检查 MCP client 是否已经能看到同名 tool。
- 不要为了“隐藏”而修改服务端工具名，除非清楚上层 SDK 如何解析 tools/call 的目标。

### 安全注意事项

| 风险 | 建议 |
|---|---|
| callback.url 被污染 | connector._validatePayload 只允许 loopback URL 的 serviceBaseUrl、mcpEndpoint、progressUrl、completeUrl、failureUrl |
| 非预期 Agent 被加载 | 生产环境固定 `AGENTDOCK_AGENTS` |
| 令牌泄露 | 只通过 AGENTDOCK_TOKEN_PATH 访问，不入 stdout |
| 大回调载荷 | readRequestBody 最大 2MiB |
| 任务丢失 | 未完成的 adapter 回退为 pending，并由 inbox 文件与内存 map 共同跟踪 |
| 长任务超死循环 | executionTimeoutSeconds 上限 86400，默认 1800；任务结束后清理 timeout 和 controller |
| 内存膨胀 | _tasks.size > 200 时删除最老项 |

**本节来源**
- [cordis.patch.yml:1-14](file://dsh/agentdock-mcp-bundle/cordis.patch.yml#L1-L14)
- [package.json:1-10](file://dsh/agentdock-mcp-bundle/package.json#L1-L10)
- [connector/index.mjs:1-40](file://connector/index.mjs#L1-L40)
- [connector/index.mjs:470-550](file://connector/index.mjs#L470-L550)

## 运维命令示例与常见故障排查

以下示例假设在仓库 root 或通过正确 cwd 执行 Node。

| 场景 | 命令意图 | 关键点 |
|---|---|---|
| 守护模式 | 以桥守护进程身份注册全部 Agent 并启动 MCP | 不使用 worker 分支；DAEMON/CONNECTOR_ONLY 决定 stop 行为 |
| 纯连接器模式 | 注册 MCP 但不做前台阻塞 | 常用于托管容器或系统服务包装层 |
| 指定 Agent 列表 | `AGENTDOCK_AGENTS=a,b node tools/bridge/server.mjs` | 只在加载期过滤，不改变 connector 个数 |
| 只加载 DeepSeek Harness | `env AGENTDOCK_AGENTS=dsh-agentdock ...` | 与 cordis.patch.yml 的 env 保持一致 |
| 一次性 worker | `node tools/bridge/server.mjs --worker --agent dsh-agentdock` | 不再启动 MCP server，也不注册 |
| worker 缺少 id | `node tools/bridge/server.mjs --worker` | 回退到 specs[0]，可能出现跨 Agent 误用 adapter 的风险 |
| 自定义 inbox | `AGENTDOCK_INBOX=/data/bridge-tasks ...` | inbox 任务按 `inboxDir/id` 分目录 |
| 禁用注册 | `AGENTDOCK_DISABLE_REGISTRATION=1 ...` | 适合只做观察、投递或自管注册的场景 |
| 开发调试 | `AGENTDOCK_BRIDGE_DEBUG=1 ...` | 查看 skipped manifest、re-registered、launch registration failed |

### 常见问题排查清单

1. **没有可加载的 Agent 配置**
   - agents 目录不存在：抛出“agents 目录不可读”。
   - 目录中没有 `.json`：同样落入空结果异常。
   - 全部 manifest 缺 `agent.id`：逐个跳过并打印 skip 日志。
   - `AGENTDOCK_AGENTS` 只列了不存在的 id：静默过滤后抛出空结果异常。

2. **Agent 可以注册但不能收到任务**
   - 检查 callback.port 是否合法；`fixedCallbackPort` 只接受 1 到 65535 的整数。
   - 检查 `callback.url` 的 path 是否与 connector.callbackPath 一致。
   - 检查 `/api/agents` 中记录的 callbackUrl 是否为 127.0.0.1。
   - 使用 bridge_status 查看 isAvailable、callbackUrl 和 lastError。

3. **离线唤醒失败**
   - 确认 launchSpec.mode 为 stdin-json。
   - 确认 command 为 Node 解释器，args 第二项仍是 server.mjs。
   - 检查 cwd 是否能解析 tools/bridge 内的 agents 目录。
   - 检查 AGENTDOCK_TOKEN_PATH 是否在新生成的进程中可读。

4. **inbox 任务认领失败**
   - 确认 taskId 对应 `inboxDir/<taskId>.json` 存在且尚未 claimed。
   - 认领成功后仍需手动完成或失败；认领不等于完成任务。
   - 查看 claimInboxTask 的写入是否被权限阻止。

5. **MCP 工具调不通**
   - 确认 request.path 是 /mcp。
   - 确认 `X-AgentDock-Token` 与 connector 读取的是同一令牌文件。
   - 确认 response content-type 是否包含 event-stream。
   - 确认 tools/call 的 name 是 server.mjs 暴露的 bridge_* 或服务端 agentdock_*。

6. **任务被当作重复**
   - connector 对已有 taskId 返回 accepted duplicate=true。
   - 检查上层是否因为接受了重复消息而没有重试。

7. **图标不显示**
   - iconUrl 为 null 时会走默认字母头像。
   - exec 提取失败、keyword 搜索失败、相对路径无法解析都可能得到 null。
   - 使用 BRIDGE_DEBUG 查看 extractVendorIcon/extractExeIcon 的调用路径。

8. **守护进程未在 stdin 关闭时退出**
   - DAEMON 分支会在 stop 中清除 maintainer timer 但直接返回。
   - 这是有意设计的常驻语义。
   - 若确需退出，应显式 kill 进程或由编排层管理。

**本节来源**
- [server.mjs:132-190](file://tools/bridge/server.mjs#L132-L190)
- [server.mjs:192-236](file://tools/bridge/server.mjs#L192-L236)
- [server.mjs:238-277](file://tools/bridge/server.mjs#L238-L277)
- [server.mjs:396-425](file://tools/bridge/server.mjs#L396-L425)
- [server.mjs:595-625](file://tools/bridge/server.mjs#L595-L625)
- [connector/index.mjs:470-550](file://connector/index.mjs#L470-L550)

## 性能注意事项与容量控制

1. **Connector 启动幂等**
   `start()` 会缓存 `_startPromise`，避免并发重复启动与重复注册。第一次失败也不会破坏后续重试路径。

2. **令牌刷新成本**
   `_readToken` 使用 stat mtime 跳过不必要的文件读取，降低高频 heartbeat 的 IO 压力。

3. **任务超时与中止**
   每个任务有独立的 AbortController 和 timeout；失败或完成后会释放定时器、清空 controller，并将 task 从 _tasks 移除。

4. **内存上限**
   `_tasks` 超过 200 项时删除最旧任务。这意味着长时间运行的批处理场景应主动完成或失败任务，不能只依赖内存回收。

5. **心跳维护开销**
   `_scheduleMaintenance` 每 heartbeatSeconds 触发一次。维护期间 `_maintenanceActive` 阻止重入，`unref` 允许事件循环在没有 I/O 时退出。

6. **回调负载限制**
   `MAX_CALLBACK_BODY_BYTES` 为 2MiB，超出即返回 400；large task payload 应拆分或改用持久化附件。

7. **bridge_pending_tasks 成本**
   复合 pendingTaskDetails 会合并各 connector 的内存 pendingTaskDetails 与 inbox 扫描结果。inbox 目录很大时建议使用 `agentId` 限制扫描范围。

8. **图标提取是一次性成本**
   resolveAgentIcon 在每个 spec 构建时调用，不适合在极短生命周期的高频 worker 中反复导入相同逻辑；桥的启动模型本身已在进程级完成清单解析。

9. **stdin-json 唤醒代价**
   每次离线唤醒都会重建进程、解析清单、建立 connector 和服务连接。批量唤醒应考虑合并任务或使用长期 connector 管理。

**本节来源**
- [connector/index.mjs:200-240](file://connector/index.mjs#L200-L240)
- [connector/index.mjs:420-550](file://connector/index.mjs#L420-L550)
- [server.mjs:595-625](file://tools/bridge/server.mjs#L595-L625)

## 结论

`tools/bridge/server.mjs` 的价值在于用一份代码承载多种 Agent 接入方式。命令行参数决定了它是守护进程、纯连接器还是一次性 worker；环境变量决定了清单范围、收件箱位置、服务基址和调试粒度；agents 清单决定了身份、图标、回调、能力、超时和执行器。

对于 DeepSeek Harness，最佳实践是：

- 使用 `AGENTDOCK_AGENTS=dsh-agentdock` 隔离清单。
- 通过 cwd 指向 `tools/bridge`，让 bridge 与 agents 的相对路径稳定。
- 用 `startupTimeoutMs=30000` 容忍首次启动。
- 用 failOnStartupError 快速暴露 node 启动错误。
- 不把 token 写入控制台、配置块或对话历史。
- 在完成主机会话认领后，显式完成、失败或上报进度，避免出现长期 pending 任务。
- 新增 bridge MCP 工具时继承 bridge_ 与 agentdock_ 命名约定，避免与服务端工具冲突。
- 在生产中把 agents 清单放在受控目录，并通过 `AGENTDOCK_BRIDGE_DIR`、`AGENTDOCK_INBOX`、`AGENTDOCK_TOKEN_PATH` 区分不同部署。