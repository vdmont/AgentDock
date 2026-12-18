# CliAgentAdapterBase CLI 适配器扩展基类

<cite>
**本文档引用的文件**   
- [CliAgentAdapterBase.cs](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs)
- [README.md](file://src/AgentDock.Adapters/README.md)
- [IAgentAdapter.cs](file://src/AgentDock.Core/IAgentAdapter.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [codex.mjs](file://connector/adapters/codex.mjs)
- [index.mjs](file://connector/index.mjs)
- [AGENT_CONNECTOR_GUIDE.md](file://docs/AGENT_CONNECTOR_GUIDE.md)
- [codex.json](file://tools/bridge/agents/codex.json)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心抽象成员](#核心抽象成员)
4. [执行流程图](#执行流程图)
5. [可用性探测机制](#可用性探测机制)
6. [详细组件分析](#详细组件分析)
7. [依赖与集成关系](#依赖与集成关系)
8. [C# 最小实现示例](#c-最小实现示例)
9. [连接器导出方式](#连接器导出方式)
10. [性能考虑](#性能考虑)
11. [故障排查指南](#故障排查指南)
12. [结论](#结论)

## 引言

`CliAgentAdapterBase` 是 AgentDock 提供的可选 C# 基类，用于把“通过命令行工具启动的外部 Agent”接入 AgentDock。它实现了 `IAgentAdapter`，但不会自行决定具体运行哪个二进制：子类必须声明可执行文件名、附加路径、进程启动参数，以及如何将标准输出逐行转换为运行时事件。

该基类的目标是帮助开发者完成以下重复职责：

- 从 `PATH` 或私有安装目录查找可执行文件。
- 用 `--version` 做真实性探测。
- 在分配的 worktree 中启动并追踪外部进程。
- 安全收集标准输出和标准错误。
- 处理超时、非零退出码、未完成完成摘要等边界情况。
- 确保取消后清理进程树、任务记录和工作区。

**本节来源**
- [CliAgentAdapterBase.cs:1-20](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L1-L20)
- [README.md:1-15](file://src/AgentDock.Adapters/README.md#L1-L15)

## 项目结构

CLI 适配器相关代码位于 `AgentDock.Adapters` 工程中；接口、运行时事件模型、注册信息等由 `AgentDock.Core` 提供。Connector 中的 `codex.mjs` 演示了如何通过 Node.js 适配器以相同协议对接一个 CLI Agent。

```mermaid
graph TB
    Core["AgentDock.Core<br/>接口与运行时事件"]
    AdapterBase["CliAgentAdapterBase<br/>CLI 适配器基类"]
    AdapterImpl["自定义继承者<br/>如 CodexCliAgentAdapter"]
    Connector["connector/index.mjs<br/>Node.js 连接器运行时"]
    CodeAdapter["connector/adapters/codex.mjs<br/>Codex 适配器"]
    Process["外部 CLI 进程"]

    Core --> AdapterBase
    AdapterBase --> AdapterImpl
    Connector --> CodeAdapter
    CodeAdapter --> Process
    AdapterImpl --> Process
```

**图示来源**
- [CliAgentAdapterBase.cs:1-20](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L1-L20)
- [IAgentAdapter.cs:1-14](file://src/AgentDock.Core/IAgentAdapter.cs#L1-L14)
- [AgentModels.cs:79-104](file://src/AgentDock.Core/AgentModels.cs#L79-L104)
- [codex.mjs:23-124](file://connector/adapters/codex.mjs#L23-L124)
- [index.mjs:154-189](file://connector/index.mjs#L154-L189)

**本节来源**
- [CliAgentAdapterBase.cs:1-20](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L1-L20)
- [IAgentAdapter.cs:1-14](file://src/AgentDock.Core/IAgentAdapter.cs#L1-L14)

## 核心抽象成员

| 成员 | 可见性 | 职责 | 默认行为 |
|---|---|---|---|
| `Info` | 必需抽象属性 | 返回 Agent 身份、名称、类型、图标、能力等元信息 | 无默认值，必须由继承者实现 |
| `ExecutableNames` | 受保护抽象属性 | 指定要查找的可执行文件名数组 | 无默认值，必须实现 |
| `AdditionalExecutablePaths` | 受保护抽象属性 | 指定优先扫描的私有安装目录或固定路径 | 无默认值，必须实现 |
| `CreateStartInfo` | 受保护抽象方法 | 根据上下文构造基础 `ProcessStartInfo` | 无默认值，必须实现 |
| `PrepareWorkspaceAsync` | 受保护虚方法 | 在执行前准备工作区 | 返回已完成任务，不做任何操作 |
| `CleanupWorkspaceAsync` | 受保护虚方法 | 在成功、失败或取消后清理工作区 | 返回已完成任务，不做任何操作 |
| `ParseLine` | 受保护虚方法 | 将标准输出的一行解析成 `AgentRuntimeEvent` | 返回 `null`，表示该行作为普通输出 |
| `IsAvailableAsync` | 公共方法 | 先用 `FindExecutable` 查找，再用 `ValidateExecutableAsync` 探测版本 | 若找不到可执行文件或 `--version` 失败则返回 `false` |
| `ExecuteAsync` | 公共方法 | 完整流程：查找、验证、启动、读取输出、判断完成、清理 | 抛出异常或产生完成事件 |
| `CancelAsync` | 公共方法 | 按任务 ID 终止已记录的子进程树 | 找不到记录或未退出时直接完成 |

### `ExecutableNames` 与 `AdditionalExecutablePaths` 的区别

`ExecutableNames` 是名字列表。`FindOnPath` 会依次尝试当前 `PATH` 环境变量中的每个目录，并为文件名追加空后缀、`.exe`、`.cmd`、`.bat`。这是最常见、最符合操作系统直觉的路径查找方式。

`AdditionalExecutablePaths` 用于私有安装位置。这些字符串会被当作环境展开路径，然后调用文件存在检查。适合指向某个 SDK 安装目录中的绝对路径或变量替换路径，而不要把它当成 `PATH` 搜索规则。

**本节来源**
- [CliAgentAdapterBase.cs:9-26](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L9-L26)
- [CliAgentAdapterBase.cs:228-274](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L228-L274)

## 执行流程图

`ExecuteAsync` 的执行顺序对调试至关重要。它不是简单启动进程后立即等待，而是按“发现 → 验证 → 准备 → 启动 → 并行读取 → 退出码校验 → 完成摘要校验 → finally 清理”的顺序推进。

```mermaid
flowchart TD
    Start["开始 ExecuteAsync"] --> Find["FindExecutable()"]
    Find --> Found{"找到可执行文件？"}
    Found -->|否| ThrowMissing["抛出未找到异常"]
    Found --> Validate["ValidateExecutableAsync<br/>使用 --version"]
    Validate --> Valid{"探测成功？"}
    Valid -->|否| ThrowInvalid["抛出未通过真实性探测异常"]
    Valid --> Prepare["调用 PrepareWorkspaceAsync"]
    Prepare --> Create["调用 CreateStartInfo 并设置 WorkingDirectory"]
    Create --> Launch["启动进程并存入 _processes"]
    Launch --> Stderr["并行读取 StandardError"]
    Stderr --> ReadOutput["逐行读取 StandardOutput"]
    ReadOutput --> Parse["调用 ParseLine"]
    Parse --> Event{"是否返回事件？"}
    Event -->|是| EmitEvent["发出对应 RuntimeEvent"]
    Event -->|否| EmitOutput["以 Output 事件输出原始行"]
    EmitEvent --> ReadOutput
    EmitOutput --> ReadOutput
    ReadOutput --> WaitExit["等待进程退出"]
    WaitExit --> ExitCode{"ExitCode != 0？"}
    ExitCode -->|是| Fail["以 Failed 报告退出码与 stderr"]
    ExitCode -->|否| Summary{"看到输出、Completed 及非空摘要？"}
    Summary -->|否| InvalidComplete["报告无效完成"]
    Summary -->|是| Complete["发出 Completed 事件"]
    Complete --> Cleanup["finally 清理"]
    Fail --> Cleanup
    InvalidComplete --> Cleanup
    Cleanup["Kill 未退出进程树<br/>移除 _processes 条目<br/>调用 CleanupWorkspaceAsync"] --> End["结束"]
```

**图示来源**
- [CliAgentAdapterBase.cs:27-151](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L27-L151)
- [CliAgentAdapterBase.cs:153-174](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L153-L174)

**本节来源**
- [CliAgentAdapterBase.cs:27-174](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L27-L174)

## 可用性探测机制

`IsAvailableAsync` 是两个步骤的组合。如果 `FindExecutable` 找不到二进制，就立即返回 `false`，不会进入进程开销。如果找到，再调用 `ValidateExecutableAsync`。

### `FindOnPath` 的行为

1. 读取系统 `PATH`。
2. 按 `Path.PathSeparator` 分割目录。
3. 为每个候选名尝试空后缀、`.exe`、`.cmd`、`.bat`。
4. 返回第一个实际存在的完整路径。
5. 全部失败时返回 `null`。

该查找只在 `PATH` 中的目录内扫描，不会对路径进行模糊匹配或递归。

### `ValidateExecutableAsync` 的判断逻辑

| 检测阶段 | 行为 |
|---|---|
| 启动探测进程 | 使用 `UseShellExecute = false`，重定向标准输出和标准错误，关闭控制台窗口 |
| 参数 | 固定追加 `--version` |
| 标准流采集 | 同时启动标准输出和标准错误的异步读取 |
| 超时控制 | 创建与原取消令牌关联的 `CancellationTokenSource`，取消间隔为 10 秒 |
| 成功条件 | `WaitForExitAsync` 正常完成、`ExitCode == 0`，且标准输出与标准错误的合并结果非空白 |
| 10 秒超时 | 捕获 `OperationCanceledException`，杀掉未退出的进程树，返回 `false` |
| 启动失败 | `Process.Start` 返回 `null` 时返回 `false` |
| 非零退出码 | 不抛出异常，但返回 `false` |

关键点是：**10 秒取消不代表 `--version` 输出内容合法**。即使没有输出，也可能返回 `true`，因为实现只要求非空白输出。若目标 CLI 确实输出空文本但返回 0，则会出现“可用但无法提取有效描述”的情况；这类场景应在连接器层做更强契约。

### `ExecuteAsync` 的两段失败入口

第一段失败发生在验证阶段。找不到可执行文件时抛出 `FileNotFoundException`，内容为显示名称加 PATH 提示；`--version` 探测失败时抛出 `InvalidOperationException`。只有这两个检查都通过后才会真正创建工作区和启动进程。

**本节来源**
- [CliAgentAdapterBase.cs:27-32](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L27-L32)
- [CliAgentAdapterBase.cs:176-226](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L176-L226)

## 详细组件分析

### `ExecuteAsync` 内部状态机

| 状态 | 触发条件 | 后续动作 |
|---|---|---|
| 尚未启动 | `FindExecutable` 返回 `null` | 抛出文件未找到异常 |
| 验证失败 | `--version` 未退出、超时或非 0 退出码 | 抛出合法性异常 |
| 已启动但未读输出 | 循环进入前 | 发送 `Started` 事件 |
| 读取输出 | 标准输出流尚未结束 | 逐行交给 `ParseLine` |
| 检测到完成 | `ParseLine` 返回 `Completed` 事件 | 记录 `sawCompleted` 和摘要文本 |
| 无匹配行 | `ParseLine` 返回 `null` | 输出为普通 `Output` |
| 进程退出 | `ReadLinesAsync` 返回 `null` | 读取剩余 `stderr` 后继续判断 |
| 非零退出码 | `ExitCode != 0` | 产出 `Failed` 事件并提前结束 |
| 无效完成 | `sawOutput` 为空，或未发现 `Completed`，或摘要为空 | 产出 `Failed` 事件并提前结束 |
| 成功完成 | 三项检查全部通过 | 产出 `Completed` |
| finally | 无论成功或失败 | 终止残留进程树、移除任务映射、清理工作区 |

```mermaid
stateDiagram-v2
    [*] --> 待查进程
    待查进程 --> 验证版本 : "找到可执行文件"
    待查进程 --> 不可用 : "找不到可执行文件"
    验证版本 --> 已启动 : "--version 成功"
    验证版本 --> 不可用 : "--version 失败或超时"
    已启动 --> 读取输出 : "StandardOutput.ReadLineAsync"
    读取输出 --> 解析行 : "ParseLine"
    解析行 --> 输出事件 : "返回 null"
    解析行 --> 运行时事件 : "返回非 null"
    运行时事件 --> 读取输出 : "输出流未结束"
    输出事件 --> 读取输出 : "输出流未结束"
    读取输出 --> 读取完成 : "输出流结束"
    读取完成 --> 成功 : "退出码 0 且有完成摘要"
    读取完成 --> 失败 : "退出码非 0"
    读取完成 --> 失败 : "缺少输出或缺少完成摘要"
    失败 --> 清理
    成功 --> 清理
    清理 --> [*]
```

**图示来源**
- [CliAgentAdapterBase.cs:33-151](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L33-L151)

### 输出编码与环境透传

启动前，基类把标准输出和标准错误统一设置为 UTF-8。这有助于避免 Windows 控制台默认的 ANSI/OEM 编码造成的乱码，尤其是面向 JSON 的 CLI。

`AGENTDOCK_TOKEN` 的透传逻辑比较保守：只有当进程中已有同名环境变量且不为空白时才写入子进程的环境字典。若宿主进程从未获得该令牌，适配器不会主动覆盖或删除该键。因此，“令牌丢失”问题通常是上游启动器未设置环境变量，而不是基类清除掉了令牌。

### 并行输出收集的注意事项

`ExecuteAsync` 先启动 `StandardError.ReadToEndAsync`，然后再在主循环中同步读取 `StandardOutput.ReadLineAsync`。虽然两者在语义上并行，但主循环阻塞式读取标准输出意味着：**若子进程持续向标准错误写入数据而未关闭输出流，仍可能保持事件迭代运行**。这一点在排查“日志停滞”时很有价值。

此外，`ParseLine` 返回 `Completed` 事件后，摘要并不会被丢弃，而是被记住。直到输出流结束后，基类才决定是否把它转化为最终完成事件。这意味着 `completedSummary` 保留的是最后一次匹配的完成文本，而中间其他 `Completed` 事件的文本会被覆盖。

### `--version` 进程树终止

当 `ValidateExecutableAsync` 在 10 秒内被取消时，实现会再次检查 `HasExited`。若仍未退出，则以 `entireProcessTree: true` 调用 `Kill`。这里使用的是 `using var process`，所以对象仍会在异常路径中被释放；但如果目标 `--version` 又派生出自身守护进程，而底层平台未能正确传播终止信号，仍需上层超时配合。

### 主执行流程中的进程树终止

`ExecuteAsync` 的 `finally` 块首先确认 `process` 引用不为 `null`。随后判断 `!process.HasExited`，只有在确实还在运行时才尝试 `Kill(entireProcessTree: true)`。外层有空的 `try-catch`，因此杀死残留进程失败不会影响 `Dispose`、`_processes.TryRemove` 和 `CleanupWorkspaceAsync`。这种设计保证了：

1. 工作区资源一定被尝试清理。
2. `_processes` 中属于当前任务的记录一定会被移除。
3. 主循环提前结束时也会走清理分支。
4. 杀死本身失败不会产生二次异常。

### `CancelAsync` 与 `finally` 的关系

`CancelAsync` 按 `taskId` 在并发字典中查找进程。若找到且进程未退出，就终止整个进程树。注意两个细节：

- 该方法不会抛出未找到的异常。
- 删除 `_processes` 的任务标记发生在 `ExecuteAsync` 的 `finally`，不在 `CancelAsync` 中。因此可能出现“已经调用 Cancel 但仍需等待 finally 真正清理进程引用”的时间差。
- 若多个 task ID 指向同一个 `Process` 实例，则任一 `CancelAsync` 都会使共享进程失去生命周期管理；这是共享进程引用的典型风险。

**本节来源**
- [CliAgentAdapterBase.cs:33-174](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L33-L174)

## 依赖与集成关系

```mermaid
classDiagram
    class IAgentAdapter {
        +Info
        +IsAvailableAsync(token)
        +ExecuteAsync(context, token)
        +CancelAsync(taskId, token)
    }

    class CliAgentAdapterBase {
        -ConcurrentDictionary~string,Process~ _processes
        +Info
        #ExecutableNames
        #AdditionalExecutablePaths
        #CreateStartInfo(context)
        #PrepareWorkspaceAsync(context)
        #CleanupWorkspaceAsync(context)
        #ParseLine(line, context)
        +IsAvailableAsync(token)
        +ExecuteAsync(context, token)
        +CancelAsync(taskId, token)
        #FindExecutable()
        #FindOnPath(name)
        #ValidateExecutableAsync(path, token)
        #ExtractString(element, names)
        #FindText(element, names)
    }

    class CustomCliAdapter {
        #ExecutableNames
        #AdditionalExecutablePaths
        #CreateStartInfo(context)
        #ParseLine(line, context)
    }

    class AgentRuntimeEvent {
        +AgentId
        +Kind
        +Text
        +CreatedAt
        +TaskId
        +RawOutput
    }

    IAgentAdapter <|.. CliAgentAdapterBase
    CliAgentAdapterBase <|-- CustomCliAdapter
    CliAgentAdapterBase --> AgentRuntimeEvent : "产生"
    CustomCliAdapter --> AgentRuntimeEvent : "解析"
```

**图示来源**
- [IAgentAdapter.cs:3-14](file://src/AgentDock.Core/IAgentAdapter.cs#L3-L14)
- [CliAgentAdapterBase.cs:9-280](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L9-L280)
- [AgentModels.cs:79-95](file://src/AgentDock.Core/AgentModels.cs#L79-L95)

**本节来源**
- [IAgentAdapter.cs:1-14](file://src/AgentDock.Core/IAgentAdapter.cs#L1-L14)
- [CliAgentAdapterBase.cs:1-280](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L1-L280)

## C# 最小实现示例

### 设计建议

一个最小但可用的实现应完成四件事：

1. 暴露稳定 `Info`。
2. 声明真实二进制名称或私有路径。
3. 在 `CreateStartInfo` 中传入命令和工作区目录。
4. 在 `ParseLine` 中识别完成事件，否则让基类把每行视为普通输出。

### 推荐实现结构

`CodexCliAdapter` 可以这样组织：

| 成员 | 建议实现 |
|---|---|
| `Info` | 返回 `id = "codex"`、`kind = "cli"` 及 UI 元信息 |
| `ExecutableNames` | `["codex"]` |
| `AdditionalExecutablePaths` | 空数组，或通过配置文件注入私有路径 |
| `CreateStartInfo` | 设置 `FileName`、`Arguments`、`RedirectStandardOutput` 与 `RedirectStandardError` |
| `PrepareWorkspaceAsync` | 可在工作区生成临时 `.codexrc`，失败时向上抛出 |
| `CleanupWorkspaceAsync` | 删除本次生成的临时配置，即使发生异常也应尝试清理 |
| `ParseLine` | 尝试解析一行 JSON；当类型为完成事件且文本非空时返回 `Completed`，否则返回 `null` |

如果 CLI 输出的是单行 JSON 任务流，`ParseLine` 应当：

1. 跳过 `null`、空白或非法 JSON。
2. 先查找顶层 `type`、`event`、`name`、`kind` 等字段。
3. 若无顶层事件关键字，再向下查找 `text`、`message`、`content`、`summary`、`result`。
4. 完成事件中必须返回非空 `Text`，否则会被 `ExecuteAsync` 判定为无效完成。

基类已提供 `ExtractString` 和 `FindText`，可用于简化 JSON 字段的松散查找。前者仅在顶层值是字符串时取值；后者还能递归进入嵌套对象。

**本节来源**
- [CliAgentAdapterBase.cs:14-26](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L14-L26)
- [CliAgentAdapterBase.cs:274-280](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L274-L280)

## 连接器导出方式

Connector 运行时不直接加载 C# 程序集。`index.mjs` 接收 `{ id, adapter }`，并要求适配器至少实现 `execute`。适配器可以是 Node.js 函数或对象，也可以是适配到 C# 进程壳的程序。`codex.mjs` 给出了 Node 侧的最小模式：导出工厂函数，工厂返回 `createCodexAdapter({ executable, logger })`，再由 connector 负责 HTTP 回调、心跳、令牌认证和执行超时。

### Node.js 适配器契约要点

| 字段 | 说明 |
|---|---|
| `id` | 唯一标识，通常与 manifest 中 `agent.id` 保持一致 |
| `execute(payload, runtime)` | 异步生成器，产出 `{ type, ... }` 事件 |
| `type: "progress"` | 显示执行进度 |
| `type: "completed"` | 带 `summary` 的最终结果 |
| `type: "failed"` | 带 `error` 的失败结果 |
| `signal` | 前端传入的取消信号 |
| `token` | 传给子进程的 AgentDock 令牌 |
| `logger` | 连接器提供的日志委托 |

`index.mjs` 还限制了 `executionTimeoutSeconds` 的有效范围是 30–86400 秒，并把默认 HTTP 请求和心跳逻辑统一收敛到同一连接器实例中。因此，C# CLI 适配器的取消职责和 Node.js Connector 的任务取消不能互相替代：前者管本地进程树，后者管 HTTP 回调、心跳与前端取消链路。

```mermaid
sequenceDiagram
    participant Service as "AgentDock Service"
    participant Connector as "connector/index.mjs"
    participant Adapter as "adapter/codex.mjs 或 C# CLI 适配器"
    participant Child as "CLI 子进程"
    participant Environment as "系统环境与 PATH"

    Service->>Connector: 分发任务
    Connector->>Adapter: execute(payload, runtime)
    Adapter->>Environment: 查找可执行文件
    Adapter->>Child: spawn/exec 工作区中的 CLI
    Child-->>Adapter: stdout 事件行
    Adapter->>Connector: 产出 progress、completed 或 failed
    Connector->>Service: HTTP 回调回报结果
    Note over Adapter,Child: C# 实现中 by CliAgentAdapterBase 负责进程树、UTF-8 与 --version 探测
```

**图示来源**
- [index.mjs:154-189](file://connector/index.mjs#L154-L189)
- [codex.mjs:23-124](file://connector/adapters/codex.mjs#L23-L124)
- [AgentConnectoR_GUIDE.md:118-180](file://docs/AGENT_CONNECTOR_GUIDE.md#L118-L180)

**本节来源**
- [index.mjs:1-200](file://connector/index.mjs#L1-L200)
- [codex.mjs:1-125](file://connector/adapters/codex.mjs#L1-L125)

## 性能考虑

| 关注点 | 现状 | 优化建议 |
|---|---|---|
| 每次执行都重新探测版本 | `ExecuteAsync` 先查找，再执行一次 `--version` | 将 `--version` 结果缓存到 `AgentInfo.IsAvailable`；避免重复启动探测进程 |
| `FindOnPath` 全量扫描 `PATH` | 每次 `FindExecutable` 都遍历 `PATH` 及其后缀组合 | 可把首次搜索结果放入弱引用缓存；频繁执行任务更适合在 `Info` 中持久化已定位路径 |
| `ReadToEndAsync` 累积 stderr | 所有标准错误一次性读取并拼接到事件文本 | 长日志可改为增量事件，或在诊断模式下才启用完整保存 |
| 每行都构造事件对象 | 大量短行会产生大量 `AgentRuntimeEvent` | 合理压缩连续输出，或在前端聚合显示 |
| 多任务共用进程 | 共享 `Process` 会导致取消和目标冲突 | 每个 `context.TaskId` 始终使用独立进程 |
| 10 秒 `--version` 超时 | 保证不会无限等待 | 对于慢速探针可显式传入更短的专用超时 |

[本节未直接分析具体代码片段，仅给出基于实现的通用优化建议]

## 故障排查指南

### PATH 找不到二进制

症状：`ExecuteAsync` 抛出未找到异常；`IsAvailableAsync` 返回 `false`。

检查清单：

1. 确认可执行文件名是否在 `ExecutableNames` 中。
2. 目标程序所在目录是否出现在 `PATH` 中。
3. 是否需要 `.exe`、`.cmd` 或 `.bat` 后缀。
4. 是否应该改用 `AdditionalExecutablePaths` 指向确定性安装路径。
5. 服务进程与终端用户环境的 `PATH` 可能不同；桌面服务不一定继承登录会话变量。

### `--version` 超时或一直挂起

症状：`ValidateExecutableAsync` 在 10 秒后返回 `false`。

原因可能是：

- CLI 需要交互式输入才能打印版本。
- 子进程创建了后台守护进程并持有句柄。
- 磁盘锁、权限检查、AV 扫描或证书链验证导致启动明显变慢。
- `--version` 没有关闭标准输出，也没有达到 0 退出码。

处理方式：

1. 用独立终端手动复现 `executable --version`。
2. 为私有实现增加超时参数。
3. 若 CLI 不支持静默版本探测，可在基类上覆写 `ValidateExecutableAsync`，或使用 `AdditionalExecutablePaths` 排除未知符号链接。
4. 不要让 `--version` 触发网络请求或交互提示。

### 标准输出过早关闭

症状：主循环提前跳出，但 `stderr` 仍有数据。

由于 `ExecuteAsync` 在输出流结束后才读取剩余 `stderr`，过早关闭会造成两部分消息分离：标准输出部分先变为输出事件，标准错误部分在后继步骤追加。若下游消费者期望单条聚合结果，应在此处合并，并在日志中标记消息来源。

### stderr 混入 completion 摘要

`completedSummary` 只在 `ParseLine` 返回 `Completed` 事件时被更新，而不是从 `stderr` 填充。因此，只要 `--version` 的标准输出包含空白内容，`ValidateExecutableAsync` 可能误判为“成功”。更重要的是，真正的完成摘要不应来自 `stderr`。

建议做法：

- 在 `ParseLine` 中明确解析完成关键字。
- 若 CLI 只支持“退出码 0 + 标准输出最后一行即摘要”，仍应在 `ParseLine` 内提取，而不要把 `stderr` 当作摘要。
- 如需诊断目的保留完整 `stderr`，请以独立的 `Output` 事件输出，而不是与完成摘要混淆。

### 多个 task 共用同一个 Process 引用

`_processes` 以 `TaskId` 为键存储 `Process`。如果子类让两个任务复用同一个 `Process`，就会发生：

- 第二次 `ExecuteAsync` 覆盖第一次记录。
- `CancelAsync("taskA")` 可能终止 `taskB` 正在使用的进程。
- `CleanupWorkspaceAsync` 在 `finally` 中对旧任务执行清理，破坏新任务工作区。

始终为每个 `TaskId` 创建一个新进程。

### CancelAsync 未能终止子进程树

可能的根因包括：

1. 查询 `_processes` 时任务已经结束，索引已不存在。
2. 进程已经完成退出，`HasExited` 为 `true`，从而跳过 `Kill`。
3. 进程本身只是父进程，但真正的子树由平台层未正确传播终止。
4. 外层 try-catch 吞掉了 `finally` 外的异常，但不影响 `finally` 本身。
5. Node.js Connector 收到取消后只关闭自己的流或 HTTP 连接，没有调 `adapter.CancelAsync`。

建议在 Connector 层同时取消本地子进程和远程回调；在 C# 层对 `--version` 与正式任务使用不同的超时策略。

### 非零退出码与无效完成的区别

| 现象 | 基类行为 |
|---|---|
| 退出码为非 0 | 输出 `Failed`，文本中包含退出码与 `stderr` |
| 退出码为 0 但无任何输出 | 输出 `Failed`，提示缺少非空完成结果 |
| 退出码为 0，也输出了行，但没有 `Completed` 事件 | 输出 `Failed` |
| 退出码为 0，有 `Completed` 但 `Text` 为空 | 输出 `Failed` |
| 退出码为 0，且有非空 `Completed` 摘要 | 输出 `Completed` |

这说明 `ExitCode == 0` 不是完成契约。适配器必须显式产出 `Completed` 事件。

**本节来源**
- [CliAgentAdapterBase.cs:27-174](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L27-L174)
- [CliAgentAdapterBase.cs:176-226](file://src/AgentDock.Adapters/CliAgentAdapterBase.cs#L176-L226)

## 结论

`CliAgentAdapterBase` 承担了 CLI 适配器中最容易出错的系统级职责：路径查找、安全性探测、工作区隔离、标准流编码、超时与进程树销毁。它的抽象层设计非常克制——子类只需表达“这个 Agent 是哪个二进制、怎么启动、哪行代表完成”；其余生命周期、并发记录、失败报告和资源清理都由基类兜底。

使用它时应牢记三条硬契约：

1. 在 `ParseLine` 中显式返回完成事件，不要假定 `ExitCode == 0` 就是完成。
2. 为每个任务使用独立 `Process`，不要跨 `TaskId` 共享进程。
3. 在 `CleanupWorkspaceAsync` 中删除本次创建的临时文件，并确保所有异常路径都能走到 `finally`。

Connector 则负责把这些 C# 适配器或 Node.js 适配器纳入统一的注册、心跳、回调和取消体系。把本地执行细节交给 `CliAgentAdapterBase`，把协议与编排交给 Connector，可以让 CLI Agent 既保持轻量，又获得 AgentDock 的任务管理与界面能力。

[本节为总结性内容，不再列出具体源码行号]