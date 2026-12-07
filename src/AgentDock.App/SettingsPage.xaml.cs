using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AgentDock_App;

public sealed partial class SettingsPage : Page
{
    private bool _syncing;
    private bool _autostartBusy;
    private AutostartStatus _autostartStatus = AutostartStatus.Disabled;

    public SettingsPage()
    {
        InitializeComponent();
        SyncFromSettings();
    }

    private void SyncFromSettings()
    {
        _syncing = true;
        var settings = AppSettings.Instance;
        RunServiceToggle.IsOn = settings.RunLocalService;
        LaunchWindowToggle.IsOn = settings.LaunchMainWindow;
        AutostartWindowToggle.IsOn = settings.LaunchMainWindowOnAutostart;
        DesktopShortcutToggle.IsOn = settings.DesktopShortcut;

        DataFolderText.Text = "数据目录：" + GetDataDirectory();
        VersionText.Text = "版本 " + GetDisplayVersion();
        _syncing = false;

        _ = RefreshAutostartAsync();
    }

    private async Task RefreshAutostartAsync()
    {
        _autostartBusy = true;
        AutostartToggle.IsEnabled = false;
        try
        {
            var status = await AutostartManager.GetStatusAsync();
            ApplyAutostart(status);
            AppSettings.Instance.Autostart = status == AutostartStatus.Enabled;
        }
        catch (Exception ex)
        {
            AutostartStatusText.Text = "读取开机自启动状态失败：" + ex.Message;
        }
        finally
        {
            _autostartBusy = false;
        }
    }

    private void ApplyAutostart(AutostartStatus status)
    {
        _autostartStatus = status;
        AutostartToggle.IsOn = status is AutostartStatus.Enabled;
        AutostartToggle.IsEnabled = status != AutostartStatus.NotSupported;
        AutostartStatusText.Text = status switch
        {
            AutostartStatus.Enabled => ShortcutManager.IsPackaged
                ? "已启用：登录 Windows 后 AgentDock 自动驻留托盘（可在 设置 > 应用 > 启动 中调整）。"
                : "已启用：已将 AgentDock 加入启动文件夹（开发模式回退方案）。",
            AutostartStatus.Disabled => "已关闭。",
            AutostartStatus.DisabledByUser => "已由用户在系统设置中关闭；如需开启，请在 设置 > 应用 > 启动 中允许 AgentDock。",
            AutostartStatus.DisabledByPolicy => "已被系统策略禁用。",
            _ => "当前环境不支持开机自启动。"
        };
    }

    private void ShowStatus(string message, Microsoft.UI.Xaml.Controls.InfoBarSeverity severity)
    {
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.IsOpen = true;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
    }

    private void RunServiceToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        AppSettings.Instance.RunLocalService = RunServiceToggle.IsOn;
        AppSettings.Save();
        ShowStatus(
            RunServiceToggle.IsOn
                ? "下次启动 AgentDock 时将自动拉起本地服务。"
                : "下次启动 AgentDock 时将不再启动本地服务。",
            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational);
    }

    private void LaunchWindowToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        AppSettings.Instance.LaunchMainWindow = LaunchWindowToggle.IsOn;
        AppSettings.Save();
    }

    private void AutostartWindowToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }
        AppSettings.Instance.LaunchMainWindowOnAutostart = AutostartWindowToggle.IsOn;
        AppSettings.Save();
    }

    private async void AutostartToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || _autostartBusy)
        {
            return;
        }

        var wantEnabled = AutostartToggle.IsOn;
        _autostartBusy = true;
        AutostartToggle.IsEnabled = false;
        AutostartStatusText.Text = "正在更新系统设置…";
        try
        {
            var status = await AutostartManager.SetEnabledAsync(wantEnabled);
            AppSettings.Instance.Autostart = status == AutostartStatus.Enabled;
            AppSettings.Save();
            ApplyAutostart(status);
        }
        catch (Exception ex)
        {
            AutostartStatusText.Text = "设置失败：" + ex.Message;
            AutostartToggle.IsOn = !wantEnabled;
        }
        finally
        {
            _autostartBusy = false;
            AutostartToggle.IsEnabled = _autostartStatus != AutostartStatus.NotSupported;
        }
    }

    private void DesktopShortcutToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        var wantShortcut = DesktopShortcutToggle.IsOn;
        if (wantShortcut)
        {
            if (ShortcutManager.EnsureDesktopShortcut())
            {
                AppSettings.Instance.DesktopShortcut = true;
                AppSettings.Save();
                ShowStatus("已在桌面创建 AgentDock 快捷方式。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success);
            }
            else
            {
                _syncing = true;
                DesktopShortcutToggle.IsOn = false;
                _syncing = false;
                ShowStatus("创建桌面快捷方式失败，详见 ui.log。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
            }
        }
        else
        {
            ShortcutManager.RemoveDesktopShortcut();
            AppSettings.Instance.DesktopShortcut = false;
            AppSettings.Save();
            ShowStatus("已移除桌面快捷方式。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational);
        }
    }

    private void OpenDataFolderButton_Click(object sender, RoutedEventArgs e)
    {
        OpenInExplorer(GetDataDirectory());
    }

    private void OpenLogFileButton_Click(object sender, RoutedEventArgs e)
    {
        OpenInExplorer(GetDataDirectory());
    }

    private static string GetDataDirectory()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgentDock");
        return directory;
    }

    private static void OpenInExplorer(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }

    private static string GetDisplayVersion()
    {
        try
        {
            if (ShortcutManager.IsPackaged)
            {
                var version = Windows.ApplicationModel.Package.Current.Id.Version;
                return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
            }
        }
        catch (Exception)
        {
        }

        var assemblyVersion = typeof(SettingsPage).Assembly.GetName().Version;
        return assemblyVersion is null ? "1.0.0" : $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}";
    }
}
