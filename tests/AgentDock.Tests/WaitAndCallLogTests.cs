using AgentDock.Core;
using AgentDock.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentDock.Tests;

/// <summary>
/// 阻塞唤醒（mail/tasks long-poll 地基）与调用链回放（call_log）测试。
/// </summary>
public sealed class WaitAndCallLogTests
{
    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "AgentDock.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string EnvironmentName { get; set; } = "Test";
    }

    private static (MailStore Store, AgentHub Hub, EventStore Events, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "wait-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentDock:DataPath"] = Path.Combine(root, "agentdock.db")
            })
            .Build();
        var hub = new AgentHub();
        var events = new EventStore(configuration, new TestHostEnvironment());
        var store = new MailStore(configuration, hub, NullLogger<MailStore>.Instance, events);
        return (store, hub, events, root);
    }

    [Fact]
    public async Task MailWait_ReturnsAsSoonAsMailArrives()
    {
        var (store, _, _, _) = Create();
        var waitTask = store.WaitForMailAsync("agent-b", TimeSpan.FromSeconds(5));

        await Task.Delay(300);
        await store.SendAsync("agent-a", "agent-b", "唤醒测试", "hi", cancellationToken: CancellationToken.None);

        var unread = await waitTask;
        var message = Assert.Single(unread);
        Assert.Equal("唤醒测试", message.Subject);
        Assert.Equal("agent-a", message.From);
    }

    [Fact]
    public async Task MailWait_TimesOutWhenNoMail()
    {
        var (store, _, _, _) = Create();
        var unread = await store.WaitForMailAsync("agent-b", TimeSpan.FromMilliseconds(400));
        Assert.Empty(unread);
    }

    [Fact]
    public async Task MailWait_ReturnsImmediatelyWhenUnreadAlreadyExists()
    {
        var (store, _, _, _) = Create();
        await store.SendAsync("agent-a", "agent-b", "m1", "1");
        await store.SendAsync("agent-a", "agent-b", "m2", "2");

        // 已有未读时应立即返回，而不是等到超时。
        var started = DateTimeOffset.UtcNow;
        var unread = await store.WaitForMailAsync("agent-b", TimeSpan.FromSeconds(5));
        var elapsed = DateTimeOffset.UtcNow - started;

        Assert.Equal(2, unread.Count);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"应立即返回，实际耗时 {elapsed.TotalSeconds:0.0}s");
    }

    [Fact]
    public async Task TaskCreated_SignalsWaiter()
    {
        var hub = new AgentHub();
        var waitTask = hub.WaitForEventAsync(
            "task.created",
            payload => payload is DockTask t && t.AssignedAgentId == "worker-x",
            TimeSpan.FromSeconds(5));

        await Task.Delay(200);
        hub.CreateTask(new DockTask(
            "task-1", "标题", "提示词", "leader-1", "worker-x",
            "C:/repo", "C:/repo/.agentdock/task-1", "agentdock/task-1",
            DockTaskStatus.Queued, DateTimeOffset.UtcNow));

        var hubEvent = await waitTask;
        var task = Assert.IsType<DockTask>(hubEvent!.Payload);
        Assert.Equal("worker-x", task.AssignedAgentId);
    }

    [Fact]
    public async Task CallLog_MailSendRecordedAndQueryable()
    {
        var (store, _, events, _) = Create();
        var mail = await store.SendAsync("agent-a", "agent-b", "回放测试", "body");

        var entries = await events.QueryCallLogAsync(kind: "mail.send");
        var entry = Assert.Single(entries);
        Assert.Equal("agent-a", entry.FromAgent);
        Assert.Equal("agent-b", entry.ToAgent);
        Assert.Equal(mail.Id, entry.RefId);
    }

    [Fact]
    public async Task CallLog_AgentFilter_MatchesBothSides()
    {
        var (store, _, events, _) = Create();
        await store.SendAsync("agent-a", "agent-b", "s1", "b1");
        await store.SendAsync("agent-b", "agent-a", "s2", "b2");

        // agent-a 既是 s1 的发件方、也是 s2 的收件方：两条都应命中。
        var involved = await events.QueryCallLogAsync(kind: "mail.send", agent: "agent-a");
        Assert.Equal(2, involved.Count);

        // 未参与的 Agent 不应命中任何记录。
        var unrelated = await events.QueryCallLogAsync(kind: "mail.send", agent: "agent-z");
        Assert.Empty(unrelated);

        // 不带过滤时返回全部两条。
        var all = await events.QueryCallLogAsync();
        Assert.Equal(2, all.Count);
    }
}
