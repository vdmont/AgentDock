# 变更检测、HEAD 比较与 Git 子进程封装

<cite>
**本文引用的文件**   
- [WorkspaceManager.cs](file://src/AgentDock.Core/WorkspaceManager.cs)
- [RemoteAgentAdapter.cs](file://src/AgentDock.Core/RemoteAgentAdapter.cs)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [AgentRegistration.cs](file://src/AgentDock.Core/AgentRegistration.cs)
- [TestGitRepository.cs](file://tests/AgentDock.Tests/TestGitRepository.cs)
</cite>

## 目录

1. [简介](#简介)
2. [项目结构与核心职责](#项目结构与核心职责)
3. [变更检测方法族](#变更检测方法族)
4. [Git 子进程实现细节](#git-子进程实现细节)
5. [调用示例](#调用示例)
6. [依赖关系分析](#依赖关系分析)
7. [性能考量](#性能考量)
8. [故障排查指南](#故障排查指南)
9. [结论](#结论)

## 简介

`WorkspaceManager` 是 AgentDock 工作区合并流程中的本地 Git 协调者。它负责创建工作区分支、检查工作区提交数、把工作区改动暂存并提交，并以 `--no-ff` 方式合并回目标仓库。其变更检测并非采用差异对比，而是先通过 `git status --porcelain` 判断是否有未暂存更改，再在干净状态下比较主工作区 HEAD 与工作区 HEAD 之间的唯一提交数量。文档重点说明两个 `HasChangesAsync` 重载的语义、`rev-list` 计数策略的适用边界，以及 `RunGitAsync`、`RunShellAsync`、`Sanitize` 等底层实现的资源管理与错误处理约定。

## 项目结构与核心职责

`WorkspaceManager` 位于 `src/AgentDock.Core`，对外暴露任务创建、工作区合并、提交变更、变更检测和根目录反查能力。它与以下组件形成协同关系：

| 组件 | 职责 |
|---|---|
| `WorkspaceManager` | 以工作区和工作树为对象执行 Git 操作、变更检测与自动合并 |
| `RemoteAgentAdapter` | 构造远程任务载荷，并把仓库路径、工作区路径和分支名传递给 Agent 连接器 |
| `RemoteTaskPayload` | 承载 `WorkspacePath`、`BranchName` 等任务上下文字段 |
| `AgentExecutionResult` | 测试场景中表示成功、摘要和错误信息的返回模型 |

```mermaid
graph TB
    Adapter["RemoteAgentAdapter<br/>远程调度入口"] --> Payload["RemoteTaskPayload<br/>任务载荷"]
    Payload --> WorkspaceManager["WorkspaceManager<br/>工作区管理器"]
    WorkspaceManager --> StatusCheck["Git status<br/>--porcelain"]
    WorkspaceManager --> HeadCompare["Git rev-parse HEAD<br/>双端读取"]
    WorkspaceManager --> CountCommits["Git rev-list --count<br/>root..branchHead"]
    WorkspaceManager --> ShellTest["cmd.exe /d /s /c<br/>用户测试命令"]
    WorkspaceManager --> Merge["Git merge<br/>--no-ff"]
```

**图表来源** 
- [RemoteAgentAdapter.cs:140-170](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L140-L170)
- [WorkspaceManager.cs:80-160](file://src/AgentDock.Core/WorkspaceManager.cs#L80-L160)
- [WorkspaceManager.cs:220-261](file://src/AgentDock.Core/WorkspaceManager.cs#L220-L261)

`CreateWorktreeAsync` 会先对传入路径运行 `git worktree list --porcelain`，从输出中解析首个 `worktree` 行作为主仓库；再通过 `git worktree add -b agentdock/任务ID 工作区路径 HEAD` 建立工作区分支。工作区默认建立在应用数据的 `worktrees` 目录下，任务 ID 由 `Sanitize` 清理成合法文件名。

`MergeWorktreeAsync` 是先“检查”再“提交”再“合并”的组合流程：先验证目标仓库无脏工作区，再用变更检测结果决定是否继续，然后可选执行用户提供的 shell 命令，最后把工作区的修改添加、提交并以无快进合并到目标仓库。

**本节来源**
- [WorkspaceManager.cs:10-77](file://src/AgentDock.Core/WorkspaceManager.cs#L10-L77)
- [WorkspaceManager.cs:79-135](file://src/AgentDock.Core/WorkspaceManager.cs#L79-L135)

## 变更检测方法族

### 重载语义差别

| 重载 | 输入 | 内部行为 | 调用方前提 |
|---|---|---|---|
| `HasChangesAsync(string targetRoot, string workspacePath)` | 目标根 + 工作区路径 | 对两者均调用 `Path.GetFullPath`，直接交给 `HasChangesCoreAsync` | 调用方必须知道最终要比较的主仓库绝对路径 |
| `HasChangesAsync(string workspacePath)` | 仅工作区路径 | 先调用 `FindRepositoryRootAsync(workspacePath)` 反查主仓库，再把结果传给 `HasChangesCoreAsync` | 调用方只已知工作区或仓库内某个子目录 |
| `FindRepositoryRootAsync(string path)` | 任意路径 | 校验目录存在后运行 `git worktree list --porcelain` 并取首个工作区路径 | 当前所在 Git 环境必须支持工作区列示 |
| `HasChangesCoreAsync(string repositoryRoot, string workspacePath)` | 目标根 + 工作区路径 | 真正执行变更判定逻辑 | 被前两个重载共用 |

第一个重载适合已经知道主仓库根的调用点，例如 `MergeWorktreeAsync` 已把 `repositoryPath` 标准化为 `targetRoot`，再统一传入核心方法。第二个重载更适合外部脚本或测试只持有工作区路径时的便捷用法：它用工作树列表反查出真实主仓库，避免调用方自行遍历父目录。

### 核心判定流程

`HasChangesCoreAsync` 的核心规则如下：

1. 对工作区运行 `git status --porcelain`；若标准输出非空，说明存在未暂存变更，直接返回有变更。
2. 在主仓库和工作区分别读取 `git rev-parse HEAD`。
3. 任一命令失败即抛出 `InvalidOperationException("无法读取 Git 分支 HEAD。")`。
4. 以 `git rev-list --count <根HEAD>..<分支HEAD>` 统计工作区独有提交数。
5. 只有退出码为 0、能够解析出整数且严格大于 0 时才认为有变更。

```mermaid
flowchart TD
    Start(["开始 HasChangesCoreAsync"]) --> Status["执行 git status --porcelain"]
    Status --> Dirty{"标准输出是否为空？"}
    Dirty -->|否| ReturnDirty["返回有变更"]
    Dirty -->|是| ParseRoot["读取目标仓库 HEAD"]
    ParseRoot --> ParseBranch["读取工作区 HEAD"]
    ParseBranch --> BothValid{"两个 HEAD 都可读取？"}
    BothValid -->|否| ThrowInvalid["抛出无法读取 Git 分支 HEAD 异常"]
    BothValid -->|是| CountUnique["执行 rev-list --count root..branchHead"]
    CountUnique --> IsCountable{"退出码为 0 且可解析为非零整数？"}
    IsCountable -->|否| NoChanges["视为无增量提交"]
    IsCountable -->|是| HasCommit["视为有新提交"]
    ReturnDirty --> End(["结束"])
    ThrowInvalid --> End
    NoChanges --> End
    HasCommit --> End
```

**图表来源** 
- [WorkspaceManager.cs:189-206](file://src/AgentDock.Core/WorkspaceManager.cs#L189-L206)
- [WorkspaceManager.cs:207-209](file://src/AgentDock.Core/WorkspaceManager.cs#L207-L209)

### “新提交计数”不等于“文件内容差异”

该算法的关键语义是：**当未暂存工作区为空时，它以 `rev-list --count` 判定增量，而不是比较工作区和根提交的 diff**。这意味着：

- Agent 如果只在已被上游追踪的文件上做修改，并且没有创建新提交，状态可能被判断为没有新提交。
- 已存在历史分支但尚未新建 `commit` 的修改仍可能触发初始路径；但一旦后续仅编辑旧文件而不提交，就可能表现为“没有增量”。
- `SummaryOnly` 类场景需要额外策略配合，因为汇总结果应基于实际产出，而不能仅依赖新提交计数。

对于只想判断 Agent 是否产出的测试或自动化流程，更稳妥的方式是：先尝试提交工作区修改，再以合并返回记录中的 `Success`、`Summary`、`Error`、`HasConflict` 综合决定下一步。

**本节来源**
- [WorkspaceManager.cs:189-209](file://src/AgentDock.Core/WorkspaceManager.cs#L189-L209)
- [WorkspaceManager.cs:136-188](file://src/AgentDock.Core/WorkspaceManager.cs#L136-L188)
- [AgentModels.cs:101-106](file://src/AgentDock.Core/AgentModels.cs#L101-L106)

## Git 子进程实现细节

### RunGitAsync：统一 Git 启动器

`RunGitAsync` 承担所有 Git 命令的进程启动：

| 配置项 | 值 | 含义 |
|---|---|---|
| 程序名 | `git` | 通过操作系统命令搜索路径查找可执行文件 |
| `WorkingDirectory` | 方法传入目录 | 保证每个命令在指定工作区内执行 |
| `RedirectStandardOutput` | `true` | 单独捕获标准输出 |
| `RedirectStandardError` | `true` | 单独捕获标准错误 |
| `UseShellExecute` | `false` | 使用原生创建进程接口，避免宿主 shell 转义 |
| `CreateNoWindow` | `true` | Windows 上不显示空白控制台窗口 |
| 参数注入 | `ArgumentList.Add(...)` | 逐项追加命令参数 |

进程启动失败会抛出 `InvalidOperationException("无法启动 git。")`；之后同时异步读取 stdout 和 stderr，并等待进程退出。返回值是一个包含退出码、标准输出和标准错误的三元组，供上层根据 `ExitCode` 区分成功、失败与诊断信息。

`RunShellAsync` 使用同样的 `ProcessStartInfo` 风格，但以 `cmd.exe /d /s /c 用户命令` 执行用户提供的 `testCommand`，主要用于合并前的自定义测试。

`Sanitize` 使用 `Path.GetInvalidFileNameChars()` 做黑名单过滤，将非法字符替换为下划线。它是文件系统安全的前置清洗步骤，尤其影响工作区路径生成。

### TestGitRepository：测试侧一致实践

测试辅助类同样使用 `ProcessStartInfo("git")`，关闭壳执行、创建无窗口进程，并重定向 stdout/stderr。它把所有 Git 子进程参数经 `ArgumentList` 追加，退出码非零时抛出 `InvalidOperationException`，并在工作目录中初始化仓库、设置提交者、完成一次初始提交。这可以视作 `WorkspaceManager` 子进程约定的最小参考实现。

**本节来源**
- [WorkspaceManager.cs:220-261](file://src/AgentDock.Core/WorkspaceManager.cs#L220-L261)
- [TestGitRepository.cs:21-41](file://tests/AgentDock.Tests/TestGitRepository.cs#L21-L41)

## 调用示例

### 构建 RemoteTaskPayload 的工作区上下文

`RemoteAgentAdapter.CreatePayload` 会从 `AgentExecutionContext` 读取 `RepositoryPath`、`WorkspacePath` 和 `BranchName`，并写入 `RemoteTaskPayload`。注册适配器时，客户端应确保远程 Agent 能在回调或命令行参数中接收这两个字段：

| 字段 | 类型 | 用途 |
|---|---|---|
| `RepositoryPath` | `string` | 上游主仓库路径，便于远端定位主分支和基线 |
| `WorkspacePath` | `string` | 工作区或产物目录，用于运行变更检测 |
| `BranchName` | `string` | 工作区分支名称，如 `agentdock/任务ID` |
| `AllowNoChanges` | `bool` | 允许没有产生增量的情况 |
| `CompleteUrl` | `Uri` | Agent 主动汇报完成的回调地址 |

### 判断 Agent 产出的推荐方式

在测试或服务侧可按以下顺序组合 API：

1. 先用 `HasChangesAsync(workspacePath)` 快速判断是否存在有效产出。
2. 若不确定是否仅是旧文件修改，可使用 `CommitChangesAsync(workspacePath, taskId)` 显式暂存并提交。
3. 通过 `MergeWorktreeAsync(repositoryPath, workspacePath, branchName, taskId)` 得到 `WorkspaceMergeResult`，并以 `Success`、`Summary`、`Error`、`HasConflict` 做最终决策。

`WorkspaceMergeResult` 的 `Summary` 常见取值包括任务已合并、无变更、DIRTY_WORKTREE、NO_CHANGES 和自动合并失败；`HasConflict` 则标识自动合并阶段出现冲突标记。

### 从 Return 记录读取结果

| 字段 | 意义 |
|---|---|
| `Success` | 整体流程是否成功 |
| `Summary` | 人类可读的结果摘要 |
| `Error` | 失败原因或诊断文本，可为空 |
| `HasConflict` | 仅在自动合并阶段识别出冲突时为 true |

**本节来源**
- [RemoteAgentAdapter.cs:140-170](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L140-L170)
- [AgentRegistration.cs:24-42](file://src/AgentDock.Core/AgentRegistration.cs#L24-L42)
- [WorkspaceManager.cs:79-135](file://src/AgentDock.Core/WorkspaceManager.cs#L79-L135)
- [WorkspaceManager.cs:136-188](file://src/AgentDock.Core/WorkspaceManager.cs#L136-L188)

## 依赖关系分析

```mermaid
classDiagram
    class WorkspaceManager {
        -string _worktreeRoot
        +CreateWorktreeAsync(repositoryPath, taskId, cancellationToken)
        +MergeWorktreeAsync(repositoryPath, workspacePath, branchName, taskId, testCommand, cancellationToken)
        +CommitChangesAsync(workspacePath, taskId, cancellationToken)
        +HasChangesAsync(targetRoot, workspacePath, cancellationToken)
        +HasChangesAsync(workspacePath, cancellationToken)
        +FindRepositoryRootAsync(path, cancellationToken)
        -HasChangesCoreAsync(repositoryRoot, workspacePath, cancellationToken)
        -Sanitize(value) string
        -RunGitAsync(workingDirectory, cancellationToken, arguments)
        -RunShellAsync(workingDirectory, command, cancellationToken)
    }

    class RemoteAgentAdapter {
        -Uri _serviceBaseUri
        +ExecuteAsync(context, cancellationToken)
        -CreatePayload(context)
        -TryDispatchCallbackAsync(payload, cancellationToken)
    }

    class RemoteTaskPayload {
        +string TaskId
        +string RepositoryPath
        +string WorkspacePath
        +string BranchName
        +bool AllowNoChanges
        +Uri CompleteUrl
    }

    class AgentExecutionResult {
        +bool Success
        +string Summary
        +string? Error
    }

    RemoteAgentAdapter --> RemoteTaskPayload : "构造载荷"
    RemoteTaskPayload --> WorkspaceManager : "传递工作区上下文"
    WorkspaceManager --> AgentExecutionResult : "测试返回值约定"
```

**图表来源** 
- [WorkspaceManager.cs:1-20](file://src/AgentDock.Core/WorkspaceManager.cs#L1-L20)
- [RemoteAgentAdapter.cs:1-20](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L1-L20)
- [AgentRegistration.cs:24-42](file://src/AgentDock.Core/AgentRegistration.cs#L24-L42)
- [AgentModels.cs:101-106](file://src/AgentDock.Core/AgentModels.cs#L101-L106)

## 性能考量

- **每次 spawn git 进程的开销。** `HasChangesCoreAsync` 在未暂存为空时会调用两次 `rev-parse HEAD`，再调用一次 `rev-list --count`；而 `MergeWorktreeAsync` 还会依次执行 status、add、commit 和 merge。大量并发子任务会在短时间内多次拉起独立 `git` 进程，带来进程创建、路径解析和锁竞争的额外成本。
- **stdout/stderr 读取与 Wait 的顺序优化。** `RunGitAsync` 与 `RunShellAsync` 都先异步启动 `ReadToEndAsync`，再 `await WaitForExitAsync`。这个顺序可以避免管道缓冲区写满导致子进程阻塞；但在磁盘 IO 延迟较大时，仍建议控制并发度，避免大量 I/O 排队造成超时抖动。
- **批处理优化方向。** 可在高并发场景下减少重复查询，例如缓存短期可见的主仓库 HEAD、按任务分组批量提交，或在同一 Git 生命周期内复用进程池。需要注意的是，Git 本身不支持长连接共享，因此真正的收益来自减少总调用次数、合并命令批次和限制并行度。
- **分支比较的稳定性。** `rev-list --count` 只做唯一提交数判断，计算复杂度与两个引用间的提交拓扑有关，一般较快；但若工作区指向很深的历史分叉，仍应结合合理的超时与取消令牌保护。

**本节来源**
- [WorkspaceManager.cs:189-206](file://src/AgentDock.Core/WorkspaceManager.cs#L189-L206)
- [WorkspaceManager.cs:220-261](file://src/AgentDock.Core/WorkspaceManager.cs#L220-L261)

## 故障排查指南

| 现象 | 可能原因 | 排查与建议 |
|---|---|---|
| `hasChanges` 为 false，但文件内容确实发生变化 | 未暂存状态为空，且 `rev-list` 返回 0 或非整数 | 检查是否只编辑了已有提交中的文件而未创建新提交；必要时改用 `CommitChangesAsync` 显式提交 |
| 报错“无法读取 Git 分支 HEAD。” | `git rev-parse HEAD` 在某个工作区或主仓库失败 | 确认路径对应真实 Git 目录，且 HEAD 引用存在；区分空提交与损坏引用 |
| `rev-list` 不可用或返回非数字 | Git 版本过旧、工作区引用不存在或路径不合法 | 记录 `ExitCode` 与完整标准错误；避免在非 Git 环境中调用 |
| 输出读取与退出竞态 | 进程退出过早或缓冲区不完整 | 保持“先 BeginReadToEnd，再 WaitForExit”的现有顺序，并给并发加限制 |
| 磁盘慢导致长时间阻塞 | 大量并发子进程竞争存储 IO | 控制最大并发、缩短单次 I/O 耗时，或将多个任务合并为较小批 |
| `WorkspaceCreationResult` 报告任务工作区已存在 | 任务 ID 生成的路径已存在 | 更换任务 ID 或使用清理策略，注意 `Sanitize` 会把非法字符转成下划线 |
| `MergeWorktreeResult.Error` 是 `NO_CHANGES` | 变更检测返回无增量 | 结合 `AllowNoChanges` 和业务策略判断是否仍可判定任务成功 |
| `HasConflict` 为 true | 自动合并时检出冲突文本 | 进入人工合并或失败处理分支，不要误判为已完成 |

`RunGitAsync` 和 `RunShellAsync` 抛出的“无法启动 git”“无法启动测试命令”等异常，通常意味着环境 PATH 缺少 Git，或工作目录无效。建议在调用前先确认 `git` 可从系统路径访问，并将完整错误日志纳入任务输出。

**本节来源**
- [WorkspaceManager.cs:136-188](file://src/AgentDock.Core/WorkspaceManager.cs#L136-L188)
- [WorkspaceManager.cs:189-206](file://src/AgentDock.Core/WorkspaceManager.cs#L189-L206)
- [WorkspaceManager.cs:220-261](file://src/AgentDock.Core/WorkspaceManager.cs#L220-L261)

## 结论

`WorkspaceManager.HasChangesAsync` 提供了“已知目标根”和“仅知工作区路径”两种入口，但最终都会收敛到同一核心算法：优先用未暂存工作区判断，否则依靠 `rev-list --count` 比较两个 HEAD 的新增提交数。这种设计简单可靠，却明确表达了自身局限——它衡量的是提交增量，而非文件内容差异。因此在 Agent 只修改了已有上游追踪文件、或者 `SummaryOnly` 场景下，不能把 `HasChangesAsync` 当作唯一的判定依据。

底层 `RunGitAsync` 和 `RunShellAsync` 统一了进程创建、shell 禁用、无窗口模式、参数逐项追加以及标准流并发读取。只要遵循统一的 `ExitCode`、`StandardOutput`、`StandardError` 契约，就可以在不同调用点稳定地处理成功、失败和冲突分支。在高并发场景中，应当重点关注进程创建成本、I/O 阻塞范围和命令次数优化，让变更检测既准确，又不会成为合并管道的瓶颈。