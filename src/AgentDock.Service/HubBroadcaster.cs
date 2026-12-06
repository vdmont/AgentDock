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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var hubEvent in _agentHub.Events.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await _signalR.Clients.All.SendAsync("ReceiveEvent", hubEvent, stoppingToken).ConfigureAwait(false);
                await _eventStore.SaveAsync(hubEvent, stoppingToken).ConfigureAwait(false);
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
