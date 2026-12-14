using AgentDock.Core;
using Microsoft.AspNetCore.SignalR;

namespace AgentDock.Service;

public sealed class HubBroadcaster : BackgroundService
{
    private readonly AgentHub _agentHub;
    private readonly IHubContext<AgentDockSignalRHub> _signalR;
    private readonly EventStore _eventStore;
    private readonly ILogger<HubBroadcaster> _logger;

    public HubBroadcaster(
        AgentHub agentHub,
        IHubContext<AgentDockSignalRHub> signalR,
        EventStore eventStore,
        ILogger<HubBroadcaster> logger)
    {
        _agentHub = agentHub;
        _signalR = signalR;
        _eventStore = eventStore;
        _logger = logger;
    }

    private static DockTask? AsTask(object? payload) => payload as DockTask;

    private static MailReceived? AsMail(object? payload) => payload as MailReceived;

    private static string? Digest(string? text) =>
        string.IsNullOrEmpty(text) ? null : text.Length <= 160 ? text : text[..160] + "…";

    /// <summary>
    /// 从事件流派生调用链回放记录（谁发起、谁接收、摘要、耗时）。
    /// 只记录任务级迁移与邮件投递，不记录高频 chatter。
    /// </summary>
    private async Task AppendCallLogAsync(HubEvent hubEvent, CancellationToken stoppingToken)
    {
        try
        {
            switch (hubEvent.Type)
            {
                case "task.created":
                {
                    var task = AsTask(hubEvent.Payload);
                    if (task is null) return;
                    var kind = task.ParentTaskId is null ? "task.submit" : "task.delegate";
                    var from = task.ParentTaskId is null ? "user" : task.LeaderAgentId;
                    await _eventStore.AppendCallLogAsync(new CallLogEntry(
                        Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, kind,
                        from, task.AssignedAgentId, task.Id, Digest(task.Prompt), null, null),
                        stoppingToken).ConfigureAwait(false);
                    break;
                }
                case "task.updated":
                {
                    var task = AsTask(hubEvent.Payload);
                    if (task is null || task.CompletedAt is null) return;
                    var kind = task.Status switch
                    {
                        DockTaskStatus.Completed => "task.complete",
                        DockTaskStatus.Failed => "task.fail",
                        DockTaskStatus.Cancelled => "task.cancel",
                        DockTaskStatus.NoChanges => "task.nochanges",
                        DockTaskStatus.InvalidCompletion => "task.invalid",
                        _ => null
                    };
                    if (kind is null) return;
                    var duration = task.CompletedAt is not null && task.CreatedAt != default
                        ? (long?)(task.CompletedAt.Value - task.CreatedAt).TotalMilliseconds
                        : null;
                    await _eventStore.AppendCallLogAsync(new CallLogEntry(
                        Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, kind,
                        task.AssignedAgentId, task.LeaderAgentId, task.Id,
                        Digest(task.Prompt), Digest(task.Result ?? task.Error), duration),
                        stoppingToken).ConfigureAwait(false);
                    break;
                }
                case "mail.received":
                {
                    var mail = AsMail(hubEvent.Payload);
                    if (mail is null) return;
                    await _eventStore.AppendCallLogAsync(new CallLogEntry(
                        Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, "mail.send",
                        mail.From, mail.To, mail.Id, Digest(mail.Subject), null, null),
                        stoppingToken).ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入调用链记录失败（{EventType}）。", hubEvent.Type);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var hubEvent in _agentHub.Events.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await _signalR.Clients.All.SendAsync("ReceiveEvent", hubEvent, stoppingToken).ConfigureAwait(false);
                await _eventStore.SaveAsync(hubEvent, stoppingToken).ConfigureAwait(false);
                await AppendCallLogAsync(hubEvent, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "广播或持久化事件 {EventType} 失败。", hubEvent.Type);
            }
        }
    }
}

public sealed class AgentDockSignalRHub : Hub
{
}
