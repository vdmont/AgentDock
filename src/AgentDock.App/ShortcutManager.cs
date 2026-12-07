using Windows.ApplicationModel;

namespace AgentDock_App;

/// <summary>
/// 桌面快捷方式与启动文件夹快捷方式的创建/删除。
/// 打包运行时指向应用执行别名或 shell:AppsFolder（AUMID），
/// 未打包（开发模式）时直接指向构建输出的 exe。
/// </summary>
internal static class ShortcutManager
{
    private const string ShortcutFileName = "AgentDock.lnk";
    private const string ShortcutDescription = "AgentDock 本地多 Agent 调度中枢";
    private const string AppExecutionAlias = "AgentDock.exe";

    private static bool? _isPackaged;

    /// <summary>当前进程是否具有 MSIX 包标识。</summary>
    public static bool IsPackaged
    {
        get
        {
            _isPackaged ??= CheckIsPackaged();
            return _isPackaged.Value;
        }
    }

    private static bool CheckIsPackaged()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static string DesktopShortcutPath => Path.Combine(GetDesktopDirectory(), ShortcutFileName);

    public static string StartupShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), ShortcutFileName);

    public static bool DesktopShortcutExists()
    {
        try
        {
            return File.Exists(DesktopShortcutPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool StartupShortcutExists()
    {
        try
        {
            return File.Exists(StartupShortcutPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>确保桌面快捷方式存在，返回是否成功。</summary>
    public static bool EnsureDesktopShortcut()
    {
        return EnsureShortcut(DesktopShortcutPath, includeTrayArgument: false);
    }

    public static void RemoveDesktopShortcut()
    {
        RemoveShortcut(DesktopShortcutPath);
    }

    /// <summary>启动文件夹快捷方式（仅未打包模式的开机自启动回退；传入 --tray 保持静默驻留）。</summary>
    public static bool EnsureStartupShortcut()
    {
        return EnsureShortcut(StartupShortcutPath, includeTrayArgument: true);
    }

    public static void RemoveStartupShortcut()
    {
        RemoveShortcut(StartupShortcutPath);
    }

    private static bool EnsureShortcut(string path, bool includeTrayArgument)
    {
        try
        {
            var (target, arguments, icon, workDir) = ResolveTarget(includeTrayArgument);
            CreateShortcut(path, target, arguments, icon, workDir);
            return true;
        }
        catch (Exception ex)
        {
            Log($"创建快捷方式失败 {path}: {ex.Message}");
            return false;
        }
    }

    private static void RemoveShortcut(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Log($"删除快捷方式失败 {path}: {ex.Message}");
        }
    }

    private static (string Target, string Arguments, string Icon, string WorkDir) ResolveTarget(bool includeTrayArgument)
    {
        if (IsPackaged)
        {
            var icon = Path.Combine(Package.Current.InstalledPath, "Assets", "AppIcon.ico");
            var alias = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", AppExecutionAlias);
            if (File.Exists(alias))
            {
                return (alias, string.Empty, alias, string.Empty);
            }

            var aumid = AppInfo.Current.AppUserModelId;
            return ("explorer.exe", $"shell:AppsFolder\\{aumid}", icon, string.Empty);
        }

        var exe = Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, "AgentDock.App.exe");
        var arguments = includeTrayArgument ? "--tray" : string.Empty;
        return (exe, arguments, exe, Path.GetDirectoryName(exe) ?? string.Empty);
    }

    private static void CreateShortcut(string path, string target, string arguments, string icon, string workDir)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell COM 组件不可用。");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(path);
        shortcut.TargetPath = target;
        if (!string.IsNullOrEmpty(arguments))
        {
            shortcut.Arguments = arguments;
        }
        if (!string.IsNullOrEmpty(icon))
        {
            shortcut.IconLocation = icon;
        }
        if (!string.IsNullOrEmpty(workDir))
        {
            shortcut.WorkingDirectory = workDir;
        }
        shortcut.Description = ShortcutDescription;
        shortcut.WindowStyle = 1;
        shortcut.Save();
    }

    private static string GetDesktopDirectory()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    private static void Log(string message)
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDock", "ui.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} [shortcut] {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
