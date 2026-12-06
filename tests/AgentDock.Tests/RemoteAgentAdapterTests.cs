using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentDock.Core;

namespace AgentDock.Tests;

public sealed class RemoteAgentAdapterTests
{
    [Fact]
    public async Task RemoteAdapter_DispatchesGenericPayloadAndWaitsForExplicitCompletion()
    {
        var hub = new AgentHub();
        var task = NewTask();
        hub.CreateTask(task);
        string? body = null;
        string? authorization = null;
        string? headerToken = null;
        var handler = new CallbackHandler(async (request, cancellationToken) =>
        {
            body = await request.Content!.ReadAsStringAsync(cancellationToken);
            authorization = request.Headers.Authorization?.Parameter;
            headerToken = request.Headers.GetValues("X-AgentDock-Token").Single();
            hub.UpdateTask(task with { Result = "remote work completed" });
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var adapter = NewAdapter(handler, hub, executionTimeoutSeconds: 2);
        var context = NewContext(adapter.Info.Id, allowNoChanges: true);

        var events = await CollectAsync(adapter, context);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Completed && x.Text == "remote work completed");
        Assert.Equal("test-token", authorization);
        Assert.Equal("test-token", headerToken);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        jsonOptions.Converters.Add(new JsonStringEnumConverter());
        var payload = JsonSerializer.Deserialize<RemoteTaskPayload>(body!, jsonOptions)!;
        Assert.Equal(task.Id, payload.TaskId);
        Assert.Equal(adapter.Info.Id, payload.AgentId);
        Assert.Equal(context.WorkspacePath, payload.WorkspacePath);
        Assert.Equal($"{adapter.Info.Id}", payload.AgentId);
        Assert.True(payload.AllowNoChanges);
        Assert.EndsWith($"/api/tasks/{task.Id}/complete", payload.CompleteUrl);
    }

    [Fact]
    public async Task RemoteAdapter_CallbackFailureIsNotSuccess()
    {
        var hub = new AgentHub();
        var task = NewTask();
        hub.CreateTask(task);
        var handler = new CallbackHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("connector failed")
        }));
        var adapter = NewAdapter(handler, hub);

        var events = await CollectAsync(adapter, NewContext(adapter.Info.Id));

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Failed);
        Assert.DoesNotContain(events, x => x.Kind == AgentRuntimeEventKind.Completed);
    }

    [Fact]
    public async Task RemoteAdapter_NoExplicitCompletionTimesOutAsFailure()
    {
        var hub = new AgentHub();
        hub.CreateTask(NewTask());
        var handler = new CallbackHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)));
        var adapter = NewAdapter(handler, hub, executionTimeoutSeconds: 1);

        var events = await CollectAsync(adapter, NewContext(adapter.Info.Id));

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Failed && x.Text.Contains("超时"));
        Assert.DoesNotContain(events, x => x.Kind == AgentRuntimeEventKind.Completed);
    }

    private static RemoteAgentAdapter NewAdapter(HttpMessageHandler handler, AgentHub hub, int executionTimeoutSeconds = 30)
    {
        var agent = new AgentInfo("agent-a", "Agent A", "test", "A", "#112233", new AgentCapabilities());
        var registration = new AgentRegistration(agent, "http://127.0.0.1:18800/tasks", 5, executionTimeoutSeconds, DateTimeOffset.UtcNow, true);
        return new RemoteAgentAdapter(registration, new Uri("http://127.0.0.1:18765"), new HttpClient(handler), hub, "test-token", true);
    }

    private static DockTask NewTask() => new(
        "task-1",
        "Task",
        "Do work",
        "leader",
        "agent-a",
        Directory.GetCurrentDirectory(),
        Directory.GetCurrentDirectory(),
        "agentdock/task-1",
        DockTaskStatus.Running,
        DateTimeOffset.UtcNow);

    private static AgentExecutionContext NewContext(string agentId, bool allowNoChanges = false) => new(
        "task-1",
        agentId,
        "Do work",
        Directory.GetCurrentDirectory(),
        Directory.GetCurrentDirectory(),
        "agentdock/task-1",
        AgentRole.Worker,
        "leader",
        null,
        new Uri("http://127.0.0.1:18765/mcp"),
        "task-1",
        allowNoChanges);

    private static async Task<List<AgentRuntimeEvent>> CollectAsync(RemoteAgentAdapter adapter, AgentExecutionContext context)
    {
        var events = new List<AgentRuntimeEvent>();
        await foreach (var runtimeEvent in adapter.ExecuteAsync(context))
        {
            events.Add(runtimeEvent);
        }
        return events;
    }

    private sealed class CallbackHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        public CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => _send = send;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _send(request, cancellationToken);
    }
}
