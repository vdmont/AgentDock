using System.Diagnostics;
using System.Net.Http;
using System.Text;

namespace AgentDock_App;

internal static class LocalServiceLauncher
{
    private static readonly HttpClient HealthClient = new() { Timeout = TimeSpan.FromSeconds(1) };
    private static readonly object LogLock = new();
    private static Process? _serviceProcess;

    public static async Task EnsureRunningAsync(CancellationToken cancellationToken = default)
    {
        if (await IsHealthyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var serviceExecutable = FindServiceExecutable()
            ?? throw new FileNotFoundException("找不到 AgentDock.Service。请先构建解决方案或运行发布脚本。");
        var serviceDirectory = Path.GetDirectoryName(serviceExecutable)!;
        ProcessStartInfo startInfo;
        if (Path.GetExtension(serviceExecutable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            // 发布包内的自包含服务，直接启动，不依赖机器上的 dotnet 运行时。
            startInfo = new ProcessStartInfo(serviceExecutable)
            {
                WorkingDirectory = serviceDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
        }
        else
        {
            startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = serviceDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(serviceExecutable);
        }

        _serviceProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 AgentDock 本地服务。");
        _serviceProcess.OutputDataReceived += (_, args) => WriteLog(args.Data);
        _serviceProcess.ErrorDataReceived += (_, args) => WriteLog(args.Data);
        _serviceProcess.BeginOutputReadLine();
        _serviceProcess.BeginErrorReadLine();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_serviceProcess.HasExited)
            {
                throw new InvalidOperationException($"AgentDock 本地服务提前退出，退出码 {_serviceProcess.ExitCode}。");
            }
            if (await IsHealthyAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("AgentDock 本地服务未在 30 秒内就绪。");
    }

    private static async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await HealthClient.GetAsync("http://127.0.0.1:18765/health", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private static string? FindServiceExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("AGENTDOCK_SERVICE_DLL");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        foreach (var directory in new[]
                 {
                     AppContext.BaseDirectory,
                     Path.Combine(AppContext.BaseDirectory, "service")
                 })
        {
            var serviceExe = Path.Combine(directory, "AgentDock.Service.exe");
            if (File.Exists(serviceExe))
            {
                return serviceExe;
            }
        }

        var local = Path.Combine(AppContext.BaseDirectory, "AgentDock.Service.dll");
        if (File.Exists(local))
        {
            return local;
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AgentDock.slnx")))
            {
                foreach (var configuration in new[] { "Debug", "Release" })
                {
                    var candidate = Path.Combine(current.FullName, "src", "AgentDock.Service", "bin", configuration, "net11.0", "AgentDock.Service.dll");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            current = current.Parent;
        }

        return null;
    }

    private static void WriteLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDock", "service.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            lock (LogLock)
            {
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {line}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
        }
    }
}
