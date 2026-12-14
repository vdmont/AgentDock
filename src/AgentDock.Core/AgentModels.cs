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

/// <summary>mail.received 事件的类型化载荷（阻塞唤醒用）。</summary>
public sealed record MailReceived(
    string Id,
    string From,
    string To,
    string Subject,
    string CommitSha);

/// <summary>调用链回放的一条记录（谁发起、谁接收、入参/结果摘要、耗时）。</summary>
public sealed record CallLogEntry(
    string Id,
    DateTimeOffset Timestamp,
    string Kind,
    string FromAgent,
    string ToAgent,
    string? RefId,
    string? SummaryIn,
    string? SummaryOut,
    long? DurationMs);
