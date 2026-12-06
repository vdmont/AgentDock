using System.Net;
using System.Net.Http;
using AgentDock.Core;
using AgentDock.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentDock.Tests;

public sealed class PersistentMountTests
{
    [Fact]
    public void RegistrationPolicy_AllowsLaunchOnlyAndRejectsMissingMount()
    {
        var agent = new AgentInfo("agent-a", "Agent A", "test", "A", "#112233", new AgentCapabilities());
        var launchOnly = new AgentRegistrationRequest(agent, null, Launch: new AgentLaunchSpec("worker", Array.Empty<string>()));
        AgentRegistrationPolicy.Validate(launchOnly);

        var missing = new AgentRegistrationRequest(agent, null);
        Assert.Throws<InvalidOperationException>(() => AgentRegistrationPolicy.Validate(missing));
    }

    [Fact]
    public async Task EventStore_PersistsLaunchSpecAndMountTime()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "mount-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentDock:DataPath"] = Path.Combine(root, "agentdock.db")
            })
            .Build();
        var store = new EventStore(configuration, new TestHostEnvironment());
        var mountedAt = DateTimeOffset.UtcNow;
        var registration = new AgentRegistration(
            CreateRequest().Agent,
            null,
            30,
            1800,
            mountedAt,
            false,
            new AgentLaunchSpec("worker", new[] { "--once" }),
            mountedAt);

        await store.SaveAgentRegistrationAsync(registration);
        var loaded = Assert.Single(await store.LoadAgentRegistrationsAsync());
        Assert.Equal("worker", loaded.Launch!.Command);
        Assert.Equal("--once", Assert.Single(loaded.Launch.Args));
        Assert.Equal(mountedAt, loaded.LastMountAt);
    }

    [Fact]
    public async Task Registry_DetachKeepsMountHistoryAndOfflineLaunchCapability()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "mount-registry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentDock:DataPath"] = Path.Combine(root, "agentdock.db"),
                ["AgentDock:TokenPath"] = Path.Combine(root, "service-token"),
                ["AgentDock:Port"] = "18765"
            })
            .Build();
        var environment = new TestHostEnvironment();
        var store = new EventStore(configuration, environment);
        var security = new LocalSecurity(environment, configuration);
        var factory = new StubHttpClientFactory(new HttpClientHandler());
        var hub = new AgentHub();
        var orchestrator = new AgentOrchestrator(hub, new WorkspaceManager(Path.Combine(root, "worktrees")), NullLogger<AgentOrchestrator>.Instance);
        var registry = new AgentRegistry(store, orchestrator, hub, security, factory, configuration, NullLogger<AgentRegistry>.Instance);
        await registry.InitializeAsync();
        var request = CreateRequest() with { Launch = new AgentLaunchSpec("worker", Array.Empty<string>()) };

        await registry.RegisterAsync(request);
        await registry.DetachAsync("agent-a");

        var agent = Assert.Single(hub.Agents);
        Assert.False(agent.IsAvailable);
        Assert.True(agent.CanLaunchOffline);
        Assert.Single(await store.LoadAgentRegistrationsAsync());
    }

    [Fact]
    public async Task RemoteAdapter_OfflineWithoutLaunchFailsClearly()
    {
        var hub = new AgentHub();
        var registration = new AgentRegistration(CreateRequest().Agent, null, 30, 30, DateTimeOffset.UtcNow, false);
        var adapter = new RemoteAgentAdapter(registration, new Uri("http://127.0.0.1:18765"), new HttpClient(new StubHandler()), hub, "token", false);

        var events = await CollectAsync(adapter);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Failed && x.Text.Contains("没有保存可用的启动规格"));
    }

    [Fact]
    public async Task RemoteAdapter_OfflineLaunchExecutesOneShotWorker()
    {
        var hub = new AgentHub();
        var command = "$input | Out-Null; Write-Output '{\"status\":\"completed\",\"summary\":\"launched done\"}'";
        var launch = new AgentLaunchSpec("powershell.exe", new[] { "-NoProfile", "-Command", command });
        var registration = new AgentRegistration(CreateRequest().Agent, null, 30, 30, DateTimeOffset.UtcNow, false, launch);
        var adapter = new RemoteAgentAdapter(registration, new Uri("http://127.0.0.1:18765"), new HttpClient(new StubHandler()), hub, "token", false);

        var events = await CollectAsync(adapter);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Completed && x.Text == "launched done");
        Assert.DoesNotContain(events, x => x.Kind == AgentRuntimeEventKind.Failed);
    }

    [Fact]
    public async Task LaunchRunner_WritesTaskPayloadToStdin()
    {
        var hub = new AgentHub();
        var command = "$text = [Console]::In.ReadToEnd(); Write-Output ('{\"status\":\"completed\",\"summary\":\"stdin-length=' + $text.Length + '\"}')";
        var launch = new AgentLaunchSpec("powershell.exe", new[] { "-NoProfile", "-Command", command });
        var registration = new AgentRegistration(CreateRequest().Agent, null, 30, 30, DateTimeOffset.UtcNow, false, launch);
        var adapter = new RemoteAgentAdapter(registration, new Uri("http://127.0.0.1:18765"), new HttpClient(new StubHandler()), hub, "token", false);

        var events = await CollectAsync(adapter);

        var summary = events.Single(x => x.Kind == AgentRuntimeEventKind.Completed).Text;
        Assert.DoesNotContain("stdin-length=0", summary);
        Assert.Contains("stdin-length=", summary);
    }

    [Fact]
    public async Task LaunchRunner_PythonWorkerReceivesPayload()
    {
        var workerPath = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "worker-" + Guid.NewGuid().ToString("N") + ".py");
        Directory.CreateDirectory(Path.GetDirectoryName(workerPath)!);
        await File.WriteAllTextAsync(workerPath, "import json,sys\np=json.load(sys.stdin)\nprint(json.dumps({'status':'completed','summary':'task='+p['taskId']}))\n");
        var payload = new RemoteTaskPayload(
            "task-1",
            "agent-a",
            "Do work",
            Directory.GetCurrentDirectory(),
            Directory.GetCurrentDirectory(),
            "agentdock/task-1",
            AgentRole.Worker,
            "leader",
            null,
            new Uri("http://127.0.0.1:18765/mcp"),
            "http://127.0.0.1:18765",
            "http://127.0.0.1:18765/api/tasks/task-1/progress",
            "http://127.0.0.1:18765/api/tasks/task-1/complete",
            "http://127.0.0.1:18765/api/tasks/task-1/failure",
            false);
        var launch = new AgentLaunchSpec("python", new[] { workerPath });
        var events = new List<AgentRuntimeEvent>();
        await foreach (var runtimeEvent in AgentLaunchRunner.RunAsync(payload, launch, TimeSpan.FromSeconds(30)))
        {
            events.Add(runtimeEvent);
        }

        var summary = events.Single(x => x.Kind == AgentRuntimeEventKind.Completed).Text;
        Assert.Equal("task=task-1", summary);
    }

    [Fact]
    public async Task RemoteAdapter_LaunchWithoutExplicitCompletionFails()
    {
        var hub = new AgentHub();
        var command = "$input | Out-Null; Write-Output '{\"status\":\"progress\",\"text\":\"working\"}'";
        var launch = new AgentLaunchSpec("powershell.exe", new[] { "-NoProfile", "-Command", command });
        var registration = new AgentRegistration(CreateRequest().Agent, null, 30, 30, DateTimeOffset.UtcNow, false, launch);
        var adapter = new RemoteAgentAdapter(registration, new Uri("http://127.0.0.1:18765"), new HttpClient(new StubHandler()), hub, "token", false);

        var events = await CollectAsync(adapter);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Progress);
        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Failed && x.Text.Contains("明确完成结果"));
    }

    private static AgentRegistrationRequest CreateRequest() => new(
        new AgentInfo("agent-a", "Agent A", "test", "A", "#112233", new AgentCapabilities()),
        "http://127.0.0.1:18800/tasks");

    private static async Task<List<AgentRuntimeEvent>> CollectAsync(RemoteAgentAdapter adapter)
    {
        var context = new AgentExecutionContext(
            "task-1",
            adapter.Info.Id,
            "Do work",
            Directory.GetCurrentDirectory(),
            Directory.GetCurrentDirectory(),
            "agentdock/task-1",
            AgentRole.Worker,
            "leader",
            null,
            new Uri("http://127.0.0.1:18765/mcp"));
        var events = new List<AgentRuntimeEvent>();
        await foreach (var runtimeEvent in adapter.ExecuteAsync(context))
        {
            events.Add(runtimeEvent);
        }
        return events;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "AgentDock.Tests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }
}
