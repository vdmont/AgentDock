# 脏检查、提交与 no-fast-forward 合并

<cite>
**本文引用的文件 **
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [UnitTest1.cs](file://tests/AgentDock.Tests/UnitTest1.cs)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构概览](#架构概览)
5. [详细组件分析](#详细组件分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能注意事项](#性能注意事项)
8. [故障排查指南](#故障排查指南)
9. [结论](#结论)

## 引言

本文聚焦 `AgentDock` 的 Git 工作区完成阶段，即 `WorkspaceManager.MergeWorktreeAsync` 与 `CommitChangesAsync` 的行为。这两个方法构成 Agent 任务收尾的两条关键路径：前者是“提交 + no-fast-forward 合并”的完整流程，后者是“只提交不合并”的最小工具。

文档按源码顺序说明以下保护机制：

- 对目标仓库工作区的脏检查硬防护；
- 对新增提交的可判定性检查；
- 可选的自测命令退出码校验；
- 对工作区未暂存变更的安全提交；
- 带冲突解析的 no-fast-forward 合并；
- 编排器如何依据 `CompletionPolicy` 和分支名决定是否触发合并。

## 项目结构

相关实现集中在 `AgentDock.Core` 项目中，其中：

- `WorkspaceManager.cs` 定义工作区创建、Git 状态检测、提交流程与无快进合并流程；
- `AgentOrchestrator.cs` 在 Agent 报告完成后调度子任务合并，并调用上述两个 API；
- `CompletionPolicy.cs` 提供与 Git 无关的“声明式完成语义”判断；
- `DockTask.cs` 保存任务上下文中的仓库路径、工作区路径、分支名、`AllowNoChanges` 与 `CompletionMode`。

```mermaid
graph TB
    Orchestrator["AgentOrchestrator<br/>任务编排与状态推进"]
    Manager["WorkspaceManager<br/>Git 状态、提交与合并"]
    Policy["CompletionPolicy<br/>完成语义纯函数"]
    Task["DockTask<br/>任务上下文数据模型"]
    Git["外部 git 进程"]
    Shell["外部 cmd.exe 进程"]

    Orchestrator --> Manager
    Orchestrator --> Policy
    Orchestrator --> Task
    Manager --> Git
    Manager --> Shell
```

**图表来源**
- [AgentOrchestrator.cs:13-28](file://src/AgentDock.Core/AgentOrchestrator.cs#L13-L28)
- [WorkspaceManager.cs:1-10](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L10)
- [CompletionPolicy.cs:1-22](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L22)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)

**小节来源**
- [WorkspaceManager.cs:1-261](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L261)
- [AgentOrchestrator.cs:420-570](file://src/AgentDock.Core/AgentOrchestrator.cs#L420-L570)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)

## 核心组件

### WorkspaceMergeResult

合并返回结果包含四个关键字段：是否成功、摘要、错误标识或错误信息、是否存在冲突。成功时为 `Success = true`，失败时通常设置 `Error`，并且在无法快速前进合并时可能设置 `HasConflict = true`。

| 字段 | 含义 |
|---|---|
| `Success` | 是否完成当前阶段的预期目标 |
| `Summary` | 面向日志或用户界面的简要说明 |
| `Error` | 失败原因键值或原始错误输出 |
| `HasConflict` | 是否为 no-fast-forward 合并产生的版本冲突 |

**小节来源**
- [WorkspaceManager.cs:3-4](file://src/AgentDock.Core/WorkspaceManager.cs#L3-L4)
- [WorkspaceManager.cs:52-117](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L117)
- [WorkspaceManager.cs:117-145](file://src/AgentDock.Core/WorkspaceManager.cs#L117-L145)

### CommitChangesAsync

这是最小工具方法：它只对指定工作区执行 `git status --porcelain`。若标准输出为空，说明没有可提交变更，直接返回 `Success = true`，`Summary = "NoChanges"`。否则依次执行 `add --all` 和含 taskId 的 commit，任一子命令失败都返回 `Success = false`。

该方法的语义是：**不进入主工作区、不进行 merge**。这正是编排器先尝试提交子任务、再基于 `HasChangesAsync` 决定是否合并的基础。

**小节来源**
- [WorkspaceManager.cs:117-145](file://src/AgentDock.Core/WorkspaceManager.cs#L117-L145)

### MergeWorktreeAsync

该方法封装了五个阶段的流水线。任一阶段失败都可以短路返回，不会继续执行后续阶段。

**小节来源**
- [WorkspaceManager.cs:52-117](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L117)

### HasChangesCoreAsync

该私有方法用于比较“当前工作区 HEAD”与“仓库 HEAD”之间的唯一提交数量：

1. 检查工作区 `status --porcelain`；
2. 读取仓库 HEAD 与工作区 HEAD；
3. 通过 `rev-list` 计数两者之间位于工作区分支但不在仓库分支的唯一提交数；
4. 只有退出码为零且计数大于零才视为存在新增提交。

```mermaid
flowchart TD
    Start["开始"]
    Porcelain["检查工作区 status --porcelain"]
    OutputNonEmpty{"标准输出是否非空？"}
    ReturnTrue["返回存在新增提交"]
    ReadRepositoryHead["读取仓库 HEAD"]
    ReadBranchHead["读取工作区分支 HEAD"]
    HeadReadFail{"HEAD 读取是否失败？"}
    CountCommits["计算唯一提交数量"]
    CountValid{"计数有效且大于零？"}
    ReturnFalse["返回不存在新增提交"]

    Start --> Porcelain
    Porcelain --> OutputNonEmpty
    OutputNonEmpty -->|是| ReturnTrue
    OutputNonEmpty -->|否| ReadRepositoryHead
    ReadRepositoryHead --> ReadBranchHead
    ReadBranchHead --> HeadReadFail
    HeadReadFail -->|是| ThrowError["抛出操作无效异常"]
    HeadReadFail -->|否| CountCommits
    CountCommits --> CountValid
    CountValid -->|是| ReturnTrue
    CountValid -->|否| ReturnFalse
```

**图表来源**
- [WorkspaceManager.cs:181-204](file://src/AgentDock.Core/WorkspaceManager.cs#L181-L204)

**小节来源**
- [WorkspaceManager.cs:147-148](file://src/AgentDock.Core/WorkspaceManager.cs#L147-L148)
- [WorkspaceManager.cs:149-151](file://src/AgentDock.Core/WorkspaceManager.cs#L149-L151)
- [WorkspaceManager.cs:181-204](file://src/AgentDock.Core/WorkspaceManager.cs#L181-L204)

## 架构概览

### 完成与合并的整体协作

Agent 完成一个任务后，编排器会：

1. 先对工作区执行最小化提交；
2. 递归处理已完成子任务；
3. 判断是否存在新增提交；
4. 必要时调用 no-fast-forward 合并；
5. 将 `WorkspaceMergeResult` 的状态、摘要、错误写入任务状态。

```mermaid
sequenceDiagram
    participant Orchestrator as "AgentOrchestrator"
    participant Manager as "WorkspaceManager"
    participant Git as "git 进程"
    participant Shell as "cmd.exe 进程"

    Orchestrator->>Manager: "CommitChangesAsync(workspacePath, taskId)"
    Manager->>Git: "git status --porcelain"
    Git-->>Manager: "空或非空状态"
    Manager-->>Orchestrator: "已提交或 NoChanges"

    Orchestrator->>Manager: "HasChangesAsync(repositoryPath, workspacePath)"
    Manager->>Git: "status --porcelain 与 rev-list"
    Git-->>Manager: "新增提交判定结果"
    Manager-->>Orchestrator: "hasChanges"

    Orchestrator->>Manager: "MergeWorktreeAsync(repositoryPath, workspacePath, branchName, taskId)"
    Manager->>Git: "git status --porcelain"
    Git-->>Manager: "目标工作区状态"

    alt "允许 testCommand"
        Manager->>Shell: "cmd.exe /d /s /c testCommand"
        Shell-->>Manager: "test 退出码"
    end

    Manager->>Git: "add --all 与 commit"
    Git-->>Manager: "提交结果"
    Manager->>Git: "merge --no-ff branchName"
    Git-->>Manager: "合并结果或冲突输出"
    Manager-->>Orchestrator: "WorkspaceMergeResult"
```

**图表来源**
- [AgentOrchestrator.cs:452-517](file://src/AgentDock.Core/AgentOrchestrator.cs#L452-L517)
- [WorkspaceManager.cs:52-145](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L145)
- [WorkspaceManager.cs:237-260](file://src/AgentDock.Core/WorkspaceManager.cs#L237-L260)

**小节来源**
- [AgentOrchestrator.cs:452-517](file://src/AgentDock.Core/AgentOrchestrator.cs#L452-L517)
- [WorkspaceManager.cs:52-145](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L145)

## 详细组件分析

### 第一阶段：目标工作区脏检查

`MergeWorktreeAsync` 首先把 `repositoryPath` 转换为绝对路径作为 `targetRoot`，随后在当前目标仓库上执行 `git status --porcelain`。只要标准输出不是空白字符串，就认为目标工作区处于未完成状态，立即返回：

- `Summary = "目标工作区存在未提交修改，已停止自动合并。"`
- `Error = "DIRTY_WORKTREE"`

这是一个硬保护层，其目的是防止自动合并覆盖用户当前手工未完成的工作。这一判断发生在任何 add、commit 或 merge 之前。

**小节来源**
- [WorkspaceManager.cs:62-71](file://src/AgentDock.Core/WorkspaceManager.cs#L62-L71)

#### 输入输出示例一

| 项目 | 值 |
|---|---|
| `repositoryPath` | 本地 Git 仓库根目录 |
| `workspacePath` | Git worktree 下的任务工作区路径 |
| `branchName` | 如 `agentdock/{taskId}` |
| `taskId` | 唯一任务标识 |
| `testCommand` | 空或省略 |
| `StandardOutput` | 非空白 dirty 状态 |

返回值字段：

| 字段 | 值 |
|---|---|
| `Success` | `false` |
| `Summary` | `"目标工作区存在未提交修改，已停止自动合并。"` |
| `Error` | `"DIRTY_WORKTREE"` |
| `HasConflict` | `false` |

### 第二阶段：新增提交判定

若目标工作区干净，则调用 `HasChangesCoreAsync(targetRoot, workspacePath)`。如果不存在新增提交，表示 agent 没有留下新的工作成果。此时返回值是：

- `Success = false`
- `Summary = "NoChanges"`
- `Error = "NO_CHANGES"`

需要注意这个返回值仍为 `Success = false`，因为从“合并工作区成果”的角度看，没有需要合并的内容。

**小节来源**
- [WorkspaceManager.cs:72-76](file://src/AgentDock.Core/WorkspaceManager.cs#L72-L76)

### 第三阶段：可选自测命令

当传入的 `testCommand` 非空白时，方法使用 `RunShellAsync` 以 `cmd.exe /d /s /c "<testCommand>"` 在工作区内启动子进程。若退出码不为零，合并流程中止，返回：

- `Summary = "合并前测试失败。"`
- `Error` 取自子进程的 `StandardError`

由于实际执行的是外层命令字符串，`StandardError` 通常是 shell 或具体命令产生的诊断信息。

```mermaid
flowchart TD
    TestCommandProvided{"是否提供了 testCommand？"}
    RunCmd["启动 cmd.exe /d /s /c 测试命令"]
    CheckExit{"退出码是否为零？"}
    Continue["继续合并流程"]
    Abort["中止并返回合并前测试失败"]

    TestCommandProvided -->|否| Continue
    TestCommandProvided -->|是| RunCmd
    RunCmd --> CheckExit
    CheckExit -->|是| Continue
    CheckExit -->|否| Abort
```

**图表来源**
- [WorkspaceManager.cs:77-83](file://src/AgentDock.Core/WorkspaceManager.cs#L77-L83)
- [WorkspaceManager.cs:237-260](file://src/AgentDock.Core/WorkspaceManager.cs#L237-L260)

**小节来源**
- [WorkspaceManager.cs:77-83](file://src/AgentDock.Core/WorkspaceManager.cs#L77-L83)

### 第四阶段：安全提交工作区变更

提交前先再次检查工作区：

1. 执行 `git status --porcelain`；
2. 只有标准输出非空白时才提交；
3. 若已干净，直接进入合并阶段；
4. 若非空白，依次执行 `git add --all` 与 `git commit -m "AgentDock: complete task {taskId}"`；
5. 若 `commit.ExitCode` 非零，返回 `Summary = "无法提交 Agent 工作区修改。"`，并把 `commit.StandardError` 放入 `Error`。

值得注意的是，`add --all` 本身失败的返回值在这条分支中未被检查；只有 commit 失败被显式包装为错误返回。

**小节来源**
- [WorkspaceManager.cs:85-112](file://src/AgentDock.Core/WorkspaceManager.cs#L85-L112)

### 第五阶段：no-fast-forward 合并

提交完成后，在 `targetRoot` 上执行 `git merge --no-ff <branchName> -m "AgentDock: merge task {taskId}"`。

- 若 `ExitCode == 0`，立即返回成功；
- 否则检查 `merge.StandardOutput` 或 `merge.StandardError` 是否包含不区分大小写的 `CONFLICT`；
- 找到冲突时设置 `HasConflict = true`；
- `Error` 保留完整的 `merge.StandardError`；
- `Summary` 固定为 `"自动合并失败。"`。

此外，整个方法被 try-catch 包裹，任何中间异常最终都会转换为 `Success = false`，`Summary = "合并过程中发生异常。"`，`Error` 为异常消息。

```mermaid
flowchart TD
    StartMerge["执行 merge --no-ff"]
    ExitZero{"合并退出码是否为零？"}
    Success["返回合并成功"]
    ParseConflict{"输出或错误是否包含 CONFLICT？"}
    SetConflict["设置 HasConflict 为 true"]
    KeepStderr["保留 StandardError"]
    Fail["返回自动合并失败"]

    StartMerge --> ExitZero
    ExitZero -->|是| Success
    ExitZero -->|否| ParseConflict
    ParseConflict -->|是| SetConflict
    SetConflict --> KeepStderr
    KeepStderr --> Fail
    ParseConflict -->|否| Fail
```

**图表来源**
- [WorkspaceManager.cs:114-116](file://src/AgentDock.Core/WorkspaceManager.cs#L114-L116)
- [WorkspaceManager.cs:116-124](file://src/AgentDock.Core/WorkspaceManager.cs#L116-L124)

**小节来源**
- [WorkspaceManager.cs:114-132](file://src/AgentDock.Core/WorkspaceManager.cs#L114-L132)

### CommitChangesAsync 的最小提交语义

`CommitChangesAsync` 与合并方法的最大区别如下：

| 维度 | `CommitChangesAsync` | `MergeWorktreeAsync` |
|---|---|---|
| 工作目录 | 仅工作区 | 先在目标仓库检查，再在工作区提交，最后在目标仓库合并 |
| 是否提交 | 是 | 仅在有未暂存变更时提交 |
| 是否合并 | 否 | 是 |
| 脏工作区检查 | 不检查 | 是 |
| `NoChanges` 语义 | `Success = true` | `Success = false` |
| 典型用途 | 子任务基础提交、只读分支、避免误操作主工作区 | 把 agent 分支合入上游分支 |

当 `git status --porcelain` 返回空白时，`CommitChangesAsync` 立即返回成功与 `"NoChanges"`。因此它的成功并不总是代表“有文件内容变化”，而是代表“提交任务已成功执行或被安全跳过”。

**小节来源**
- [WorkspaceManager.cs:117-145](file://src/AgentDock.Core/WorkspaceManager.cs#L117-L145)

### CompletionPolicy 与完成模式的交互

`CompletionPolicy.Evaluate` 是一个纯函数，接收 `CompletionMode`、总结、是否有真实变更以及 `allowNoChanges`，返回 `Completed`、`NoChanges`、`Invalid` 或 `AwaitLeaderConfirmation`。

- `SummaryOnly`：只要总结非空即返回 `Completed`，并且明确“不要求文件变更，也不触发合并”；
- `LeaderConfirmed`：返回 `AwaitLeaderConfirmation`，等待主 Agent 确认后再完成；
- `FileChanges`：默认模式，有真实变更或显式允许无变更时返回 `Completed`。

编排器的 `MergeTaskAsync` 会根据 `HasChangesAsync` 的返回值决定任务是否直接进入 `Completed`，而非无条件进入合并。也就是说，`CompletionMode.SummaryOnly` 由完成策略表达“无需文件变更”，但 `WorkspaceManager` 仍独立保证脏目标工作区不会被自动合并覆盖。

```mermaid
flowchart TD
    Input["CompletionMode、总结、hasChanges、allowNoChanges"]
    SummaryEmpty{"总结是否为空？"}
    Invalid["返回 Invalid"]
    ModeSummaryOnly{"是否 SummaryOnly？"}
    CompletedSummaryOnly["返回 Completed"]
    ModeLeader{"是否 LeaderConfirmed？"}
    AwaitLeader["返回 AwaitLeaderConfirmation"]
    DefaultCheck{"hasChanges 或 allowNoChanges？"}
    CompletedDefault["返回 Completed"]
    NoChanges["返回 NoChanges"]

    Input --> SummaryEmpty
    SummaryEmpty -->|是| Invalid
    SummaryEmpty -->|否| ModeSummaryOnly
    ModeSummaryOnly -->|是| CompletedSummaryOnly
    ModeSummaryOnly -->|否| ModeLeader
    ModeLeader -->|是| AwaitLeader
    ModeLeader -->|否| DefaultCheck
    DefaultCheck -->|是| CompletedDefault
    DefaultCheck -->|否| NoChanges
```

**图表来源**
- [CompletionPolicy.cs:29-56](file://src/AgentDock.Core/CompletionPolicy.cs#L29-L56)

**小节来源**
- [CompletionPolicy.cs:29-56](file://src/AgentDock.Core/CompletionPolicy.cs#L29-L56)
- [DockTask.cs:13-36](file://src/AgentDock.Core/DockTask.cs#L13-L36)
- [AgentOrchestrator.cs:486-517](file://src/AgentDock.Core/AgentOrchestrator.cs#L486-L517)

### MergeWorktreeAsync 的典型调用点

编排器的合并流程具有以下特征：

1. 通过 `_mergeLock` 串行化所有合并，避免并发覆盖；
2. 先把任务状态设为 `Merging`；
3. 对父任务及其子任务分别调用 `CommitChangesAsync`；
4. 用 `HasChangesAsync` 判断是否需要真正执行合并；
5. 将 `MergeWorktreeAsync` 的结果写回任务状态。

虽然 `CompletionPolicy.SummaryOnly` 会让上层判定提前完成，但一旦实际进入 `MergeTaskAsync`，`WorkspaceManager` 仍会先检查目标工作区是否为脏，再根据新增提交情况决定是否继续。

```mermaid
sequenceDiagram
    participant Caller as "调用方"
    participant Orchest as "MergeTaskAsync"
    participant Manager as "WorkspaceManager"
    participant Git as "git 进程"

    Caller->>Orchest: "提交完成任务"
    Orchest->>Manager: "CommitChangesAsync"
    Manager->>Git: "status --porcelain"
    Git-->>Manager: "工作区状态"
    Manager-->>Orchest: "提交结果"

    Orchest->>Manager: "HasChangesAsync"
    Manager->>Git: "rev-list 与 HEAD 比对"
    Git-->>Manager: "新增提交计数"
    Manager-->>Orchest: "hasChanges"

    alt "存在新增提交"
        Orchest->>Manager: "MergeWorktreeAsync"
        Manager-->>Orchest: "WorkspaceMergeResult"
        Orchest-->>Caller: "更新 Completed 或 Failed"
    else "无新增提交"
        Orchest-->>Caller: "标记为 Completed"
    end
```

**图表来源**
- [AgentOrchestrator.cs:452-517](file://src/AgentDock.Core/AgentOrchestrator.cs#L452-L517)

**小节来源**
- [AgentOrchestrator.cs:452-517](file://src/AgentDock.Core/AgentOrchestrator.cs#L452-L517)

### 单元测试中的调用形态

测试代码展示了合并调用的参数形态：仓库根路径、工作区路径、分支名与一个占位 taskId。测试主要验证 `MergeWorktreeAsync` 能够接受这类工作区参数并以 `WorkspaceMergeResult` 形式返回结果。

**小节来源**
- [UnitTest1.cs:60](file://tests/AgentDock.Tests/UnitTest1.cs#L60)

## 依赖关系分析

```mermaid
classDiagram
    class WorkspaceManager {
        -string _worktreeRoot
        +CreateWorktreeAsync(repositoryPath, taskId)
        +MergeWorktreeAsync(repositoryPath, workspacePath, branchName, taskId, testCommand)
        +CommitChangesAsync(workspacePath, taskId)
        +HasChangesAsync(targetRoot, workspacePath)
        +FindRepositoryRootAsync(path)
        -HasChangesCoreAsync(repositoryRoot, workspacePath)
        -RunGitAsync(workingDirectory, arguments)
        -RunShellAsync(workingDirectory, command)
    }

    class AgentOrchestrator {
        -AgentHub _hub
        -WorkspaceManager _workspaces
        -ILogger _logger
        -SemaphoreSlim _mergeLock
        +SubmitTaskAsync(request)
        +MergeTaskAsync(task)
        +MergeCompletedChildrenAsync(parent)
    }

    class WorkspaceMergeResult {
        +bool Success
        +string Summary
        +string Error
        +bool HasConflict
    }

    class CompletionPolicy {
        +Evaluate(mode, summary, hasChanges, allowNoChanges)
    }

    class DockTask {
        +string RepositoryPath
        +string WorkspacePath
        +string BranchName
        +bool AllowNoChanges
        +CompletionMode CompletionMode
    }

    WorkspaceManager --> WorkspaceMergeResult : "返回"
    AgentOrchestrator --> WorkspaceManager : "调用"
    AgentOrchestrator --> DockTask : "持有上下文"
    AgentOrchestrator --> CompletionPolicy : "遵循完成语义"
```

**图表来源**
- [WorkspaceManager.cs:5-260](file://src/AgentDock.Core/WorkspaceManager.cs#L5-L260)
- [AgentOrchestrator.cs:13-570](file://src/AgentDock.Core/AgentOrchestrator.cs#L13-L570)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)

### 内部命令依赖

`RunGitAsync` 通过 `ProcessStartInfo` 启动 `git`，重定向标准输出和标准错误，并等待退出。`RunShellAsync` 则以相同方式启动 `cmd.exe`，追加 `/d /s /c` 后拼接外层命令字符串。

```mermaid
flowchart TD
    Call["调用 RunGitAsync 或 RunShellAsync"]
    ProcessStart["构造 ProcessStartInfo"]
    Redirect["重定向标准输出与标准错误"]
    Execute["启动外部进程"]
    Wait["异步读取输出并等待退出"]
    Result["返回 ExitCode、StandardOutput、StandardError"]

    Call --> ProcessStart
    ProcessStart --> Redirect
    Redirect --> Execute
    Execute --> Wait
    Wait --> Result
```

**图表来源**
- [WorkspaceManager.cs:206-235](file://src/AgentDock.Core/WorkspaceManager.cs#L206-L235)
- [WorkspaceManager.cs:237-260](file://src/AgentDock.Core/WorkspaceManager.cs#L237-L260)

**小节来源**
- [WorkspaceManager.cs:206-260](file://src/AgentDock.Core/WorkspaceManager.cs#L206-L260)

## 性能注意事项

当前实现通过 `git` 和 `cmd.exe` 启动外部进程完成每个步骤，属于轻量级集成方案，而不是调用原生 Git 库。其性能与正确性高度依赖：

- `git` 是否在系统路径中可用；
- 工作区磁盘 I/O 速度；
- 提交数量较大时的 `rev-list --count` 耗时；
- 大仓库合并时的冲突分析时间；
- `cmd.exe` 执行的 shell 命令复杂度；
- 并发合并被 `_mergeLock` 串行化的影响。

对于大量小提交任务，`git status --porcelain` 与两次 `rev-parse` 开销很小；但对于巨型历史仓库，`rev-list` 扫描范围可能成为合并前的主导成本。由于所有外部调用都是异步读取标准流并等待退出，应避免在该阶段阻塞大量任务的同时提交。

此外，`run-shell` 以 `cmd.exe /d /s /c` 执行完整命令行，适合运行脚本或单个命令；若测试命令本身很复杂，建议由外部批处理文件或短命令适配层负责，而不是在任务配置中拼接过长命令串。

## 故障排查指南

### DIRTY_WORKTREE

**触发位置**：`MergeWorktreeAsync` 首行的 `git status --porcelain` 输出非空白。

**常见原因**

- 目标仓库存在用户手动创建或修改的未提交文件；
- 上一次任务失败后残留 `.patch`、缓存、临时构建产物；
- 多 Agent 共享同一个 `repositoryPath` 而未清理工作区；
- 任务完成后没有重新回到干净的仓库状态。

**处理建议**

1. 切换到目标仓库，执行 `git status` 查看未暂存变更；
2. 备份人工修改的文件；
3. 根据需求使用 `git stash` 暂存或 `git checkout` 恢复；
4. 再次尝试完成或合并。

返回值特征为 `Error = "DIRTY_WORKTREE"`，且不会再执行后续的 add、commit 与 merge。

**小节来源**
- [WorkspaceManager.cs:62-71](file://src/AgentDock.Core/WorkspaceManager.cs#L62-L71)

### NO_CHANGES

**触发位置**：`HasChangesCoreAsync` 返回假，表示当前工作区 HEAD 与仓库 HEAD 之间没有新唯一提交。

**常见原因**

- Agent 只更新了任务记录或日志，没有修改受控文件；
- 所有文件变更都被忽略或未加入工作树；
- `CompletionPolicy` 的 `allowNoChanges` 与 `CompletionMode` 组合使上层提前完成，但合并阶段仍发现无新增提交；
- 工作区尚未产生任何 commit。

注意：这里的 `Error = "NO_CHANGES"` 与 `Success = false` 表示“没有东西可合并”，并非致命系统错误。

**小节来源**
- [WorkspaceManager.cs:72-76](file://src/AgentDock.Core/WorkspaceManager.cs#L72-L76)
- [WorkspaceManager.cs:181-204](file://src/AgentDock.Core/WorkspaceManager.cs#L181-L204)

### 无法提交

**触发位置**：第四阶段 `git commit -m "AgentDock: complete task {taskId}"` 的退出码非零。

**常见原因**

- Git 全局配置缺失用户名或邮箱；
- 工作区不可写；
- hook 拒绝提交；
- 当前分支需要前置合并；
- 工作区中仍存在只读文件或句柄占用；
- `git add --all` 成功后因提交对象问题导致 `commit` 失败。

排查时应优先查看返回的 `Error`，它保留了 git 的原始错误输出。

**小节来源**
- [WorkspaceManager.cs:96-112](file://src/AgentDock.Core/WorkspaceManager.cs#L96-L112)

### CONFLICT

**触发位置**：`git merge --no-ff` 返回非零退出码，且输出中包含 `CONFLICT`。

**常见行为**

- `Success` 为 `false`；
- `HasConflict` 设置为 `true`；
- `Error` 保留完整的 `merge.StandardError`；
- `Summary` 为 `"自动合并失败。"`

**人工修复步骤**

| 场景 | 推荐操作步骤 |
|---|---|
| 想保留分支历史并重写冲突 | `git rebase` 对应冲突分支，解决文件后继续 |
| 只想把某个分支的一次提交应用到目标分支 | `git cherry-pick <提交哈希>` |
| 需要取消本次失败合并 | `git merge --abort` |
| 需要销毁任务工作区 | `git worktree remove <工作区路径>` |
| 需要查看所有工作区 | `git worktree list` |

`git worktree remove` 适用于彻底删除不再需要的任务工作树，而 `git merge --abort` 只撤销上次 `merge` 引入的不完全合并状态，不会删除分支或工作区。

**小节来源**
- [WorkspaceManager.cs:114-132](file://src/AgentDock.Core/WorkspaceManager.cs#L114-L132)

### 其他边界情形

| 情形 | 表现 |
|---|---|
| `git` 不可用或无法启动 | 调用层可能抛出启动异常，并最终落入 catch 返回通用异常摘要 |
| `FindRepositoryRootAsync` 找不到工作区列表 | 抛出操作无效异常 |
| 自测命令返回非零 | 返回“合并前测试失败。”及标准错误 |
| `testCommand` 为空 | 自动跳过第三阶段 |

`WorkspaceManager` 对这三个 API 统一使用 try-catch，并把未预期异常转为 `Success = false` 与人类可读的错误摘要。

**小节来源**
- [WorkspaceManager.cs:52-132](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L132)
- [WorkspaceManager.cs:152-179](file://src/AgentDock.Core/WorkspaceManager.cs#L152-L179)

## 结论

`MergeWorktreeAsync` 是一条以“保护用户工作”为前提的合并流水线：先确保目标仓库不被意外覆盖，再检查是否有新增提交，接着按需执行自测命令，然后在确保安全的前提下提交工作区变更，最后使用 no-fast-forward 方式合并，并在冲突时保留完整错误信息。

`CommitChangesAsync` 则承担更小的职责：只做提交，不做合并，且在无变更时安全返回 `NoChanges`。这种差异让编排器能够在父子任务、子任务链和多分支场景中反复提交，而不必每次都把工作区强制合入主工作区。

`CompletionPolicy` 负责“是否满足完成语义”，而 `WorkspaceManager` 负责“Git 工作区的安全状态”。二者分工清晰：前者控制任务是否算完成，后者保证合并动作不会破坏用户当前未完成的工作。

典型调用应满足以下条件：`CompletionPolicy` 返回 `Completed`，分支名不为空，并且目标仓库处于干净状态；随后编排器把 `repositoryPath`、`workspacePath`、`branchName` 与 `taskId` 一起交给 `MergeWorktreeAsync`，由它返回结构化结果供 UI 或重试逻辑使用。