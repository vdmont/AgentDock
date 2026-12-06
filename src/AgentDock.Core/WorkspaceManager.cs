using System.Diagnostics;

namespace AgentDock.Core;

public sealed record WorkspaceCreationResult(bool Success, string WorkspacePath, string BranchName, string? Error = null);

public sealed record WorkspaceMergeResult(bool Success, string Summary, string? Error = null, bool HasConflict = false);

public sealed class WorkspaceManager
{
    private readonly string _worktreeRoot;

    public WorkspaceManager(string? worktreeRoot = null)
    {
        _worktreeRoot = worktreeRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgentDock",
            "worktrees");
    }

    public async Task<WorkspaceCreationResult> CreateWorktreeAsync(
        string repositoryPath,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var root = await FindRepositoryRootAsync(repositoryPath, cancellationToken).ConfigureAwait(false);
            var safeTaskId = Sanitize(taskId);
            var workspacePath = Path.Combine(_worktreeRoot, safeTaskId);
            var branchName = $"agentdock/{safeTaskId}";

            if (Directory.Exists(workspacePath))
            {
                return new WorkspaceCreationResult(false, workspacePath, branchName, "任务工作区已存在。");
            }

            Directory.CreateDirectory(_worktreeRoot);
            var result = await RunGitAsync(root, cancellationToken, "worktree", "add", "-b", branchName, workspacePath, "HEAD")
                .ConfigureAwait(false);

            return result.ExitCode == 0
                ? new WorkspaceCreationResult(true, workspacePath, branchName)
                : new WorkspaceCreationResult(false, workspacePath, branchName, result.StandardError.Trim());
        }
        catch (Exception ex)
        {
            return new WorkspaceCreationResult(false, string.Empty, string.Empty, ex.Message);
        }
    }

    public async Task<WorkspaceMergeResult> MergeWorktreeAsync(
        string repositoryPath,
        string workspacePath,
        string branchName,
        string taskId,
        string? testCommand = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var targetRoot = Path.GetFullPath(repositoryPath);
            var status = await RunGitAsync(targetRoot, cancellationToken, "status", "--porcelain").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(status.StandardOutput))
            {
                return new WorkspaceMergeResult(false, "目标工作区存在未提交修改，已停止自动合并。", "DIRTY_WORKTREE");
            }

            var hasChanges = await HasChangesCoreAsync(targetRoot, workspacePath, cancellationToken).ConfigureAwait(false);
            if (!hasChanges)
            {
                return new WorkspaceMergeResult(false, "NoChanges", "NO_CHANGES");
            }

            if (!string.IsNullOrWhiteSpace(testCommand))
            {
                var testResult = await RunShellAsync(workspacePath, testCommand, cancellationToken).ConfigureAwait(false);
                if (testResult.ExitCode != 0)
                {
                    return new WorkspaceMergeResult(false, "合并前测试失败。", testResult.StandardError.Trim());
                }
            }

            var changes = await RunGitAsync(workspacePath, cancellationToken, "status", "--porcelain").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(changes.StandardOutput))
            {
                await RunGitAsync(workspacePath, cancellationToken, "add", "--all").ConfigureAwait(false);
                var commit = await RunGitAsync(
                    workspacePath,
                    cancellationToken,
                    "commit",
                    "-m",
                    $"AgentDock: complete task {taskId}").ConfigureAwait(false);
                if (commit.ExitCode != 0)
                {
                    return new WorkspaceMergeResult(false, "无法提交 Agent 工作区修改。", commit.StandardError.Trim());
                }
            }

            var merge = await RunGitAsync(targetRoot, cancellationToken, "merge", "--no-ff", branchName, "-m", $"AgentDock: merge task {taskId}")
                .ConfigureAwait(false);
            if (merge.ExitCode == 0)
            {
                return new WorkspaceMergeResult(true, "已合并到主工作区。");
            }

            var hasConflict = merge.StandardOutput.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase)
                || merge.StandardError.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase);
            return new WorkspaceMergeResult(false, "自动合并失败。", merge.StandardError.Trim(), hasConflict);
        }
        catch (Exception ex)
        {
            return new WorkspaceMergeResult(false, "合并过程中发生异常。", ex.Message);
        }
    }

    public async Task<WorkspaceMergeResult> CommitChangesAsync(
        string workspacePath,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var changes = await RunGitAsync(workspacePath, cancellationToken, "status", "--porcelain").ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(changes.StandardOutput))
        {
            return new WorkspaceMergeResult(true, "NoChanges");
        }

        var add = await RunGitAsync(workspacePath, cancellationToken, "add", "--all").ConfigureAwait(false);
        if (add.ExitCode != 0)
        {
            return new WorkspaceMergeResult(false, "无法暂存 Agent 工作区修改。", add.StandardError.Trim());
        }

        var commit = await RunGitAsync(
            workspacePath,
            cancellationToken,
            "commit",
            "-m",
            $"AgentDock: complete task {taskId}").ConfigureAwait(false);
        return commit.ExitCode == 0
            ? new WorkspaceMergeResult(true, "已提交 Agent 工作区修改。")
            : new WorkspaceMergeResult(false, "无法提交 Agent 工作区修改。", commit.StandardError.Trim());
    }

    public async Task<bool> HasChangesAsync(string targetRoot, string workspacePath, CancellationToken cancellationToken = default)
    {
        return await HasChangesCoreAsync(Path.GetFullPath(targetRoot), Path.GetFullPath(workspacePath), cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> HasChangesAsync(string workspacePath, CancellationToken cancellationToken = default)
    {
        var root = await FindRepositoryRootAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        return await HasChangesCoreAsync(root, workspacePath, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> FindRepositoryRootAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"目录不存在：{fullPath}");
        }

        var result = await RunGitAsync(fullPath, cancellationToken, "worktree", "list", "--porcelain").ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(result.StandardError.Trim());
        }

        var firstWorktree = result.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(x => x.StartsWith("worktree ", StringComparison.Ordinal));
        if (firstWorktree is null)
        {
            throw new InvalidOperationException("无法确定 Git 主工作区。");
        }

        return firstWorktree["worktree ".Length..].Trim();
    }

    private static async Task<bool> HasChangesCoreAsync(string repositoryRoot, string workspacePath, CancellationToken cancellationToken)
    {
        var status = await RunGitAsync(workspacePath, cancellationToken, "status", "--porcelain").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            return true;
        }

        var head = await RunGitAsync(repositoryRoot, cancellationToken, "rev-parse", "HEAD").ConfigureAwait(false);
        var branchHead = await RunGitAsync(workspacePath, cancellationToken, "rev-parse", "HEAD").ConfigureAwait(false);
        if (head.ExitCode != 0 || branchHead.ExitCode != 0)
        {
            throw new InvalidOperationException("无法读取 Git 分支 HEAD。");
        }

        var uniqueCommits = await RunGitAsync(
            workspacePath,
            cancellationToken,
            "rev-list",
            "--count",
            $"{head.StandardOutput.Trim()}..{branchHead.StandardOutput.Trim()}").ConfigureAwait(false);
        return uniqueCommits.ExitCode == 0 && int.TryParse(uniqueCommits.StandardOutput.Trim(), out var count) && count > 0;
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunGitAsync(
        string workingDirectory,
        CancellationToken cancellationToken,
        params string[] arguments)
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

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 git。");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunShellAsync(
        string workingDirectory,
        string command,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/s");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add(command);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动测试命令。");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }
}
