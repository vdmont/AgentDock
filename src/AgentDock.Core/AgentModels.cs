namespace AgentDock.Core;

public enum AgentStatus
{
    Offline,
    Idle,
    Working,
    WaitingForInput,
    AwaitingApproval,
    Completed,
    Error
}

public enum AgentRole
{
    Worker,
    Leader
}

public enum AgentMessageKind
{
    System,
    Task,
    Progress,
    Question,
    Approval,
    Result
}

public sealed record AgentCapabilities(
    bool CanLead = true,
    bool CanCode = true,
    bool CanReview = true,
    bool CanUseTools = true,
    bool SupportsStreaming = true,
    bool SupportsApproval = true);

public sealed record AgentInfo(
    string Id,
    string DisplayName,
    string Kind,
    string AvatarGlyph,
    string AccentHex,
    AgentCapabilities Capabilities,
    string? IconUrl = null,
    bool IsAvailable = true,
    bool CanLaunchOffline = false,
    DateTimeOffset? LastSeenAt = null);

public sealed class AgentState
{
    public string AgentId { get; set; } = string.Empty;
    public AgentStatus Status { get; set; } = AgentStatus.Offline;
    public AgentRole Role { get; set; } = AgentRole.Worker;
    public string? CurrentTaskId { get; set; }
    public string? Activity { get; set; }
    public string? LastResult { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record AgentMessage(
    string Id,
    string FromAgentId,
    string ToAgentId,
    AgentMessageKind Kind,
    string Content,
    DateTimeOffset CreatedAt,
    string? TaskId = null,
    string? CorrelationId = null);

public enum AgentRuntimeEventKind
{
    Started,
    Progress,
    Output,
    Question,
    ApprovalRequired,
    Completed,
    Failed
}

public sealed record AgentRuntimeEvent(
    string AgentId,
    AgentRuntimeEventKind Kind,
    string Text,
    DateTimeOffset CreatedAt,
    string? TaskId = null,
    string? RawOutput = null);

public sealed record AgentExecutionResult(
    bool Success,
    string Summary,
    string? Error = null);
