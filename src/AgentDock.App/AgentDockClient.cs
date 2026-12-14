using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentDock.Core;
using Microsoft.AspNetCore.SignalR.Client;

namespace AgentDock_App;

public sealed class AgentDockClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly string _token;
    private readonly HubConnection _connection;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, AgentViewModel> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<AgentMessage> _messages = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private IReadOnlyList<DockTask> _tasks = Array.Empty<DockTask>();

    public AgentDockClient()
    {
        _jsonOptions.Converters.Add(new JsonStringEnumConverter());
        var tokenPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgentDock",
            "service-token");
        _token = File.Exists(tokenPath) ? File.ReadAllText(tokenPath).Trim() : string.Empty;
        _http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:18765") };
        _http.DefaultRequestHeaders.Add("X-AgentDock-Token", _token);

        _connection = new HubConnectionBuilder()
            .WithUrl("http://127.0.0.1:18765/hubs/agentdock", options =>
            {
                options.Headers["X-AgentDock-Token"] = _token;
            })
            .WithAutomaticReconnect()
            .Build();

        _connection.On<HubEvent>("ReceiveEvent", OnHubEvent);
        _connection.Reconnected += _ =>
        {
            ConnectionChanged?.Invoke("已连接");
            return Task.CompletedTask;
        };
        _connection.Reconnecting += _ =>
        {
            ConnectionChanged?.Invoke("正在重连…");
            return Task.CompletedTask;
        };
        _connection.Closed += _ =>
        {
            ConnectionChanged?.Invoke("已断开");
            return Task.CompletedTask;
        };
    }

    public event Action<AgentInfo>? AgentInfoReceived;
    public event Action<AgentState>? AgentStateReceived;
    public event Action<AgentMessage>? MessageReceived;
    public event Action<string>? ConnectionChanged;
    public event Action<string>? AgentUnregisteredReceived;

    public IReadOnlyCollection<AgentViewModel> CurrentAgents => _agents.Values.OrderBy(x => x.Info.DisplayName).ToArray();

    public IReadOnlyCollection<AgentMessage> CurrentMessages => _messages.ToArray();

    /// <summary>最近一次从 /api/state 读到的任务列表（调度拓扑页使用）。</summary>
    public IReadOnlyList<DockTask> CurrentTasks => _tasks;

    public async Task<Dictionary<string, AgentViewModel>> ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var agents = await RefreshAsync(cancellationToken).ConfigureAwait(false);
            if (_connection.State != HubConnectionState.Connected)
            {
                await _connection.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            ConnectionChanged?.Invoke("已连接");
            return agents;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task<Dictionary<string, AgentViewModel>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var state = await _http.GetFromJsonAsync<StatePayload>("/api/state", _jsonOptions, cancellationToken)
            ?? new StatePayload(Array.Empty<AgentInfo>(), Array.Empty<AgentState>(), Array.Empty<DockTask>(), Array.Empty<AgentMessage>());

        var agents = new Dictionary<string, AgentViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in state.Agents)
        {
            var agentState = state.States.FirstOrDefault(x => string.Equals(x.AgentId, info.Id, StringComparison.OrdinalIgnoreCase))
                ?? new AgentState { AgentId = info.Id, Status = info.IsAvailable ? AgentStatus.Idle : AgentStatus.Offline };
            agents[info.Id] = new AgentViewModel(info, agentState);
        }

        _agents.Clear();
        foreach (var pair in agents)
        {
            _agents[pair.Key] = pair.Value;
        }
        _messages.Clear();
        foreach (var message in state.Messages.TakeLast(100))
        {
            _messages.Enqueue(message);
        }

        _tasks = state.Tasks;

        return agents;
    }

    /// <summary>只读拉取任务列表：复用 GET /api/state，不新增端点。</summary>
    public async Task<IReadOnlyList<DockTask>> FetchTasksAsync(CancellationToken cancellationToken = default)
    {
        var state = await _http.GetFromJsonAsync<StatePayload>("/api/state", _jsonOptions, cancellationToken).ConfigureAwait(false)
            ?? new StatePayload(Array.Empty<AgentInfo>(), Array.Empty<AgentState>(), Array.Empty<DockTask>(), Array.Empty<AgentMessage>());
        _tasks = state.Tasks;
        return _tasks;
    }

    public async Task<DockTask> SubmitTaskAsync(string leaderAgentId, string prompt, string repositoryPath, bool allowNoChanges = false)
    {
        var response = await _http.PostAsJsonAsync("/api/tasks", new SubmitTaskRequest(leaderAgentId, prompt, repositoryPath, AllowNoChanges: allowNoChanges), _jsonOptions);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException(error);
        }
        return (await response.Content.ReadFromJsonAsync<DockTask>(_jsonOptions))!;
    }

    private void OnHubEvent(HubEvent hubEvent)
    {
        try
        {
            switch (hubEvent.Type)
            {
                case "agent.registered":
                case "agent.availability":
                {
                    var info = hubEvent.Payload is JsonElement element
                        ? element.Deserialize<AgentInfo>(_jsonOptions)
                        : JsonSerializer.Deserialize<AgentInfo>(hubEvent.Payload.ToString() ?? "{}", _jsonOptions);
                    if (info is not null)
                    {
                        if (_agents.TryGetValue(info.Id, out var existing))
                        {
                            existing.UpdateInfo(info);
                        }
                        else
                        {
                            _agents[info.Id] = new AgentViewModel(info, new AgentState
                            {
                                AgentId = info.Id,
                                Status = info.IsAvailable ? AgentStatus.Idle : AgentStatus.Offline
                            });
                        }
                        AgentInfoReceived?.Invoke(info);
                    }
                    break;
                }
                case "agent.unregistered":
                {
                    var info = hubEvent.Payload is JsonElement element
                        ? element.Deserialize<AgentInfo>(_jsonOptions)
                        : JsonSerializer.Deserialize<AgentInfo>(hubEvent.Payload.ToString() ?? "{}", _jsonOptions);
                    if (info is not null)
                    {
                        _agents.TryRemove(info.Id, out _);
                        AgentUnregisteredReceived?.Invoke(info.Id);
                    }
                    break;
                }
                case "agent.state":
                {
                    var state = hubEvent.Payload is JsonElement stateElement
                        ? stateElement.Deserialize<AgentState>(_jsonOptions)
                        : JsonSerializer.Deserialize<AgentState>(hubEvent.Payload.ToString() ?? "{}", _jsonOptions);
                    if (state is not null)
                    {
                        if (_agents.TryGetValue(state.AgentId, out var existing))
                        {
                            existing.UpdateState(state);
                        }
                        else
                        {
                            _agents[state.AgentId] = new AgentViewModel(
                                new AgentInfo(state.AgentId, state.AgentId, "unknown", state.AgentId[..Math.Min(2, state.AgentId.Length)], "#64748B", new AgentCapabilities()),
                                state);
                        }
                        AgentStateReceived?.Invoke(state);
                    }
                    break;
                }
                case "message":
                {
                    var message = hubEvent.Payload is JsonElement messageElement
                        ? messageElement.Deserialize<AgentMessage>(_jsonOptions)
                        : JsonSerializer.Deserialize<AgentMessage>(hubEvent.Payload.ToString() ?? "{}", _jsonOptions);
                    if (message is not null)
                    {
                        _messages.Enqueue(message);
                        while (_messages.Count > 100)
                        {
                            _messages.TryDequeue(out _);
                        }
                        MessageReceived?.Invoke(message);
                    }
                    break;
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed events from older service versions.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
        _http.Dispose();
    }

    private sealed record StatePayload(
        AgentInfo[] Agents,
        AgentState[] States,
        DockTask[] Tasks,
        AgentMessage[] Messages);
}
