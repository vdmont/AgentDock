namespace AgentDock.Core;

public enum DockTaskStatus
{
    Queued,
    Running,
    WaitingForInput,
    WaitingForApproval,
    Merging,
    Completed,
    Failed,
    Cancelled,
    NoChanges,
    InvalidCompletion
}

/// <summary>
/// 完成判定模式：校验器只判断"是否满足任务声明的完成语义"，不做内容判断。
/// </summary>
public enum CompletionMode
{
    /// <summary>默认：必须有真实文件变更（或显式 allowNoChanges）。</summary>
    FileChanges,

    /// <summary>只要提交非空总结即可完成，不要求文件变更，也不触发合并。</summary>
    SummaryOnly,

    /// <summary>总结非空后进入 WaitingForApproval，等主 Agent（或用户）确认后才算完成。</summary>
    LeaderConfirmed
}

public sealed record DockTask(
    string Id,
    string Title,
    string Prompt,
    string LeaderAgentId,
    string AssignedAgentId,
    string RepositoryPath,
    string WorkspacePath,
    string BranchName,
    DockTaskStatus Status,
    DateTimeOffset CreatedAt,
    string? ParentTaskId = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    string? Result = null,
    string? Error = null,
    bool AllowNoChanges = false,
    string? RawOutput = null,
    string? MergeSummary = null,
    CompletionMode CompletionMode = CompletionMode.FileChanges,
    string? OutputsJson = null,
    string? SelfCheck = null);

public sealed record SubmitTaskRequest(
    string LeaderAgentId,
    string Prompt,
    string RepositoryPath,
    string? Title = null,
    bool AllowNoChanges = false,
    CompletionMode CompletionMode = CompletionMode.FileChanges,
    string? OutputsJson = null,
    string? SelfCheck = null);

public sealed record DelegateTaskRequest(
    string FromAgentId,
    string ToAgentId,
    string Prompt,
    string ParentTaskId,
    string? Title = null,
    bool AllowNoChanges = false,
    CompletionMode CompletionMode = CompletionMode.FileChanges,
    string? OutputsJson = null,
    string? SelfCheck = null);

public sealed record ApprovalRequest(
    string Id,
    string AgentId,
    string TaskId,
    string Title,
    string Detail,
    DateTimeOffset CreatedAt,
    bool IsResolved = false,
    bool? Approved = null);

public sealed record AgentExecutionContext(
    string TaskId,
    string AgentId,
    string Prompt,
    string RepositoryPath,
    string WorkspacePath,
    string BranchName,
    AgentRole Role,
    string LeaderAgentId,
    string? ParentTaskId,
    Uri McpEndpoint,
    string? CorrelationId = null,
    bool AllowNoChanges = false);
