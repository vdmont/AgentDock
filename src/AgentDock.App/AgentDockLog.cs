namespace AgentDock_App;

/// <summary>
/// UI 侧轻量日志，写入 %LOCALAPPDATA%\AgentDock\ui.log。
/// 打包运行时该写入由 MSIX 重定向到包私有数据目录。
/// </summary>
public static class AgentDockLog
{
    private static readonly object Lock = new();

    public static void Write(string message)
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDock", "ui.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            lock (Lock)
            {
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }
}
