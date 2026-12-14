using System.Collections.Concurrent;
using System.Threading.Channels;

namespace AgentDock.Core;

public sealed record HubEvent(string Type, object Payload);

public sealed class AgentHub
{
    private readonly ConcurrentDictionary<string, AgentInfo> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AgentState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DockTask> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<AgentMessage> _messages = new();
    private readonly Channel<HubEvent> _events = Channel.CreateUnbounded<HubEvent>(new UnboundedChannelOptions
    {
        SingleReader = false,
        AllowSynchronousContinuations = false
    });
    private readonly ConcurrentDictionary<Guid, EventWaiter> _waiters = new();

    private sealed record EventWaiter(Guid Id, string Kind, Func<object?, bool> Match, TaskCompletionSource<HubEvent> Completion);

    /// <summary>
    /// 阻塞等待下一个匹配事件（长轮询/阻塞唤醒的地基）。
    /// 超时返回 null；取消时自动注销等待者。
    /// </summary>
    public ChannelReader<HubEvent> Events => _events.Reader;

    public async Task<HubEvent?> WaitForEventAsync(
        string kind,
        Func<object?, bool> match,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var waiter = new EventWaiter(
            Guid.NewGuid(),
            kind,
            match,
            new TaskCompletionSource<HubEvent>(TaskCreationOptions.RunContinuationsAsynchronously));
        _waiters[waiter.Id] = waiter;
        try
        {
            var completedTask = waiter.Completion.Task;
            var delayTask = Task.Delay(timeout, cancellationToken);
            var finished = await Task.WhenAny(completedTask, delayTask).ConfigureAwait(false);
            return finished == completedTask ? completedTask.Result : null;
        }
        finally
        {
            _waiters.TryRemove(waiter.Id, out _);
        }
    }

    public IReadOnlyCollection<AgentInfo> Agents => _agents.Values.OrderBy(x => x.DisplayName).ToArray();

    public IReadOnlyCollection<AgentState> States => _states.Values.OrderBy(x => x.AgentId).ToArray();

    public IReadOnlyCollection<DockTask> Tasks => _tasks.Values.OrderByDescending(x => x.CreatedAt).ToArray();

    public IReadOnlyCollection<AgentMessage> Messages => _messages.ToArray();

    public void RegisterAgent(AgentInfo agent, bool available = true)
    {
        _agents[agent.Id] = agent with { IsAvailable = available };
        if (_states.TryGetValue(agent.Id, out var state))
        {
            state.Status = available
                ? state.Status == AgentStatus.Offline ? AgentStatus.Idle : state.Status
                : AgentStatus.Offline;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            Publish(new HubEvent("agent.state", state));
        }
        else
        {
            _states[agent.Id] = new AgentState
            {
                AgentId = agent.Id,
                Status = available ? AgentStatus.Idle : AgentStatus.Offline,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }
        Publish(new HubEvent("agent.registered", _agents[agent.Id]));
    }

    public void RemoveAgent(string agentId)
    {
        if (_agents.TryRemove(agentId, out var agent))
        {
            Publish(new HubEvent("agent.unregistered", agent));
        }
        if (_states.TryRemove(agentId, out _))
        {
        }
    }

    public void SetAvailability(string agentId, bool available)
    {
        if (_agents.TryGetValue(agentId, out var agent))
        {
            _agents[agentId] = agent with { IsAvailable = available };
            Publish(new HubEvent("agent.availability", _agents[agentId]));
        }

        if (_states.TryGetValue(agentId, out var state))
        {
            state.Status = available && state.Status == AgentStatus.Offline
                ? AgentStatus.Idle
                : !available ? AgentStatus.Offline : state.Status;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            Publish(new HubEvent("agent.state", state));
        }
    }

    public AgentState? GetState(string agentId) => _states.GetValueOrDefault(agentId);

    public DockTask? GetTask(string taskId) => _tasks.GetValueOrDefault(taskId);

    public void SetState(string agentId, AgentStatus status, string? activity = null, string? taskId = null, AgentRole? role = null)
    {
        var state = _states.GetOrAdd(agentId, id => new AgentState { AgentId = id });
        state.Status = status;
        state.Activity = activity;
        state.UpdatedAt = DateTimeOffset.UtcNow;
        if (taskId != null)
        {
            state.CurrentTaskId = taskId;
        }
        if (role.HasValue)
        {
            state.Role = role.Value;
        }
        Publish(new HubEvent("agent.state", state));
    }

    public void CompleteAgent(string agentId, string result)
    {
        var state = _states.GetOrAdd(agentId, id => new AgentState { AgentId = id });
        state.Status = AgentStatus.Completed;
        state.Activity = "已完成";
        state.LastResult = result;
        state.CurrentTaskId = null;
        state.UpdatedAt = DateTimeOffset.UtcNow;
        Publish(new HubEvent("agent.state", state));
    }

    public DockTask CreateTask(DockTask task)
    {
        _tasks[task.Id] = task;
        Publish(new HubEvent("task.created", task));
        return task;
    }

    public DockTask UpdateTask(DockTask task)
    {
        _tasks[task.Id] = task;
        Publish(new HubEvent("task.updated", task));
        return task;
    }

    public AgentMessage AddMessage(AgentMessage message)
    {
        _messages.Enqueue(message);
        while (_messages.Count > 500)
        {
            _messages.TryDequeue(out _);
        }
        Publish(new HubEvent("message", message));
        return message;
    }

    public AgentMessage SendMessage(
        string fromAgentId,
        string toAgentId,
        AgentMessageKind kind,
        string content,
        string? taskId = null,
        string? correlationId = null)
    {
        return AddMessage(new AgentMessage(
            Guid.NewGuid().ToString("N"),
            fromAgentId,
            toAgentId,
            kind,
            content,
            DateTimeOffset.UtcNow,
            taskId,
            correlationId));
    }

    public void Publish(HubEvent hubEvent)
    {
        _events.Writer.TryWrite(hubEvent);
        DispatchToWaiters(hubEvent);
    }

    private void DispatchToWaiters(HubEvent hubEvent)
    {
        foreach (var waiter in _waiters.Values)
        {
            if (!string.Equals(waiter.Kind, hubEvent.Type, StringComparison.Ordinal))
            {
                continue;
            }
            bool matched;
            try
            {
                matched = waiter.Match(hubEvent.Payload);
            }
            catch
            {
                continue;
            }
            if (matched && _waiters.TryRemove(waiter.Id, out var registration))
            {
                registration.Completion.TrySetResult(hubEvent);
            }
        }
    }
}
