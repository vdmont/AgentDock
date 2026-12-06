using System.Net.Http;
using AgentDock.Core;
using AgentDock.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentDock.Tests;

public sealed class RegistrationTests
{
    [Fact]
    public async Task Registry_PersistsRegistrationAndRestoresOfflineUntilHeartbeat()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "registry-" + Guid.NewGuid().ToString("N"));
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

        var firstHub = new AgentHub();
        var firstOrchestrator = new AgentOrchestrator(firstHub, new WorkspaceManager(Path.Combine(root, "worktrees")), NullLogger<AgentOrchestrator>.Instance);
        var firstRegistry = new AgentRegistry(store, firstOrchestrator, firstHub, security, factory, configuration, NullLogger<AgentRegistry>.Instance);
        await firstRegistry.InitializeAsync();
        var request = CreateRequest();
        var registered = await firstRegistry.RegisterAsync(request);
        Assert.True(registered.IsAvailable);
        Assert.Single(firstHub.Agents);

        var secondHub = new AgentHub();
        var secondOrchestrator = new AgentOrchestrator(secondHub, new WorkspaceManager(Path.Combine(root, "worktrees")), NullLogger<AgentOrchestrator>.Instance);
        var secondRegistry = new AgentRegistry(store, secondOrchestrator, secondHub, security, factory, configuration, NullLogger<AgentRegistry>.Instance);
        await secondRegistry.InitializeAsync();
        Assert.False(secondHub.Agents.Single().IsAvailable);

        await secondRegistry.HeartbeatAsync("agent-a");
        Assert.True(secondHub.Agents.Single().IsAvailable);

        await secondRegistry.UnregisterAsync("agent-a");
        Assert.Empty(secondHub.Agents);
        Assert.Empty(await store.LoadAgentRegistrationsAsync());
    }

    [Fact]
    public async Task EventStore_SavesLoadsAndDeletesRegistration()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentDock:DataPath"] = Path.Combine(root, "agentdock.db")
            })
            .Build();
        var store = new EventStore(configuration, new TestHostEnvironment());
        var registration = new AgentRegistration(CreateRequest().Agent, CreateRequest().CallbackUrl, 30, 1800, DateTimeOffset.UtcNow, true);

        await store.SaveAgentRegistrationAsync(registration);
        Assert.Single(await store.LoadAgentRegistrationsAsync());
        await store.DeleteAgentRegistrationAsync(registration.Agent.Id);
        Assert.Empty(await store.LoadAgentRegistrationsAsync());
    }

    private static AgentRegistrationRequest CreateRequest() => new(
        new AgentInfo("agent-a", "Agent A", "test", "A", "#112233", new AgentCapabilities()),
        "http://127.0.0.1:18800/tasks");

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
