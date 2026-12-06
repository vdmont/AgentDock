namespace AgentDock.Core;

public interface IAgentAdapter
{
    AgentInfo Info { get; }

    ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgentRuntimeEvent> ExecuteAsync(
        AgentExecutionContext context,
        CancellationToken cancellationToken = default);

    ValueTask CancelAsync(string taskId, CancellationToken cancellationToken = default);
}
