using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace AgentDock.Core;

public sealed class AgentOrchestrator
{
    private readonly AgentHub _hub;
    private readonly WorkspaceManager _workspaces;
    private readonly ILogger<AgentOrchestrator> _logger;
    private readonly ConcurrentDictionary<string, IAgentAdapter> _adapters = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _mergeLock = new(1, 1);

    public AgentOrchestrator(
        AgentHub hub,
        WorkspaceManager workspaces,
        ILogger<AgentOrchestrator> logger)
    {
        _hub = hub;
        _workspaces = workspaces;
        _logger = logger;
    }

    public void RegisterAdapter(IAgentAdapter adapter) => _adapters[adapter.Info.Id] = adapter;

    public void UnregisterAdapter(string agentId) => _adapters.TryRemove(agentId, out _);

    public async Task RefreshAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        foreach (var adapter in _adapters.Values)
        {
            var available = await adapter.IsAvailableAsync(cancellationToken).ConfigureAwait(false);
            _hub.RegisterAgent(adapter.Info, available);
        }
    }

    public async Task<DockTask> SubmitTaskAsync(SubmitTaskRequest request, CancellationToken cancellationToken = default)
    {
        var agent = RequireAgent(request.LeaderAgentId);
        if (!agent.Capabilities.CanLead)
        {
            throw new InvalidOperationException($"{agent.DisplayName} 当前不具备主 Agent 能力。");
        }

        var taskId = Guid.NewGuid().ToString("N");
        var workspace = await _workspaces.CreateWorktreeAsync(request.RepositoryPath, taskId, cancellationToken)
            .ConfigureAwait(false);
        if (!workspace.Success)
        {
            throw new InvalidOperationException(workspace.Error ?? "无法创建任务工作区。");
        }

        var task = _hub.CreateTask(new DockTask(
            taskId,
            request.Title ?? BuildTitle(request.Prompt),
            request.Prompt,
            agent.Id,
            agent.Id,
            request.RepositoryPath,
            workspace.WorkspacePath,
            workspace.BranchName,
            DockTaskStatus.Queued,
            DateTimeOffset.UtcNow,
            AllowNoChanges: request.AllowNoChanges,
            CompletionMode: request.CompletionMode,
            OutputsJson: request.OutputsJson,
            SelfCheck: request.SelfCheck));

        _hub.SendMessage("user", agent.Id, AgentMessageKind.Task, request.Prompt, task.Id);
        _ = RunTaskAsync(task);
        return task;
    }

    public async Task<DockTask> DelegateTaskAsync(DelegateTaskRequest request, CancellationToken cancellationToken = default)
    {
        var target = RequireAgent(request.ToAgentId);
        var parent = _hub.GetTask(request.ParentTaskId)
            ?? throw new InvalidOperationException("父任务不存在。");

        var taskId = Guid.NewGuid().ToString("N");
        var workspace = await _workspaces.CreateWorktreeAsync(parent.RepositoryPath, taskId, cancellationToken)
            .ConfigureAwait(false);
        if (!workspace.Success)
        {
            throw new InvalidOperationException(workspace.Error ?? "无法创建子任务工作区。");
        }

        var task = _hub.CreateTask(new DockTask(
            taskId,
            request.Title ?? BuildTitle(request.Prompt),
            request.Prompt,
            parent.LeaderAgentId,
            target.Id,
            parent.RepositoryPath,
            workspace.WorkspacePath,
            workspace.BranchName,
            DockTaskStatus.Queued,
            DateTimeOffset.UtcNow,
            parent.Id,
            AllowNoChanges: request.AllowNoChanges,
            CompletionMode: request.CompletionMode,
            OutputsJson: request.OutputsJson,
            SelfCheck: request.SelfCheck));

        _hub.SendMessage(request.FromAgentId, target.Id, AgentMessageKind.Task, request.Prompt, task.Id, parent.Id);
        _ = RunTaskAsync(task);
        return task;
    }

    public async Task<DockTask?> WaitForTaskAsync(string taskId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var task = _hub.GetTask(taskId);
            if (task is null || IsTerminal(task.Status))
            {
                return task;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);
        }
        return _hub.GetTask(taskId);
    }

    public void ReportProgress(string agentId, string taskId, string text)
    {
        var task = RequireAssignedTask(agentId, taskId);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("进展说明不能为空。");
        }
        _hub.SetState(agentId, AgentStatus.Working, text, taskId);
        _hub.SendMessage(agentId, "user", AgentMessageKind.Progress, text, taskId);
    }

    public void RequestInput(string agentId, string taskId, string question)
    {
        var task = RequireAssignedTask(agentId, taskId);
        if (string.IsNullOrWhiteSpace(question))
        {
            throw new InvalidOperationException("问题不能为空。");
        }

        _hub.UpdateTask(task with
        {
            Status = DockTaskStatus.WaitingForInput,
            Error = question
        });
        _hub.SetState(agentId, AgentStatus.WaitingForInput, question, taskId);
        _hub.SendMessage(agentId, "user", AgentMessageKind.Question, question, taskId);
    }

    public void RequestApproval(string agentId, string taskId, string detail)
    {
        var task = RequireAssignedTask(agentId, taskId);
        if (string.IsNullOrWhiteSpace(detail))
        {
            throw new InvalidOperationException("审批说明不能为空。");
        }

        _hub.UpdateTask(task with
        {
            Status = DockTaskStatus.WaitingForApproval,
            Error = detail
        });
        _hub.SetState(agentId, AgentStatus.AwaitingApproval, detail, taskId);
        _hub.SendMessage(agentId, "user", AgentMessageKind.Approval, detail, taskId);
    }

    public DockTask ReportCompletion(
        string agentId,
        string taskId,
        string summary,
        string? outputsJson = null,
        string? selfCheck = null)
    {
        var task = RequireAssignedTask(agentId, taskId);
        if (string.IsNullOrWhiteSpace(summary))
        {
            throw new InvalidOperationException("完成总结不能为空。");
        }
        if (IsTerminal(task.Status))
        {
            throw new InvalidOperationException("任务已经结束，不能重复提交完成结果。");
        }

        // outputsJson / selfCheck 只做记录（dashboard / 回放 / 恢复），不解析、不校验、不参与调度决策。
        _hub.UpdateTask(task with
        {
            Result = summary.Trim(),
            OutputsJson = string.IsNullOrWhiteSpace(outputsJson) ? task.OutputsJson : outputsJson,
            SelfCheck = string.IsNullOrWhiteSpace(selfCheck) ? task.SelfCheck : selfCheck
        });
        var recipient = string.Equals(task.LeaderAgentId, agentId, StringComparison.OrdinalIgnoreCase) ? "user" : task.LeaderAgentId;
        _hub.SendMessage(agentId, recipient, AgentMessageKind.Progress, summary.Trim(), taskId);
        return _hub.GetTask(taskId)!;
    }

    /// <summary>
    /// 主 Agent（或用户）确认 leaderConfirmed 模式的任务完成：把 WaitingForApproval 推进到 Completed。
    /// 若该任务确实产生了文件变更且是根任务，仍复用原有合并路径。
    /// </summary>
    public async Task<DockTask> ConfirmCompletionAsync(
        string confirmerAgentId,
        string taskId,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(confirmerAgentId))
        {
            throw new InvalidOperationException("确认方 Agent ID 不能为空。");
        }

        var task = _hub.GetTask(taskId) ?? throw new InvalidOperationException("任务不存在。");
        if (task.Status != DockTaskStatus.WaitingForApproval)
        {
            throw new InvalidOperationException("只有等待审批/确认的任务才能被确认完成。");
        }

        var summary = task.Result;
        if (string.IsNullOrWhiteSpace(summary))
        {
            throw new InvalidOperationException("任务没有可确认的完成总结。");
        }

        var (hasChanges, probeError) = await TryTaskHasChangesAsync(task).ConfigureAwait(false);
        var message = string.IsNullOrWhiteSpace(note)
            ? $"已确认任务完成：{summary.Trim()}"
            : $"已确认任务完成：{summary.Trim()}{Environment.NewLine}{note.Trim()}";

        if (task.ParentTaskId is null && hasChanges)
        {
            _hub.UpdateTask(task with { Status = DockTaskStatus.Merging, Error = null });
            await MergeTaskAsync(_hub.GetTask(task.Id)!).ConfigureAwait(false);
            var finalized = _hub.GetTask(task.Id)!;
            if (finalized.Status == DockTaskStatus.Completed)
            {
                _hub.CompleteAgent(task.AssignedAgentId, summary);
                _hub.SendMessage(confirmerAgentId, task.AssignedAgentId, AgentMessageKind.Result, message, task.Id);
            }
            else
            {
                _hub.SetState(task.AssignedAgentId, AgentStatus.Error, finalized.Error, task.Id);
                _hub.SendMessage(confirmerAgentId, task.AssignedAgentId, AgentMessageKind.System, finalized.Error ?? "任务合并失败。", task.Id);
            }
            return _hub.GetTask(task.Id)!;
        }

        var completed = _hub.UpdateTask(task with
        {
            Status = DockTaskStatus.Completed,
            Error = null,
            CompletedAt = DateTimeOffset.UtcNow,
            MergeSummary = probeError is null
                ? "主 Agent 已确认完成。"
                : $"主 Agent 已确认完成；未能探测工作区变更，未执行合并：{probeError}"
        });
        _hub.CompleteAgent(task.AssignedAgentId, summary);
        _hub.SendMessage(confirmerAgentId, task.AssignedAgentId, AgentMessageKind.Result, message, task.Id);
        return completed;
    }

    public DockTask ReportFailure(string agentId, string taskId, string error)
    {
        var task = RequireAssignedTask(agentId, taskId);
        if (string.IsNullOrWhiteSpace(error))
        {
            throw new InvalidOperationException("失败原因不能为空。");
        }

        var failed = _hub.UpdateTask(task with
        {
            Status = DockTaskStatus.Failed,
            Error = error.Trim(),
            CompletedAt = DateTimeOffset.UtcNow
        });
        _hub.SetState(agentId, AgentStatus.Error, error.Trim(), taskId);
        _hub.SendMessage(agentId, "user", AgentMessageKind.System, error.Trim(), taskId);
        return failed;
    }

    private async Task RunTaskAsync(DockTask task)
    {
        var output = new List<string>();
        var rawOutput = new List<string>();
        try
        {
            var adapter = RequireAdapter(task.AssignedAgentId);
            var context = new AgentExecutionContext(
                task.Id,
                task.AssignedAgentId,
                BuildAgentPrompt(task),
                task.RepositoryPath,
                task.WorkspacePath,
                task.BranchName,
                task.AssignedAgentId == task.LeaderAgentId ? AgentRole.Leader : AgentRole.Worker,
                task.LeaderAgentId,
                task.ParentTaskId,
                new Uri("http://127.0.0.1:18765/mcp"),
                task.Id,
                task.AllowNoChanges);

            _hub.UpdateTask(task with
            {
                Status = DockTaskStatus.Running,
                StartedAt = DateTimeOffset.UtcNow
            });
            _hub.SetState(task.AssignedAgentId, AgentStatus.Working, task.Title, task.Id, context.Role);

            string? completedSummary = null;
            await foreach (var runtimeEvent in adapter.ExecuteAsync(context).ConfigureAwait(false))
            {
                output.Add(runtimeEvent.Text);
                rawOutput.Add(runtimeEvent.RawOutput ?? runtimeEvent.Text);
                switch (runtimeEvent.Kind)
                {
                    case AgentRuntimeEventKind.Progress:
                        ReportProgress(task.AssignedAgentId, task.Id, runtimeEvent.Text);
                        break;
                    case AgentRuntimeEventKind.Question:
                        RequestInput(task.AssignedAgentId, task.Id, runtimeEvent.Text);
                        break;
                    case AgentRuntimeEventKind.ApprovalRequired:
                        RequestApproval(task.AssignedAgentId, task.Id, runtimeEvent.Text);
                        break;
                    case AgentRuntimeEventKind.Completed:
                        completedSummary = runtimeEvent.Text;
                        break;
                    case AgentRuntimeEventKind.Failed:
                        throw new InvalidOperationException(runtimeEvent.Text);
                }
            }

            var current = _hub.GetTask(task.Id) ?? task;
            if (IsTerminal(current.Status))
            {
                return;
            }

            var summary = !string.IsNullOrWhiteSpace(current.Result) ? current.Result : completedSummary;
            if (string.IsNullOrWhiteSpace(summary))
            {
                var invalid = _hub.UpdateTask(current with
                {
                    Status = DockTaskStatus.InvalidCompletion,
                    Error = "Agent 退出码为 0，但没有提供非空的明确完成结果。",
                    RawOutput = string.Join(Environment.NewLine, rawOutput),
                    CompletedAt = DateTimeOffset.UtcNow
                });
                _hub.SetState(task.AssignedAgentId, AgentStatus.Error, invalid.Error, task.Id);
                _hub.SendMessage(task.AssignedAgentId, "user", AgentMessageKind.System, invalid.Error!, task.Id);
                return;
            }

            // 只有默认的 fileChanges 模式才去探测真实文件变更；summaryOnly / leaderConfirmed 不碰工作区。
            var hasChanges = current.CompletionMode == CompletionMode.FileChanges
                && await TaskHasChangesAsync(current).ConfigureAwait(false);
            var outcome = CompletionPolicy.Evaluate(current.CompletionMode, summary, hasChanges, current.AllowNoChanges);

            if (outcome == CompletionOutcome.NoChanges)
            {
                var noChanges = _hub.UpdateTask(current with
                {
                    Status = DockTaskStatus.NoChanges,
                    Result = summary,
                    Error = "Agent 未产生任何文件变更。如果这是分析或审查任务，请显式设置 allowNoChanges=true。",
                    RawOutput = string.Join(Environment.NewLine, rawOutput),
                    CompletedAt = DateTimeOffset.UtcNow
                });
                _hub.SetState(task.AssignedAgentId, AgentStatus.Error, noChanges.Error, task.Id);
                _hub.SendMessage(task.AssignedAgentId, "user", AgentMessageKind.System, noChanges.Error!, task.Id);
                return;
            }

            if (outcome == CompletionOutcome.AwaitLeaderConfirmation)
            {
                // leaderConfirmed：总结非空只代表"可以提交确认"，不直接算完成。
                var pending = _hub.UpdateTask(current with
                {
                    Status = DockTaskStatus.WaitingForApproval,
                    Result = summary,
                    Error = "等待主 Agent 确认完成。",
                    RawOutput = string.Join(Environment.NewLine, rawOutput)
                });
                _hub.SetState(task.AssignedAgentId, AgentStatus.AwaitingApproval, pending.Error, task.Id);
                _hub.SendMessage(task.AssignedAgentId, task.LeaderAgentId, AgentMessageKind.Approval, summary, task.Id);
                return;
            }

            if (task.ParentTaskId is null && hasChanges)
            {
                var merging = _hub.UpdateTask(current with
                {
                    Status = DockTaskStatus.Merging,
                    Result = summary,
                    RawOutput = string.Join(Environment.NewLine, rawOutput)
                });
                await MergeTaskAsync(merging).ConfigureAwait(false);
                var finalized = _hub.GetTask(task.Id)!;
                if (finalized.Status == DockTaskStatus.Completed)
                {
                    _hub.CompleteAgent(task.AssignedAgentId, summary);
                    _hub.SendMessage(task.AssignedAgentId, task.LeaderAgentId, AgentMessageKind.Result, summary, task.Id);
                }
                else
                {
                    _hub.SetState(task.AssignedAgentId, AgentStatus.Error, finalized.Error, task.Id);
                    _hub.SendMessage(task.AssignedAgentId, "user", AgentMessageKind.System, finalized.Error ?? "任务合并失败。", task.Id);
                }
                return;
            }

            var completed = _hub.UpdateTask(current with
            {
                Status = DockTaskStatus.Completed,
                Result = summary,
                RawOutput = string.Join(Environment.NewLine, rawOutput),
                CompletedAt = DateTimeOffset.UtcNow,
                MergeSummary = current.CompletionMode == CompletionMode.SummaryOnly
                    ? "summaryOnly：总结非空即完成，不要求文件变更。"
                    : task.ParentTaskId is null ? "只读任务，无文件变更。" : null
            });
            _hub.CompleteAgent(task.AssignedAgentId, summary);
            _hub.SendMessage(task.AssignedAgentId, task.LeaderAgentId, AgentMessageKind.Result, summary, task.Id);
        }
        catch (OperationCanceledException)
        {
            var current = _hub.GetTask(task.Id) ?? task;
            _hub.UpdateTask(current with
            {
                Status = DockTaskStatus.Cancelled,
                RawOutput = string.Join(Environment.NewLine, rawOutput),
                CompletedAt = DateTimeOffset.UtcNow
            });
            _hub.SetState(task.AssignedAgentId, AgentStatus.Idle, "已取消", task.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent {AgentId} 执行任务 {TaskId} 失败。", task.AssignedAgentId, task.Id);
            var current = _hub.GetTask(task.Id) ?? task;
            _hub.UpdateTask(current with
            {
                Status = DockTaskStatus.Failed,
                Error = ex.Message,
                RawOutput = string.Join(Environment.NewLine, rawOutput),
                CompletedAt = DateTimeOffset.UtcNow
            });
            _hub.SetState(task.AssignedAgentId, AgentStatus.Error, ex.Message, task.Id);
            _hub.SendMessage(task.AssignedAgentId, "user", AgentMessageKind.System, ex.Message, task.Id);
        }
    }

    private async Task MergeTaskAsync(DockTask task)
    {
        await _mergeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _hub.UpdateTask(_hub.GetTask(task.Id)! with { Status = DockTaskStatus.Merging });
            var rootCommit = await _workspaces.CommitChangesAsync(task.WorkspacePath, task.Id).ConfigureAwait(false);
            if (rootCommit is { Success: false })
            {
                _hub.UpdateTask(_hub.GetTask(task.Id)! with
                {
                    Status = DockTaskStatus.Failed,
                    Error = rootCommit.Error ?? rootCommit.Summary,
                    CompletedAt = DateTimeOffset.UtcNow
                });
                return;
            }

            var childError = await MergeCompletedChildrenAsync(task).ConfigureAwait(false);
            if (childError is not null)
            {
                _hub.UpdateTask(_hub.GetTask(task.Id)! with
                {
                    Status = DockTaskStatus.Failed,
                    Error = childError,
                    CompletedAt = DateTimeOffset.UtcNow
                });
                return;
            }

            var hasChanges = await _workspaces.HasChangesAsync(task.RepositoryPath, task.WorkspacePath).ConfigureAwait(false);
            if (!hasChanges)
            {
                _hub.UpdateTask(_hub.GetTask(task.Id)! with
                {
                    Status = DockTaskStatus.Completed,
                    MergeSummary = "只读任务，无文件变更。",
                    CompletedAt = DateTimeOffset.UtcNow
                });
                return;
            }

            var merge = await _workspaces.MergeWorktreeAsync(
                task.RepositoryPath,
                task.WorkspacePath,
                task.BranchName,
                task.Id).ConfigureAwait(false);
            var current = _hub.GetTask(task.Id)!;
            _hub.UpdateTask(current with
            {
                Status = merge.Success ? DockTaskStatus.Completed : DockTaskStatus.Failed,
                MergeSummary = merge.Summary,
                Error = merge.Error,
                CompletedAt = DateTimeOffset.UtcNow
            });
        }
        finally
        {
            _mergeLock.Release();
        }
    }

    private async Task<string?> MergeCompletedChildrenAsync(DockTask parent)
    {
        var children = _hub.Tasks
            .Where(x => x.ParentTaskId == parent.Id && x.Status == DockTaskStatus.Completed)
            .OrderBy(x => x.CreatedAt)
            .ToArray();
        foreach (var child in children)
        {
            var commit = await _workspaces.CommitChangesAsync(child.WorkspacePath, child.Id).ConfigureAwait(false);
            if (commit is { Success: false })
            {
                return commit.Error ?? commit.Summary;
            }

            var childError = await MergeCompletedChildrenAsync(child).ConfigureAwait(false);
            if (childError is not null)
            {
                return childError;
            }

            if (!await _workspaces.HasChangesAsync(child.WorkspacePath).ConfigureAwait(false))
            {
                continue;
            }

            var merge = await _workspaces.MergeWorktreeAsync(
                parent.WorkspacePath,
                child.WorkspacePath,
                child.BranchName,
                child.Id).ConfigureAwait(false);
            if (!merge.Success)
            {
                return merge.Error ?? merge.Summary;
            }
        }
        return null;
    }

    private async Task<bool> TaskHasChangesAsync(DockTask task)
    {
        if (await _workspaces.HasChangesAsync(task.WorkspacePath).ConfigureAwait(false))
        {
            return true;
        }

        foreach (var child in _hub.Tasks.Where(x => x.ParentTaskId == task.Id))
        {
            if (await TaskHasChangesAsync(child).ConfigureAwait(false))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 确认完成时的"是否需要合并"探测：探测失败不阻断确认（确认本身只是状态推进），
    /// 但会把失败原因写进 MergeSummary，避免静默丢产出。
    /// </summary>
    private async Task<(bool HasChanges, string? ProbeError)> TryTaskHasChangesAsync(DockTask task)
    {
        try
        {
            return (await TaskHasChangesAsync(task).ConfigureAwait(false), null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "确认任务 {TaskId} 时无法探测工作区变更，按无变更处理。", task.Id);
            return (false, ex.Message);
        }
    }

    private IAgentAdapter RequireAdapter(string agentId)
    {
        if (!_adapters.TryGetValue(agentId, out var adapter))
        {
            throw new InvalidOperationException($"Agent 未注册：{agentId}");
        }
        return adapter;
    }

    private AgentInfo RequireAgent(string agentId)
    {
        var adapter = RequireAdapter(agentId);
        if (!adapter.Info.IsAvailable && !adapter.Info.CanLaunchOffline)
        {
            throw new InvalidOperationException($"{adapter.Info.DisplayName} 当前离线，且没有保存可用的启动规格。请先打开一次连接器完成挂载。");
        }
        return adapter.Info;
    }

    private DockTask RequireAssignedTask(string agentId, string taskId)
    {
        var task = _hub.GetTask(taskId) ?? throw new InvalidOperationException("任务不存在。");
        if (!string.Equals(task.AssignedAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Agent 与任务不匹配。");
        }
        return task;
    }

    private static bool IsTerminal(DockTaskStatus status) => status is
        DockTaskStatus.Completed or DockTaskStatus.Failed or DockTaskStatus.Cancelled or DockTaskStatus.NoChanges or DockTaskStatus.InvalidCompletion;

    private static string BuildTitle(string prompt)
    {
        var line = prompt.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "新任务";
        return line.Length <= 48 ? line : line[..48] + "…";
    }

    private static string BuildAgentPrompt(DockTask task)
    {
        var role = task.AssignedAgentId == task.LeaderAgentId ? "主 Agent" : "子 Agent";
        var changeRequirement = task.AllowNoChanges
            ? "本任务允许不修改文件；完成后仍必须给出非空、可验证的总结。"
            : "本任务必须产生可验证的文件变更；如果只是分析或审查，请明确说明并请求以 allowNoChanges=true 重新提交。";
        var completionRequirement = task.CompletionMode switch
        {
            CompletionMode.SummaryOnly => "本任务的完成判定为 summaryOnly：只要求非空、可验证的总结，不要求文件变更。",
            CompletionMode.LeaderConfirmed => "本任务的完成判定为 leaderConfirmed：提交非空总结后进入等待主 Agent 确认，确认通过才算完成。",
            _ => "本任务的完成判定为 fileChanges：必须有真实文件变更，或由任务显式声明 allowNoChanges。"
        };
        return $"""
            你是 AgentDock 中的{role}。
            你的 Agent ID：{task.AssignedAgentId}
            当前任务 ID：{task.Id}
            任务：{task.Prompt}

            你可以使用 MCP 工具与其他 Agent 协作：
            - agentdock_list_agents：查看可用 Agent 和能力。
            - agentdock_delegate：把独立子任务派给其他 Agent。
            - agentdock_wait_task：等待子任务结果。
            - agentdock_report_progress：汇报当前进展。
            - agentdock_complete_task：提交最终结果。
            - agentdock_request_input：需要用户补充信息时调用。

            请只修改当前工作区，不要直接操作主仓库。
            {changeRequirement}
            {completionRequirement}
            完成后给出简洁、可验证的总结。
            """;
    }
}
