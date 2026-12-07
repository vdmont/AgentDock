using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;

namespace AgentDock_App;

public partial class App : Application
{
    private Window? _window;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showUiEvent;
    private DispatcherQueue? _dispatcherQueue;

    public AgentDockClient Client { get; private set; } = null!;

    public MainWindow? MainWindow => _window as MainWindow;

    public App()
    {
        InitializeComponent();
        Application.Current.UnhandledException += (_, e) =>
            AgentDockLog.Write($"UnhandledException: {e.Message}\n{e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AgentDockLog.Write($"AppDomain.UnhandledException: {e.ExceptionObject}");
    }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        AgentDockLog.Write($"OnLaunched begin (packaged={ShortcutManager.IsPackaged})");
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _instanceMutex = new Mutex(true, @"Local\AgentDock.App", out var createdNew);
        if (!createdNew)
        {
            SignalRunningInstanceToShowUi();
            Application.Current.Exit();
            return;
        }

        AppSettings.Load();
        _showUiEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AgentDock.ShowUI");
        StartShowUiListener();

        var autostartLaunch = IsAutostartLaunch();
        AgentDockLog.Write($"OnLaunched autostartLaunch={autostartLaunch}");
        try
        {
            if (AppSettings.Instance.RunLocalService)
            {
                await LocalServiceLauncher.EnsureRunningAsync();
                AgentDockLog.Write("OnLaunched service ready");
            }
        }
        catch (Exception ex)
        {
            Log("Local service startup failed: " + ex.Message);
        }

        Client = new AgentDockClient();
        AgentDockLog.Write("OnLaunched creating MainWindow");
        _window = new MainWindow();
        _window.Activate();

        var showMainWindow = autostartLaunch
            ? AppSettings.Instance.LaunchMainWindowOnAutostart || HasShowUiFlag()
            : AppSettings.Instance.LaunchMainWindow || HasShowUiFlag();
        AgentDockLog.Write($"OnLaunched MainWindow activated, show={showMainWindow}");
        if (!showMainWindow)
        {
            _window.AppWindow.Hide();
        }

        if (AppSettings.Instance.DesktopShortcut && ShortcutManager.IsPackaged)
        {
            ShortcutManager.EnsureDesktopShortcut();
        }

        _ = InitializeClientAsync();
    }

    private void SignalRunningInstanceToShowUi()
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(@"Local\AgentDock.ShowUI");
            existing.Set();
        }
        catch (Exception)
        {
        }
    }

    private void StartShowUiListener()
    {
        var handle = _showUiEvent!;
        var dispatcher = _dispatcherQueue!;
        var listener = new Thread(() =>
        {
            while (handle.WaitOne())
            {
                dispatcher.TryEnqueue(() =>
                    (Application.Current as App)?.MainWindow?.ShowMainWindow());
            }
        })
        {
            IsBackground = true,
            Name = "AgentDock.ShowUiListener"
        };
        listener.Start();
    }

    /// <summary>是否为开机自启动唤醒：MSIX StartupTask 激活，或带 --tray / AGENTDOCK_TRAY=1 的静默启动。</summary>
    private static bool IsAutostartLaunch()
    {
        try
        {
            var currentInstance = AppInstance.GetCurrent();
            var activation = currentInstance.GetActivatedEventArgs();
            if (activation?.Kind == ExtendedActivationKind.StartupTask)
            {
                return true;
            }
        }
        catch (Exception)
        {
        }

        var cli = Environment.GetCommandLineArgs();
        return cli.Any(x => x.Equals("--tray", StringComparison.OrdinalIgnoreCase)
            || x.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
            || Environment.GetEnvironmentVariable("AGENTDOCK_TRAY") == "1";
    }

    private static bool HasShowUiFlag()
    {
        return Environment.GetCommandLineArgs().Any(x => x.Equals("--show", StringComparison.OrdinalIgnoreCase))
            || Environment.GetEnvironmentVariable("AGENTDOCK_SHOW_UI") == "1";
    }

    private async Task InitializeClientAsync()
    {
        try
        {
            await Client.ConnectAsync();
        }
        catch
        {
            // The UI and tray flyout will show the disconnected state and retry on open.
        }
    }

    private static void Log(string message)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDock", "ui.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
