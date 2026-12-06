using System.Collections.Concurrent;
using AgentDock.Core;
using Microsoft.Extensions.Logging;

namespace AgentDock.Service;

public sealed class AgentRegistry
{
    private readonly ConcurrentDictionary<string, RegistryEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly EventStore _store;
    private readonly AgentOrchestrator _orchestrator;
    private readonly AgentHub _hub;
    private readonly LocalSecurity _security;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Uri _serviceBaseUri;
    private readonly ILogger<AgentRegistry> _logger;
    private bool _initialized;

    public AgentRegistry(
        EventStore store,
        AgentOrchestrator orchestrator,
        AgentHub hub,
        LocalSecurity security,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<AgentRegistry> logger)
    {
        _store = store;
        _orchestrator = orchestrator;
        _hub = hub;
        _security = security;
        _httpClientFactory = httpClientFactory;
        var port = configuration.GetValue("AgentDock:Port", 18765);
        _serviceBaseUri = new Uri($"http://127.0.0.1:{port}");
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var registrations = await _store.LoadAgentRegistrationsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var registration in registrations)
            {
                var adapter = CreateAdapter(registration, isAvailable: false);
                _entries[registration.Agent.Id] = new RegistryEntry(registration, adapter);
                _orchestrator.RegisterAdapter(adapter);
                _hub.RegisterAgent(adapter.Info, available: false);
            }
            _initialized = true;
            _logger.LogInformation(
                "已恢复 {Count} 个 Agent 挂载记录；其中 {Launchable} 个保存了离线启动规格，等待心跳或任务唤醒。",
                registrations.Count,
                registrations.Count(x => x.Launch is not null));
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<AgentInfo> RegisterAsync(AgentRegistrationRequest request, CancellationToken cancellationToken = default)
    {
        AgentRegistrationPolicy.Validate(request);
        var now = DateTimeOffset.UtcNow;
        var agent = request.Agent with
        {
            IsAvailable = true,
            CanLaunchOffline = request.Launch is not null,
            LastSeenAt = now
        };
        var registration = new AgentRegistration(
            agent,
            request.CallbackUrl,
            request.HeartbeatSeconds,
            request.ExecutionTimeoutSeconds,
            now,
            true,
            request.Launch,
            now);
        var adapter = CreateAdapter(registration, isAvailable: true);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _entries[agent.Id] = new RegistryEntry(registration, adapter);
            _orchestrator.RegisterAdapter(adapter);
            _hub.RegisterAgent(agent, available: true);
            await _store.SaveAgentRegistrationAsync(registration, cancellationToken).ConfigureAwait(false);
            return agent;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task HeartbeatAsync(string agentId, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_entries.TryGetValue(agentId, out var entry))
            {
                throw new KeyNotFoundException($"Agent 未注册：{agentId}");
            }

            var now = DateTimeOffset.UtcNow;
            var registration = entry.Registration with
            {
                LastHeartbeat = now,
                LastMountAt = now,
                IsAvailable = true
            };
            entry.Adapter.SetAvailability(true, now);
            _entries[agentId] = new RegistryEntry(registration, entry.Adapter);
            _hub.RegisterAgent(entry.Adapter.Info, available: true);
            await _store.SaveAgentRegistrationAsync(registration, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DetachAsync(string agentId, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_entries.TryGetValue(agentId, out var entry))
            {
                throw new KeyNotFoundException($"Agent 未注册：{agentId}");
            }

            var registration = entry.Registration with { IsAvailable = false };
            entry.Adapter.SetAvailability(false, registration.LastHeartbeat);
            _entries[agentId] = new RegistryEntry(registration, entry.Adapter);
            _hub.RegisterAgent(entry.Adapter.Info, available: false);
            await _store.SaveAgentRegistrationAsync(registration, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Agent {AgentId} 已离线，挂载历史已保留。", agentId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UnregisterAsync(string agentId, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_entries.TryRemove(agentId, out _))
            {
                throw new KeyNotFoundException($"Agent 未注册：{agentId}");
            }
            _orchestrator.UnregisterAdapter(agentId);
            _hub.RemoveAgent(agentId);
            await _store.DeleteAgentRegistrationAsync(agentId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ExpireStaleAgentsAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in _entries)
            {
                var entry = pair.Value;
                if (!entry.Registration.IsAvailable)
                {
                    continue;
                }

                var staleAfter = TimeSpan.FromSeconds(Math.Max(30, entry.Registration.HeartbeatSeconds * 3));
                if (now - entry.Registration.LastHeartbeat <= staleAfter)
                {
                    continue;
                }

                var registration = entry.Registration with { IsAvailable = false };
                entry.Adapter.SetAvailability(false, registration.LastHeartbeat);
                _entries[pair.Key] = new RegistryEntry(registration, entry.Adapter);
                _hub.RegisterAgent(entry.Adapter.Info, available: false);
                await _store.SaveAgentRegistrationAsync(registration, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Agent {AgentId} 心跳超时，已标记为离线；挂载历史已保留。", pair.Key);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private RemoteAgentAdapter CreateAdapter(AgentRegistration registration, bool isAvailable)
    {
        var httpClient = _httpClientFactory.CreateClient("AgentDockCallback");
        return new RemoteAgentAdapter(registration, _serviceBaseUri, httpClient, _hub, _security.Token, isAvailable);
    }

    private sealed record RegistryEntry(AgentRegistration Registration, RemoteAgentAdapter Adapter);
}
