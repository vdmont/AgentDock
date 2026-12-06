using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace AgentDock.Core;

public sealed class RemoteAgentAdapter : IAgentAdapter
{
    private const string CallbackTimeoutMessage = "远程 Agent 在执行超时内没有明确回报完成结果。";
    private readonly AgentInfo _info;
    private readonly Uri? _callbackUri;
    private readonly AgentLaunchSpec? _launchSpec;
    private readonly Uri _serviceBaseUri;
    private readonly HttpClient _http;
    private readonly AgentHub _hub;
    private readonly string _token;
    private readonly TimeSpan _executionTimeout;
    private bool _isAvailable;
    private DateTimeOffset? _lastSeenAt;

    public RemoteAgentAdapter(
        AgentRegistration registration,
        Uri serviceBaseUri,
        HttpClient httpClient,
        AgentHub hub,
        string token,
        bool isAvailable = false)
    {
        _info = registration.Agent;
        _callbackUri = string.IsNullOrWhiteSpace(registration.CallbackUrl)
            ? null
            : new Uri(registration.CallbackUrl, UriKind.Absolute);
        _launchSpec = registration.Launch;
        _serviceBaseUri = serviceBaseUri;
        _http = httpClient;
        _hub = hub;
        _token = token;
        _executionTimeout = TimeSpan.FromSeconds(registration.ExecutionTimeoutSeconds);
        _isAvailable = isAvailable;
        _lastSeenAt = registration.LastHeartbeat;
    }

    public AgentInfo Info => _info with
    {
        IsAvailable = _isAvailable,
        CanLaunchOffline = _launchSpec is not null,
        LastSeenAt = _lastSeenAt
    };

    public ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(_isAvailable);

    public void SetAvailability(bool isAvailable, DateTimeOffset? lastSeenAt = null)
    {
        _isAvailable = isAvailable;
        if (lastSeenAt.HasValue)
        {
            _lastSeenAt = lastSeenAt;
        }
    }

    public async IAsyncEnumerable<AgentRuntimeEvent> ExecuteAsync(
        AgentExecutionContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Started, "任务已准备派发到 Agent 连接器。", DateTimeOffset.UtcNow, context.TaskId);

        var payload = CreatePayload(context);
        if (_isAvailable && _callbackUri is not null)
        {
            var callbackError = await TryDispatchCallbackAsync(payload, cancellationToken).ConfigureAwait(false);
            if (callbackError is null)
            {
                yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Progress, "任务已发送，等待 Agent 明确回报结果。", DateTimeOffset.UtcNow, context.TaskId);
                AgentRuntimeEvent? callbackFailure = null;
                await foreach (var runtimeEvent in WaitForCallbackCompletionAsync(context).ConfigureAwait(false))
                {
                    if (runtimeEvent.Kind == AgentRuntimeEventKind.Failed)
                    {
                        callbackFailure = runtimeEvent;
                        break;
                    }
                    yield return runtimeEvent;
                }

                if (callbackFailure is null)
                {
                    yield break;
                }
                if (_launchSpec is null || !string.Equals(callbackFailure.Text, CallbackTimeoutMessage, StringComparison.Ordinal))
                {
                    yield return callbackFailure;
                    yield break;
                }

                yield return new AgentRuntimeEvent(
                    context.AgentId,
                    AgentRuntimeEventKind.Progress,
                    "在线回调超时，改用已保存的历史挂载启动规格执行一次性任务。",
                    DateTimeOffset.UtcNow,
                    context.TaskId);
            }
            else if (_launchSpec is null)
            {
                yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Failed, callbackError, DateTimeOffset.UtcNow, context.TaskId);
                yield break;
            }
            else
            {
                yield return new AgentRuntimeEvent(
                    context.AgentId,
                    AgentRuntimeEventKind.Progress,
                    $"在线回调不可用，改用已保存的历史挂载启动规格：{callbackError}",
                    DateTimeOffset.UtcNow,
                    context.TaskId);
            }
        }

        if (_launchSpec is null)
        {
            yield return new AgentRuntimeEvent(
                context.AgentId,
                AgentRuntimeEventKind.Failed,
                "Agent 当前离线，且没有保存可用的启动规格。请打开一次 Agent 连接器完成挂载后再试。",
                DateTimeOffset.UtcNow,
                context.TaskId);
            yield break;
        }

        yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Progress, "正在使用历史挂载启动规格执行一次性无会话任务。", DateTimeOffset.UtcNow, context.TaskId);
        await foreach (var runtimeEvent in AgentLaunchRunner.RunAsync(payload, _launchSpec, _executionTimeout, cancellationToken).ConfigureAwait(false))
        {
            yield return runtimeEvent;
        }
    }

    private RemoteTaskPayload CreatePayload(AgentExecutionContext context)
    {
        var taskPath = $"api/tasks/{Uri.EscapeDataString(context.TaskId)}";
        return new RemoteTaskPayload(
            context.TaskId,
            context.AgentId,
            context.Prompt,
            context.RepositoryPath,
            context.WorkspacePath,
            context.BranchName,
            context.Role,
            context.LeaderAgentId,
            context.ParentTaskId,
            context.McpEndpoint,
            _serviceBaseUri.AbsoluteUri.TrimEnd('/'),
            new Uri(_serviceBaseUri, taskPath + "/progress").AbsoluteUri,
            new Uri(_serviceBaseUri, taskPath + "/complete").AbsoluteUri,
            new Uri(_serviceBaseUri, taskPath + "/failure").AbsoluteUri,
            context.AllowNoChanges,
            context.CorrelationId);
    }

    private async Task<string?> TryDispatchCallbackAsync(RemoteTaskPayload payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _callbackUri!)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Add("X-AgentDock-Token", _token);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return $"无法连接 Agent 回调端点：{ex.Message}";
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return null;
            }
            var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return $"Agent 回调端点返回 HTTP {(int)response.StatusCode}：{detail}";
        }
    }

    private async IAsyncEnumerable<AgentRuntimeEvent> WaitForCallbackCompletionAsync(
        AgentExecutionContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + _executionTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var task = _hub.GetTask(context.TaskId);
            if (task is null)
            {
                yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Failed, "任务在等待远程结果时被移除。", DateTimeOffset.UtcNow, context.TaskId);
                yield break;
            }

            if (!string.IsNullOrWhiteSpace(task.Result))
            {
                yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Completed, task.Result, DateTimeOffset.UtcNow, context.TaskId);
                yield break;
            }

            if (task.Status is DockTaskStatus.Failed or DockTaskStatus.Cancelled or DockTaskStatus.NoChanges or DockTaskStatus.InvalidCompletion)
            {
                yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Failed, task.Error ?? "远程 Agent 未能完成任务。", DateTimeOffset.UtcNow, context.TaskId);
                yield break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }

        yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Failed, CallbackTimeoutMessage, DateTimeOffset.UtcNow, context.TaskId);
    }

    public ValueTask CancelAsync(string taskId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
