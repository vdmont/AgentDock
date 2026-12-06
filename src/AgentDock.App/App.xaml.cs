using Microsoft.UI.Xaml;

namespace AgentDock_App;

public partial class App : Application
{
    private Window? _window;
    private Mutex? _instanceMutex;

    public AgentDockClient Client { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        _instanceMutex = new Mutex(true, @"Local\AgentDock.App", out var createdNew);
        if (!createdNew)
        {
            Application.Current.Exit();
            return;
        }

        try
        {
            await LocalServiceLauncher.EnsureRunningAsync();
        }
        catch (Exception ex)
        {
            Log("Local service startup failed: " + ex.Message);
        }

        Client = new AgentDockClient();
        _window = new MainWindow();
        _window.Activate();

        var showMainWindow = args.Arguments.Contains("--show", StringComparison.OrdinalIgnoreCase)
            || Environment.GetCommandLineArgs().Any(x => x.Equals("--show", StringComparison.OrdinalIgnoreCase))
            || Environment.GetEnvironmentVariable("AGENTDOCK_SHOW_UI") == "1";
        if (!showMainWindow)
        {
            _window.AppWindow.Hide();
        }

        _ = InitializeClientAsync();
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
