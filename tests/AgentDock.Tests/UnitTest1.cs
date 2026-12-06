using System.Diagnostics;
using AgentDock.Adapters;
using AgentDock.Core;

namespace AgentDock.Tests;

public sealed class AdapterTests
{
    [Fact]
    public async Task CliAdapter_ZeroExitWithoutOutputIsFailure()
    {
        var adapter = new TestCliAdapter("exit /b 0");
        var events = await CollectAsync(adapter);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Failed);
        Assert.DoesNotContain(events, x => x.Kind == AgentRuntimeEventKind.Completed);
    }

    [Fact]
    public async Task CliAdapter_ZeroExitWithoutExplicitCompletionIsFailure()
    {
        var adapter = new TestCliAdapter("echo hello");
        var events = await CollectAsync(adapter);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Output);
        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Failed);
        Assert.DoesNotContain(events, x => x.Kind == AgentRuntimeEventKind.Completed);
    }

    [Fact]
    public async Task CliAdapter_ExplicitNonEmptyCompletionSucceeds()
    {
        var adapter = new TestCliAdapter("echo DONE");
        var events = await CollectAsync(adapter);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Completed && x.Text == "DONE");
        Assert.DoesNotContain(events, x => x.Kind == AgentRuntimeEventKind.Failed);
    }

    [Fact]
    public async Task CliAdapter_NonZeroExitIsFailure()
    {
        var adapter = new TestCliAdapter("exit /b 7");
        var events = await CollectAsync(adapter);

        Assert.Contains(events, x => x.Kind == AgentRuntimeEventKind.Failed);
        Assert.DoesNotContain(events, x => x.Kind == AgentRuntimeEventKind.Completed);
    }

    [Fact]
    public async Task WorkspaceManager_EmptyWorktreeIsNotMergeable()
    {
        var root = CreateGitRepository();
        var worktrees = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", Guid.NewGuid().ToString("N"));
        var manager = new WorkspaceManager(worktrees);
        var workspace = await manager.CreateWorktreeAsync(root, "task-empty");

        Assert.True(workspace.Success);
        Assert.False(await manager.HasChangesAsync(workspace.WorkspacePath));
        var merge = await manager.MergeWorktreeAsync(root, workspace.WorkspacePath, workspace.BranchName, "task-empty");
        Assert.False(merge.Success);
        Assert.Equal("NO_CHANGES", merge.Error);
    }

    [Fact]
    public async Task WorkspaceManager_DetectsUncommittedChanges()
    {
        var root = CreateGitRepository();
        var worktrees = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", Guid.NewGuid().ToString("N"));
        var manager = new WorkspaceManager(worktrees);
        var workspace = await manager.CreateWorktreeAsync(root, "task-change");
        await File.WriteAllTextAsync(Path.Combine(workspace.WorkspacePath, "result.txt"), "real output");

        Assert.True(await manager.HasChangesAsync(workspace.WorkspacePath));
    }

    [Fact]
    public void RegistrationPolicy_RejectsNonLoopbackCallback()
    {
        var request = new AgentRegistrationRequest(
            new AgentInfo("agent-a", "Agent A", "test", "A", "#112233", new AgentCapabilities()),
            "https://example.com/tasks");

        Assert.Throws<InvalidOperationException>(() => AgentRegistrationPolicy.Validate(request));
    }

    [Fact]
    public void RegistrationPolicy_AcceptsLoopbackCallback()
    {
        var request = new AgentRegistrationRequest(
            new AgentInfo("agent-a", "Agent A", "test", "A", "#112233", new AgentCapabilities()),
            "http://127.0.0.1:18800/tasks");

        AgentRegistrationPolicy.Validate(request);
    }

    [Fact]
    public void AgentHub_TracksDynamicRoleAndMessageFlow()
    {
        var hub = new AgentHub();
        hub.RegisterAgent(new AgentInfo("a", "Agent A", "test", "A", "#000000", new AgentCapabilities()));
        hub.RegisterAgent(new AgentInfo("b", "Agent B", "test", "B", "#FFFFFF", new AgentCapabilities()));

        hub.SetState("a", AgentStatus.Working, "leading", "task-1", AgentRole.Leader);
        hub.SetState("b", AgentStatus.Working, "working", "task-2", AgentRole.Worker);
        var message = hub.SendMessage("a", "b", AgentMessageKind.Task, "do work", "task-2");

        Assert.Equal(AgentRole.Leader, hub.GetState("a")!.Role);
        Assert.Equal(AgentRole.Worker, hub.GetState("b")!.Role);
        Assert.Equal("b", message.ToAgentId);
        Assert.Single(hub.Messages);
    }

    private static async Task<List<AgentRuntimeEvent>> CollectAsync(TestCliAdapter adapter)
    {
        var context = new AgentExecutionContext(
            "task-1",
            adapter.Info.Id,
            "test task",
            Environment.CurrentDirectory,
            Environment.CurrentDirectory,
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

    private static string CreateGitRepository()
    {
        var path = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        RunGit(path, "init");
        RunGit(path, "config", "user.email", "tests@example.local");
        RunGit(path, "config", "user.name", "AgentDock Tests");
        File.WriteAllText(Path.Combine(path, "README.md"), "test");
        RunGit(path, "add", "--all");
        RunGit(path, "commit", "-m", "initial");
        return path;
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        using var process = Process.Start(startInfo)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    private sealed class TestCliAdapter : CliAgentAdapterBase
    {
        private readonly string _command;

        public TestCliAdapter(string command)
        {
            _command = command;
        }

        public override AgentInfo Info { get; } = new("test-cli", "Test CLI", "test", "T", "#112233", new AgentCapabilities());

        protected override string[] ExecutableNames => new[] { "cmd.exe" };

        protected override string[] AdditionalExecutablePaths => Array.Empty<string>();

        protected override ProcessStartInfo CreateStartInfo(AgentExecutionContext context)
        {
            var startInfo = new ProcessStartInfo();
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(_command);
            return startInfo;
        }

        protected override ValueTask<bool> ValidateExecutableAsync(string executable, CancellationToken cancellationToken) => ValueTask.FromResult(true);

        protected override AgentRuntimeEvent? ParseLine(string line, AgentExecutionContext context)
        {
            return line == "DONE"
                ? new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Completed, line, DateTimeOffset.UtcNow, context.TaskId)
                : null;
        }
    }
}
