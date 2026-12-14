using AgentDock.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentDock.Tests;

/// <summary>
/// 可插拔完成判定（<see cref="CompletionMode"/>）与轻量元数据（outputsJson / selfCheck）测试。
/// 全部走纯函数 / Hub 状态，不依赖真实 git 仓库。
/// </summary>
public sealed class CompletionModeTests
{
    [Fact]
    public void DockTask_DefaultsToFileChanges()
    {
        var task = CreateTask(DockTaskStatus.Queued);

        // 默认值保持现状：不强制迁移到新模式。
        Assert.Equal(CompletionMode.FileChanges, task.CompletionMode);
        Assert.Null(task.OutputsJson);
        Assert.Null(task.SelfCheck);

        // 请求记录（MCP / HTTP 入参）的默认值同样是 FileChanges。
        var submit = new SubmitTaskRequest("leader-1", "prompt", "C:/repo");
        Assert.Equal(CompletionMode.FileChanges, submit.CompletionMode);
        Assert.Null(submit.OutputsJson);
        Assert.Null(submit.SelfCheck);

        var delegated = new DelegateTaskRequest("leader-1", "worker-1", "prompt", "task-parent");
        Assert.Equal(CompletionMode.FileChanges, delegated.CompletionMode);
        Assert.Null(delegated.OutputsJson);
        Assert.Null(delegated.SelfCheck);
    }

    [Fact]
    public void CompletionPolicy_EmptySummaryIsInvalidForEveryMode()
    {
        // 三个模式共同的前置约束：总结为空 → InvalidCompletion。
        Assert.Equal(CompletionOutcome.Invalid, CompletionPolicy.Evaluate(CompletionMode.FileChanges, null, false, false));
        Assert.Equal(CompletionOutcome.Invalid, CompletionPolicy.Evaluate(CompletionMode.FileChanges, "   ", true, true));
        Assert.Equal(CompletionOutcome.Invalid, CompletionPolicy.Evaluate(CompletionMode.SummaryOnly, "", false, false));
        Assert.Equal(CompletionOutcome.Invalid, CompletionPolicy.Evaluate(CompletionMode.LeaderConfirmed, null, true, false));
    }

    [Fact]
    public void CompletionPolicy_LeaderConfirmedAwaitsApprovalInsteadOfCompleting()
    {
        var outcome = CompletionPolicy.Evaluate(
            CompletionMode.LeaderConfirmed,
            "调研完成：已确认三个结论。",
            hasChanges: true,
            allowNoChanges: false);

        // 非空总结不等于完成：必须等主 Agent 确认。
        Assert.Equal(CompletionOutcome.AwaitLeaderConfirmation, outcome);
        Assert.NotEqual(CompletionOutcome.Completed, outcome);
    }

    [Fact]
    public void CompletionPolicy_SummaryOnlyIgnoresFileChanges()
    {
        // 没有任何文件变更也直接满足声明。
        Assert.Equal(CompletionOutcome.Completed, CompletionPolicy.Evaluate(CompletionMode.SummaryOnly, "查资料完成", false, false));

        // allowNoChanges 不是必要条件。
        Assert.Equal(CompletionOutcome.Completed, CompletionPolicy.Evaluate(CompletionMode.SummaryOnly, "查资料完成", false, true));
    }

    [Fact]
    public void CompletionPolicy_FileChangesKeepsExistingBehaviour()
    {
        // 有变更 → 已完成。
        Assert.Equal(CompletionOutcome.Completed, CompletionPolicy.Evaluate(CompletionMode.FileChanges, "改完了", true, false));

        // 无变更且未允许 → NoChanges（现有行为）。
        Assert.Equal(CompletionOutcome.NoChanges, CompletionPolicy.Evaluate(CompletionMode.FileChanges, "只读分析", false, false));

        // 无变更但显式 allowNoChanges → 已完成（现有行为）。
        Assert.Equal(CompletionOutcome.Completed, CompletionPolicy.Evaluate(CompletionMode.FileChanges, "只读分析", false, true));
    }

    [Fact]
    public void CompletionModeParser_IsCaseInsensitiveAndRejectsUnknown()
    {
        // 缺省值。
        Assert.Equal(CompletionMode.FileChanges, CompletionModeParser.Parse(null));
        Assert.Equal(CompletionMode.FileChanges, CompletionModeParser.Parse("   "));

        // 合法值大小写不敏感（camelCase / PascalCase / 全大写 / 首尾空白）。
        Assert.Equal(CompletionMode.FileChanges, CompletionModeParser.Parse("fileChanges"));
        Assert.Equal(CompletionMode.SummaryOnly, CompletionModeParser.Parse("summaryOnly"));
        Assert.Equal(CompletionMode.LeaderConfirmed, CompletionModeParser.Parse("leaderConfirmed"));
        Assert.Equal(CompletionMode.LeaderConfirmed, CompletionModeParser.Parse("  LEADERCONFIRMED  "));

        // 非法值抛明确异常。
        var error = Assert.Throws<InvalidOperationException>(() => CompletionModeParser.Parse("bogus"));
        Assert.Contains("completionMode", error.Message);
    }

    [Fact]
    public async Task ConfirmCompletion_MovesWaitingForApprovalTaskToCompleted()
    {
        var hub = new AgentHub();
        var orchestrator = new AgentOrchestrator(
            hub,
            new WorkspaceManager(Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "worktrees-" + Guid.NewGuid().ToString("N"))),
            NullLogger<AgentOrchestrator>.Instance);

        var task = CreateTask(DockTaskStatus.WaitingForApproval, "调研完成：已确认三个结论。", CompletionMode.LeaderConfirmed);
        hub.CreateTask(task with { Error = "等待主 Agent 确认完成。" });

        var confirmed = await orchestrator.ConfirmCompletionAsync("leader-1", task.Id);

        Assert.Equal(DockTaskStatus.Completed, confirmed.Status);
        Assert.Null(confirmed.Error);
        Assert.Equal(DockTaskStatus.Completed, hub.GetTask(task.Id)!.Status);
        Assert.Equal(AgentStatus.Completed, hub.GetState("worker-1")!.Status);

        // 已完成的任务不能被重复确认。
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ConfirmCompletionAsync("leader-1", task.Id));
    }

    private static DockTask CreateTask(
        DockTaskStatus status,
        string? result = null,
        CompletionMode mode = CompletionMode.FileChanges,
        string? parentTaskId = null)
    {
        return new DockTask(
            "task-" + Guid.NewGuid().ToString("N"),
            "完成判定测试",
            "提示词",
            "leader-1",
            "worker-1",
            "C:/repo",
            Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "worktree-" + Guid.NewGuid().ToString("N")),
            "agentdock/task-test",
            status,
            DateTimeOffset.UtcNow,
            parentTaskId,
            Result: result,
            CompletionMode: mode);
    }
}
