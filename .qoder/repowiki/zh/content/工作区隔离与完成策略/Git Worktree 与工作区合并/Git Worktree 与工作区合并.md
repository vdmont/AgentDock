# Git Worktree 与工作区合并

<cite>
**本文档引用的文件**
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [TestGitRepository.cs](file://tests/AgentDock.Tests/TestGitRepository.cs)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [详细组件分析](#详细组件分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能考虑](#性能考虑)
8. [故障排查与运维](#故障排查与运维)
9. [结论](#结论)
10. [附录：最小示例与结果字段说明](#附录最小示例与结果字段说明)

## 引言

`WorkspaceManager` 是 AgentDock 主仓库与每个任务工作区之间的隔离层。它通过 `git worktree` 为每个任务创建独立的分支和工作目录，确保子任务不会误改主工作区；在任务完成时，负责把工作区变更提交并安全地合并回主工作区。

需要区分三层语义：

- **隔离**：`CreateWorktreeAsync` 为 taskId 创建 `agentdock/{taskId}` 分支和 `_worktreeRoot/{taskId}` 目录。
- **提交**：`CommitChangesAsync` 只把工作区内容加入并创建提交，不执行合并。
- **合并**：`MergeWorktreeAsync` 检查目标主仓库状态、可选运行测试命令、提交工作区修改，再把 worktree 分支以非快进方式合并到主仓库。
- **变更探测**：`HasChangesAsync` 既可以在“指定目标根与工作区根”的显式模式下调用，也可以在“自动发现工作区所属主仓库”的隐式模式下调用。

## 项目结构

与本次目标直接相关的源代码位于 `src/AgentDock.Core`，测试支持代码位于 `tests/AgentDock.Tests/TestGitRepository.cs`。

```mermaid
graph TB
    Core["AgentDock.Core"]
    Orchestrator["AgentOrchestrator<br/>调度任务生命周期"]
    WorkspaceManager["WorkspaceManager<br/>工作区隔离与合并"]
    DockTask["DockTask<br/>任务数据模型"]
    CompletionPolicy["CompletionPolicy<br/>完成判定纯函数"]
    TestGitRepository["TestGitRepository<br/>测试临时仓库"]

    Core --> Orchestrator
    Core --> WorkspaceManager
    Core --> DockTask
    Core --> CompletionPolicy
    Core --> TestGitRepository
    Orchestrator --> WorkspaceManager
```

**图表来源**
- [WorkspaceManager.cs:1-261](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L261)
- [AgentOrchestrator.cs:1-657](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L657)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [TestGitRepository.cs:1-41](file://tests/AgentDock.Tests/TestGitRepository.cs#L1-L41)

本节关注文件组织方式，不直接分析具体实现行，因此不再附加分段来源。

## 核心组件

### WorkspaceManager 的职责边界

`WorkspaceManager` 是一个不可变根目录、可注入根目录、无共享可变字段的静态工具类包装器。它维护的核心字段只有 `_worktreeRoot`，所有对外行为都通过 `async Task<T>` 返回结构化结果记录，而不是抛出业务错误。

关键设计点如下：

| 成员 | 作用 |
|---|---|
| `_worktreeRoot` | worktree 根目录。默认使用用户本地应用数据目录下的 `AgentDock\worktrees`；构造函数允许外部传入测试或自定义路径。 |
| `CreateWorktreeAsync` | 定位主仓库、清洗 taskId、创建工作区、创建分支、写入失败原因。 |
| `MergeWorktreeAsync` | 检查目标主仓库脏状态、判断是否有变更、可选运行测试命令、提交工作区、合并分支。 |
| `CommitChangesAsync` | 只提交，不做任何合并操作。 |
| `HasChangesAsync` | 提供基于目标根/工作区根的两种重载。 |
| `FindRepositoryRootAsync` | 从当前工作区解析 Git 主工作区根目录。 |
| `RunGitAsync` | 启动 `git` 子进程，统一处理 stdout、stderr 与退出码。 |
| `RunShellAsync` | 通过 `cmd.exe /s /c` 执行可选测试命令。 |
| `Sanitize` | 将文件名非法字符替换为下划线。 |

**分段来源**
- [WorkspaceManager.cs:1-261](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L261)

### 与任务模型的关系

`DockTask` 保存任务被创建时的 `RepositoryPath`、`WorkspacePath` 和 `BranchName`。`AgentOrchestrator` 在提交任务前调用 `CreateWorktreeAsync`，并把工作区结果填充进 `DockTask`。因此，工作区目录与分支名不是运行时猜测得到的，而是任务上下文的一部分。

`DockTask` 还包含 `AllowNoChanges`、`CompletionMode`、`Result`、`MergeSummary`、`Error`、`Status` 等字段，使上层状态机能够区分“没有变更”“完成”“失败”“需要审批”等结果。

**分段来源**
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [AgentOrchestrator.cs:46-101](file://src/AgentDock.Core/AgentOrchestrator.cs#L46-L101)

## 架构总览

任务从提交到合并的完整控制流中，`WorkspaceManager` 被 `AgentOrchestrator` 分阶段调用。

```mermaid
sequenceDiagram
    participant Client as "外部调用者"
    participant Orchestrator as "AgentOrchestrator"
    participant Manager as "WorkspaceManager"
    participant Git as "git 命令行"
    participant Shell as "系统 shell"

    Client->>Orchestrator: "提交任务请求"
    Orchestrator->>Manager: "CreateWorktreeAsync(repositoryPath, taskId)"
    Manager->>Git: "git worktree list --porcelain"
    Git-->>Manager: "主工作区信息或错误"
    Manager->>Git: "git worktree add -b agentdock/taskId workspacePath HEAD"
    Git-->>Manager: "创建结果"
    Manager-->>Orchestrator: "WorkspaceCreationResult"
    Orchestrator->>Orchestrator: "构造 DockTask 并启动任务"

    Note over Orchestrator,Client: "Agent 在独立 branch 上编辑 workspacePath"

    Orchestrator->>Manager: "CommitChangesAsync(workspacePath, taskId)"
    Manager->>Git: "git status / git add --all / git commit"
    Git-->>Manager: "提交结果"
    Manager-->>Orchestrator: "WorkspaceMergeResult"

    Orchestrator->>Manager: "HasChangesAsync(targetRoot, workspacePath)"
    Manager->>Git: "status --porcelain<br/>rev-parse HEAD<br/>rev-list --count"
    Git-->>Manager: "唯一提交数量"
    Manager-->>Orchestrator: "是否包含未合并的唯一提交"

    Orchestrator->>Manager: "MergeWorktreeAsync(targetRoot, workspacePath, branchName, taskId)"
    Manager->>Git: "git status --porcelain on targetRoot"
    Manager->>Manager: "HasChangesCoreAsync(targetRoot, workspacePath)"
    Manager->>Shell: "可选 testCommand"
    Shell-->>Manager: "退出码"
    Manager->>Git: "git add --all / git commit / git merge --no-ff"
    Git-->>Manager: "合并输出"
    Manager-->>Orchestrator: "WorkspaceMergeResult"
    Orchestrator->>Orchestrator: "更新 DockTask 状态并结束合并"
```

**图表来源**
- [WorkspaceManager.cs:21-200](file://src/AgentDock.Core/WorkspaceManager.cs#L21-L200)
- [AgentOrchestrator.cs:450-549](file://src/AgentDock.Core/AgentOrchestrator.cs#L450-L549)

## 详细组件分析

### Worktree 根目录构造

`WorkspaceManager` 的构造函数接受可选的 `worktreeRoot`。当调用方省略该参数时，默认值为：

```
%LOCALAPPDATA%\AgentDock\worktrees
```

这使多个应用实例可以共享同一平台标准路径，同时仍可通过构造函数注入隔离目录，便于测试和多环境部署。

```mermaid
flowchart TD
    Start["构造 WorkspaceManager"] --> HasRoot{"是否传入 worktreeRoot？"}
    HasRoot -->|否| UseDefault["使用<br/>LocalApplicationData\\AgentDock\\worktrees"]
    HasRoot -->|是| UseInjected["使用注入的绝对路径"]
    UseDefault --> Field["_worktreeRoot 赋值"]
    UseInjected --> Field
```

**图表来源**
- [WorkspaceManager.cs:9-19](file://src/AgentDock.Core/WorkspaceManager.cs#L9-L19)

**分段来源**
- [WorkspaceManager.cs:9-19](file://src/AgentDock.Core/WorkspaceManager.cs#L9-L19)

### CreateWorktreeAsync

方法接收 `repositoryPath` 与 `taskId`，主要流程如下：

1. 调用 `FindRepositoryRootAsync` 确定 Git 主工作区根目录。
2. 调用 `Sanitize(taskId)` 生成 `safeTaskId`。
3. 拼接 `workspacePath = _worktreeRoot/safeTaskId`。
4. 分支名为 `agentdock/{safeTaskId}`。
5. 如果 `workspacePath` 目录已存在，返回失败结果，错误消息提示任务工作区已存在。
6. 创建 `_worktreeRoot` 目录（若不存在）。
7. 以主仓库根为工作目录执行 `git worktree add -b agentdock/{safeTaskId} workspacePath HEAD`。
8. 如果 `git` 返回非零退出码，失败结果携带 stderr。
9. 捕获异常时，返回失败结果并携带异常消息。

```mermaid
flowchart TD
    Entry["CreateWorktreeAsync(repositoryPath, taskId)"] --> FindRoot["FindRepositoryRootAsync(repositoryPath)"]
    FindRoot --> Sanitize["Sanitize(taskId)"]
    Sanitize --> BuildPaths["构造 workspacePath 与 branchName"]
    BuildPaths --> Exists{"workspacePath 目录是否存在？"}
    Exists -->|是| ReturnExisting["返回失败：<br/>任务工作区已存在"]
    Exists -->|否| CreateRoot["创建 _worktreeRoot"]
    CreateRoot --> AddWorktree["git worktree add -b branchName workspacePath HEAD"]
    AddWorktree --> ExitCode{"exitCode == 0？"}
    ExitCode -->|是| Success["返回成功<br/>WorkspacePath 与 BranchName"]
    ExitCode -->|否| Fail["返回失败<br/>StandardError"]
    FindRoot --> Exception{"查找主仓库过程是否抛异常？"}
    Exception -->|是| Catch["捕获异常<br/>返回失败与异常消息"]
```

**图表来源**
- [WorkspaceManager.cs:21-52](file://src/AgentDock.Core/WorkspaceManager.cs#L21-L52)

#### Sanitize 的行为

`Sanitize` 会遍历输入字符串中的每个字符，只要该字符属于操作系统拒绝用于文件名的字符集合，就替换为下划线。这意味着：

- 普通英文字母、数字和下划线保持不变。
- 空格、`.`、`:`、`\`、`/`、引号以及其他平台拒绝的字符会被替换。
- 中文本身通常不在 `Path.GetInvalidFileNameChars()` 中，因此中文 taskId 不会因该方法被转义；但若中文与非法字符共存，非法字符会被替换。
- 该方法只处理字符合法性，不限制长度；Git 和文件系统可能对过长名称产生后续失败。

**分段来源**
- [WorkspaceManager.cs:203-209](file://src/AgentDock.Core/WorkspaceManager.cs#L203-L209)
- [WorkspaceManager.cs:21-52](file://src/AgentDock.Core/WorkspaceManager.cs#L21-L52)

#### 与 DockTask 的数据回写

`CreateWorktreeAsync` 本身不会直接修改传入任务对象，因为 C# `string` 和 `record` 的简单参数无法按引用更新。真正的回写发生在 `AgentOrchestrator.SubmitTaskAsync` 和 `DelegateTaskAsync` 中：它们读取返回值中的 `WorkspacePath` 与 `BranchName`，并把这两个字段写入新创建的 `DockTask`。

因此，“把 WorkspacePath 与 BranchName 写回 DockTask”应理解为由 Orchestrator 在构造 `DockTask` 时完成，而 `WorkspaceManager` 提供的是结果记录：

```mermaid
classDiagram
    class WorkspaceManager {
        -string _worktreeRoot
        +CreateWorktreeAsync(repositoryPath, taskId) WorkspaceCreationResult
        +MergeWorktreeAsync(repositoryPath, workspacePath, branchName, taskId, testCommand) WorkspaceMergeResult
        +CommitChangesAsync(workspacePath, taskId) WorkspaceMergeResult
        +HasChangesAsync(targetRoot, workspacePath) bool
        +HasChangesAsync(workspacePath) bool
        +FindRepositoryRootAsync(path) string
    }

    class WorkspaceCreationResult {
        +bool Success
        +string WorkspacePath
        +string BranchName
        +string Error
    }

    class WorkspaceMergeResult {
        +bool Success
        +string Summary
        +string Error
        +bool HasConflict
    }

    class DockTask {
        +string Id
        +string RepositoryPath
        +string WorkspacePath
        +string BranchName
        +string Status
        +string? Result
        +string? Error
        +string? MergeSummary
        +bool AllowNoChanges
        +CompletionMode CompletionMode
    }

    WorkspaceManager --> WorkspaceCreationResult : "创建返回"
    WorkspaceManager --> WorkspaceMergeResult : "提交与合并返回"
    AgentOrchestrator --> WorkspaceManager : "调用"
    AgentOrchestrator --> DockTask : "填入 WorkspacePath 与 BranchName"
```

**图表来源**
- [WorkspaceManager.cs:3-5](file://src/AgentDock.Core/WorkspaceManager.cs#L3-L5)
- [WorkspaceManager.cs:9-200](file://src/AgentDock.Core/WorkspaceManager.cs#L9-L200)
- [DockTask.cs:24-46](file://src/AgentDock.Core/DockTask.cs#L24-L46)
- [AgentOrchestrator.cs:46-101](file://src/AgentDock.Core/AgentOrchestrator.cs#L46-L101)

### FindRepositoryRootAsync

该方法先绝对化路径；如果目录不存在，抛出 `DirectoryNotFoundException`。随后用 `git worktree list --porcelain` 查询工作区列表，退出码非零时抛出 `InvalidOperationException`，并携带 git 输出的 stderr。如果没有形如 `worktree <path>` 的行，抛出 `InvalidOperationException("无法确定 Git 主工作区。")`，并从首行匹配项中提取路径。

因此，找不到 Git 主工作区、`git` 不可用、当前目录不是合法 worktree 的工作树时，都会由该方法抛出明确异常，而不是静默返回空值。

**分段来源**
- [WorkspaceManager.cs:156-186](file://src/AgentDock.Core/WorkspaceManager.cs#L156-L186)

### HasChangesCoreAsync 与两个 HasChangesAsync 重载

`HasChangesCoreAsync` 是变更检测的核心：

1. 先在工作区执行 `git status --porcelain`。如果存在未暂存或未提交的变更，立即返回 `true`。
2. 否则读取主仓库根和工作区分支各自的 `HEAD`。
3. 如果任一 `rev-parse HEAD` 退出码非零，抛出 `InvalidOperationException("无法读取 Git 分支 HEAD。")`。
4. 在工作区执行 `git rev-list --count`，计算“只在本分支、不在主分支 HEAD 上”的唯一提交数。
5. 仅当命令成功、文本可解析为整数且大于零时返回 `true`。

这种设计的意义在于：**即使 worktree 工作区当前没有未暂存变更，仍可能包含尚未合并的主仓库 HEAD 之上的提交**。因此不能使用单纯的文件级 diff 或 status 代替提交计数。

两个重载的区别如下：

| 重载 | 目标根来源 | 典型用途 |
|---|---|---|
| `HasChangesAsync(string targetRoot, string workspacePath)` | 直接使用传入的两个绝对路径 | 合并阶段的精确比较 |
| `HasChangesAsync(string workspacePath)` | 先调用 `FindRepositoryRootAsync` 自动发现主仓库 | 通用探测与子任务递归探测 |

第二个重载对 Git 可用性更敏感：当工作区所在工作树无法解析主仓库根时会抛出异常。在 `TryTaskHasChangesAsync` 中，异常被捕获、记录警告，并按“无变更”继续执行，避免探测失败中断完成确认。

**分段来源**
- [WorkspaceManager.cs:145-200](file://src/AgentDock.Core/WorkspaceManager.cs#L145-L200)
- [AgentOrchestrator.cs:574-587](file://src/AgentDock.Core/AgentOrchestrator.cs#L574-L587)

### CommitChangesAsync 的只提交语义

`CommitChangesAsync` 的工作顺序是：

1. 检查工作区 `git status --porcelain`。
2. 若为空，返回成功，Summary 为 `NoChanges`。
3. 执行 `git add --all`；失败则返回失败结果。
4. 执行 `git commit -m "AgentDock: complete task {taskId}"`。
5. 提交成功返回成功；否则返回失败结果。

该方法是“清理工作区并提交”的原子语义单元，但它**不进入主仓库、不执行 merge、不检查冲突**。这是它与 `MergeWorktreeAsync` 的关键差异。

**分段来源**
- [WorkspaceManager.cs:117-143](file://src/AgentDock.Core/WorkspaceManager.cs#L117-L143)

### MergeWorktreeAsync 的顺序语义

`MergeWorktreeAsync` 的顺序非常重要，不能随意调换：

```mermaid
flowchart TD
    Start["MergeWorktreeAsync(targetRoot, workspacePath, branchName, taskId, testCommand)"] --> Absolute["targetRoot 绝对化为 Path.GetFullPath"]
    Absolute --> TargetStatus["目标主仓库执行 git status --porcelain"]
    TargetStatus --> Dirty{"主工作区是否存在未提交修改？"}
    Dirty -->|是| DirtyResult["返回失败<br/>Error = DIRTY_WORKTREE"]
    Dirty -->|否| Changes["HasChangesCoreAsync(targetRoot, workspacePath)"]
    Changes --> Has{"是否有未合并变更？"}
    Has -->|否| NoChange["返回失败<br/>Error = NO_CHANGES"]
    Has -->|是| Test{"是否提供 testCommand？"}
    Test -->|是| RunTest["cmd /s /c testCommand"]
    RunTest --> TestOk{"testCommand 退出码是否为零？"}
    TestOk -->|否| TestFail["返回失败<br/>携带 stderr"]
    TestOk -->|是| WorkspaceStatus["工作区执行 git status --porcelain"]
    Test -->|否| WorkspaceStatus
    WorkspaceStatus --> NeedsCommit{"工作区是否存在未暂存变更？"}
    NeedsCommit -->|是| AddAll["git add --all"]
    AddAll --> Commit["git commit -m 'AgentDock: complete task {taskId}'"]
    Commit --> CommitOk{"提交是否成功？"}
    CommitOk -->|否| CommitFail["返回失败"]
    CommitOk -->|是| Merge["targetRoot 执行 git merge --no-ff branchName -m ..."]
    NeedsCommit -->|否| Merge
    Merge --> MergeOk{"merge exitCode == 0？"}
    MergeOk -->|是| Success["返回成功"]
    MergeOk -->|否| Conflict["检查输出是否含 CONFLICT<br/>HasConflict 标记后返回失败"]
```

**图表来源**
- [WorkspaceManager.cs:52-115](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L115)

关键行为说明：

| 阶段 | 输入 | 失败值或错误语义 |
|---|---|---|
| 目标主仓库检查 | `targetRoot` | 若 `git status --porcelain` 有输出，返回 `Error = "DIRTY_WORKTREE"` |
| 变更判断 | 主仓库根与工作区分支 | 若无变更，返回 `Error = "NO_CHANGES"` |
| 前置测试 | `testCommand` | `cmd.exe /s /c` 失败即返回失败，中止合并 |
| 工作区提交 | workspace 的 status | 若仍有未暂存变更，则 `add --all` 再 `commit`；提交失败返回失败 |
| 合并 | targetRoot + branchName | 非零退出码返回失败；检测输出中的 “CONFLICT”，设置 `HasConflict` |
| 异常保护 | 任意阶段 | catch 块返回失败，`Error` 为异常消息 |

需要注意：`testCommand` 使用 `cmd.exe /s /c` 而非直接执行 `git`，因此它适合脚本、批处理、PowerShell 或带扩展名的命令。但当前实现没有专门返回 “测试失败” 的错误码，而是复用 `Error` 字段， callers 应根据 `Success`、`Error` 与 `Summary` 共同判定。

**分段来源**
- [WorkspaceManager.cs:52-115](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L115)

### 与 AgentOrchestrator 合并阶段的关系

`AgentOrchestrator.MergeTaskAsync` 使用信号量 `_mergeLock` 保证同一时刻只有一个任务进入合并流程。典型流程为：

1. 把任务状态改为 `Merging`。
2. 调用 `CommitChangesAsync` 提交工作区。
3. 提交失败则转为 `Failed` 并结束。
4. 递归合并已完成子任务。
5. 使用 `HasChangesAsync(task.RepositoryPath, task.WorkspacePath)` 判断是否需要合并。
6. 没有变更则标记为 `Completed`，并写入“只读任务，无文件变更”。
7. 调用 `MergeWorktreeAsync`，根据 `Success` 设置 `Completed` 或 `Failed`。
8. `finally` 释放合并锁。

子任务合并由 `MergeCompletedChildrenAsync` 按创建时间排序递归处理：先提交，再递归子子任务，然后判断是否有未合并提交，最后尝试把子任务分支合并到父任务工作空间。这样形成多叉任务的自底向上合并序列。

```mermaid
stateDiagram-v2
    [*] --> 排队
    排队 --> 运行
    运行 --> 等待输入 : "RequestInput"
    运行 --> 等待审批 : "LeaderConfirmed 模式"
    运行 --> 待合并 : "ReportCompletion"
    等待输入 --> 运行 : "补充输入"
    等待审批 --> 待合并 : "主 Agent 确认"
    待合并 --> 提交工作区 : "CommitChangesAsync"
    提交工作区 --> 变更探测 : "HasChangesAsync"
    变更探测 --> 已完成无变更 : "无未合并提交"
    变更探测 --> 合并 : "存在未合并提交"
    合并 --> 已完成 : "MergeWorktreeAsync 成功"
    合并 --> 失败 : "合并失败"
    提交工作区 --> 失败 : "提交失败"
    已完成 --> [*]
    失败 --> [*]
```

**图表来源**
- [AgentOrchestrator.cs:450-549](file://src/AgentDock.Core/AgentOrchestrator.cs#L450-L549)
- [WorkspaceManager.cs:117-200](file://src/AgentDock.Core/WorkspaceManager.cs#L117-L200)

### 与 CompletionPolicy 的关系

`CompletionPolicy.Evaluate` 是完成判定的纯函数，决定“当前总结与变更状态是否满足任务声明的完成语义”。

| 模式 | summary 非空时的结果 | 文件变更要求 | 是否触发合并 |
|---|---|---|---|
| `FileChanges` | `Completed` 或 `NoChanges` | 通常需要真实变更，除非 `allowNoChanges` | 由上层决定是否走合并 |
| `SummaryOnly` | `Completed` | 不需要文件变更 | 上层逻辑不强制合并 |
| `LeaderConfirmed` | `AwaitLeaderConfirmation` | 不在此层判定 | 等待主 Agent 确认后继续 |

若 summary 为空，三种模式均返回 `Invalid`。

`CompletionPolicy` 与 `WorkspaceManager` 职责清晰分离：前者做“语义判定”，后者做“Git 工作区与提交合并”。`MergeSummary` 字段用于承载合并结果描述，例如“已合并到主工作区”或“只读任务，无文件变更”。

**分段来源**
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [DockTask.cs:1-23](file://src/AgentDock.Core/DockTask.cs#L1-L23)
- [AgentOrchestrator.cs:474-506](file://src/AgentDock.Core/AgentOrchestrator.cs#L474-L506)

## 依赖关系分析

`WorkspaceManager` 的强依赖包括：

- 操作系统路径 API：`Path.Combine`、`Path.GetFullPath`、`Path.GetInvalidFileNameChars`、`Directory.Exists`、`Directory.CreateDirectory`。
- Git 命令行：`ProcessStartInfo`、`git`、`cmd.exe`。
- `DockTask` 作为上层任务载体。
- `AgentOrchestrator` 作为编排入口。

内部依赖是单向的：`WorkspaceManager` 不感知 `AgentOrchestrator`，`AgentOrchestrator` 感知 `WorkspaceManager`。这种分层降低了耦合，也便于单独测试工作区创建<docs>
# Git Worktree 与工作区合并

<cite>
**本文档引用的文件**
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [TestGitRepository.cs](file://tests/AgentDock.Tests/TestGitRepository.cs)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [详细组件分析](#详细组件分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能考虑](#性能考虑)
8. [故障排查与运维](#故障排查与运维)
9. [结论](#结论)
10. [附录：最小示例与结果字段说明](#附录最小示例与结果字段说明)

## 引言

`WorkspaceManager` 是 AgentDock 主仓库与每个任务工作区之间的隔离层。它通过 `git worktree` 为每个任务创建独立的分支和工作目录，确保子任务不会误改主工作区；在任务完成时，负责把工作区变更提交并安全地合并回主工作区。

需要区分三层语义：

- **隔离**：`CreateWorktreeAsync` 为 taskId 创建 `agentdock/{taskId}` 分支和 `_worktreeRoot/{taskId}` 目录。
- **提交**：`CommitChangesAsync` 只把工作区内容加入并创建提交，不执行合并。
- **合并**：`MergeWorktreeAsync` 检查目标主仓库状态、可选运行测试命令、提交工作区修改，再把 worktree 分支以非快进方式合并到主仓库。
- **变更探测**：`HasChangesAsync` 既可以在“指定目标根与工作区根”的显式模式下调用，也可以在“自动发现工作区所属主仓库”的隐式模式下调用。

## 项目结构

与本次目标直接相关的源代码位于 `src/AgentDock.Core`，测试支持代码位于 `tests/AgentDock.Tests/TestGitRepository.cs`。

```mermaid
graph TB
    Core["AgentDock.Core"]
    Orchestrator["AgentOrchestrator<br/>调度任务生命周期"]
    WorkspaceManager["WorkspaceManager<br/>工作区隔离与合并"]
    DockTask["DockTask<br/>任务数据模型"]
    CompletionPolicy["CompletionPolicy<br/>完成判定纯函数"]
    TestGitRepository["TestGitRepository<br/>测试临时仓库"]

    Core --> Orchestrator
    Core --> WorkspaceManager
    Core --> DockTask
    Core --> CompletionPolicy
    Core --> TestGitRepository
    Orchestrator --> WorkspaceManager
```

**图表来源**
- [WorkspaceManager.cs:1-261](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L261)
- [AgentOrchestrator.cs:1-657](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L657)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [TestGitRepository.cs:1-41](file://tests/AgentDock.Tests/TestGitRepository.cs#L1-L41)

本节关注文件组织方式，不直接分析具体实现行，因此不再附加分段来源。

## 核心组件

### WorkspaceManager 的职责边界

`WorkspaceManager` 是一个不可变根目录、可注入根目录、无共享可变字段的静态工具类包装器。它维护的核心字段只有 `_worktreeRoot`，所有对外行为都通过 `async Task<T>` 返回结构化结果记录，而不是抛出业务错误。

关键设计点如下：

| 成员 | 作用 |
|---|---|
| `_worktreeRoot` | worktree 根目录。默认使用用户本地应用数据目录下的 `AgentDock\worktrees`；构造函数允许外部传入测试或自定义路径。 |
| `CreateWorktreeAsync` | 定位主仓库、清洗 taskId、创建工作区、创建分支、写入失败原因。 |
| `MergeWorktreeAsync` | 检查目标主仓库脏状态、判断是否有变更、可选运行测试命令、提交工作区、合并分支。 |
| `CommitChangesAsync` | 只提交，不做任何合并操作。 |
| `HasChangesAsync` | 提供基于目标根/工作区根的两种重载。 |
| `FindRepositoryRootAsync` | 从当前工作区解析 Git 主工作区根目录。 |
| `RunGitAsync` | 启动 `git` 子进程，统一处理 stdout、stderr 与退出码。 |
| `RunShellAsync` | 通过 `cmd.exe /s /c` 执行可选测试命令。 |
| `Sanitize` | 将文件名非法字符替换为下划线。 |

**分段来源**
- [WorkspaceManager.cs:1-261](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L261)

### 与任务模型的关系

`DockTask` 保存任务被创建时的 `RepositoryPath`、`WorkspacePath` 和 `BranchName`。`AgentOrchestrator` 在提交任务前调用 `CreateWorktreeAsync`，并把工作区结果填充进 `DockTask`。因此，工作区目录与分支名不是运行时猜测得到的，而是任务上下文的一部分。

`DockTask` 还包含 `AllowNoChanges`、`CompletionMode`、`Result`、`MergeSummary`、`Error`、`Status` 等字段，使上层状态机能够区分“没有变更”“完成”“失败”“需要审批”等结果。

**分段来源**
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [AgentOrchestrator.cs:46-101](file://src/AgentDock.Core/AgentOrchestrator.cs#L46-L101)

## 架构总览

任务从提交到合并的完整控制流中，`WorkspaceManager` 被 `AgentOrchestrator` 分阶段调用。

```mermaid
sequenceDiagram
    participant Client as "外部调用者"
    participant Orchestrator as "AgentOrchestrator"
    participant Manager as "WorkspaceManager"
    participant Git as "git 命令行"
    participant Shell as "系统 shell"

    Client->>Orchestrator: "提交任务请求"
    Orchestrator->>Manager: "CreateWorktreeAsync(repositoryPath, taskId)"
    Manager->>Git: "git worktree list --porcelain"
    Git-->>Manager: "主工作区信息或错误"
    Manager->>Git: "git worktree add -b agentdock/taskId workspacePath HEAD"
    Git-->>Manager: "创建结果"
    Manager-->>Orchestrator: "WorkspaceCreationResult"
    Orchestrator->>Orchestrator: "构造 DockTask 并启动任务"

    Note over Orchestrator,Client: "Agent 在独立 branch 上编辑 workspacePath"

    Orchestrator->>Manager: "CommitChangesAsync(workspacePath, taskId)"
    Manager->>Git: "git status / git add --all / git commit"
    Git-->>Manager: "提交结果"
    Manager-->>Orchestrator: "WorkspaceMergeResult"

    Orchestrator->>Manager: "HasChangesAsync(targetRoot, workspacePath)"
    Manager->>Git: "status --porcelain<br/>rev-parse HEAD<br/>rev-list --count"
    Git-->>Manager: "唯一提交数量"
    Manager-->>Orchestrator: "是否包含未合并的唯一提交"

    Orchestrator->>Manager: "MergeWorktreeAsync(targetRoot, workspacePath, branchName, taskId)"
    Manager->>Git: "git status --porcelain on targetRoot"
    Manager->>Manager: "HasChangesCoreAsync(targetRoot, workspacePath)"
    Manager->>Shell: "可选 testCommand"
    Shell-->>Manager: "退出码"
    Manager->>Git: "git add --all / git commit / git merge --no-ff"
    Git-->>Manager: "合并输出"
    Manager-->>Orchestrator: "WorkspaceMergeResult"
    Orchestrator->>Orchestrator: "更新 DockTask 状态并结束合并"
```

**图表来源**
- [WorkspaceManager.cs:21-200](file://src/AgentDock.Core/WorkspaceManager.cs#L21-L200)
- [AgentOrchestrator.cs:450-549](file://src/AgentDock.Core/AgentOrchestrator.cs#L450-L549)

## 详细组件分析

### Worktree 根目录构造

`WorkspaceManager` 的构造函数接受可选的 `worktreeRoot`。当调用方省略该参数时，默认值为：

```
%LOCALAPPDATA%\AgentDock\worktrees
```

这使多个应用实例可以共享同一平台标准路径，同时仍可通过构造函数注入隔离目录，便于测试和多环境部署。

```mermaid
flowchart TD
    Start["构造 WorkspaceManager"] --> HasRoot{"是否传入 worktreeRoot？"}
    HasRoot -->|否| UseDefault["使用<br/>LocalApplicationData\\AgentDock\\worktrees"]
    HasRoot -->|是| UseInjected["使用注入的绝对路径"]
    UseDefault --> Field["_worktreeRoot 赋值"]
    UseInjected --> Field
```

**图表来源**
- [WorkspaceManager.cs:9-19](file://src/AgentDock.Core/WorkspaceManager.cs#L9-L19)

**分段来源**
- [WorkspaceManager.cs:9-19](file://src/AgentDock.Core/WorkspaceManager.cs#L9-L19)

### CreateWorktreeAsync

方法接收 `repositoryPath` 与 `taskId`，主要流程如下：

1. 调用 `FindRepositoryRootAsync` 确定 Git 主工作区根目录。
2. 调用 `Sanitize(taskId)` 生成 `safeTaskId`。
3. 拼接 `workspacePath = _worktreeRoot/safeTaskId`。
4. 分支名为 `agentdock/{safeTaskId}`。
5. 如果 `workspacePath` 目录已存在，返回失败结果，错误消息提示任务工作区已存在。
6. 创建 `_worktreeRoot` 目录（若不存在）。
7. 以主仓库根为工作目录执行 `git worktree add -b agentdock/{safeTaskId} workspacePath HEAD`。
8. 如果 `git` 返回非零退出码，失败结果携带 stderr。
9. 捕获异常时，返回失败结果并携带异常消息。

```mermaid
flowchart TD
    Entry["CreateWorktreeAsync(repositoryPath, taskId)"] --> FindRoot["FindRepositoryRootAsync(repositoryPath)"]
    FindRoot --> Sanitize["Sanitize(taskId)"]
    Sanitize --> BuildPaths["构造 workspacePath 与 branchName"]
    BuildPaths --> Exists{"workspacePath 目录是否存在？"}
    Exists -->|是| ReturnExisting["返回失败：<br/>任务工作区已存在"]
    Exists -->|否| CreateRoot["创建 _worktreeRoot"]
    CreateRoot --> AddWorktree["git worktree add -b branchName workspacePath HEAD"]
    AddWorktree --> ExitCode{"exitCode == 0？"}
    ExitCode -->|是| Success["返回成功<br/>WorkspacePath 与 BranchName"]
    ExitCode -->|否| Fail["返回失败<br/>StandardError"]
    FindRoot --> Exception{"查找主仓库过程是否抛异常？"}
    Exception -->|是| Catch["捕获异常<br/>返回失败与异常消息"]
```

**图表来源**
- [WorkspaceManager.cs:21-52](file://src/AgentDock.Core/WorkspaceManager.cs#L21-L52)

#### Sanitize 的行为

`Sanitize` 会遍历输入字符串中的每个字符，只要该字符属于操作系统拒绝用于文件名的字符集合，就替换为下划线。这意味着：

- 普通英文字母、数字和下划线保持不变。
- 空格、`.`、`:`、`\`、`/`、引号以及其他平台拒绝的字符会被替换。
- 中文本身通常不在 `Path.GetInvalidFileNameChars()` 中，因此中文 taskId 不会因该方法被转义；但若中文与非法字符共存，非法字符会被替换。
- 该方法只处理字符合法性，不限制长度；Git 和文件系统可能对过长名称产生后续失败。

**分段来源**
- [WorkspaceManager.cs:203-209](file://src/AgentDock.Core/WorkspaceManager.cs#L203-L209)
- [WorkspaceManager.cs:21-52](file://src/AgentDock.Core/WorkspaceManager.cs#L21-L52)

#### 与 DockTask 的数据回写

`CreateWorktreeAsync` 本身不会直接修改传入任务对象，因为 C# `string` 和 `record` 的简单参数无法按引用更新。真正的回写发生在 `AgentOrchestrator.SubmitTaskAsync` 和 `DelegateTaskAsync` 中：它们读取返回值中的 `WorkspacePath` 与 `BranchName`，并把这两个字段写入新创建的 `DockTask`。

因此，“把 WorkspacePath 与 BranchName 写回 DockTask”应理解为由 Orchestrator 在构造 `DockTask` 时完成，而 `WorkspaceManager` 提供的是结果记录：

```mermaid
classDiagram
    class WorkspaceManager {
        -string _worktreeRoot
        +CreateWorktreeAsync(repositoryPath, taskId) WorkspaceCreationResult
        +MergeWorktreeAsync(repositoryPath, workspacePath, branchName, taskId, testCommand) WorkspaceMergeResult
        +CommitChangesAsync(workspacePath, taskId) WorkspaceMergeResult
        +HasChangesAsync(targetRoot, workspacePath) bool
        +HasChangesAsync(workspacePath) bool
        +FindRepositoryRootAsync(path) string
    }

    class WorkspaceCreationResult {
        +bool Success
        +string WorkspacePath
        +string BranchName
        +string Error
    }

    class WorkspaceMergeResult {
        +bool Success
        +string Summary
        +string Error
        +bool HasConflict
    }

    class DockTask {
        +string Id
        +string RepositoryPath
        +string WorkspacePath
        +string BranchName
        +string Status
        +string? Result
        +string? Error
        +string? MergeSummary
        +bool AllowNoChanges
        +CompletionMode CompletionMode
    }

    WorkspaceManager --> WorkspaceCreationResult : "创建返回"
    WorkspaceManager --> WorkspaceMergeResult : "提交与合并返回"
    AgentOrchestrator --> WorkspaceManager : "调用"
    AgentOrchestrator --> DockTask : "填入 WorkspacePath 与 BranchName"
```

**图表来源**
- [WorkspaceManager.cs:3-5](file://src/AgentDock.Core/WorkspaceManager.cs#L3-L5)
- [WorkspaceManager.cs:9-200](file://src/AgentDock.Core/WorkspaceManager.cs#L9-L200)
- [DockTask.cs:24-46](file://src/AgentDock.Core/DockTask.cs#L24-L46)
- [AgentOrchestrator.cs:46-101](file://src/AgentDock.Core/AgentOrchestrator.cs#L46-L101)

### FindRepositoryRootAsync

该方法先绝对化路径；如果目录不存在，抛出 `DirectoryNotFoundException`。随后用 `git worktree list --porcelain` 查询工作区列表，退出码非零时抛出 `InvalidOperationException`，并携带 git 输出的 stderr。如果没有形如 `worktree <path>` 的行，抛出 `InvalidOperationException("无法确定 Git 主工作区。")`，并从首行匹配项中提取路径。

因此，找不到 Git 主工作区、`git` 不可用、当前目录不是合法 worktree 的工作树时，都会由该方法抛出明确异常，而不是静默返回空值。

**分段来源**
- [WorkspaceManager.cs:156-186](file://src/AgentDock.Core/WorkspaceManager.cs#L156-L186)

### HasChangesCoreAsync 与两个 HasChangesAsync 重载

`HasChangesCoreAsync` 是变更检测的核心：

1. 先在工作区执行 `git status --porcelain`。如果存在未暂存或未提交的变更，立即返回 `true`。
2. 否则读取主仓库根和工作区分支各自的 `HEAD`。
3. 如果任一 `rev-parse HEAD` 退出码非零，抛出 `InvalidOperationException("无法读取 Git 分支 HEAD。")`。
4. 在工作区执行 `git rev-list --count`，计算“只在本分支、不在主分支 HEAD 上”的唯一提交数。
5. 仅当命令成功、文本可解析为整数且大于零时返回 `true`。

这种设计的意义在于：**即使 worktree 工作区当前没有未暂存变更，仍可能包含尚未合并的主仓库 HEAD 之上的提交**。因此不能使用单纯的文件级 diff 或 status 代替提交计数。

两个重载的区别如下：

| 重载 | 目标根来源 | 典型用途 |
|---|---|---|
| `HasChangesAsync(string targetRoot, string workspacePath)` | 直接使用传入的两个绝对路径 | 合并阶段的精确比较 |
| `HasChangesAsync(string workspacePath)` | 先调用 `FindRepositoryRootAsync` 自动发现主仓库 | 通用探测与子任务递归探测 |

第二个重载对 Git 可用性更敏感：当工作区所在工作树无法解析主仓库根时会抛出异常。在 `TryTaskHasChangesAsync` 中，异常被捕获、记录警告，并按“无变更”继续执行，避免探测失败中断完成确认。

**分段来源**
- [WorkspaceManager.cs:145-200](file://src/AgentDock.Core/WorkspaceManager.cs#L145-L200)
- [AgentOrchestrator.cs:574-587](file://src/AgentDock.Core/AgentOrchestrator.cs#L574-L587)

### CommitChangesAsync 的只提交语义

`CommitChangesAsync` 的工作顺序是：

1. 检查工作区 `git status --porcelain`。
2. 若为空，返回成功，Summary 为 `NoChanges`。
3. 执行 `git add --all`；失败则返回失败结果。
4. 执行 `git commit -m "AgentDock: complete task {taskId}"`。
5. 提交成功返回成功；否则返回失败结果。

该方法是“清理工作区并提交”的原子语义单元，但它**不进入主仓库、不执行 merge、不检查冲突**。这是它与 `MergeWorktreeAsync` 的关键差异。

**分段来源**
- [WorkspaceManager.cs:117-143](file://src/AgentDock.Core/WorkspaceManager.cs#L117-L143)

### MergeWorktreeAsync 的顺序语义

`MergeWorktreeAsync` 的顺序非常重要，不能随意调换：

```mermaid
flowchart TD
    Start["MergeWorktreeAsync(targetRoot, workspacePath, branchName, taskId, testCommand)"] --> Absolute["targetRoot 绝对化为 Path.GetFullPath"]
    Absolute --> TargetStatus["目标主仓库执行 git status --porcelain"]
    TargetStatus --> Dirty{"主工作区是否存在未提交修改？"}
    Dirty -->|是| DirtyResult["返回失败<br/>Error = DIRTY_WORKTREE"]
    Dirty -->|否| Changes["HasChangesCoreAsync(targetRoot, workspacePath)"]
    Changes --> Has{"是否有未合并变更？"}
    Has -->|否| NoChange["返回失败<br/>Error = NO_CHANGES"]
    Has -->|是| Test{"是否提供 testCommand？"}
    Test -->|是| RunTest["cmd /s /c testCommand"]
    RunTest --> TestOk{"testCommand 退出码是否为零？"}
    TestOk -->|否| TestFail["返回失败<br/>携带 stderr"]
    TestOk -->|是| WorkspaceStatus["工作区执行 git status --porcelain"]
    Test -->|否| WorkspaceStatus
    WorkspaceStatus --> NeedsCommit{"工作区是否存在未暂存变更？"}
    NeedsCommit -->|是| AddAll["git add --all"]
    AddAll --> Commit["git commit -m 'AgentDock: complete task {taskId}'"]
    Commit --> CommitOk{"提交是否成功？"}
    CommitOk -->|否| CommitFail["返回失败"]
    CommitOk -->|是| Merge["targetRoot 执行 git merge --no-ff branchName -m ..."]
    NeedsCommit -->|否| Merge
    Merge --> MergeOk{"merge exitCode == 0？"}
    MergeOk -->|是| Success["返回成功"]
    MergeOk -->|否| Conflict["检查输出是否含 CONFLICT<br/>HasConflict 标记后返回失败"]
```

**图表来源**
- [WorkspaceManager.cs:52-115](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L115)

关键行为说明：

| 阶段 | 输入 | 失败值或错误语义 |
|---|---|---|
| 目标主仓库检查 | `targetRoot` | 若 `git status --porcelain` 有输出，返回 `Error = "DIRTY_WORKTREE"` |
| 变更判断 | 主仓库根与工作区分支 | 若无变更，返回 `Error = "NO_CHANGES"` |
| 前置测试 | `testCommand` | `cmd.exe /s /c` 失败即返回失败，中止合并 |
| 工作区提交 | workspace 的 status | 若仍有未暂存变更，则 `add --all` 再 `commit`；提交失败返回失败 |
| 合并 | targetRoot + branchName | 非零退出码返回失败；检测输出中的 “CONFLICT”，设置 `HasConflict` |
| 异常保护 | 任意阶段 | catch 块返回失败，`Error` 为异常消息 |

需要注意：`testCommand` 使用 `cmd.exe /s /c` 而非直接执行 `git`，因此它适合脚本、批处理、PowerShell 或带扩展名的命令。但当前实现没有专门返回 “测试失败” 的错误码，而是复用 `Error` 字段，callers 应根据 `Success`、`Error` 与 `Summary` 共同判定。

**分段来源**
- [WorkspaceManager.cs:52-115](file://src/AgentDock.Core/WorkspaceManager.cs#L52-L115)

### 与 AgentOrchestrator 合并阶段的关系

`AgentOrchestrator.MergeTaskAsync` 使用信号量 `_mergeLock` 保证同一时刻只有一个任务进入合并流程。典型流程为：

1. 把任务状态改为 `Merging`。
2. 调用 `CommitChangesAsync` 提交工作区。
3. 提交失败则转为 `Failed` 并结束。
4. 递归合并已完成子任务。
5. 使用 `HasChangesAsync(task.RepositoryPath, task.WorkspacePath)` 判断是否需要合并。
6. 没有变更则标记为 `Completed`，并写入“只读任务，无文件变更”。
7. 调用 `MergeWorktreeAsync`，根据 `Success` 设置 `Completed` 或 `Failed`。
8. `finally` 释放合并锁。

子任务合并由 `MergeCompletedChildrenAsync` 按创建时间排序递归处理：先提交，再递归子子任务，然后判断是否有未合并提交，最后尝试把子任务分支合并到父任务工作空间。这样形成多叉任务的自底向上合并序列。

```mermaid
stateDiagram-v2
    [*] --> 排队
    排队 --> 运行
    运行 --> 等待输入 : "RequestInput"
    运行 --> 等待审批 : "LeaderConfirmed 模式"
    运行 --> 待合并 : "ReportCompletion"
    等待输入 --> 运行 : "补充输入"
    等待审批 --> 待合并 : "主 Agent 确认"
    待合并 --> 提交工作区 : "CommitChangesAsync"
    提交工作区 --> 变更探测 : "HasChangesAsync"
    变更探测 --> 已完成无变更 : "无未合并提交"
    变更探测 --> 合并 : "存在未合并提交"
    合并 --> 已完成 : "MergeWorktreeAsync 成功"
    合并 --> 失败 : "合并失败"
    提交工作区 --> 失败 : "提交失败"
    已完成 --> [*]
    失败 --> [*]
```

**图表来源**
- [AgentOrchestrator.cs:450-549](file://src/AgentDock.Core/AgentOrchestrator.cs#L450-L549)
- [WorkspaceManager.cs:117-200](file://src/AgentDock.Core/WorkspaceManager.cs#L117-L200)

### 与 CompletionPolicy 的关系

`CompletionPolicy.Evaluate` 是完成判定的纯函数，决定“当前总结与变更状态是否满足任务声明的完成语义”。

| 模式 | summary 非空时的结果 | 文件变更要求 | 是否触发合并 |
|---|---|---|---|
| `FileChanges` | `Completed` 或 `NoChanges` | 通常需要真实变更，除非 `allowNoChanges` | 由上层决定是否走合并 |
| `SummaryOnly` | `Completed` | 不需要文件变更 | 上层逻辑不强制合并 |
| `LeaderConfirmed` | `AwaitLeaderConfirmation` | 不在此层判定 | 等待主 Agent 确认后继续 |

若 summary 为空，三种模式均返回 `Invalid`。

`CompletionPolicy` 与 `WorkspaceManager` 职责清晰分离：前者做“语义判定”，后者做“Git 工作区与提交合并”。`MergeSummary` 字段用于承载合并结果描述，例如“已合并到主工作区”或“只读任务，无文件变更”。

**分段来源**
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [DockTask.cs:1-23](file://src/AgentDock.Core/DockTask.cs#L1-L23)
- [AgentOrchestrator.cs:474-506](file://src/AgentDock.Core/AgentOrchestrator.cs#L474-L506)

## 依赖关系分析

`WorkspaceManager` 的强依赖包括：

- 操作系统路径 API：`Path.Combine`、`Path.GetFullPath`、`Path.GetInvalidFileNameChars`、`Directory.Exists`、`Directory.CreateDirectory`。
- Git 命令行：`ProcessStartInfo`、`git`、`cmd.exe`。
- `DockTask` 作为上层任务载体。
- `AgentOrchestrator` 作为编排入口。

内部依赖是单向的：`WorkspaceManager` 不感知 `AgentOrchestrator`，`AgentOrchestrator` 感知 `WorkspaceManager`。这种分层降低了耦合，也便于单独测试工作区创建与合并逻辑。

```mermaid
graph LR
    Orchestrator["AgentOrchestrator"]
    Manager["WorkspaceManager"]
    Git["git 命令行"]
    Shell["cmd.exe"]
    DockTask["DockTask"]

    Orchestrator --> Manager
    Manager --> Git
    Manager --> Shell
    Orchestrator --> DockTask
```

**图表来源**
- [WorkspaceManager.cs:210-261](file://src/AgentDock.Core/WorkspaceManager.cs#L210-L261)
- [AgentOrchestrator.cs:1-20](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L20)

## 性能考虑

`WorkspaceManager` 每次操作都会启动新的外部进程：

- `FindRepositoryRootAsync` 启动一次 `git worktree list`。
- `CreateWorktreeAsync` 启动一次 `git worktree add`。
- `CommitChangesAsync` 可能启动 2 到 3 次 `git` 进程。
- `MergeWorktreeAsync` 可能启动 4 到 6 次 `git` 进程，再加上一次 `cmd.exe`。
- `HasChangesCoreAsync` 至少启动一次 `git status` 和两次 `git rev-parse`，必要时再启动一次 `git rev-list`。

长任务列表下的整体成本来自：

1. **大量进程启动开销**：每个 `RunGitAsync` 和 `RunShellAsync` 都会创建 `ProcessStartInfo`、启动进程、读取两个输出流。
2. **同步阻塞等待**：`WaitForExitAsync` 配合 `ReadToEndAsync` 会使单条调用串行等待外部命令完成。
3. **多次 Git 调用**：合并前反复执行 status 与 rev-parse，有利于准确性，但在大仓库或磁盘较慢环境中成本明显。
4. **磁盘 I/O**：`git add --all` 和 `git commit` 会在每个工作区建立索引和提交对象。
5. **磁盘空间**：`git worktree add` 复制工作树相关元数据；若 worktrees 目录与仓库在同一盘符，残留 worktree 会占用额外空间。

优化建议：

- 对于批量任务，保持任务串行或受控并发，避免所有任务同时启动大量 `git` 进程。
- 合并阶段不要频繁重复扫描工作区；现有 `MergeWorktreeAsync` 的调用频率由 Orchestrator 控制。
- 清理长期残留 worktree，降低 `git worktree list` 与文件系统遍历压力。
- 对非常大的仓库，优先考虑只在必要分支上运行工作区，减少索引对象数量和磁盘压力。
- 把 `testCommand` 限制为轻量命令，避免让合并阶段成为慢测试流水线瓶颈。

本节为一般性性能讨论，不直接分析具体实现行，因此不再附加分段来源。

## 故障排查与运维

### 常见错误与对应现象

| 场景 | 表现 | 原因与建议 |
|---|---|---|
| 找不到 Git 主工作区 | `FindRepositoryRootAsync` 抛出 `InvalidOperationException("无法确定 Git 主工作区。")` | 传入的路径不在合法 worktree 之下，或 Git 安装不完整。先确认 `git worktree list` 可列出主工作区。 |
| Git 不可用 | `RunGitAsync` 抛出“无法启动 git” | PATH 缺少 `git` 或 Git 未正确安装。 |
| 工作区目录已存在 | `CreateWorktreeAsync` 返回失败，`Error` 提示任务工作区已存在 | 同一路径被重复使用。先删除残留目录或更换 `taskId`。 |
| 目标主工作区脏 | `MergeWorktreeAsync` 返回 `Error = "DIRTY_WORKTREE"` | 目标 `targetRoot` 工作区存在未提交修改。应先提交或恢复目标工作区后再合并。 |
| 没有可合并变更 | `MergeWorktreeAsync` 返回 `Error = "NO_CHANGES"` | 工作区没有未暂存变更，也没有位于主分支之上且未合并的唯一提交。这是“无变更”语义，不是真正错误。 |
| 前置测试失败 | `MergeWorktreeAsync` 返回失败，`Error` 为测试 stderr | 停止合并，修复测试命令后重试。 |
| 工作区提交失败 | `CommitChangesAsync` 或 `MergeWorktreeAsync` 返回失败 | 查看 stderr；可能是权限、只读文件、钩子失败或存储损坏。 |
| 合并失败并出现冲突 | `MergeWorktreeAsync` 返回失败，`HasConflict = true` | 分支改动与目标冲突。需要人工介入解决冲突或重新 rebase。 |
| 无法读取 HEAD | `HasChangesCoreAsync` 抛出“无法读取 Git 分支 HEAD” | 工作区分支不可读、仓库初始化不完整或 Git 版本过旧。 |
| 只读仓库 | Git 命令返回非零退出码，失败结果携带 stderr | 检查工作区与仓库目录的 NTFS 权限。 |
| 分支名过长或含非法字符 | `git worktree add` 失败 | `Sanitize` 会把非法文件名字符替换为下划线，但不截断长度；过长名称需改用更短、稳定的 taskId。 |
| 重复 taskId 残留 | `CreateWorktreeAsync` 返回“任务工作区已存在” | 清理 `%LOCALAPPDATA%\AgentDock\worktrees\{taskId}` 及对应 `git worktree remove`。 |
| 磁盘空间不足 | 各类 git 命令失败 | 检查 worktrees 根目录和目标仓库所在分区剩余空间。 |

### 清理残留 worktree 的步骤

建议在排查完成后按以下顺序操作：

1. 列出所有工作区：
   ```text
   git -C 目标仓库根目录 worktree list --porcelain
   ```
2. 确认某个残留目录不在任务上下文中，且不处于正在运行的 Agent 工作区。
3. 在 Git 主仓库根目录移除残留工作树：
   ```text
   git worktree remove --force 目标工作区目录
   ```
4. 若 Git 报告目录仍被锁定，先关闭可能持有句柄的程序。
5. 删除残留文件目录：
   ```text
   rmdir /s /q "%LOCALAPPDATA%\AgentDock\worktrees\{残留 taskId}"
   ```
6. 若残留分支名仍在 `git branch` 中出现，则确认该分支是否已被 worktree 管理；未被 worktree 管理的孤立分支可由人工决定是否删除。
7. 验证清理结果：
   ```text
   git worktree list --porcelain
   ```

### 恢复脏目标工作区的步骤

当合并阶段收到 `DIRTY_WORKTREE` 时，目标主工作区处于未提交修改状态。建议：

1. 查看目标工作区的变更：
   ```text
   git status --short
   git diff
   ```
2. 如果变更是临时调试产物，可以选择暂存并清理：
   ```text
   git stash push -u
   ```
3. 如果需要保留变更，先提交：
   ```text
   git add --all
   git commit -m "手动整理主工作区变更"
   ```
4. 如果想丢弃脏状态并恢复到上次提交：
   ```text
   git checkout -- .
   git clean -fdx
   ```
5. 再次运行合并流程。

### 长任务列表下的运维建议

1. **给每个任务使用稳定、简短的 taskId。** 不建议用用户友好的中文标题作为 taskId，因为 taskId 最终会成为工作区目录和分支名的一部分。
2. **不要手工在主仓库中创建名为 `agentdock/` 开头的分支。** 这容易与 `WorkspaceManager` 的预期命名冲突。
3. **合并阶段使用 `_mergeLock` 的串行语义。** 不要让外部并行线程同时提交或合并同一仓库。
4. **在 CI 或长期任务集群中，定期执行 `git worktree list --porcelain` 快照。** 及时发现悬空 worktree。
5. **任务失败后先保留 worktree 日志，再决定删除。** 通过 `git log branchName`、`git status`、`git diff` 收集证据。
6. **合并冲突任务不要盲目重跑全部 Agent 工作区。** 优先 `rebase` 子任务，再把工作成果按顺序合并回父工作区。
7. **不要把工作区放在网络盘、挂载盘或具有慢速 I/O 的位置。** Git 的索引构建和对象写盘对延迟很敏感。
8. **监控 `COMPLETED`、`FAILED`、`NoChanges`、`Merging` 状态分布。** 大量长期停留在 `Merging` 说明存在持久冲突或只读问题。

本节为运维指导，不直接分析具体实现行，因此不再附加分段来源。

## 结论

`WorkspaceManager` 的核心价值是把“任务工作区隔离”“提交”“变更探测”和“合并”四个职责集中在一个可测试、可注入根目录的服务中。`CreateWorktreeAsync` 负责安全和唯一的任务工作区命名；`CommitChangesAsync` 负责只提交；`MergeWorktreeAsync` 负责顺序化的脏检查、测试、提交与 `--no-ff` 合并；`HasChangesAsync` 在两种重载间平衡精度与便利性；`FindRepositoryRootAsync` 把“从哪里找到主仓库”这一易错路径统一起来。

`AgentOrchestrator` 在此基础上完成了任务生命周期与合并串行化；`CompletionPolicy` 负责不依赖 Git 的完成语义；`DockTask` 固定了工作区路径与分支名的任务级契约。

实践中最值得注意的风险点有三处：目标工作区脏状态必须拒绝合并；重复 taskId 会造成目录级别冲突；`HasChangesCoreAsync` 依赖 Git 引用完整性，因此 HEAD 不可读时应视为严重问题。

## 附录：最小示例与结果字段说明

### 如何在测试中传入临时 worktrees 目录

推荐的测试思路是：

1. 使用临时目录作为 worktrees 根目录，例如 `Path.GetTempPath()` 下的某个 GUID 路径。
2. 创建一个可用的初始 Git 仓库。
3. 在该仓库上添加至少一个初始提交，使其可作为 `HEAD`。
4. 构造 `new WorkspaceManager(tempWorktreesPath)`。
5. 调用 `CreateWorktreeAsync(仓库路径, taskId)`。
6. 读取成功结果中的 `WorkspacePath` 与 `BranchName`。
7. 在 `WorkspacePath` 下修改文件并提交。
8. 调用 `HasChangesAsync` 验证变更。
9. 如需测试测试命令失败，传入无效 `testCommand`。
10. 调用 `MergeWorktreeAsync(仓库路径, WorkspacePath, BranchName, taskId)`。
11. 读取 `WorkspaceMergeResult.Success`、`Summary`、`Error` 和 `HasConflict`。
12. 测试结束后删除临时 worktrees 目录和临时仓库。

已有测试辅助工具 `TestGitRepository.Create` 演示了如何生成临时仓库、配置 user.email/user.name、提交初始版本并运行 `git` 命令。虽然它没有直接创建 worktree，但其 `Run` 方法展示了统一的 git 调用方式，适合作为测试基线。

**分段来源**
- [TestGitRepository.cs:1-41](file://tests/AgentDock.Tests/TestGitRepository.cs#L1-L41)

### 如何在真实仓库上运行创建与合并

面向真实仓库的最小操作流程如下：

1. 确认目标目录是 Git 主仓库，且 `git worktree list` 能列出主工作区。
2. 创建 worktree：
   ```text
   调用 CreateWorktreeAsync(仓库路径, 稳定的 taskId)
   ```
3. 读取 `WorkspacePath` 和 `BranchName`。
4. 在 `WorkspacePath` 中执行任务。
5. 提交工作区：
   ```text
   调用 CommitChangesAsync(WorkspacePath, taskId)
   ```
6. 判断是否真的存在未合并提交：
   ```text
   调用 HasChangesAsync(仓库路径, WorkspacePath)
   ```
7. 如有变更，执行合并：
   ```text
   调用 MergeWorktreeAsync(仓库路径, WorkspacePath, BranchName, taskId, optionalTestCommand)
   ```
8. 根据 `MergeWorktreeResult` 更新任务状态。

### 从结果中取 BranchName、WorkspacePath 与 Error

`WorkspaceManager` 始终返回结构化记录：

| 返回类型 | 重要字段 | 说明 |
|---|---|---|
| `WorkspaceCreationResult` | `Success` | 创建工作区是否成功。 |
| `WorkspaceCreationResult` | `WorkspacePath` | 成功时为实际路径；失败时可能为空字符串。 |
| `WorkspaceCreationResult` | `BranchName` | 成功时为 `agentdock/{safeTaskId}`；失败时也可能保留分支名。 |
| `WorkspaceCreationResult` | `Error` | 失败时为错误消息，例如“任务工作区已存在”或 Git stderr。 |
| `WorkspaceMergeResult` | `Success` | 提交或合并是否成功。 |
| `WorkspaceMergeResult` | `Summary` | 人类可读摘要，例如“NoChanges”“已合并到主工作区”“只读任务，无文件变更”。 |
| `WorkspaceMergeResult` | `Error` | 失败原因，可能为“DIRTY_WORKTREE”“NO_CHANGES”、测试 stderr 或 git stderr。 |
| `WorkspaceMergeResult` | `HasConflict` | 合并失败且输出中包含冲突语义时为 `true`。 |

由于这些成员都是公共记录字段，调用方应以 `Success` 为主判定条件，并以 `Error`、`Summary`、`HasConflict` 辅助区分失败类型。

### 与 CompletionPolicy 和 AgentOrchestrator 合并阶段的关系

`CompletionPolicy` 回答“任务是否符合完成语义”，`WorkspaceManager` 回答“工作区能否被提交和合并”，`AgentOrchestrator` 串联这两者并推进 `DockTask.Status`。

典型链路是：

1. Agent 调用 `ReportCompletion`。
2. Orchestrator 记录总结，并根据 CompletionPolicy 判定是否为有效完成。
3. 对需要合并的任务，Orchestrator 先把状态设为 `Merging`。
4. 调用 `CommitChangesAsync` 提交 Agent 工作区。
5. 通过 `HasChangesAsync` 判断是否存在未合并提交。
6. 无变更则直接进入“已完成无变更”路径。
7. 有变更则调用 `MergeWorktreeAsync`。
8. 根据 `WorkspaceMergeResult` 设置 `Completed`、`Failed`、`MergeSummary` 和 `Error`。

这样，Git 细节被完全封装在 `WorkspaceManager` 中，而上层只需关心任务状态、合并结果和完成策略。

**分段来源**
- [WorkspaceManager.cs:3-5](file://src/AgentDock.Core/WorkspaceManager.cs#L3-L5)
- [WorkspaceManager.cs:21-200](file://src/AgentDock.Core/WorkspaceManager.cs#L21-L200)
- [AgentOrchestrator.cs:450-549](file://src/AgentDock.Core/AgentOrchestrator.cs#L450-L549)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)