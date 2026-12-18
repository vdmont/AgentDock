# 仓库发现与 Worktree 创建

<cite>
**本文引用的文件**   
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [TestGitRepository.cs](file://tests/AgentDock.Tests/TestGitRepository.cs)
- [CompletionModeTests.cs](file://tests/AgentDock.Tests/CompletionModeTests.cs)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [详细组件分析](#详细组件分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能与行为特性](#性能与行为特性)
8. [故障排查指南](#故障排查指南)
9. [结论](#结论)
10. [附录：最小运行示例](#附录最小运行示例)

## 引言

`WorkspaceManager` 是 AgentDock Core 中负责 Git worktree 生命周期的单职责类。它承担两类关键职责：

- **仓库发现与规范化**：把调用方传入的路径转换为真实 Git 主工作区根路径，并通过 `git worktree list --porcelain` 确认输入目录属于某个已初始化的 Git 仓库。
- **隔离任务工作区创建**：为每个任务在共享的 worktree 根目录下创建一个独立分支、独立工作目录的任务 workspace，用于限制单个 Agent 对主仓库的写入影响。

该类对外只暴露少数异步方法，不持有持久状态（除了构造函数注入的 `_worktreeRoot`），也不直接操作 `DockTask` 或 `AgentOrchestrator`；所有失败结果统一通过 `WorkspaceCreationResult`、`WorkspaceMergeResult` 等纯记录类型返回，适合单元测试和上层调度逻辑使用。

## 项目结构

与 worktree 创建相关的主要代码集中在 `src/AgentDock.Core` 中；测试代码位于 `tests/AgentDock.Tests`。

```mermaid
graph TB
    Tests["测试程序集<br/>tests/AgentDock.Tests"]
    Core["核心服务程序集<br/>src/AgentDock.Core"]

    Subscriptions["AgentOrchestrator.cs<br/>任务派发与合并"]
    Manager["WorkspaceManager.cs<br/>仓库发现与 worktree 创建"]
    TaskModel["DockTask.cs<br/>任务元数据"]
    Policy["CompletionPolicy.cs<br/>完成判定策略<docs>
# 仓库发现与 Worktree 创建

<cite>
**本文引用的文件**   
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [DockTask.cs](file://src/AgentDock.Core/DockTask.cs)
- [CompletionPolicy.cs](file://src/AgentDock.Core/CompletionPolicy.cs)
- [TestGitRepository.cs](file://tests/AgentDock.Tests/TestGitRepository.cs)
- [CompletionModeTests.cs](file://tests/AgentDock.Tests/CompletionModeTests.cs)
</cite>

## 目录

1. [引言](#引言)
2. [项目结构](#项目结构)
3. [核心组件](#核心组件)
4. [架构总览](#架构总览)
5. [详细组件分析](#详细组件分析)
6. [依赖关系分析](#依赖关系分析)
7. [性能与行为特性](#性能与行为特性)
8. [故障排查指南](#故障排查指南)
9. [结论](#结论)
10. [附录：最小运行示例](#附录最小运行示例)

## 引言

`WorkspaceManager` 是 AgentDock Core 中负责 Git worktree 生命周期的单职责类。它承担两类关键职责：

- **仓库发现与规范化**：把调用方传入的路径转换为真实 Git 主工作区根路径，并通过 `git worktree list --porcelain` 确认输入目录属于某个已初始化的 Git 仓库。
- **隔离任务工作区创建**：为每个任务在共享的 worktree 根目录下创建一个独立分支、独立工作目录的任务 workspace，用于限制单个 Agent 对主仓库的写入影响。

该类对外只暴露少数异步方法，不持有持久状态（除了构造函数注入的 `_worktreeRoot`），也不直接操作 `DockTask` 或 `AgentOrchestrator`；所有失败结果统一通过 `WorkspaceCreationResult`、`WorkspaceMergeResult` 等纯记录类型返回，适合单元测试和上层调度逻辑使用。

## 项目结构

与 worktree 创建相关的主要代码集中在 `src/AgentDock.Core` 中；测试代码位于 `tests/AgentDock.Tests`。

```mermaid
graph TB
    Tests["测试程序集<br/>tests/AgentDock.Tests"]
    Core["核心服务程序集<br/>src/AgentDock.Core"]

    Subscriptions["AgentOrchestrator.cs<br/>任务派发与合并"]
    Manager["WorkspaceManager.cs<br/>仓库发现与 worktree 创建"]
    TaskModel["DockTask.cs<br/>任务元数据"]
    Policy["CompletionPolicy.cs<br/>完成判定策略"]

    Tests --> Subscriptions
    Subscriptions --> Manager
    Subscriptions --> TaskModel
    Subscriptions --> Policy
    Subscriptions -. 构造注入 .-> Manager
```

**图表来源** 
- [AgentOrchestrator.cs:1-40](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L40)
- [WorkspaceManager.cs:1-20](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L20)

**章节来源**
- [WorkspaceManager.cs:1-261](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L261)
- [AgentOrchestrator.cs:1-40](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L40)

## 核心组件

| 成员 | 类型 | 职责 |
|---|---|---|
| `_worktreeRoot` | 私有字符串字段 | worktree 共享根目录，由构造函数决定 |
| `WorkspaceManager(string? worktreeRoot)` | 构造函数 | 解析 null 回退路径或接受宿主注入目录 |
| `CreateWorktreeAsync` | 公共异步方法 | 查找仓库、检查冲突、创建 `agentdock/{taskId}` worktree |
| `MergeWorktreeAsync` | 公共异步方法 | 提交 worktree 变更并尝试非快进合并到主仓库 |
| `CommitChangesAsync` | 公共异步方法 | 只在 worktree 下暂存并提交更改 |
| `HasChangesAsync` | 公共重载方法 | 判断 worktree 相对于其分支 HEAD 是否包含变更 |
| `FindRepositoryRootAsync` | 公共异步方法 | 规范化路径、检查存在性、通过 `git worktree list` 找到主仓库 |
| `Sanitize` | 私有静态方法 | 把非法 Windows 文件名字符替换为下划线 |
| `RunGitAsync` | 私有静态方法 | 以进程方式调用 `git`，返回退出码与标准输出 |
| `RunShellAsync` | 私有静态方法 | 在指定工作目录内启动 `cmd.exe /c ...` |
| `HasChangesCoreAsync` | 私有静态方法 | 比较主工作区 HEAD 与分支 HEAD 的差异 |

`CreateWorktreeAsync` 的返回值类型为 `WorkspaceCreationResult`，其中 `Success` 表示 worktree 是否真正可用；当 `Success` 为 false 时，`Error` 承载具体错误信息，而 `WorkspacePath` 仍可能指向已被部分创建或尚未创建的目录，因此调用方不应假定非成功等于“没有残留文件”。

**章节来源**
- [WorkspaceManager.cs:1-62](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L62)
- [WorkspaceManager.cs:205-261](file://src/AgentDock.Core/WorkspaceManager.cs#L205-L261)

## 架构总览

`WorkspaceManager` 处于“调用方 — Git 进程”之间。`AgentOrchestrator` 在派发阶段调用它创建工作区，并把返回的 `BranchName`、`WorkspacePath` 保存进新 `DockTask`；最终合并阶段再把这些路径作为参数传回 `WorkspaceManager`。

```mermaid
sequenceDiagram
    participant Caller as "调用方"
    participant Orchestrator as "AgentOrchestrator"
    participant Manager as "WorkspaceManager"
    participant Git as "git 子进程"

    Caller->>Orchestrator: "SubmitTaskAsync(request)"
    Orchestrator->>Manager: "CreateWorktreeAsync(repositoryPath, taskId)"
    Manager->>Manager: "FindRepositoryRootAsync(repositoryPath)"
    Manager->>Git: "worktree list --porcelain"
    Git-->>Manager: "ExitCode + StandardOutput"
    Manager->>Manager: "Sanitize(taskId)"
    Manager->>Manager: "Directory.Exists(workspacePath)"
    alt "工作区不存在"
        Manager->>Manager: "Directory.CreateDirectory(_worktreeRoot)"
        Manager->>Git: "worktree add -b agentdock/safeTaskId workspacePath HEAD"
        Git-->>Manager: "ExitCode + StandardError"
        Manager-->>Orchestrator: "WorkspaceCreationResult"
        Orchestrator-->>Caller: "DockTask(含 BranchName、WorkspacePath)"
    else "工作区已存在"
        Manager-->>Orchestrator: "Success=false，Error=任务工作区已存在。"
        Orchestrator-->>Caller: "抛出 InvalidOperationException"
    end
```

**图表来源** 
- [AgentOrchestrator.cs:43-70](file://src/AgentDock.Core/AgentOrchestrator.cs#L43-L70)
- [WorkspaceManager.cs:20-62](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L62)

## 详细组件分析

### 构造函数与工作目录回退机制

构造函数接受可空的 `worktreeRoot` 参数。若宿主调用时为 `null`，框架会构建以下默认路径：

1. 调用 `Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)` 取得当前用户的本地应用数据目录；
2. 拼接 `"AgentDock"` 子目录；
3. 再拼接 `"worktrees"`，形成用户级隔离的工作树根；
4. 存入 `_worktreeRoot`，供后续 `CreateWorktreeAsync` 使用。

这种设计的优点在于：应用程序默认不会污染任意用户的主项目目录，而是落在操作系统指定的应用数据目录中。更重要的是，它让测试能够显式注入一个临时目录，避免跨测试干扰。

典型的两种用法如下：

| 用法 | 说明 |
|---|---|
| `new WorkspaceManager()` | 回退到 `%LOCALAPPDATA%\AgentDock\worktrees` |
| `new WorkspaceManager(Path.Combine(root, "worktrees"))` | 由测试或宿主把 worktree 根放在仓库同级，便于一次性清理 |

`CreateWorktreeAsync` 内部会在确定目标路径之前先执行 `Directory.CreateDirectory(_worktreeRoot)`。这意味着即使传入路径不存在，只要当前进程对该盘符具备写权限，方法仍会继续创建工作区；只有真正的磁盘不可写或权限受限才会转为异常。

**章节来源**
- [WorkspaceManager.cs:12-18](file://src/AgentDock.Core/WorkspaceManager.cs#L12-L18)
- [WorkspaceManager.cs:29-45](file://src/AgentDock.Core/WorkspaceManager.cs#L29-L45)

### 仓库发现流程

`FindRepositoryRootAsync(path, cancellationToken)` 按以下顺序执行：

1. 对输入调用 `Path.GetFullPath(path)`，消除相对路径、多余分隔符以及空名称段；
2. 检查该完整路径是否为已有目录，不存在则抛出 `DirectoryNotFoundException`；
3. 在完整路径所指向的目录上执行 `git worktree list --porcelain`；
4. 若 `git` 返回非零退出码，抛出 `InvalidOperationException`，消息内容为 `StandardError` 去空白后的文本；
5. 从输出中挑选第一个以 `worktree ` 开头的行；
6. 若找不到这样的行，说明当前目录不是 `git worktree` 管理下的主工作区，抛出 `InvalidOperationException("无法确定 Git 主工作区。")`；
7. 去掉前缀后返回主仓库的真实绝对路径。

```mermaid
flowchart TD
    Start(["FindRepositoryRootAsync 入口"]) --> Normalize["Path.GetFullPath 规范化路径"]
    Normalize --> Exists{"目录是否存在？"}
    Exists -->|"否"| ThrowDir["抛出 DirectoryNotFoundException"]
    Exists -->|"是"| RunList["执行 git worktree list --porcelain"]
    RunList --> ExitOk{"git 退出码为零？"}
    ExitOk -->|"否"| ThrowInvalid["抛出 InvalidOperationException"]
    ExitOk -->|"是"| FindLine["查找首行 worktree 前缀"]
    FindLine --> LineFound{"找到有效行？"}
    LineFound -->|"否"| ThrowNoMain["抛出 InvalidOperationException：无法确定 Git 主工作区"]
    LineFound -->|"是"| ReturnRoot["返回主仓库绝对路径"]
```

**图表来源** 
- [WorkspaceManager.cs:154-181](file://src/AgentDock.Core/WorkspaceManager.cs#L154-L181)

需要注意：该方法在 Git 工具链不可用时会进入正常异常分支，而非优雅降级。由于整个实现使用 `ProcessStartInfo` 直接以可执行文件名 `git` 启动进程，如果 `PATH` 未配置正确，底层进程启动即失败；此时异常会被外部 try/catch 捕获，并最终变成 `ex.Message`。

### worktree 创建步骤

`CreateWorktreeAsync(repositoryPath, taskId, cancellationToken)` 是仓库发现与 worktree 创建的总控点。

| 步骤 | 行为 | 失败表现 |
|---|---|---|
| 仓库发现 | 调用 `FindRepositoryRootAsync` | 抛 `DirectoryNotFoundException` 或 `InvalidOperationException` |
| 名称清洗 | 调用 `Sanitize(taskId)` | 不抛异常，仅替换非法字符 |
| 路径合成 | `Path.Combine(_worktreeRoot, safeTaskId)` | 合成结果由操作系统命名规则约束 |
| 分支名 | 固定为 `agentdock/{safeTaskId}` | 分支名随 taskId 变化 |
| 存在性检查 | `Directory.Exists(workspacePath)` | 返回 `Success = false`、`Error = "任务工作区已存在。"` |
| 根目录补齐 | `Directory.CreateDirectory(_worktreeRoot)` | 目录已存在时静默通过 |
| 执行 worktree add | 在 `repositoryRoot` 中执行 `git worktree add -b <branchName> <workspacePath> HEAD` | 非零退出码返回 `StandardError.Trim()` |
| 其他异常 | catch 块 | `Success = false`，`Error = ex.Message` |

`Sanitize` 的实现并不理解文件系统语义，只是逐字符扫描 `Path.GetInvalidFileNameChars()` 的结果，凡是命中就替换成下划线。这个设计对 Windows 特别友好：反斜杠、冒号、双引号、小于号、大于号、竖线等保留字符都被安全转义，同时不会删除正常的中文、字母和数字。

```mermaid
flowchart TD
    Entry(["CreateWorktreeAsync 入口"]) --> Root["FindRepositoryRootAsync(repositoryPath)"]
    Root --> Safe["Sanitize(taskId)"]
    Safe --> Build["组合 _worktreeRoot/sanitized/taskId"]
    Build --> Branch["branchName = agentdock/safeTaskId"]
    Branch --> Exists{"目录存在？"}
    Exists -->|"是"| Already["返回 Success=false<br/>Error=任务工作区已存在。"]
    Exists -->|"否"| MkRoot["Directory.CreateDirectory(_worktreeRoot)"]
    MkRoot --> Add["RunGitAsync root<br/>git worktree add -b branchName workspacePath HEAD"]
    Add --> CodeZero{"ExitCode == 0？"}
    CodeZero -->|"是"| Success["返回 Success=true"]
    CodeZero -->|"否"| Error["返回 StandardError"]
    Add --> AnyErr["非退出码异常"]
    AnyErr --> Catch["返回 ex.Message"]
```

**图表来源** 
- [WorkspaceManager.cs:20-62](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L62)
- [WorkspaceManager.cs:205-233](file://src/AgentDock.Core/WorkspaceManager.cs#L205-L233)

#### 重要约定：不修改 DockTask

`CreateWorktreeAsync` 是一个纯粹的“基础设施方法”，它返回的是结果记录，而不是对象引用。它**不会**更新任何由 `AgentOrchestrator` 持有的 `DockTask`，也不会向 `AgentHub` 发送事件。这意味着：

- 返回 `Success = true` 只代表 worktree 已成功创建，不代表任务已进入任何状态；
- `BranchName` 和 `WorkspacePath` 必须由调用方显式写入任务；
- `AgentOrchestrator.SubmitTaskAsync` 正是这样做的：它先检查工作区是否成功，成功才用 `new DockTask(...)` 把这两个值传入 `AgentHub.CreateTask`，随后才异步派发任务。

这一划分降低了耦合面，也使 `CreateWorktreeAsync` 可以在不受 Hub 生命周期约束的情况下进行单元测试。

**章节来源**
- [WorkspaceManager.cs:20-62](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L62)
- [AgentOrchestrator.cs:43-70](file://src/AgentDock.Core/AgentOrchestrator.cs#L43-L70)

### 失败残留目录的清理思路

当前实现在 `git worktree add` 之前的检查发生在创建目录之后。也就是说：

- `_worktreeRoot` 会在每次非冲突调用中被确保存在；
- 若 `git worktree add` 因磁盘空间不足、只读分区、权限不足或仓库无 HEAD 而在中途失败，Windows 上仍可能留下已被初始化的 `.git` 文件或半初始化目录；
- `Directory.Exists(workspacePath)` 已经无法区分“干净存在”和“损坏残留”，因此再次提交相同 `taskId` 会直接走到“任务工作区已存在”分支，而不是重试修复。

推荐的处理策略如下：

| 场景 | 建议处理方式 |
|---|---|
| `Success = false` 且 `WorkspacePath` 不为空 | 在调用方判断目录是否存在，再决定是否删除 |
| `Exists(workspacePath) && !Directory.Exists(Path.Combine(workspacePath, ".git"))` | 视为孤儿目录，可安全删除 |
| `git worktree remove` 可用环境 | 优先通过 Git 解除 worktree 绑定后再删目录 |
| 只读分区 | 不要强制删除，应直接向调用层报错并保留诊断信息 |
| `taskId` 重复提交 | 保持现有“已存在”错误语义，让上层选择丢弃、重试不同 `taskId` 或报告业务冲突 |

一个更健壮的上层封装可以先读取 `Directory.GetFiles(workspacePath)`，仅在目录为空或明显为无效残留时清理，然后重新尝试一次 `CreateWorktreeAsync`。注意必须同步考虑同一进程内的并发风险，避免两个线程同时判定“目录为空”后发生重建竞态。

### API 与 AgentOrchestrator 各阶段的衔接

| 阶段 | 参与对象 | 相关行为 |
|---|---|---|
| 注册 | `AgentOrchestrator.RegisterAdapter` | 建立 agent 索引，不接触 `WorkspaceManager` |
| 提交 | `SubmitTaskAsync` | 生成 guid 型 `taskId`，调用 `CreateWorktreeAsync`，成功后构造 `DockTask` |
| 委派 | `DelegateTaskAsync` | 复用父任务仓库，同样创建独立 worktree |
| 派发 | `RunTaskAsync` | 把 `WorkspacePath`、`BranchName` 放入 `AgentExecutionContext` |
| Agent 执行 | `IAgentAdapter.ExecuteAsync` | 使用注入的上下文工作目录和分支名，不改主工作区 |
| 完成判定 | `TaskHasChangesAsync` + `CompletionPolicy.Evaluate` | 默认模式探测真实文件变更 |
| 合并 | `MergeWorktreeAsync` | 提交 worktree 变更后以 `--no-ff` 合并回主仓库 |
| 子任务汇聚 | `MergeCompletedChildrenAsync` | 按时间序依次 commit 并合并至父 task 的 workspace |

```mermaid
classDiagram
    class WorkspaceManager {
        -string _worktreeRoot
        +CreateWorktreeAsync(repositoryPath, taskId, token) WorkspaceCreationResult
        +MergeWorktreeAsync(repositoryPath, workspacePath, branchName, taskId, testCommand, token) WorkspaceMergeResult
        +CommitChangesAsync(workspacePath, taskId, token) WorkspaceMergeResult
        +FindRepositoryRootAsync(path, token) string
        -Sanitize(value) string
        -RunGitAsync(workdir, token, args) (int, string, string)
        -RunShellAsync(workdir, command, token) (int, string, string)
    }

    class AgentOrchestrator {
        -AgentHub _hub
        -WorkspaceManager _workspaces
        -ILogger~AgentOrchestrator~ _logger
        +RegisterAdapter(adapter) void
        +SubmitTaskAsync(request, token) DockTask
        +DelegateTaskAsync(request, token) DockTask
        -RunTaskAsync(task) Task
    }

    class DockTask {
        +string Id
        +string RepositoryPath
        +string WorkspacePath
        +string BranchName
        +CompletionMode CompletionMode
        +bool AllowNoChanges
    }

    class CompletionPolicy {
        +Evaluate(mode, summary, hasChanges, allowNoChanges) CompletionOutcome
    }

    AgentOrchestrator --> WorkspaceManager : "创建工作区并合并"
    AgentOrchestrator --> DockTask : "创建与上报"
    AgentOrchestrator --> CompletionPolicy : "完成判定"
    WorkspaceManager ..> DockTask : "间接通过上下文路径协作"
```

**图表来源** 
- [WorkspaceManager.cs:1-181](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L181)
- [AgentOrchestrator.cs:1-110](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L110)
- [DockTask.cs:1-98](file://src/AgentDock.Core/DockTask.cs#L1-L98)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)

**章节来源**
- [AgentOrchestrator.cs:43-70](file://src/AgentDock.Core/AgentOrchestrator.cs#L43-L70)
- [AgentOrchestrator.cs:282-360](file://src/AgentDock.Core/AgentOrchestrator.cs#L282-L360)
- [AgentOrchestrator.cs:495-560](file://src/AgentDock.Core/AgentOrchestrator.cs#L495-L560)

### 已完成任务的合并阶段

当 Agent 以正常方式结束并提供总结时，`AgentOrchestrator.RunTaskAsync` 会根据 `DockTask.CompletionMode` 决定是否检测变更，再通过 `CompletionPolicy.Evaluate` 得到完成结果。只有 `FileChanges` 模式会在需要时调用 `HasChangesAsync`。

若任务仍有文件变更，合并阶段会调用 `MergeWorktreeAsync`，其行为包括：

1. 检查目标仓库是否有未提交修改；
2. 调用内部变更检测算法；
3. 若提供 `testCommand`，先在 workspace 内执行 Shell 命令；
4. 把有差异的文件全部暂存并提交，提交信息中包含 `AgentDock: complete task {taskId}`；
5. 在主仓库执行 `git merge --no-ff -m "AgentDock: merge task {taskId}"`；
6. 根据 `CONFLICT` 关键词判断是否产生合并冲突。

```mermaid
sequenceDiagram
    participant Orchestrator as "AgentOrchestrator"
    participant Manager as "WorkspaceManager"
    participant Git as "git 子进程"

    Orchestrator->>Manager: "HasChangesAsync(repositoryPath, WorkspacePath)"
    Manager->>Git: "status --porcelain"
    Git-->>Manager: "未提交的变更"
    Orchestrator->>Manager: "MergeWorktreeAsync(...)"
    Manager->>Git: "status --porcelain on target"
    Manager->>Manager: "HasChangesCoreAsync"
    Manager->>Git: "commit -m AgentDock: complete task"
    Manager->>Git: "merge --no-ff agentdock/safeTaskId"
    Git-->>Manager: "合并结果或冲突信息"
    Manager-->>Orchestrator: "WorkspaceMergeResult"
```

**图表来源** 
- [WorkspaceManager.cs:63-116](file://src/AgentDock.Core/WorkspaceManager.cs#L63-L116)
- [WorkspaceManager.cs:181-204](file://src/AgentDock.Core/WorkspaceManager.cs#L181-L204)
- [AgentOrchestrator.cs:495-560](file://src/AgentDock.Core/AgentOrchestrator.cs#L495-L560)

## 依赖关系分析

```mermaid
graph LR
    Git["系统 git 命令行<br/>PATH 环境变量"]
    FS["操作系统文件系统<br/>LocalApplicationData 与指定根"]
    WSM["WorkspaceManager"]
    AO["AgentOrchestrator"]
    DH["AgentHub"]
    DP["DockTask 模型"]
    CP["CompletionPolicy"]

    WSM --> Git
    WSM --> FS
    AO --> WSM
    AO --> DH
    AO --> DP
    AO --> CP
    CP --> DP
```

**图表来源** 
- [WorkspaceManager.cs:12-233](file://src/AgentDock.Core/WorkspaceManager.cs#L12-L233)
- [AgentOrchestrator.cs:1-110](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L110)

### 依赖要点

| 依赖 | 行为 |
|---|---|
| `System.Diagnostics.ProcessStartInfo` | 直接启动 `git` 和 `cmd.exe` |
| `System.IO.Path` | 规范化路径与拼接目录 |
| `System.IO.Directory` | 检查及创建 worktree 根 |
| `System.Environment` | 提供 LocalApplicationData 默认位置 |
| `System.Threading.CancellationToken` | 传递取消信号给 git 输出读取过程 |
| `AgentHub` | 由调用方构造并注入，不在 `WorkspaceManager` 中访问 |
| `git` 可执行文件 | 不在进程列表中维护，每次调用都重新启动进程 |

该设计的一个显著特点是 `RunGitAsync` 使用静态函数包装 `Process.StartInfo`，并每次都创建新的进程对象。好处是隔离性好；代价是每个 Git 命令都会触发进程创建开销。由于 worktree 创建和合并都是低频操作，整体开销可控，但如果未来扩展为高频批量化命令，应考虑连接池或单次 git CLI 会话。

**章节来源**
- [WorkspaceManager.cs:212-261](file://src/AgentDock.Core/WorkspaceManager.cs#L212-L261)

## 性能与行为特性

`CreateWorktreeAsync` 的时间复杂度受文件系统、Git 版本和存储介质影响，但主要开销来自两次 `git` 子进程调用：

1. `git worktree list --porcelain`：快速枚举 worktree；
2. `git worktree add -b branchName workspacePath HEAD`：复制 Git 引用并完成初始 checkout。

对于大多数仓库，这两个命令应在毫秒到秒级范围内完成；真正的瓶颈通常出现在大仓库首次 clone 工作树、磁盘严重拥塞或防病毒软件扫描 `.git` 对象目录时。

`Sanitize` 是纯函数，时间复杂度为 O(n)，其中 n 是 `taskId` 长度。对常规 guid 字符串而言耗时可忽略；对超长字符串而言，它是线性扫描，不会产生额外分配峰值以外的复杂内存结构。

工作区存在性检查采用一次 `Directory.Exists`。该方法不会遍历目录内容，因此在只读挂载点上失败表现为异常，而不是静默返回 false。

## 故障排查指南

| 症状 | 最可能的原因 | 处理方法 |
|---|---|---|
| `DirectoryNotFoundException` | `repositoryPath` 不是已有目录 | 检查 `SubmitTaskRequest.RepositoryPath` 是否为已初始化仓库 |
| `InvalidOperationException`：无法确定 Git 主工作区 | 输入目录没有 `worktree` 条目 | 先用 `git init`，再用 `git worktree add` 初始化 |
| `InvalidOperationException`：Unknown subcommand 或其他 `git` 错误 | `git` 未在 PATH | 安装 Git 或将 Git bin 目录加入系统环境变量 |
| `InvalidOperationException`：无法启动 git | `Process.Start` 失败 | 检查工作目录权限、工作路径是否可访问 |
| 返回 `Error` 为 `git` 标准错误 | `git worktree add` 退出码非零 | 查看错误消息中的实际原因 |
| `Error` 为“任务工作区已存在。” | 同一 `taskId` 被重复提交 | 改用新的 `taskId`，或在调用方清理残留工作区 |
| 中文 `taskId` 导致命名失败 | 某些文件系统或 Git 拒绝特殊 Unicode | 让 `Sanitize` 转义非法字符；必要时在上层也做业务校验 |
| 长 `taskId` 被截断 | 操作系统路径长度限制 | 缩短标识符或使用哈希方案 |
| 磁盘空间不足 | worktree 初始化未完成 | 检查剩余空间，并在收到失败后清理部分目录 |
| 只读磁盘 | 无法创建 `_worktreeRoot` 或 `.git` | 切换可写目录，不要把 worktree 根放在只读卷 |
| 重复提交未报错 | `taskId` 未保证全局唯一 | 始终通过 `AgentOrchestrator` 生成 guid，或在外层加唯一约束 |
| 工作区残留 `.git` 但未列出 | `git worktree add` 中断 | 先尝试 `git worktree remove`，失败后用安全检查删除目录 |

### 关于“git 未初始化”的具体表现

`FindRepositoryRootAsync` 首先检查目录存在，然后才执行 `git worktree list --porcelain`。若目录存在但没有 `.git`，Git 通常会返回非零退出码；此时该方法抛出 `InvalidOperationException`，并由外层 try/catch 包裹。在 `CreateWorktreeAsync` 中，这条异常会被 catch 转换成一个 `WorkspaceCreationResult(Success = false, Error = ex.Message)`，因此上层拿不到原异常对象，只能看到格式化后的消息。

这表示：**不能把“错误”当作普通业务分支条件**。如果希望上层精确区分“目录不存在”“不是 Git 仓库”“git 缺失”“磁盘不可写”，应在使用处捕获原始异常，或者把 `WorkspaceCreationResult` 中的错误类别进一步结构化。

**章节来源**
- [WorkspaceManager.cs:20-62](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L62)
- [WorkspaceManager.cs:154-181](file://src/AgentDock.Core/WorkspaceManager.cs#L154-L181)
- [WorkspaceManager.cs:212-233](file://src/AgentDock.Core/WorkspaceManager.cs#L212-L233)

## 结论

`WorkspaceManager` 把“哪个仓库是主工作区”和“如何在隔离工作区中提交任务”这两种常见需求收敛到一个清晰接口中。它以 Git 命令为边界，以记录对象为契约，既不污染任务模型，也不侵入 Hub 调度流程。

其最关键的三个约定是：

1. 仓库根由 Git 声明，不由路径猜测；
2. 任务工作区以 `agentdock/{safeTaskId}` 为固定分支名，落在注入或默认回退的 `_worktreeRoot` 之下；
3. 失败时尽量返回结构化结果，但对非退出码异常统一捕获为 `ex.Message`。

对于生产使用，建议调用方至少补充三件事：保证 `taskId` 全局唯一、在 `Success = false` 时清理半初始化工作区、并在日志中保留 `workspacePath` 和 `branchName` 以便定位失败残留。

## 附录：最小运行示例

以下描述可在 `tests/AgentDock.Tests` 中实现为一个端到端单元测试：

1. 使用测试助手创建临时 Git 仓库。当前测试代码中的 `TestGitRepository.Create` 会在临时目录中执行 `git init`、设置用户邮箱与用户名、写入 `README.md`、暂存并提交初始提交，最后返回仓库路径。
2. 构造 `WorkspaceManager`，将 worktree 根设为 `Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "worktrees-" + Guid)`，使其随测试运行结束被清理。
3. 生成任务标识。可复用 `AgentOrchestrator` 的 guid 生成方式 `Guid.NewGuid().ToString("N")`，也可直接使用固定简短标识。
4. 调用 `CreateWorktreeAsync(request.RepositoryPath, taskId)`，并使用 `Assert.True(result.Success)`。
5. 校验 `result.BranchName` 形如 `agentdock/<taskId>`，其中 `<taskId>` 是 `Sanitize` 后的安全标识。
6. 校验 `result.WorkspacePath` 以 `_worktreeRoot` 开头，并且位于同一文件系统层级。
7. 第二次以相同 `taskId` 调用，期望得到 `Success = false` 且 `Error` 等于“任务工作区已存在。”
8. 验证 `_worktreeRoot` 下恰好有一个带 `.git` 的任务工作区目录，并且 `git worktree list` 能列出该分支。

### 极端输入的预期行为

| 输入 | 预期行为 |
|---|---|
| 超长 `taskId` | 非法字符被替换；超出 OS 路径长度时，由 `Directory.CreateDirectory` 或 `git worktree add` 报错 |
| 含中文 `taskId` | 中文合法时被保留；若 Git 或文件系统拒绝，失败信息来自 `StandardError` 或 `ex.Message` |
| 含冒号的 Windows 非法字符 | 被 `Sanitize` 转为下划线，分支名变为 `agentdock/{safeTaskId}` |
| 只读磁盘 | `CreateDirectory` 或 `git worktree add` 抛出异常，最终成为 `ex.Message` |
| 磁盘空间不足 | `git worktree add` 退出码非零，返回对应 `StandardError` |
| `git` 不在 `PATH` | 进程启动失败并被捕获，返回 `ex.Message` |
| 输入目录不是仓库 | 抛 `InvalidOperationException`，最终成为 `ex.Message` |
| 输入目录不存在 | 抛 `DirectoryNotFoundException`，最终成为 `ex.Message` |

`CompletionMode` 与此 API 的关系是：工作区创建阶段不考虑完成模式；完成模式只在任务结束后由 `AgentOrchestrator` 传给 `CompletionPolicy.Evaluate`，决定是否需要 `HasChangesAsync` 和 `MergeWorktreeAsync`。因此，即使 `CompletionMode` 是 `SummaryOnly`，工作区仍然会被创建；只是合并阶段可能因无变更而跳过合并。

**章节来源**
- [TestGitRepository.cs:1-41](file://tests/AgentDock.Tests/TestGitRepository.cs#L1-L41)
- [CompletionModeTests.cs:115-130](file://tests/AgentDock.Tests/CompletionModeTests.cs#L115-L130)
- [WorkspaceManager.cs:20-62](file://src/AgentDock.Core/WorkspaceManager.cs#L20-L62)
- [WorkspaceManager.cs:205-209](file://src/AgentDock.Core/WorkspaceManager.cs#L205-L209)
- [CompletionPolicy.cs:1-71](file://src/AgentDock.Core/CompletionPolicy.cs#L1-L71)