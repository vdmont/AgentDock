using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WinUIEx;

namespace AgentDock_App;

public sealed partial class MainWindow : Window
{
    private readonly AgentDockClient _client;
    private bool _allowClose;

    public MainWindow()
    {
        _client = ((App)Application.Current).Client;
        AgentDockLog.Write("MainWindow ctor begin");
        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            AgentDockLog.Write($"MainWindow InitializeComponent FAILED: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        AgentDockLog.Write("MainWindow InitializeComponent done");

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // 打包启动时进程工作目录是 system32，必须用绝对路径（安装目录内）。
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Title = "AgentDock";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1120, 760));

        var windowManager = WindowManager.Get(this);
        windowManager.IsVisibleInTray = true;
        windowManager.TrayIconSelected += (_, args) =>
        {
            try
            {
                var statusControl = new TrayStatusControl(_client);
                statusControl.OpenFullPanelRequested += () =>
                {
                    args.Flyout?.Hide();
                    ShowMainWindow();
                };
                statusControl.CloseRequested += () => args.Flyout?.Hide();

                var flyout = new Flyout
                {
                    Content = statusControl,
                    ShowMode = FlyoutShowMode.Transient,
                    FlyoutPresenterStyle = CreateFlyoutPresenterStyle()
                };
                flyout.Opened += (_, _) => Log("Tray flyout opened");
                flyout.Closed += (_, _) => Log("Tray flyout closed");
                args.Flyout = flyout;
                args.Handled = true;
                Log("TrayIconSelected: flyout created");
            }
            catch (Exception ex)
            {
                Log("TrayIconSelected failed: " + ex);
            }
        };
        windowManager.TrayIconContextMenu += (_, args) =>
        {
            var menu = new MenuFlyout();
            var openItem = new MenuFlyoutItem { Text = "打开 AgentDock" };
            openItem.Click += (_, _) => ShowMainWindow();
            menu.Items.Add(openItem);

            var refreshItem = new MenuFlyoutItem { Text = "刷新状态" };
            refreshItem.Click += async (_, _) =>
            {
                await _client.RefreshAsync();
            };
            menu.Items.Add(refreshItem);

            menu.Items.Add(new MenuFlyoutSeparator());
            var exitItem = new MenuFlyoutItem { Text = "退出" };
            exitItem.Click += (_, _) =>
            {
                _allowClose = true;
                Application.Current.Exit();
            };
            menu.Items.Add(exitItem);
            args.Flyout = menu;
        };
        AppWindow.Closing += (_, args) =>
        {
            if (_allowClose)
            {
                return;
            }
            args.Cancel = true;
            AppWindow.Hide();
        };

        RootFrame.Navigate(typeof(MainPage));
        AgentDockLog.Write("MainWindow RootFrame navigated");
        Log("MainWindow initialized");
    }

    public void ShowMainWindow()
    {
        AppWindow.Show();
        Activate();
        Log("MainWindow shown");
    }

    private static void Log(string message)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDock", "ui.log");
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private static Style CreateFlyoutPresenterStyle()
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(FlyoutPresenter.BackgroundProperty, new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0))));
        style.Setters.Add(new Setter(FlyoutPresenter.BorderThicknessProperty, new Thickness(0)));
        return style;
    }
}
