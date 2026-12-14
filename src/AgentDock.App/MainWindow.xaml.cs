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
                // 不走 WinUIEx 的 args.Flyout 展示路径（它把排除区钉死在托盘图标矩形上沿，
                // 弹窗必然贴死任务栏）。改为自管 1x1 锚点窗口：锚点放在
                // "任务栏上沿 - 16 DIP" 处，在锚点上 ShowAt 弹出——位置完全由我们控制。
                // 宿主窗口与 Flyout 常驻复用；弹窗开着时再点一次 = 关闭。
                args.Handled = true;
                Log("TrayIconSelected: toggle tray flyout");
                ShowTrayFlyout();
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
    private Microsoft.UI.Xaml.Controls.Grid? _trayFlyoutHostGrid;
    private Flyout? _trayFlyout;
    private TrayStatusControl? _trayStatusControl;

    /// <summary>
    /// 用 0x0 隐形锚点窗口展示托盘 Flyout：锚点放在"任务栏上沿 - 16 DIP"处，
    /// Flyout 以排除区向上排出——可见底边即 16 DIP 间隙处，与系统通知一致。
    /// </summary>
    private void ShowTrayFlyout()
    {
        try
        {
            _trayFlyoutHost ??= CreateTrayFlyoutHost();

            // 弹窗已开：本次点击=关闭（切换语义）。
            if (_trayFlyout is { IsOpen: true })
            {
                HideTrayFlyout();
                return;
            }

            if (!NativeMethods.GetCursorPos(out var cursor))
            {
                return;
            }
            var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (taskbar == IntPtr.Zero || !NativeMethods.GetWindowRect(taskbar, out var taskbarRect))
            {
                return;
            }

            var scale = _trayStatusControl?.XamlRoot?.RasterizationScale ?? 1.5;
            var gapPx = (int)Math.Round(16 * scale);
            var flyoutBottom = taskbarRect.Top - gapPx;
            var exW = (int)Math.Round(48 * scale);
            var exH = (int)Math.Round(48 * scale);
            var anchorX = cursor.X - exW / 2;
            var anchorY = flyoutBottom;

            // 1x1 物理像素的锚点窗口（0x0 会让 ShowAt 抛参数错误），落在排除区左上角。
            _trayFlyoutHost.AppWindow.MoveAndResize(
                new Windows.Graphics.RectInt32(anchorX, anchorY, 1, 1),
                Microsoft.UI.Windowing.DisplayArea.GetFromPoint(
                    new Windows.Graphics.PointInt32(anchorX, anchorY),
                    Microsoft.UI.Windowing.DisplayAreaFallback.Primary));
            _trayFlyoutHost.AppWindow.Show();
            _trayFlyoutHost.Activate();

            var grid = (Microsoft.UI.Xaml.Controls.Grid)_trayFlyoutHost.Content;
            // WinUI Flyout 关闭后旧实例不可复用——每次打开新建包装（内容控件常驻复用）。
            var flyout = new Flyout
            {
                Content = _trayStatusControl,
                ShowMode = FlyoutShowMode.Transient,
            };
            flyout.Closed += (_, _) => Log("Tray flyout closed");
            _trayFlyout = flyout;
            grid.ContextFlyout = flyout;
            flyout.ShowAt(grid, new FlyoutShowOptions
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
        // 只关 Flyout；宿主窗口保持 1x1 常驻（隐藏再显示会让 ShowAt 抛参数错误）。
        _trayFlyout?.Hide();
    }

    private Window CreateTrayFlyoutHost()
    {
        var window = new Window();
        var grid = new Microsoft.UI.Xaml.Controls.Grid();
        window.Content = grid;
        _trayFlyoutHostGrid = grid;

        _trayStatusControl = new TrayStatusControl(_client);
        _trayStatusControl.OpenFullPanelRequested += () =>
        {
            HideTrayFlyout();
            ShowMainWindow();
        };
        _trayStatusControl.CloseRequested += () => HideTrayFlyout();

        _trayFlyout = new Flyout
        {
            Content = _trayStatusControl,
            ShowMode = FlyoutShowMode.Transient,
        };
        _trayFlyout.Closed += (_, _) => Log("Tray flyout closed");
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
