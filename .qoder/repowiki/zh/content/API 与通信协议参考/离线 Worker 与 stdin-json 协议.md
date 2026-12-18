# 离线 Worker 与 stdin-json 协议

<cite>
**本文档引用的文件**
- [RemoteAgentAdapter.cs](file://src/AgentDock.Core/RemoteAgentAdapter.cs)
- [AgentLaunchRunner.cs](file://src/AgentDock.Core/AgentLaunchRunner.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [runner.mjs](file://connector/adapters/runner.mjs)
- [index.mjs](file://connector/index.mjs)
- [server.mjs](file://tools/bridge/server.mjs)
- [AGENT_CONNECTOR_GUIDE.md](file://docs/AGENT_CONNECTOR_GUIDE.md)
- [offline-launch.json](file://docs/examples/offline-launch.json)
- [remote-task.json](file://docs/examples/remote-task.json)
- [RemoteAgentAdapterTests.cs](file://tests/AgentDock.Tests/RemoteAgentAdapterTests.cs)
</cite>

## 目录

1. [文档目标与适用范围](#文档目标与适用范围)
2. [触发条件与控制流程总览](#触发条件与控制流程总览)
3. [启动规格约定](#启动规格约定)
4. [入站载荷 RemoteTaskPayload](#入站载荷-remotetaskpayload)
5. [出站事件与 stdout JSON 协议](#出站事件与-stdout-json-协议)
6. [Node connector runner 适配器](#node-connector-runner-适配器)
7. [桥服务器 server.mjs 的注入点](#桥服务器-servermjs-的注入点)
8. [退出码、超时与清理语义](#退出码超时与清理语义)
9. [完整离线任务示例](#完整离线任务示例)
10. [故障排查指南](#故障排查指南)
11. [可靠性和运维建议](#可靠性和运维建议)

### 文档目标与适用范围

本参考文档描述 AgentDock 的“离线 worker”通道。当在线 Agent 无法完成任务时，系统不会直接放弃该任务，而是把同样的 `RemoteTaskPayload` 通过标准输入一次性发给新启动的命令进程；命令进程用标准输出逐行回报进度、完成结果或失败原因。

这个通道由三个部分共同实现：

| 组件 | 职责 | 相关路径 |
|---|---|---|
| `RemoteAgentAdapter` | 决定走远程回调还是离线子进程 | `RemoteAgentAdapter.cs` |
| `AgentLaunchRunner` | 拉起子进程、写入 stdin、解析 stdout 事件 | `AgentLaunchRunner.cs` |
| Node connector 与桥脚本 | 保存 launch 规格、注入 `--worker --agent <id>`、可选代理到真实连接器 | `runner.mjs`、`index.mjs`、`server.mjs` |

该通道适合以下场景：Agent 是 CLI、本地 GUI 工具、私有协议客户端，或其心跳已经断开但历史挂载仍然可用。它不是持久消息总线，不应假设重启后仍能保证每条任务都被消费。

**本节为范围说明，不直接分析具体代码行。**

### 触发条件与控制流程总览

调度器最终会调用 `RemoteAgentAdapter.ExecuteAsync`。它首先构造 `RemoteTaskPayload`，然后按以下顺序判定执行策略：

```mermaid
flowchart TD
    Start["ExecuteAsync 收到 AgentExecutionContext"] --> Payload["构造 RemoteTaskPayload"]
    Payload --> Available{"是否可到达<br/>并且有 callbackUrl"}
    Available -->|否| LaunchSpecNull{"launchSpec 是否存在"}
    Available -->|是| Callback["POST 到注册时的回调端点"]
    Callback --> CallbackOk{"HTTP 成功？"}
    CallbackOk -->|否| LaunchSpecNull
    CallbackOk -->|是| Wait["轮询 Hub 等待任务回调结果"]
    Wait --> TimeoutOrFailed{"未得到明确完成结果"}
    TimeoutOrFailed -->|是且错误属于超时| UseOffline["改为使用已保存的 launchSpec"]
    TimeoutOrFailed -->|否| ReturnCallbackFailure["把失败事件回传给调度器"]
    LaunchSpecNull -->|否| ReportNoLaunch["返回没有启动规格的失败事件"]
    LaunchSpecNull -->|是| RunProcess["调用 AgentLaunchRunner.RunAsync"]
    RunProcess --> StdoutEvents["逐行解析 stdout JSON 事件"]
    StdoutEvents --> ExitCode["检查超时、失败事件和进程退出码"]
```

#### 关键判定规则

1. **只在线时可优先回调：** 若 `_isAvailable` 为真且 `_callbackUri` 不为空，则先发 HTTP POST。
2. **回调超时视为可降级：** `WaitForCallbackCompletionAsync` 在 `_executionTimeout` 内轮询 `AgentHub`；到期时生成固定文本“远程 Agent 在执行超时内没有明确回报完成结果”。
3. **只有具备 launchSpec 才允许离线降级：** 若超时错误等于该文本，且 `_launchSpec` 存在，则改用子进程。
4. **回调网络异常可直接降级：** 连接超时、取消或非成功状态码会被记录，随后进入相同降级分支。
5. **无 launchSpec 即失败：** 如果既不能回调，也没有 launchSpec，则立即返回失败事件。

其中，超时判定和降级选择位于 `RemoteAgentAdapter` 中；实际进程执行完全委托给 `AgentLaunchRunner.RunAsync`。

```mermaid
sequenceDiagram
    participant Scheduler as "调度器"
    participant Adapter as "RemoteAgentAdapter"
    participant Hub as "AgentHub"
    participant Runner as "AgentLaunchRunner"
    participant Child as "launcher 子进程"

    Scheduler->>Adapter: ExecuteAsync(context)
    Adapter->>Adapter: CreatePayload(context)
    Adapter->>Adapter: IsAvailable && callbackUri 判定
    alt 在线回调
        Adapter->>Hub: WaitForCallbackCompletionAsync
        Hub-->>Adapter: Completed / Failed / 超时
        opt 超时或回调失败且有 launchSpec
            Adapter->>Runner: RunAsync(payload, launchSpec, executionTimeout)
            Runner->>Child: 写一次 RemoteTaskPayload 到 stdin
            loop stdout 逐行
                Child-->>Runner: JSON 事件
                Runner-->>Scheduler: AgentRuntimeEvent
            end
        end
    else 直接离线
        Adapter->>Runner: RunAsync(payload, launchSpec, executionTimeout)
        Runner->>Child: 写一次 RemoteTaskPayload 到 stdin
        Child-->>Runner: stdout JSON 事件
        Runner-->>Scheduler: AgentRuntimeEvent
    end
```

**图表来源**
- [RemoteAgentAdapter.cs:50-121](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L50-L121)
- [RemoteAgentAdapter.cs:143-221](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L143-L221)
- [AgentLaunchRunner.cs:14-155](file://src/AgentDock.Core/AgentLaunchRunner.cs#L14-L155)

**本节源码来源**
- [RemoteAgentAdapter.cs:50-121](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L50-L121)
- [RemoteAgentAdapter.cs:143-221](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L143-L221)

### 启动规格约定

启动规格保存在注册记录的 `launch` 字段中。AgentDock 服务将其持久化后，`Info.CanLaunchOffline` 才会为真，离线分支才得以进入。

#### manifest 结构

| 字段 | 类型 | 是否必填 | 含义 |
|---|---|---|---|
| `launch.command` | 字符串 | 必填 | 子进程可执行文件或命令行入口。Windows 上应包含 `.exe` 等扩展名。 |
| `launch.args` | 字符串数组 | 可选 | 追加参数；由 `ProcessStartInfo.ArgumentList` 逐项拼接。 |
| `launch.workingDirectory` | 字符串 | 可选 | 工作目录；为空时回退到 payload 中的 `workspacePath`。 |
| `launch.mode` | 枚举 | 默认 `stdin-json` | 当前只支持 `stdin-json`。 |

`runner.mjs` 中的 launch 包装还要求 `mode` 为 `stdin-json`，否则 Node 侧不启用一次性 worker 行为。示例位置见 `offline-launch.json`，其中 `command` 指向外部 CLI，并通过 `args` 传入 `--once` 之类参数。

#### CLI 参数约定

| 参数 | 来源 | 作用 |
|---|---|---|
| `--worker` | bridge 自动注入 | 告诉 `server.mjs` 进入一次性 worker 模式，不再提供 MCP 注册服务。 |
| `--agent <agentId>` | bridge 自动注入 | 指定本次离线任务所属的 agent；后续 worker 逻辑可读取它进行日志、过滤或身份区分。 |
| `-` | connector 内部约定 | 表示从标准输入读 `RemoteTaskPayload`。 |

Node connector 层对 worker 模式有以下约束：

- 必须通过 `--worker` 进入 worker 模式。
- 通过 `readline` 从 stdin 读取 JSON 行。
- 读取完成后关闭 stdin 并等待 child_process 结束。
- child_process 的 `cwd` 默认为 payload 的工作空间。
- 默认超时 30 分钟，除非连接器配置了不同值。
- 最后一个非空非空白 stdout 行被视作完成总结；不存在则报失败。
- child_process 退出码非 0 也被视为失败。

需要注意：`runner.mjs` 作为 connector 侧适配器运行时，会把完成总结限制在 4000 字符，并把 stderr 或退出码封装成 `{ type: "failed", error }`。真正终止整个 .NET 进程的超时，则由 `AgentLaunchRunner` 中的 `Timer` 与 `Process.Kill(entireProcessTree: true)` 负责。

**本节源码来源**
- [offline-launch.json:1-25](file://docs/examples/offline-launch.json#L1-L25)
- [runner.mjs:6-79](file://connector/adapters/runner.mjs#L6-L79)
- [AGENT_CONNECTOR_GUIDE.md:127-186](file://docs/AGENT_CONNECTOR_GUIDE.md#L127-L186)

### 入站载荷 RemoteTaskPayload

AgentDock 在发起离线任务前，会把 `AgentExecutionContext` 转换为一个 JSON 对象。它和远程回调使用的数据模型一致，因此 connector 可以同时消费两类入站载荷。

| 字段 | 语义 | 典型值示例 |
|---|---|---|
| `taskId` | 本次任务标识 | `0197b3c1-...` |
| `agentId` | 被调度的 agent 标识 | `my-agent` |
| `leaderAgentId` | 上级 agent 标识，可能为 null | `leader-agent` |
| `parentTaskId` | 父任务标识，可能为 null | `null` |
| `summary` | 上层调度器附加的任务摘要 | 见下方说明 |
| `inputsJson` | 上游任务产生的结构化输入，可能为空或序列化内容 | JSON 字符串或空值 |
| `branchName` | worktree 分支名 | `agentdock/0197b3c1-...` |
| `repositoryUrl` | 仓库地址，可能为空 | Git 地址或 null |
| `worktreePath` | 隔离工作区路径 | `.../worktrees/...` |
| `executionTimeoutSeconds` | 执行超时时长（秒） | `1800` |
| `completionMode` | 完成策略标识 | 如显式回调模式 |
| `allowNoChanges` | 是否允许仅产生 noChanges 结局 | `true` 或 `false` |
| `requestInput` | 是否需要交互式人工输入 | 布尔值 |
| `requestApproval` | 是否需要人工审批 | 布尔值 |

以上字段用于定位数据来源、判断是否允许空变更、是否依赖审批流，以及为真实 CLI 保留上下文。实际字段名可能因 C# record 到 JSON 的映射策略而略有差异；对接方应以 Connector 接收到的 JSON 为准，而不是只凭名称猜测。文档给出的最小负载可在 `remote-task.json` 中看到，其中包含 `taskId`、`agentId`、`prompt`、`repositoryPath`、`workspacePath`、`branchName`、`role`、`leaderAgentId`、`parentTaskId`、`mcpEndpoint`、服务 URL 以及三项回调地址。

离线场景下，`RemoteAgentAdapter.CreatePayload` 还会填入四个面向服务的回调 URL：

- `<base>/api/tasks/<taskId>/progress`
- `<base>/api/tasks/<taskId>/complete`
- `<base>/api/tasks/<taskId>/failure`
- 服务基础地址

这意味着离线子进程仍可在完成时调用服务端 API 报告状态；但这些调用受网络连接、令牌和服务可用性影响，因此不能作为唯一结果依据。

**本节源码来源**
- [remote-task.json:1-18](file://docs/examples/remote-task.json#L1-L18)
- [RemoteAgentAdapter.cs:123-141](file://src/AgentDock.Core/RemoteTaskPayload 相关路径不可用，以公开实现为准)

### 出站事件与 stdout JSON 协议

`AgentLaunchRunner` 以阻塞方式从子进程 stdout 一行一行读取。每一行先尝试解析为标准 JSON 事件；解析失败则作为普通调试输出处理。

JSON 事件至少需要识别出 kind 和正文；kind 字段的兼容名如下：

| 兼容字段名 | 解析方式 |
|---|---|
| `type` | 首选 |
| `status` | 备选 |
| `event` | 备选 |

正文字段兼容 `summary`、`text`、`message`、`error`。只要能够找到 kind，事件就会被分类；找不到时整行进入 `Output` 事件。

#### 支持的 kind

| kind | .NET 事件类型 | 含义 | 缺失或错误的后果 |
|---|---|---|---|
| `progress` | Progress | 中间进度；不影响最终结局 | 安全忽略 |
| `completed` | Completed | 任务已完成，文本作为完成摘要 | 缺少此项会导致失败 |
| `failed` | Failed | 显式失败 | 立即结束管道 |
| `error` | Failed | 与 `failed` 等效 | 立即结束管道 |
| `nochanges` | 由上层 CompletionPolicy 决定 | 表示没有有效变更 | 由完成策略决定 outcome |
| `invalid` | 由上层 CompletionPolicy 决定 | 完成结果无效 | 由完成策略决定 outcome |
| 其他 | Output | 未识别的事件当作日志行 | 不改变任务结局 |

`AgentLaunchRunner` 对 `nochanges` 和 `invalid` 不做硬编码分支；它们落入 default 分支，成为普通 Output。最终决策交给 CompletionPolicy 和业务层根据 `allowNoChanges`、`Completed`、`Failed` 综合判断。这一点很重要：stdout 只提供事件流，最终任务状态不是“只要进程退出码为 0 就一定成功”。

#### 强制完成摘要

进程结束后，`AgentLaunchRunner` 按以下优先级判定结局：

1. 如果定时器先触发，输出“启动规格执行超时”，即使子进程正常退出。
2. 如果出现过 `failed` 或 `error`，停止继续上报成功。
3. 如果退出码非 0，把退出码和 stderr 作为失败事件。
4. 如果退出码为 0，但没有记录到非空的 `completed` 摘要，输出“退出码为 0，但没有提供非空的明确完成结果”，并视为失败。

因此，**缺少 `completed` 是致命缺陷**。CLI 应该至少打印一个非空摘要，并且让自身退出码为 0。

#### 超时保护与输出截断

`AgentLaunchRunner` 同时维护两项安全边界：

- 通过 `Timer` 在超过 `executionTimeout` 后杀死整个进程树。
- 把 stdout 捕获长度限制在 262144 字符；超出部分只记录原始事件的元信息，避免内存增长。

**本节源码来源**
- [AgentLaunchRunner.cs:14-155](file://src/AgentDock.Core/AgentLaunchRunner.cs#L14-L155)
- [AgentLaunchRunner.cs:157-183](file://src/AgentDock.Core/AgentLaunchRunner.cs#L157-L183)
- [AgentModels.cs:84-108](file://src/AgentDock.Core/AgentModels.cs#L84-L108)

### Node connector runner 适配器

`runner.mjs` 导出 `createRunnerAdapter`，其 `execute` 异步迭代器承担 connector 侧的一次性 worker 逻辑。它不负责解析 `RemoteTaskPayload` 的完整字段名，而是把关键字段放入子进程环境变量，然后启动用户命令。

#### 环境注入字段

| 环境变量 | 载荷字段 | 用途 |
|---|---|---|
| `AGENTDOCK_AGENT_ID` | `agentId` | 当前 agent 标识 |
| `AGENTDOCK_TASK_ID` | `taskId` | 当前任务标识 |
| `AGENTDOCK_ROLE` | `role`，默认 `Worker` | agent 角色 |
| `AGENTDOCK_LEADER_ID` | `leaderAgentId` | 上级 agent |
| `AGENTDOCK_PARENT_TASK_ID` | `parentTaskId` | 父任务 |
| `AGENTDOCK_PROMPT` | `prompt` | 用户提示词 |
| `AGENTDOCK_WORKSPACE` | `workspacePath` | 工作空间 |
| `AGENTDOCK_REPOSITORY` | `repositoryPath` | 代码仓库 |
| `AGENTDOCK_BRANCH` | `branchName` | Git 分支 |
| `AGENTDOCK_MCP_ENDPOINT` | `mcpEndpoint` | MCP 端点 |
| `AGENTDOCK_SERVICE_BASE` | `serviceBaseUrl` | 服务基址 |

这些变量适合被真实 CLI 读取，从而在不修改主程序的情况下接入 AgentDock。

#### 生命周期流程

```mermaid
flowchart TD
    AdapterStart["adapter.execute(payload)"] --> Spawn["spawn(command, command.slice(1))"]
    Spawn --> Env["注入 AGENTDOCK_* 环境变量"]
    Env --> Watcher["监听 stdout/stderr 并限制 256KB"]
    Watcher --> Close{"child.close / error"}
    Close -->|信号中断| TimeoutFail["输出 failed：Runner 执行超时或被取消"]
    Close -->|退出码非 0| CmdFail["输出 failed：stderr 或退出码"]
    Close -->|退出码 0| LastLine["取最后一个非空 stdout 行"]
    LastLine --> HasSummary{"是否有完成摘要"}
    HasSummary -->|否| NoSummaryFail["输出 failed：没有非空完成总结"]
    HasSummary -->|是| Completed["输出 completed 摘要"]
```

**图表来源**
- [runner.mjs:6-79](file://connector/adapters/runner.mjs#L6-L79)

需要注意的是，`runner.mjs` 的超时发生在 Node 层面，只终止其自己的 child_process。如果 Node connector 本身是被 `AgentLaunchRunner` 拉起的一层，那么整体任务的最终退出码语义仍由 .NET 层决定；`AgentLaunchRunner` 会在没有 `completed` 时拒绝接受该结果为成功。

**本节源码来源**
- [runner.mjs:6-79](file://connector/adapters/runner.mjs#L6-L79)

### 桥服务器 server.mjs 的注入点

`tools/bridge/server.mjs` 是多个 Agent 共用的一份 Node 桥脚本。它负责加载 `agents/*.json`，创建 `AgentDockConnector`，并在每个 connector 的 `launchSpec` 中写入离线唤醒配置。

#### launchSpec 注入位置

对于 `connection.type = "runner"` 的 Agent，桥脚本构造 `AgentDockConnector` 时设置：

```json
{
  "command": "当前 Node 可执行文件路径",
  "args": ["--worker", "--agent", spec.id],
  "mode": "stdin-json"
}
```

这样当 Connector 或服务侧需要离线执行时，会重新启动同一个桥脚本，并带着 `--worker --agent <id>` 进入一次性 worker 流程。

#### 工作模式标志

| 参数 | 行为 |
|---|---|
| `--daemon` | stdin 关闭后继续注册、心跳和收任务 |
| `--connector` | 只提供 MCP 服务器，不注册完整桥能力 |
| `--worker` | 一次性 worker 模式，从 stdin 接收 `RemoteTaskPayload` |
| `--agent <agentId>` | 指定本次离线任务所属的 agent |

此外，`loadAgentSpecs` 会从 `agents/*.json` 中读取 agent、metadata、capabilities、callback、icon、heartbeat、`executionTimeoutSeconds` 和 connection 配置；如果 JSON 格式错误或缺少 `agent.id`，则会跳过对应文件并继续加载其余项。

```mermaid
graph TB
    Bridge["bridge/server.mjs"] --> LoadSpecs["扫描 agents/*.json"]
    LoadSpecs --> Connector["AgentDockConnector"]
    Connector --> AdapterType{"connection.type"}
    AdapterType -->|"runner"| Runner["runner.mjs"]
    AdapterType -->|"codex"| Codex["codex.mjs"]
    AdapterType -->|"inbox"| Inbox["manual-inbox.mjs"]
    Connector --> LaunchSpec["launchSpec<br/>--worker --agent id"]
```

**图表来源**
- [server.mjs:1-110](file://tools/bridge/server.mjs#L1-L110)
- [server.mjs:190-232](file://tools/bridge/server.mjs#L190-L232)

**本节源码来源**
- [server.mjs:1-110](file://tools/bridge/server.mjs#L1-L110)
- [server.mjs:190-232](file://tools/bridge/server.mjs#L190-L232)

### 退出码、超时与清理语义

进程结束后的最终结局，是“事件流 + 退出码 + 超时标志”三者共同决定的。

| 情形 | 预期结局 |
|---|---|
| 收到 `completed` 摘要、退出码为 0、超时未触发 | 成功 |
| 超时先触发 | 失败，即使进程在超时后被杀死也可能返回非 0 |
| stdout 中出现 `failed` 或 `error` | 失败，提前结束 |
| 退出码非 0 | 失败，stderr 可作为诊断信息 |
| 退出码为 0，但没有非空 `completed` | 失败 |
| 子进程卡住且不产出 JSON | 依赖定时器杀死进程树，随后报超时失败 |
| 超时后残留 worktree | `.NET` 层保证 `entireProcessTree` 被杀，但 worktree 残留应由 connector 自行清理或通过磁盘钩子释放 |

`AgentLaunchRunner.TryKill(process)` 使用 `process.Kill(entireProcessTree: true)`，以减少父进程退出后留下孤儿子进程的风险。不过，worktree 的删除并非由这条 .NET 调用自动保证；若 connector 在临时目录创建了工作副本，应在完成或失败后主动清理。

适配器不会绕过正常的 `CompletionPolicy`：离线事件进入 `AgentRuntimeEvent` 流后，由更上层根据 Completed、Failed、NoChanges、Invalid 及 `allowNoChanges` 确定最终 task 状态。因此，`nochanges` 和 `invalid` 在 stdout 层面仍是合法输出，只是不会自动等价于 Completed。

**本节源码来源**
- [AgentLaunchRunner.cs:52-155](file://src/AgentDock.Core/AgentLaunchRunner.cs#L52-L155)
- [AgentLaunchRunner.cs:168-183](file://src/AgentDock.Core/AgentLaunchRunner.cs#L168-L183)
- [AGENT_CONNECTOR_GUIDE.md:127-186](file://docs/AGENT_CONNECTOR_GUIDE.md#L127-L186)

### 完整离线任务示例

下面的示例仅说明操作流程和观察点，不包含敏感令牌或生产密钥。

#### 第一步：注册含 launch 规格的 Agent

使用 `POST /api/agents`，请求体中包含 agent 基本信息和 `launch` 字段。最小必需组合是：

- `agent.id`
- `agent.displayName`
- `launch.command`
- `launch.mode = "stdin-json"`

可选字段包括 `launch.args`、`launch.workingDirectory`、`callbackUrl`、`heartbeatSeconds`、`executionTimeoutSeconds`。`offline-launch.json` 提供了一个仅使用 launch 的 cli 型示例，其中 `command` 指向 `C:\Tools\my-agent-worker.exe`，`args` 为 `["--once"]`，并显式声明 `workingDirectory` 和 `mode`。

注册成功后，Agent 初始可能处于离线状态；`CanLaunchOffline` 由 launch 规格是否存在决定。若希望保持会话能力，还应提供 `callbackUrl`。

#### 第二步：提交任务并观察调度器切换

通过 `POST /api/tasks` 提交任务。调度器将：

1. 创建 `AgentExecutionContext` 并调用目标 adapter。
2. 若 agent 在线且有回调地址，先尝试 HTTP 回调。
3. 若在 `_executionTimeout` 内没有收到明确的完成、失败或变更结果，则判断为远程回调超时。
4. 若该 agent 具有 launchSpec，则发出“改用已保存的历史挂载启动规格执行一次性无会话任务”的 progress。
5. 调用 `AgentLaunchRunner.RunAsync` 拉起子进程。

可通过服务的 `/api/agents` 查看每个 agent 的 `canLaunchOffline`、`lastSeenAt`、`executionTimeoutSeconds` 等信息。多 agent 桥还提供了 `bridge_status`、`bridge_pending_tasks` 等 MCP 工具。

#### 第三步：connector runner 的伪输出示例

离线 worker 的输出应为每行一个 JSON 事件。下面演示的是连接器或 CLI 的典型输出形状，供测试和日志对照使用：

```json
{"type":"progress","text":"正在初始化 worktree"}
{"type":"progress","text":"克隆并提交改动"}
{"type":"problem","text":"发现一处样式差异"}
{"type":"completed","summary":"已更新排序算法，提交 SHA abc123def"}
```

如果出现以下情况，最终仍会是失败：

- 所有输出都是 `progress`，没有任何 `completed`。
- 进程退出码不是 0。
- 超时先触发。
- `completed` 的 summary 为空。

**本节源码来源**
- [offline-launch.json:1-25](file://docs/examples/offline-launch.json#L1-L25)
- [remote-task.json:1-18](file://docs/examples/remote-task.json#L1-L18)
- [RemoteAgentAdapter.cs:50-121](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L50-L121)
- [server.mjs:190-232](file://tools/bridge/server.mjs#L190-L232)

### 故障排查指南

| 症状 | 可能原因 | 排查方法 |
|---|---|---|
| `无法启动已保存的 Agent 启动规格` | `launch.command` 不在 PATH，或 Windows 扩展名不完整 | 确认 `.exe`、`.cmd`、`.ps1` 等命令能由当前用户直接执行；不要只写文件名 |
| `命令启动后立即退出，无 completion` | `launch.workingDirectory` 不存在，或 CLI 期望的环境变量缺失 | 显式设置 `workingDirectory`，并将必要工作目录放进 `launch.args` 或环境变量 |
| `每次启动都重新拉起，看不到进程 ID` | 这是设计行为：通道是一次性子进程 | 若需常驻连接器，应使用 `--daemon` 或心跳回调通道 |
| `stdout 中有大量调试文本，但任务是失败的` | 非 JSON 行被当作 Output | 先用纯 JSON 事件验证协议；把非结构化日志写进 stderr 而非 stdout |
| `解析失败或事件类型为空` | 行首有空格、BOM、UTF-8 标识符或缺少 type/status/event | `AgentLaunchRunner` 使用 UTF-8 输出且禁用 BOM 标识；确保 JSON 每行严格合法 |
| `命令长时间无输出` | 子进程卡在 IO、同步锁或大文件操作 | 给 CLI 加进程级超时；确认 stdout 刷新，不要仅在结束时输出 |
| `超时后仍有残留 worktree` | 连接器只杀进程，未删除磁盘挂载 | 在 complete/failure/hook 中删除工作副本；避免依赖 .NET 层清理 workspace |
| `SQLite 相关数据库操作失败` | `AgentDock:DataPath` 指向不含 SQLite 文件或权限不足的目录 | 检查服务数据目录、`AGENTDOCK_BRIDGE_DIR`、`data` 目录和运行账户权限 |
| `Agent 始终显示不可离线` | 注册时没有保存 `launch`，或 mode 不是 `stdin-json` | 重新提交带 launch 的注册请求，并确保 `mode` 匹配 schema |
| `离线超时后仍出现多次拉起` | 该通道不是可靠消息总线 | 使用任务幂等键，例如 `taskId`、`branchName`、`repositoryUrl` |
| `Node connector 报告 Runner 退出码异常` | child_process 未显式返回 0 | 在 CLI 末尾输出摘要后再正常退出；不要把 JSON 之外的字节写进 stdout |

#### 排查清单

1. 用最小的 `command` 和 `args` 手动运行，确认可从命令行直接执行。
2. 手动向进程 stdin 写一份 `remote-task.json` 风格的载荷，观察 stdout 和退出码。
3. 把详细日志写进 stderr；stdout 仅保留 JSON 事件。
4. 确认 `--worker` 出现在 `launch.args` 之前，`server.mjs` 会自动注入。
5. 检查 `executionTimeoutSeconds` 是否与 CLI 的最坏耗时匹配。
6. 在 finally 钩子中删除工作副本；不要假设重启后仍存在。
7. 对同一 `taskId` 和 `branchName` 做幂等处理，避免因重跑产生副作用。

**本节源码来源**
- [AgentLaunchRunner.cs:26-155](file://src/AgentDock.Core/AgentLaunchRunner.cs#L26-L155)
- [runner.mjs:13-79](file://connector/adapters/runner.mjs#L13-L79)
- [server.mjs:111-188](file://tools/bridge/server.mjs#L111-L188)
- [AGENT_CONNECTOR_GUIDE.md:103-186](file://docs/AGENT_CONNECTOR_GUIDE.md#L103-L186)

### 可靠性和运维建议

| 方面 | 现状 | 建议 |
|---|---|---|
| 消息持久性 | 该通道是进程 stdio，不保证任务落盘 | 不要把离线 stdio 当作可靠消息总线 |
| 重启行为 | 服务或桥重启后会用 launchSpec 重新拉起 | 任务实现应为幂等 |
| 超时 | 由 `executionTimeoutSeconds` 控制 | 大型 worktree 要预留足够时间 |
| 进程树 | 超时后使用 `entireProcessTree: true` 终止 | 仍需在应用层清理文件和 worktree |
| 结果完整性 | 没有 `completed` 即失败 | CLI 必须输出非空摘要 |
| 认证 | 回调端口使用 token，stdout 协议没有内置加密 | 不要让 CLI 把敏感信息写进 stdout |
| 可观测性 | output 事件可记录原始 JSON | 收集 stdout、stderr 和执行时长，用于离线诊断 |
| 多 agent 桥 | `bridge_status` 暴露 `canLaunchOffline`、`pendingTasks` | 上线前先验证每个 agent 的真实 launch |

总体结论是：离线 worker 是一个轻量、可靠的“无状态唤醒机制”，但不是事务消息队列。它适合配合 Git branch、task id 和工作区目录做幂等执行；一旦涉及磁盘数据和外部资源，务必在 `completed`、`failed` 和各终止路径上都做好清理。

**本节为一般性指导，不直接分析具体代码行。**