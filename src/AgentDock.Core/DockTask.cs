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
    string? MergeSummary = null);

public sealed record SubmitTaskRequest(
    string LeaderAgentId,
    string Prompt,
    string RepositoryPath,
    string? Title = null,
    bool AllowNoChanges = false);

public sealed record DelegateTaskRequest(
    string FromAgentId,
    string ToAgentId,
    string Prompt,
    string ParentTaskId,
    string? Title = null,
    bool AllowNoChanges = false);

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
