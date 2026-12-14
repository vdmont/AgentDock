using AgentDock.Core;
using AgentDock.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentDock.Tests;

/// <summary>
/// git 邮箱（MailStore）测试：裸仓库 + 每收件人一个分支 + 游标确认。
/// 全部走真实 git CLI（仓库在临时目录，DataPath 一并隔离）。
/// 注意：AgentDock:DataPath 的语义是**数据库文件路径**，mailbox.git 落在它的父目录；
/// 这里必须给 …/agentdock.db，否则多个测试会共享同一个邮箱仓库而互相污染。
/// </summary>
public sealed class MailStoreTests
{
    private static (MailStore Store, string Root) CreateStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "mail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentDock:DataPath"] = Path.Combine(root, "agentdock.db")
            })
            .Build();
        var store = new MailStore(configuration, new AgentHub(), NullLogger<MailStore>.Instance);
        return (store, root);
    }

    [Fact]
    public async Task Send_AppearsAsUnread_InChronologicalOrder()
    {
        var (store, _) = CreateStore();
        await store.SendAsync("agent-a", "agent-b", "第一封", "hello");
        await store.SendAsync("agent-a", "agent-b", "第二封", "hello again");

        var unread = await store.ListAsync("agent-b");
        Assert.Equal(2, unread.Count);
        Assert.True(unread[0].CreatedAt <= unread[1].CreatedAt);
        Assert.Equal("第一封", unread[0].Subject);
        Assert.All(unread, m => Assert.False(m.Acked));
        Assert.All(unread, m => Assert.Equal("agent-a", m.From));
        Assert.All(unread, m => Assert.False(string.IsNullOrWhiteSpace(m.CommitSha)));
    }

    [Fact]
    public async Task Ack_AdvancesCursor_AndRemainingCounts()
    {
        var (store, _) = CreateStore();
        var first = await store.SendAsync("agent-a", "agent-b", "m1", "1");
        await store.SendAsync("agent-a", "agent-b", "m2", "2");

        var (cursor, remaining) = await store.AckAsync("agent-b", first.CommitSha);
        Assert.False(string.IsNullOrWhiteSpace(cursor));
        Assert.Equal(1, remaining); // 只剩 m2

        var unread = await store.ListAsync("agent-b");
        var message = Assert.Single(unread);
        Assert.Equal("m2", message.Subject);

        var all = await store.ListAsync("agent-b", includeAcked: true);
        Assert.Equal(2, all.Count);
        Assert.Contains(all, m => m.Subject == "m1" && m.Acked);
    }

    [Fact]
    public async Task Mailboxes_Are_Isolated_Per_Agent()
    {
        var (store, _) = CreateStore();
        await store.SendAsync("agent-a", "agent-b", "to-b", "b");
        await store.SendAsync("agent-a", "agent-c", "to-c", "c");

        var inboxB = await store.ListAsync("agent-b");
        var inboxC = await store.ListAsync("agent-c");
        Assert.Single(inboxB);
        Assert.Single(inboxC);
        Assert.Equal("to-b", inboxB[0].Subject);
        Assert.Equal("to-c", inboxC[0].Subject);
    }

    [Fact]
    public async Task Reply_Chain_Preserves_InReplyTo()
    {
        var (store, _) = CreateStore();
        var original = await store.SendAsync("agent-a", "agent-b", "问题", "怎么配图标？");
        var reply = await store.SendAsync("agent-b", "agent-a", "答复", "走 vendor-icon 自动提取", inReplyTo: original.Id);

        Assert.Equal(original.Id, reply.InReplyTo);
        var inboxA = await store.ListAsync("agent-a");
        var message = Assert.Single(inboxA);
        Assert.Equal("agent-b", message.From);
        Assert.Equal(original.Id, message.InReplyTo);
    }

    [Fact]
    public async Task Empty_Mailbox_Returns_Empty()
    {
        var (store, _) = CreateStore();
        var inbox = await store.ListAsync("nobody");
        Assert.Empty(inbox);
    }
}
