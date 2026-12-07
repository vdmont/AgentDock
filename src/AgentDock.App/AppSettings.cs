using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentDock_App;

/// <summary>
/// 应用级设置。保存于 %LOCALAPPDATA%\AgentDock\settings.json；
/// 打包（MSIX）运行时由系统重定向到包私有数据目录，应用与服务读取到同一份。
/// 之前由 AgentDock.cmd / Install-Startup.cmd 等脚本承担的一键启动、
/// 开机自启动等行为，全部迁移为这里的可调选项，并在设置页中开放。
/// </summary>
public sealed class AppSettings
{
    private static readonly object SaveLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static AppSettings Instance { get; private set; } = new();

    /// <summary>正常启动（双击图标、开始菜单）时是否打开主窗口。默认打开。</summary>
    [JsonPropertyName("launchMainWindow")]
    public bool LaunchMainWindow { get; set; } = true;

    /// <summary>开机自启动启动时是否打开主窗口。默认只驻留托盘。</summary>
    [JsonPropertyName("launchMainWindowOnAutostart")]
    public bool LaunchMainWindowOnAutostart { get; set; } = false;

    /// <summary>启动时自动拉起本地 AgentDock.Service（一键启动）。</summary>
    [JsonPropertyName("runLocalService")]
    public bool RunLocalService { get; set; } = true;

    /// <summary>维护桌面快捷方式（打包后首次运行自动创建）。</summary>
    [JsonPropertyName("desktopShortcut")]
    public bool DesktopShortcut { get; set; } = true;

    /// <summary>开机自启动（打包后映射到系统 StartupTask）。</summary>
    [JsonPropertyName("autostart")]
    public bool Autostart { get; set; } = false;

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDock",
        "settings.json");

    public static void Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                Instance = new AppSettings();
                return;
            }

            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions);
            Instance = loaded ?? new AppSettings();
        }
        catch (Exception)
        {
            Instance = new AppSettings();
        }
    }

    public static void Save()
    {
        lock (SaveLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Instance, JsonOptions));
            }
            catch (Exception)
            {
                // 设置写入失败不影响主流程；下次修改时重试。
            }
        }
    }
}
