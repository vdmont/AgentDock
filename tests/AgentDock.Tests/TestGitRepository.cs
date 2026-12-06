using System.Diagnostics;

namespace AgentDock.Tests;

internal static class TestGitRepository
{
    public static string Create()
    {
        var path = Path.Combine(Path.GetTempPath(), "AgentDock.Tests", "repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        Run(path, "init");
        Run(path, "config", "user.email", "tests@example.local");
        Run(path, "config", "user.name", "AgentDock Tests");
        File.WriteAllText(Path.Combine(path, "README.md"), "test");
        Run(path, "add", "--all");
        Run(path, "commit", "-m", "initial");
        return path;
    }

    public static void Run(string workingDirectory, params string[] arguments)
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
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(process.StandardError.ReadToEnd());
        }
    }
}
