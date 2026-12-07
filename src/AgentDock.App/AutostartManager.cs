using Windows.ApplicationModel;

namespace AgentDock_App;

public enum AutostartStatus
{
    /// <summary>当前环境不支持开机自启动。</summary>
    NotSupported,
    /// <summary>已启用。</summary>
    Enabled,
    /// <summary>已禁用（默认状态）。</summary>
    Disabled,
    /// <summary>用户在系统设置中禁用；需到 设置 > 应用 > 启动 手动开启。</summary>
    DisabledByUser,
    /// <summary>被系统策略禁用。</summary>
    DisabledByPolicy
}

/// <summary>
/// 开机自启动管理。
/// 打包运行时使用 MSIX StartupTask（设置 > 应用 > 启动 中可见、可控）；
/// 未打包的开发模式回退到启动文件夹快捷方式。
/// 取代旧的 Install-Startup.cmd / uninstall-startup.ps1 脚本。
/// </summary>
internal static class AutostartManager
{
    public const string StartupTaskId = "AgentDockAutostart";

    public static async Task<AutostartStatus> GetStatusAsync()
    {
        if (ShortcutManager.IsPackaged)
        {
            var task = await FindStartupTaskAsync().ConfigureAwait(true);
            return task is null ? AutostartStatus.NotSupported : MapState(task.State);
        }

        return ShortcutManager.StartupShortcutExists()
            ? AutostartStatus.Enabled
            : AutostartStatus.Disabled;
    }

    /// <summary>尝试启用/禁用开机自启动，返回生效后的状态。</summary>
    public static async Task<AutostartStatus> SetEnabledAsync(bool enabled)
    {
        if (!ShortcutManager.IsPackaged)
        {
            if (enabled)
            {
                return ShortcutManager.EnsureStartupShortcut()
                    ? AutostartStatus.Enabled
                    : AutostartStatus.Disabled;
            }

            ShortcutManager.RemoveStartupShortcut();
            return AutostartStatus.Disabled;
        }

        var task = await FindStartupTaskAsync().ConfigureAwait(true);
        if (task is null)
        {
            return AutostartStatus.NotSupported;
        }

        if (enabled)
        {
            if (task.State == StartupTaskState.Enabled || task.State == StartupTaskState.EnabledByPolicy)
            {
                return MapState(task.State);
            }

            var result = await task.RequestEnableAsync();
            return MapState(result);
        }

        if (task.State == StartupTaskState.Enabled)
        {
            task.Disable();
        }

        task = await FindStartupTaskAsync().ConfigureAwait(true);
        return task is null ? AutostartStatus.Disabled : MapState(task.State);
    }

    private static async Task<StartupTask?> FindStartupTaskAsync()
    {
        try
        {
            var tasks = await StartupTask.GetForCurrentPackageAsync();
            foreach (var task in tasks)
            {
                if (task.TaskId == StartupTaskId)
                {
                    return task;
                }
            }
        }
        catch (Exception)
        {
            return null;
        }

        return null;
    }

    private static AutostartStatus MapState(StartupTaskState state) => state switch
    {
        StartupTaskState.Enabled => AutostartStatus.Enabled,
        StartupTaskState.EnabledByPolicy => AutostartStatus.Enabled,
        StartupTaskState.DisabledByUser => AutostartStatus.DisabledByUser,
        StartupTaskState.DisabledByPolicy => AutostartStatus.DisabledByPolicy,
        _ => AutostartStatus.Disabled
    };
}
