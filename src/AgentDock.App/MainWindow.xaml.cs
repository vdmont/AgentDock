using System.Runtime.InteropServices;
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
                    HideTrayFlyout();
                    ShowMainWindow();
                };
                statusControl.CloseRequested += () => HideTrayFlyout();

                // 不走 WinUIEx 的 args.Flyout 展示路径（它把排除区钉死在托盘图标矩形上沿，
                // 弹窗必然贴死任务栏）。改为自管 0x0 锚点窗口：锚点放在
                // "任务栏上沿 - 16 DIP" 处，在锚点上 ShowAt 弹出——位置完全由我们控制。
                args.Handled = true;
                Log("TrayIconSelected: showing custom flyout");
                ShowTrayFlyout(statusControl);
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

    private static class NativeMethods
    {
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string className, string? title);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT point);

        public struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder text, int count);

        public static string GetClassName(IntPtr hWnd)
        {
            var builder = new System.Text.StringBuilder(128);
            GetClassName(hWnd, builder, builder.Capacity);
            return builder.ToString();
        }

        public struct RECT
        {
            public int Left, Top, Right, Bottom;
        }
    }

    private Window? _trayFlyoutHost;
    private Flyout? _trayFlyout;

    /// <summary>
    /// 用 0x0 隐形锚点窗口展示托盘 Flyout：锚点放在"任务栏上沿 - 16 DIP"处，
    /// Flyout 以排除区向上排出——可见底边即 16 DIP 间隙处，与系统通知一致。
    /// </summary>
    private void ShowTrayFlyout(TrayStatusControl statusControl)
    {
        try
        {
            _trayFlyoutHost ??= CreateTrayFlyoutHost();
            if (!NativeMethods.GetCursorPos(out var cursor))
            {
                return;
            }
            var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (taskbar == IntPtr.Zero || !NativeMethods.GetWindowRect(taskbar, out var taskbarRect))
            {
                return;
            }

            var scale = statusControl.XamlRoot?.RasterizationScale ?? 1.5;
            var gapPx = (int)Math.Round(16 * scale);
            var flyoutBottom = taskbarRect.Top - gapPx;

            HideTrayFlyout();
            _trayFlyout = new Flyout
            {
                Content = statusControl,
                ShowMode = FlyoutShowMode.Transient,
            };
            _trayFlyout.Closed += (_, _) =>
            {
                Log("Tray flyout closed");
                _trayFlyoutHost?.AppWindow.Hide();
            };

            var exW = (int)Math.Round(48 * scale);
            var exH = (int)Math.Round(48 * scale);
            var anchorX = cursor.X - exW / 2;
            var anchorY = flyoutBottom;
            _trayFlyoutHost.AppWindow.MoveAndResize(
                new Windows.Graphics.RectInt32(anchorX, anchorY, 0, 0),
                Microsoft.UI.Windowing.DisplayArea.GetFromPoint(
                    new Windows.Graphics.PointInt32(anchorX, anchorY),
                    Microsoft.UI.Windowing.DisplayAreaFallback.Primary));

            var grid = (Microsoft.UI.Xaml.Controls.Grid)_trayFlyoutHost.Content;
            grid.ContextFlyout = _trayFlyout;
            _trayFlyoutHost.AppWindow.Show();
            _trayFlyoutHost.Activate();
            _trayFlyout.ShowAt(grid, new FlyoutShowOptions
            {
                Position = new Windows.Foundation.Point(0, 0),
                ExclusionRect = new Windows.Foundation.Rect(0, 0, exW / scale, exH / scale),
            });
            Log($"Tray flyout shown: anchor=({anchorX},{anchorY}) flyoutBottom={flyoutBottom}");
        }
        catch (Exception ex)
        {
            Log("ShowTrayFlyout failed: " + ex);
        }
    }

    private void HideTrayFlyout()
    {
        _trayFlyout?.Hide();
        _trayFlyoutHost?.AppWindow.Hide();
    }

    private Window CreateTrayFlyoutHost()
    {
        var window = new Window();
        var grid = new Microsoft.UI.Xaml.Controls.Grid();
        window.Content = grid;

        window.AppWindow.Hide();
        return window;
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

}
