using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentDock.Core;

namespace AgentDock.Adapters;

public abstract class CliAgentAdapterBase : IAgentAdapter
{
    private readonly ConcurrentDictionary<string, Process> _processes = new(StringComparer.OrdinalIgnoreCase);

    public abstract AgentInfo Info { get; }

    protected abstract string[] ExecutableNames { get; }

    protected abstract string[] AdditionalExecutablePaths { get; }

    protected abstract ProcessStartInfo CreateStartInfo(AgentExecutionContext context);

    protected virtual ValueTask PrepareWorkspaceAsync(AgentExecutionContext context) => ValueTask.CompletedTask;

    protected virtual ValueTask CleanupWorkspaceAsync(AgentExecutionContext context) => ValueTask.CompletedTask;

    protected virtual AgentRuntimeEvent? ParseLine(string line, AgentExecutionContext context) => null;

    public async ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        var executable = FindExecutable();
        return executable is not null
            && await ValidateExecutableAsync(executable, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AgentRuntimeEvent> ExecuteAsync(
        AgentExecutionContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var executable = FindExecutable()
            ?? throw new FileNotFoundException($"{Info.DisplayName} CLI 未安装或不在 PATH 中。");
        if (!await ValidateExecutableAsync(executable, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"{Info.DisplayName} 未通过真实性探测。");
        }

        await PrepareWorkspaceAsync(context).ConfigureAwait(false);
        Process? process = null;
        try
        {
            var startInfo = CreateStartInfo(context);
            startInfo.FileName = executable;
            startInfo.WorkingDirectory = context.WorkspacePath;
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.CreateNoWindow = true;
            startInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
            startInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;

            var token = Environment.GetEnvironmentVariable("AGENTDOCK_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
            {
                startInfo.Environment["AGENTDOCK_TOKEN"] = token;
            }

            process = Process.Start(startInfo) ?? throw new InvalidOperationException($"无法启动 {Info.DisplayName}。");
            _processes[context.TaskId] = process;
            yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Started, $"{Info.DisplayName} 开始执行", DateTimeOffset.UtcNow, context.TaskId);

            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var sawOutput = false;
            var sawCompleted = false;
            var completedSummary = string.Empty;
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                sawOutput = true;
                var runtimeEvent = ParseLine(line, context);
                if (runtimeEvent is not null)
                {
                    if (runtimeEvent.Kind == AgentRuntimeEventKind.Completed)
                    {
                        sawCompleted = true;
                        completedSummary = runtimeEvent.Text;
                    }
                    yield return runtimeEvent with { RawOutput = line };
                }
                else
                {
                    yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Output, line, DateTimeOffset.UtcNow, context.TaskId, line);
                }
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Output, stderr.Trim(), DateTimeOffset.UtcNow, context.TaskId, stderr);
            }

            if (process.ExitCode != 0)
            {
                var error = string.IsNullOrWhiteSpace(stderr) ? "Agent 进程以非零退出码结束。" : stderr.Trim();
                yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Failed, $"{Info.DisplayName} 退出码 {process.ExitCode}：{error}", DateTimeOffset.UtcNow, context.TaskId, stderr);
                yield break;
            }

            if (!sawOutput || !sawCompleted || string.IsNullOrWhiteSpace(completedSummary))
            {
                yield return new AgentRuntimeEvent(
                    context.AgentId,
                    AgentRuntimeEventKind.Failed,
                    $"{Info.DisplayName} 退出码为 0，但没有提供非空的明确完成结果。",
                    DateTimeOffset.UtcNow,
                    context.TaskId);
                yield break;
            }

            yield return new AgentRuntimeEvent(context.AgentId, AgentRuntimeEventKind.Completed, completedSummary, DateTimeOffset.UtcNow, context.TaskId);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }
                }
                process.Dispose();
            }
            _processes.TryRemove(context.TaskId, out _);
            await CleanupWorkspaceAsync(context).ConfigureAwait(false);
        }
    }

    public ValueTask CancelAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (_processes.TryGetValue(taskId, out var process) && !process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
        return ValueTask.CompletedTask;
    }

    protected virtual async ValueTask<bool> ValidateExecutableAsync(string executable, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--version");
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var output = $"{await stdout.ConfigureAwait(false)}\n{await stderr.ConfigureAwait(false)}";
            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            return false;
        }
    }

    protected string? FindExecutable()
    {
        foreach (var name in ExecutableNames)
        {
            var path = FindOnPath(name);
            if (path is not null)
            {
                return path;
            }
        }

        foreach (var path in AdditionalExecutablePaths)
        {
            var expanded = Environment.ExpandEnvironmentVariables(path);
            if (File.Exists(expanded))
            {
                return expanded;
            }
        }

        return null;
    }

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = new[] { string.Empty, ".exe", ".cmd", ".bat" };
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim(), fileName + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    protected static string? ExtractString(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        return null;
    }

    protected static string? FindText(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
                if (value.ValueKind == JsonValueKind.Object)
                {
                    var nested = FindText(value, "text", "message", "content", "summary", "result");
                    if (nested is not null)
                    {
                        return nested;
                    }
                }
            }
        }
        return null;
    }
}
