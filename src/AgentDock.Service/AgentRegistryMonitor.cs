namespace AgentDock.Service;

public sealed class AgentRegistryMonitor : BackgroundService
{
    private readonly AgentRegistry _registry;
    private readonly ILogger<AgentRegistryMonitor> _logger;

    public AgentRegistryMonitor(AgentRegistry registry, ILogger<AgentRegistryMonitor> logger)
    {
        _registry = registry;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _registry.InitializeAsync(stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            do
            {
                await _registry.ExpireStaleAgentsAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent 注册表监控失败。");
        }
    }
}
