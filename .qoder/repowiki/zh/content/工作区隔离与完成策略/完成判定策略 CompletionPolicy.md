# 完成判定策略 CompletionPolicy

<cite>
**本文引用的文件**
- [src/AgentDock.Core/CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [src/AgentDock.Core/DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [src/AgentDock.Core/AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [tests/AgentDock.Tests/CompletionModeTests.cs](file://tests/AgentDock.Tests/CompletionModeTests.cs)
</cite>

## 目录
1. [引言](#引言)
2. [项目结构中的位置](#项目结构中的位置)
3. [核心组件总览](#核心组件总览)
4. [架构与调用流程](#架构与调用流程)
5. [CompletionOutcome 语义分析](#completionoutcome-语义分析)
6. [CompletionPolicy.Evaluate 逐行解析](#completionpolicyevaluate-逐行解析)
7. [CompletionModeParser.Parse 字符串到模式转换](#completionmodeparserparse-字符串到模式转换)
8. [提交阶段字段消费顺序](#提交阶段字段消费顺序)
9. [SummaryOnly 为何跳过工作区合并但仍设置 MergeSummary](#summaryonly-为何跳过工作区合并但仍设置-mergesummary)
10. [LeaderConfirmed 的确认触发路径](#leaderconfirmed-的确认触发路径)
11. [单元测试等价示例](#单元测试等价示例)
12. [破坏性变更注意事项](#破坏性变更注意事项)
13. [是否依赖 Git 的设计验证](#是否依赖-git-的设计验证)
14. [调试诊断清单](#调试诊断清单)
15. [结论](#结论)

## 引言

`CompletionPolicy` 是 AgentDock 中“任务能否算作完成”的纯函数层。它不读取 git、不修改工作区，只回答一个明确问题：给定完成模式、总结内容和是否有真实文件变更，是否满足该模式的完成声明。这一层把“内容是否符合要求”和“声明是否被满足”分开，使单元测试不需要真实仓库即可完成覆盖，也使后续新增完成模式时不会污染现有的工作区合并逻辑。

当前支持三种完成模式：默认的文件变更模式、仅需非空总结的模式，以及需要主 Agent 确认的模式。结果由 `CompletionOutcome` 表达，包括无效、已完成、无变更和等待主 Agent 确认四种取值。

## 项目结构中的位置

完成策略位于 `src/AgentDock.Core`，属于内核模块，不包含任何外部存储或网络访问代码。它的直接使用者是任务编排器；测试在独立的测试项目中。

```mermaid
graph TB
    Tests["测试项目<br/>CompletionModeTests.cs"] --> Policy["完成策略<br/>CompletionPolicy.cs"]
    Orchestrator["任务编排器<br/>AgentOrchestrator.cs"] --> Policy
    Task["任务模型<br/>DockTask.cs"] --> Orchestrator
    Task --> Policy
```

**图表来源**
- [src/AgentDock.Core/CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [src/AgentDock.Core/DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [src/AgentDock.Core/AgentOrchestrator.cs:1-200](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L200)
- [tests/AgentDock.Tests/CompletionModeTests.cs:1-143](file://tests/AgentDock.Tests/CompletionModeTests.cs#L1-L143)

**本节来源**
- [src/AgentDock.Core/CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [src/AgentDock.Core/DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [src/AgentDock.Core/AgentOrchestrator.cs:1-200](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L200)
- [tests/AgentDock.Tests/CompletionModeTests.cs:1-143](file://tests/AgentDock.Tests/CompletionModeTests.cs#L1-L143)

## 核心组件总览

| 组件 | 角色 | 是否可测试 | 是否读写 Git |
|---|---|---:|---:|
| `CompletionOutcome` | 表达策略只返回的结果类型 | 是 | 否 |
| `CompletionMode` | 表达任务的完成声明 | 是 | 否 |
| `CompletionPolicy` | 纯判定函数 | 是 | 否 |
| `CompletionModeParser` | 把 MCP 或 HTTP 参数字符串转为完成模式 | 是 | 否 |
| `DockTask` | 承载完成模式、是否允许无变更、总结和其他元数据 | 是 | 否 |
| `AgentOrchestrator` | 调用策略并决定任务状态、是否合并工作区 | 部分需要 WorkspaceManager | 是 |
| `WorkspaceManager` | 实际执行 git 变更探测与工作区合并 | 测试可注入 | 是 |

这种分层使得 `CompletionPolicy` 可以被独立测试，而真正的工作区访问由编排器和 `WorkspaceManager` 负责。

**本节来源**
- [src/AgentDock.Core/CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [src/AgentDock.Core/DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [src/AgentDock.Core/AgentOrchestrator.cs:200-657](file://src/AgentDock.Core/AgentOrchestrator.cs#L200-L657)

## 架构与调用流程

完成判定的高层流程如下：代理运行结束并提供完成摘要后，编排器先校验摘要是否为空；随后只对默认文件变更模式才探测工作区真实变更；接着调用 `CompletionPolicy.Evaluate`；最后根据结果进入 `InvalidCompletion`、`NoChanges`、`WaitingForApproval` 或直接合并与完成等分支。

```mermaid
flowchart TD
    Start(["Agent 报告完成"]) --> CheckSummary["检查总结是否为空"]
    CheckSummary --> SummaryEmpty{"总结为空？"}
    SummaryEmpty -->|是| Invalid["标记为 InvalidCompletion"]
    SummaryEmpty -->|否| DetectChanges{"模式是否为 FileChanges？"}
    DetectChanges -->|是| Probe["探测工作区是否有真实变更"]
    DetectChanges -->|否| Evaluate["调用 CompletionPolicy.Evaluate"]
    Probe --> Evaluate
    Evaluate --> ModeCheck{"返回值是什么？"}
    ModeCheck -->|Invalid| Invalid
    ModeCheck -->|NoChanges| NoChanges["标记为 NoChanges 且不进入合并"]
    ModeCheck -->|AwaitLeaderConfirmation| Waiting["标记为 WaitingForApproval 并通知主 Agent"]
    ModeCheck -->|Completed| HasParent{"是否存在父任务？"}
    HasParent -->|存在| Complete["直接 Completed"]
    HasParent -->|不存在且 hasChanges| Merge["进入工作区合并"]
```

**图表来源**
- [src/AgentDock.Core/AgentOrchestrator.cs:400-563](file://src/AgentDock.Core/AgentOrchestrator.cs#L400-L563)
- [src/AgentDock.Core/CompletionPolicy.cs:19-50](file://src/AgentDock.Core/CompletionPolicy.cs#L19-L50)

**本节来源**
- [src/AgentDock.Core/AgentOrchestrator.cs:400-563](file://src/AgentDock.Core/AgentOrchestrator.cs#L400-L563)
- [src/AgentDock.Core/CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)

## CompletionOutcome 语义分析

`CompletionOutcome` 是一个纯结果枚举，只表达“完成声明是否被满足”，不做内容正确性判断。

| 取值 | 含义 | 典型触发条件 | 后续行为 |
|---|---|---|---|
| `Invalid` | 完成声明无法评估 | 总结为 null、空串或仅空白 | 进入 `InvalidCompletion` |
| `Completed` | 声明已满足 | 摘要非空且符合模式 | 继续合并或立即完成 |
| `NoChanges` | 模式要求变更但实际没有 | 默认模式且没有文件变更，同时未允许无变更 | 进入 `NoChanges`，不合并 |
| `AwaitLeaderConfirmation` | 需要主 Agent 确认 | LeaderConfirmed 模式且摘要非空 | 进入 `WaitingForApproval`，不直接完成 |

关键点在于：枚举本身不记录工作区状态，也不保存错误文本。真正的错误信息是由 `AgentOrchestrator` 写入 `DockTask.Error` 和 `MergeSummary` 的。因此，不能通过 `CompletionOutcome.NoChanges` 推断具体原因；必须结合 `DockTask.Error` 和完成模式一起排查。

**本节来源**
- [src/AgentDock.Core/CompletionPolicy.cs:1-18](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L18)
- [src/AgentDock.Core/AgentOrchestrator.cs:440-520](file://src/AgentDock.Core/AgentOrchestrator.cs#L440-L520)

## CompletionPolicy.Evaluate 逐行解析

`Evaluate` 接收四个参数：`mode`、`summary`、`hasChanges`、`allowNoChanges`。其设计目标是把“公共前置约束”和“按模式分派”分离开来。

第一步处理的是三个模式共同的前置条件：只要 `string.IsNullOrWhiteSpace(summary)` 为真，就直接返回 `Invalid`。这意味着 `null`、空字符串、空格、制表符以及所有不可见空白都会得到同样的结果。此分支优先于任何模式分支，因此即使是 `SummaryOnly`，也无法用空白摘要绕过无效检查。

第二步是 `mode` 分派：

1. `SummaryOnly` 直接返回 `Completed`。该分支不使用 `hasChanges`，说明此模式只关心“用户是否提供完成意义的内容”。
2. `LeaderConfirmed` 返回 `AwaitLeaderConfirmation`。该分支同样不使用 `hasChanges`，所以即使有真实文件变更，也不会直接进入 `Completed`。
3. `_` 分支是默认回退，对应 `FileChanges`。当 `hasChanges` 或 `allowNoChanges` 为真时返回 `Completed`，否则返回 `NoChanges`。这正是“保持原有行为”的语义。

需要注意返回值是 `await` 友好的同步值类型，因此 `CompletionPolicy` 本身仍是纯同步代码，适合在无异步上下文的环境中计算。

```mermaid
flowchart TD
    Entry["接收 mode、summary、hasChanges、allowNoChanges"] --> Empty{"summary 为空或全空白？"}
    Empty -->|是| InvalidOut["返回 Invalid"]
    Empty -->|否| Switch{"选择 CompletionMode"}
    Switch -->|SummaryOnly| CompletedOut["返回 Completed"]
    Switch -->|LeaderConfirmed| AwaitOut["返回 AwaitLeaderConfirmation"]
    Switch -->|其他即 FileChanges| ChangesCheck{"hasChanges 或 allowNoChanges 为真？"}
    ChangesCheck -->|是| CompletedOut
    ChangesCheck -->|否| NoChangesOut["返回 NoChanges"]
```

**图表来源**
- [src/AgentDock.Core/CompletionPolicy.cs:19-50](file://src/AgentDock.Core/CompletionPolicy.cs#L19-L50)

**本节来源**
- [src/AgentDock.Core/CompletionPolicy.cs:19-50](file://src/AgentDock.Core/CompletionPolicy.cs#L19-L50)

## CompletionModeParser.Parse 字符串到模式转换

`CompletionModeParser.Parse` 负责把来自 MCP 或 HTTP 请求的参数转换为 `CompletionMode`。其行为可以拆成四步。

1. **缺省处理**：如果输入为 null、空串或仅空白，不抛异常，而是返回 `CompletionMode.FileChanges`。这是为了兼容旧请求中未显式传递 completionMode 的情况。
2. **修剪空白**：使用 `value.Trim()` 去掉首尾空白。
3. **大小写不敏感匹配**：遍历 `Enum.GetValues<CompletionMode>()` 中的候选值，使用 `StringComparison.OrdinalIgnoreCase` 比较。这保证了 `fileChanges`、`FILECHANGES`、`SummaryOnly`、`summaryonly` 等写法都能生效。
4. **失败抛出带候选信息的异常**：若没有候选值相等，则抛出 `InvalidOperationException`，错误消息包含原始值和三个可选值 `fileChanges`、`summaryOnly`、`leaderConfirmed`。

这意味着“未知文本”不是静默降级为默认值，而是明确报错。这个设计对接口消费者更友好：拼写错误的客户端会收到可诊断的错误，而不是意外以默认策略运行。

```mermaid
flowchart TD
    ParseStart["Parse(value)"] --> NullCheck{"value 为 null、空串或全空白？"}
    NullCheck -->|是| FileChangesDefault["返回 FileChanges"]
    NullCheck -->|否| Trim["trim 首尾空白"]
    Trim --> Iterate["遍历所有 CompletionMode 候选值"]
    Iterate --> Found{"找到大小写相同名称？"}
    Found -->|是| ReturnCandidate["返回该候选值"]
    Found -->|否| Throw["抛出带可选值的 InvalidOperationException"]
```

**图表来源**
- [src/AgentDock.Core/CompletionPolicy.cs:53-70](file://src/AgentDock.Core/CompletionPolicy.cs#L53-L70)

**本节来源**
- [src/AgentDock.Core/CompletionPolicy.cs:53-70](file://src/AgentDock.Core/CompletionPolicy.cs#L53-L70)
- [tests/AgentDock.Tests/CompletionModeTests.cs:80-101](file://tests/AgentDock.Tests/CompletionModeTests.cs#L80-L101)

## 提交阶段字段消费顺序

`DockTask` 上相关字段在任务生命周期中有清晰的用途区分。以下字段主要在创建和提交阶段参与决策：

| 字段 | 主要用途 | 消费方 |
|---|---|---|
| `AllowNoChanges` | 告诉默认模式是否接受无真实文件变更 | `CompletionPolicy.Evaluate` |
| `CompletionMode` | 决定策略采用哪种完成声明 | `CompletionPolicy.Evaluate` |
| `MergeSummary` | 记录完成方式和工作区合并结果 | 编排器在完成、合并或确认阶段写入 |
| `OutputsJson` | 供仪表板、回放和恢复使用的原始输出元数据 | 编排器只做写入，不参与调度 |
| `SelfCheck` | 自检查信息，同样只做记录 | 编排器只做写入，不参与调度 |

在 `RunTaskAsync` 中，实际消费顺序大致如下：

1. 从代理事件流取 `completedSummary`。
2. 若任务当前 `Result` 为空，则使用完成摘要；若仍为空，进入 `InvalidCompletion`。
3. 仅在 `CompletionMode == CompletionMode.FileChanges` 时才调用工作区变更探测。
4. 调用 `CompletionPolicy.Evaluate(current.CompletionMode, summary, hasChanges, current.AllowNoChanges)`。
5. 若结果为 `NoChanges`，更新任务状态为 `NoChanges`，写入 `Error` 提示可设置 `AllowNoChanges=true`，不进入 merge。
6. 若结果为 `AwaitLeaderConfirmation`，更新为 `WaitingForApproval`，并向主 Agent 发送审批请求。
7. 若根任务且有真实变更，进入合并分支。
8. 否则更新为 `Completed`，并根据模式和任务关系写入 `MergeSummary`。

`ReportCompletion` 也消费了 `OutputsJson` 和 `SelfCheck`，但它只保留不为空的值，因此不会影响已有值。这些字段不作为分支条件。

```mermaid
sequenceDiagram
    participant Adapter as "代理适配器"
    participant Orchestrator as "AgentOrchestrator"
    participant Policy as "CompletionPolicy"
    participant Workspaces as "WorkspaceManager"

    Adapter->>Orchestrator: 报告完成摘要
    Orchestrator->>Orchestrator: 校验 Result 是否为空
    Orchestrator->>Orchestrator: 仅 FileChanges 时探测工作区变更
    Orchestrator->>Policy: Evaluate(CompletionMode, summary, hasChanges, AllowNoChanges)
    Policy-->>Orchestrator: 返回 CompletionOutcome
    Orchestrator->>Orchestrator: 按结果设置 Invalid、NoChanges、WaitingForApproval、Completed
    Orchestrator->>Workspaces: 仅在符合条件时进入合并
    Workspaces-->>Orchestrator: 合并摘要或失败原因
```

**图表来源**
- [src/AgentDock.Core/AgentOrchestrator.cs:400-563](file://src/AgentDock.Core/AgentOrchestrator.cs#L400-L563)
- [src/AgentDock.Core/AgentOrchestrator.cs:240-320](file://src/AgentDock.Core/AgentOrchestrator.cs#L240-L320)
- [src/AgentDock.Core/CompletionPolicy.cs:19-50](file://src/AgentDock.Core/CompletionPolicy.cs#L19-L50)

**本节来源**
- [src/AgentDock.Core/DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [src/AgentDock.Core/AgentOrchestrator.cs:240-320](file://src/AgentDock.Core/AgentOrchestrator.cs#L240-L320)
- [src/AgentDock.Core/AgentOrchestrator.cs:400-563](file://src/AgentDock.Core/AgentOrchestrator.cs#L400-L563)

## SummaryOnly 为何跳过工作区合并但仍设置 MergeSummary

`SummaryOnly` 的核心语义是：用户只需要“明确的非空完成总结”，不要求文件变更，也不要求合并。因此它在 `CompletionPolicy` 中直接返回 `Completed`，编排器也会跳过默认模式中独有的变更探测分支。

不过，编排器在最终生成 `Completed` 状态时仍会为 `MergeSummary` 赋值。这条赋值语句依据三个因素：

1. 若 `CompletionMode == CompletionMode.SummaryOnly`，写入表明“总结非空即完成，不要求文件变更”的说明。
2. 若不是 SummaryOnly，则是根任务，写入“只读任务，无文件变更”。
3. 若是子任务，`MergeSummary` 保持现有值，即不覆盖历史记录。

也就是说，`MergeSummary` 在这里不是工作区合并的返回值，而是完成策略的“原因说明”。对于 SummaryOnly，这个原因说明正是为了让使用者理解任务成功的原因与文件变更无关。

此外，只有在 `task.ParentTaskId is null && hasChanges` 为真时才进入 `MergeTaskAsync`。由于 SummaryOnly 没有走默认的 `hasChanges` 探测分支，通常不会出现 `Merging` 状态，从而避免误合并。

**本节来源**
- [src/AgentDock.Core/CompletionPolicy.cs:24-27](file://src/AgentDock.Core/CompletionPolicy.cs#L24-L27)
- [src/AgentDock.Core/AgentOrchestrator.cs:510-545](file://src/AgentDock.Core/AgentOrchestrator.cs#L510-L545)

## LeaderConfirmed 的确认触发路径

`LeaderConfirmed` 模式的关键特征是：总结非空不代表完成，只代表“已经具备申请完成的资格”。它先把状态推进到 `WaitingForApproval`，并把错误字段改为“等待主 Agent 确认完成”，随后向主 Agent 发送审批消息。

确认由 `ConfirmCompletionAsync` 触发。该方法首先校验确认方 Agent ID、任务存在性以及任务必须是 `WaitingForApproval`，然后再次检查总结非空。之后它会尝试探测工作区变更，并分两种路径推进：

- 如果是根任务且存在真实变更，则进入 `Merging`，调用 `MergeTaskAsync`。合并成功后调用代理完成回调并发送结果消息。
- 如果不是根任务，或没有真实变更，则直接更新为 `Completed`，设置 `CompletedAt`，并根据是否成功探测变更写入 `MergeSummary`。

这个设计的目的是保留对既有工作区合并语义的复用，同时保证 LeaderConfirmed 模式不会像普通完成那样自动跳过确认。重复确认同一个已成功完成的任务会抛出异常，因为它不再是 `WaitingForApproval`。

```mermaid
stateDiagram-v2
    [*] --> Running
    Running --> WaitingForApproval : "LeaderConfirmed 且总结非空"
    WaitingForApproval --> Completed : "ConfirmCompletionAsync 并通过校验"
    WaitingForApproval --> Merging : "根任务且有工作区变更"
    Merging --> Completed : "合并成功"
    Merging --> Failed : "合并失败"
    Completed --> [*]
    Failed --> [*]
```

**图表来源**
- [src/AgentDock.Core/AgentOrchestrator.cs:200-275](file://src/AgentDock.Core/AgentOrchestrator.cs#L200-L275)
- [src/AgentDock.Core/AgentOrchestrator.cs:460-510](file://src/AgentDock.Core/AgentOrchestrator.cs#L460-L510)

**本节来源**
- [src/AgentDock.Core/AgentOrchestrator.cs:200-275](file://src/AgentDock.Core/AgentOrchestrator.cs#L200-L275)
- [src/AgentDock.Core/AgentOrchestrator.cs:460-510](file://src/AgentDock.Core/AgentOrchestrator.cs#L460-L510)

## 单元测试等价示例

测试文件中已经覆盖了大部分关键场景。以下表格把这些场景组织为可直接对照实现的等价用例集合。

| 场景 | 输入要点 | 期望结果 | 参考实现位置 |
|---|---|---|---|
| 空总结、任何模式 | summary 为 null 或 `"   "` | `Invalid` | `CompletionPolicy_EmptySummaryIsInvalidForEveryMode` |
| SummaryOnly 且无文件变更 | `SummaryOnly`、非空摘要、`hasChanges=false` | `Completed` | `CompletionPolicy_SummaryOnlyIgnoresFileChanges` |
| SummaryOnly 且 `allowNoChanges=true` | `SummaryOnly`、非空摘要、`hasChanges=false` | `Completed` | `CompletionPolicy_SummaryOnlyIgnoresFileChanges` |
| FileChanges 有变更 | `FileChanges`、非空摘要、`hasChanges=true` | `Completed` | `CompletionPolicy_FileChangesKeepsExistingBehaviour` |
| FileChanges 无变更且不允许 | `FileChanges`、非空摘要、`hasChanges=false`、`allowNoChanges=false` | `NoChanges` | `CompletionPolicy_FileChangesKeepsExistingBehaviour` |
| FileChanges 无变更但允许 | `FileChanges`、非空摘要、`hasChanges=false`、`allowNoChanges=true` | `Completed` | `CompletionPolicy_FileChangesKeepsExistingBehaviour` |
| LeaderConfirmed 有变更 | `LeaderConfirmed`、非空摘要、`hasChanges=true`、`allowNoChanges=false` | `AwaitLeaderConfirmation` | `CompletionPolicy_LeaderConfirmedAwaitsApprovalInsteadOfCompleting` |
| 字符串解析缺省 | null 或空白 | `FileChanges` | `CompletionModeParser_IsCaseInsensitiveAndRejectsUnknown` |
| 字符串解析大小写不敏感 | `summaryOnly`、`LEADERCONFIRMED` 及带空白形式 | 对应枚举 | `CompletionModeParser_IsCaseInsensitiveAndRejectsUnknown` |
| 字符串解析非法值 | `"bogus"` | 抛出 `InvalidOperationException`，消息含 `completionMode` 和可选值 | `CompletionModeParser_IsCaseInsensitiveAndRejectsUnknown` |
| 重复确认已完成任务 | 第二次调用确认 | 抛出 `InvalidOperationException` | `ConfirmCompletion_MovesWaitingForApprovalTaskToCompleted` |
| 状态从 `WaitingForApproval` 到 `Completed` | 有效确认方、任务存在且状态为 `WaitingForApproval` | 任务为 `Completed`、无 Error、Agent 状态为完成 | `ConfirmCompletion_MovesWaitingForApprovalTaskToCompleted` |

需要注意的是，`DockTask_DefaultsToFileChanges` 验证了 `DockTask`、`SubmitTaskRequest` 和 `DelegateTaskRequest` 的默认完成模式均为 `FileChanges`。这对兼容性很重要，因为上游契约可能假设未传值时使用默认行为。

**本节来源**
- [tests/AgentDock.Tests/CompletionModeTests.cs:1-143](file://tests/AgentDock.Tests/CompletionModeTests.cs#L1-L143)

## 破坏性变更注意事项

修改完成策略时，最容易破坏的行为不是新分支，而是默认值和前置约束。

**不要改变 `Summary` 为空时的返回值。** 当前所有模式共享“空总结返回 `Invalid`”的规则。若把某个模式单独放行，会破坏“无有效摘要就不能完成任务”的一致语义。

**不要改变 `CompletionModeParser` 对空白输入的默认值。** 当前返回 `FileChanges`，这保证旧请求仍按原策略运行。若改为抛异常，会破坏没有显式传入 `completionMode` 的历史调用。

**不要改变 `CompletionMode` 的枚举成员名而不同步 `CompletionModeParser` 候选。** `Parse` 当前通过枚举名称做匹配，新增成员需要确保解析器能识别或显式处理。

**不要在 `CompletionPolicy` 中添加副作用。** 它是纯函数，不应访问日志、数据库、Git、时间源或全局状态。任何副作用都应下沉到 `AgentOrchestrator`。

**不要扩大 `CompletionOutcome` 的含义。** 结果类型只表达完成声明是否满足。若要把“没有检测工作区变更”“主 Agent 未确认”等额外原因编码进结果，应考虑改用组合字段、可选消息或编排层的 `Error`、`MergeSummary`。

**不要改动默认完成模式的分支回退。** 当前默认分支是 `hasChanges || allowNoChanges ? Completed : NoChanges`。新增模式应作为显式分支插入，而不是替换默认分支。

**提交请求对象的默认值要保持一致。** 测试明确要求 `SubmitTaskRequest`、`DelegateTaskRequest` 和 `DockTask` 的默认 `CompletionMode` 都是 `FileChanges`。迁移到新模式时应先提供显式默认值测试，再修改默认值。

## 是否依赖 Git 的设计验证

`CompletionPolicy` 目前不依赖任何 Git 代码，这一点可以从三方面确认：

1. **方法签名不含工作区依赖。** `Evaluate` 只接收模式、字符串、布尔值和布尔值，没有 `WorkspaceManager`、`Task` 引用句柄或 IO 参数。
2. **内部只使用 .NET 基础库。** 字符串为空判断和枚举匹配都是内存操作。
3. **工作区探测发生在编排层。** `TaskHasChangesAsync` 或 `TryTaskHasChangesAsync` 才是真正调用 `WorkspaceManager.HasChangesAsync` 的位置，并且它只在默认模式下才被调用。

因此，测试只需构造 `CompletionMode`、字符串和布尔值即可覆盖全部判定逻辑。当前测试类注释也明确声明“全部走纯函数或 Hub 状态，不依赖真实 git 仓库”。

需要小心的是 `MergeSummary` 这类字段。虽然 `CompletionPolicy` 不产生它，但 `AgentOrchestrator` 会根据模式写入完成原因；这些内容可能被上层视为 Git 相关内容，因此在排查时应把它们归因于编排层而非策略层。

**本节来源**
- [src/AgentDock.Core/CompletionPolicy.cs:19-70](file://src/AgentDock.Core/CompletionPolicy.cs#L19-L70)
- [src/AgentDock.Core/AgentOrchestrator.cs:415-545](file://src/AgentDock.Core/AgentOrchestrator.cs#L415-L545)
- [tests/AgentDock.Tests/CompletionModeTests.cs:1-20](file://tests/AgentDock.Tests/CompletionModeTests.cs#L1-L20)

## 调试诊断清单

当出现“明明有总结却被标记为 `InvalidCompletion` 或 `NoChanges`”时，应按以下顺序排查。

### 为什么显示 InvalidCompletion

1. 检查 `DockTask.Result` 是否为 null、空串、或者仅包含空白字符。
2. 检查 `CompletionPolicy.Evaluate` 的第一个分支是否命中。
3. 检查 `ReportCompletion` 是否在提交完成前就触发了终止状态。
4. 确认调用者没有在摘要前后加入大量不可见空白。
5. 查看 `RawOutput` 是否能反映代理实际退出时的输出内容。

### 为什么显示 NoChanges

1. 确认 `CompletionMode` 是否为 `FileChanges`。
2. 检查 `hasChanges` 是否为 false。
3. 检查 `AllowNoChanges` 是否为 false。
4. 检查工作区是否确实有变更；若任务是只读分析任务，应显式设置 `AllowNoChanges=true`。
5. 确认任务不是 `SummaryOnly`。`SummaryOnly` 不会进入文件变更探测，正常情况下不应返回 `NoChanges`。
6. 查看 `Error` 字段是否提示“Agent 未产生任何文件变更”。

### 为什么 LeaderConfirmed 没有完成

1. 检查任务状态是否为 `WaitingForApproval`。
2. 检查 `Result` 是否为空总结。
3. 确认主 Agent 是否调用了 `ConfirmCompletionAsync`。
4. 若调用多次，检查第一次是否已经把状态变成 `Completed`。
5. 若任务有工作区变更但不是根任务，确认是否会进入预期分支。

### 为什么字符串模式解析失败

1. 检查原始字符串是否为 null、空白或拼写错误。
2. 注意解析器会对空白进行 trim 处理，但不会规范化中间空白。
3. 查看异常消息中列出的 `fileChanges`、`summaryOnly`、`leaderConfirmed` 候选值。
4. 若使用了 PascalCase，确认是否真的存在对应的枚举名称。
5. 检查上游接口文档是否与当前枚举成员命名一致。

### 为什么 MergeSummary 不符合预期

1. SummaryOnly 会写入“总结非空即完成，不要求文件变更”。
2. 根任务无文件变更时写入“只读任务，无文件变更”。
3. 子任务可能保留历史 `MergeSummary`。
4. 主 Agent 确认后，若工作区变更探测失败，会写入探测错误信息。

**本节来源**
- [src/AgentDock.Core/AgentOrchestrator.cs:400-563](file://src/AgentDock.Core/AgentOrchestrator.cs#L400-L563)
- [src/AgentDock.Core/CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [tests/AgentDock.Tests/CompletionModeTests.cs:21-143](file://tests/AgentDock.Tests/CompletionModeTests.cs#L21-L143)

## 结论

`CompletionPolicy` 用最小接口回答了完成判定的核心问题：给定模式、总结和是否有文件变更，任务声明是否已被满足。它通过四类结果明确区分无效、满足、无变更和等待确认，并通过纯函数形态隔离 Git 工作区访问。

三种完成模式形成清晰的责任边界：`FileChanges` 保持传统语义，`SummaryOnly` 允许只读任务快速完成，`LeaderConfirmed` 引入主 Agent 安全确认。`CompletionModeParser` 用大小写不敏感解析、空白容错和带候选值的失败消息，兼顾了易用性和安全性。

设计上最值得坚持的原则有三条：一是前置总结约束对所有模式统一生效；二是策略层不持有副作用；三是工作区合并与状态推进放在编排层。扩展时应优先新增完成模式分支和单元测试，而不是修改默认分支，以避免破坏旧的 `FileChanges` 行为。