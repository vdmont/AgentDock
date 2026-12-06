using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentDock.Core;

public static class AgentLaunchRunner
{
    private const int MaxCapturedCharacters = 262144;

    public static async IAsyncEnumerable<AgentRuntimeEvent> RunAsync(
        RemoteTaskPayload payload,
        AgentLaunchSpec launchSpec,
        TimeSpan timeout,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo(launchSpec.Command)
        {
            WorkingDirectory = launchSpec.WorkingDirectory ?? payload.WorkspacePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in launchSpec.Args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动已保存的 Agent 启动规格。");
        var timedOut = 0;
        using var timer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref timedOut, 1) == 0)
            {
                TryKill(process);
            }
        }, null, timeout, Timeout.InfiniteTimeSpan);

        try
        {
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            jsonOptions.Converters.Add(new JsonStringEnumConverter());
            var requestJson = JsonSerializer.Serialize(payload, jsonOptions);
            await process.StandardInput.WriteLineAsync(requestJson.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();

            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            string? completedSummary = null;
            string? failure = null;
            var captured = 0;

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

                captured += line.Length + 1;
                var raw = captured <= MaxCapturedCharacters ? line : null;
                var parsed = TryParseEvent(line, out var type, out var text);
                if (!parsed)
                {
                    yield return new AgentRuntimeEvent(payload.AgentId, AgentRuntimeEventKind.Output, line, DateTimeOffset.UtcNow, payload.TaskId, raw);
                    continue;
                }

                switch (type)
                {
                    case "progress":
                        yield return new AgentRuntimeEvent(payload.AgentId, AgentRuntimeEventKind.Progress, text, DateTimeOffset.UtcNow, payload.TaskId, raw);
                        break;
                    case "completed":
                        completedSummary = text;
                        yield return new AgentRuntimeEvent(payload.AgentId, AgentRuntimeEventKind.Completed, text, DateTimeOffset.UtcNow, payload.TaskId, raw);
                        break;
                    case "failed":
                    case "error":
                        failure = text;
                        yield return new AgentRuntimeEvent(payload.AgentId, AgentRuntimeEventKind.Failed, text, DateTimeOffset.UtcNow, payload.TaskId, raw);
                        break;
                    default:
                        yield return new AgentRuntimeEvent(payload.AgentId, AgentRuntimeEventKind.Output, line, DateTimeOffset.UtcNow, payload.TaskId, raw);
                        break;
                }
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (Volatile.Read(ref timedOut) != 0)
            {
                yield return new AgentRuntimeEvent(payload.AgentId, AgentRuntimeEventKind.Failed, "已保存的 Agent 启动规格执行超时。", DateTimeOffset.UtcNow, payload.TaskId, stderr);
                yield break;
            }
            if (!string.IsNullOrWhiteSpace(failure))
            {
                yield break;
            }
            if (process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"启动进程退出码 {process.ExitCode}。" : stderr.Trim();
                yield return new AgentRuntimeEvent(payload.AgentId, AgentRuntimeEventKind.Failed, detail, DateTimeOffset.UtcNow, payload.TaskId, stderr);
                yield break;
            }
            if (string.IsNullOrWhiteSpace(completedSummary))
            {
                yield return new AgentRuntimeEvent(
                    payload.AgentId,
                    AgentRuntimeEventKind.Failed,
                    "已保存的 Agent 启动规格退出码为 0，但没有提供非空的明确完成结果。",
                    DateTimeOffset.UtcNow,
                    payload.TaskId,
                    stderr);
            }
        }
        finally
        {
            TryKill(process);
        }
    }

    private static bool TryParseEvent(string line, out string type, out string text)
    {
        type = string.Empty;
        text = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            type = (ReadString(root, "type", "status", "event") ?? string.Empty).Trim().ToLowerInvariant();
            text = ReadString(root, "summary", "text", "message", "error") ?? string.Empty;
            return type.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        return null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }
}
