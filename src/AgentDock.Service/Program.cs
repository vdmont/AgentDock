using AgentDock.Core;
using AgentDock.Service;
using System.Text.Json.Serialization;

using var serviceMutex = new Mutex(true, @"Local\AgentDock.Service", out var serviceCreatedNew);
if (!serviceCreatedNew)
{
    return;
}

var builder = WebApplication.CreateBuilder(args);

var port = builder.Configuration.GetValue("AgentDock:Port", 18765);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddSingleton<LocalSecurity>();
builder.Services.AddSingleton<AgentHub>();
// worktree 根目录可配置（AgentDock:WorktreesPath），默认仍是 %LOCALAPPDATA%\AgentDock\worktrees。
builder.Services.AddSingleton(sp => new WorkspaceManager(
    sp.GetRequiredService<IConfiguration>()["AgentDock:WorktreesPath"]));
builder.Services.AddSingleton<EventStore>();
builder.Services.AddSingleton<MailStore>();
builder.Services.AddSingleton<AgentOrchestrator>();
builder.Services.AddSingleton<AgentRegistry>();
builder.Services.AddSingleton<AgentDockTools>();
builder.Services.AddHostedService<HubBroadcaster>();
builder.Services.AddHostedService<AgentRegistryMonitor>();
builder.Services.AddSignalR();
builder.Services.AddHttpClient("AgentDockCallback", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services
    .AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<AgentDockTools>();

var app = builder.Build();

app.Use(async (context, next) =>
{
    var security = context.RequestServices.GetRequiredService<LocalSecurity>();
    if (!security.IsAuthorized(context))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" });
        return;
    }

    await next(context);
});

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// 阻塞唤醒：长轮询端点。无新邮件/新任务时在服务端挂起到超时，避免客户端反复空轮询。
app.MapGet("/api/mail/wait", async (string agent, int? timeout, MailStore mail, CancellationToken cancellationToken) =>
{
    var seconds = Math.Clamp(timeout ?? 25, 1, 55);
    var messages = await mail.WaitForMailAsync(agent, TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
    return Results.Ok(new { agent, count = messages.Count, messages });
});
app.MapGet("/api/tasks/wait", async (string agent, int? timeout, AgentHub hub, CancellationToken cancellationToken) =>
{
    var seconds = Math.Clamp(timeout ?? 25, 1, 55);
    var signaled = await hub.WaitForEventAsync("task.created",
        payload => payload is DockTask t && string.Equals(t.AssignedAgentId, agent, StringComparison.OrdinalIgnoreCase),
        TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
    var pending = hub.Tasks
        .Where(t => string.Equals(t.AssignedAgentId, agent, StringComparison.OrdinalIgnoreCase)
            && t.Status is DockTaskStatus.Queued or DockTaskStatus.Running
                or DockTaskStatus.WaitingForInput or DockTaskStatus.WaitingForApproval)
        .ToArray();
    return Results.Ok(new { agent, count = pending.Length, tasks = pending, signaled });
});
app.MapGet("/api/state", (AgentHub hub) => Results.Ok(new
{
    agents = hub.Agents,
    states = hub.States,
    tasks = hub.Tasks,
    messages = hub.Messages
}));
app.MapGet("/api/agents", (AgentHub hub) => Results.Ok(hub.Agents));
app.MapPost("/api/agents", async (AgentRegistrationRequest request, AgentRegistry registry, CancellationToken cancellationToken) =>
{
    try
    {
        return Results.Ok(await registry.RegisterAsync(request, cancellationToken));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});
app.MapPost("/api/agents/register", async (AgentRegistrationRequest request, AgentRegistry registry, CancellationToken cancellationToken) =>
{
    try
    {
        return Results.Ok(await registry.RegisterAsync(request, cancellationToken));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});
app.MapPost("/api/agents/{agentId}/heartbeat", async (string agentId, AgentRegistry registry, CancellationToken cancellationToken) =>
{
    try
    {
        await registry.HeartbeatAsync(agentId, cancellationToken);
        return Results.Ok(new { ok = true });
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
});
app.MapPost("/api/agents/{agentId}/detach", async (string agentId, AgentRegistry registry, CancellationToken cancellationToken) =>
{
    try
    {
        await registry.DetachAsync(agentId, cancellationToken);
        return Results.Ok(new { ok = true });
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
});
app.MapPost("/api/agents/{agentId}/unregister", async (string agentId, AgentRegistry registry, CancellationToken cancellationToken) =>
{
    try
    {
        await registry.UnregisterAsync(agentId, cancellationToken);
        return Results.Ok(new { ok = true });
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
});
app.MapGet("/api/tasks/{taskId}", (string taskId, AgentHub hub) =>
{
    var task = hub.GetTask(taskId);
    return task is null ? Results.NotFound() : Results.Ok(task);
});
app.MapPost("/api/tasks", async (SubmitTaskRequest request, AgentOrchestrator orchestrator, CancellationToken cancellationToken) =>
{
    try
    {
        var task = await orchestrator.SubmitTaskAsync(request, cancellationToken);
        return Results.Ok(task);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});
app.MapPost("/api/tasks/{taskId}/progress", (string taskId, TaskProgressRequest request, AgentOrchestrator orchestrator) =>
{
    orchestrator.ReportProgress(request.AgentId, taskId, request.Text);
    return Results.Ok(new { ok = true });
});
app.MapPost("/api/tasks/{taskId}/complete", (string taskId, TaskCompletionRequest request, AgentOrchestrator orchestrator) =>
{
    var task = orchestrator.ReportCompletion(request.AgentId, taskId, request.Summary, request.OutputsJson, request.SelfCheck);
    return Results.Ok(task);
});
app.MapPost("/api/tasks/{taskId}/failure", (string taskId, TaskFailureRequest request, AgentOrchestrator orchestrator) =>
{
    var task = orchestrator.ReportFailure(request.AgentId, taskId, request.Error);
    return Results.Ok(task);
});
app.MapHub<AgentDockSignalRHub>("/hubs/agentdock");
app.MapMcp("/mcp");

var security = app.Services.GetRequiredService<LocalSecurity>();
Environment.SetEnvironmentVariable("AGENTDOCK_TOKEN", security.Token);
await app.Services.GetRequiredService<AgentRegistry>().InitializeAsync();

app.Run();
