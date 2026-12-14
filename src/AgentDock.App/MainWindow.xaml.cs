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
                    args.Flyout?.Hide();
                    ShowMainWindow();
                };
                statusControl.CloseRequested += () => args.Flyout?.Hide();

                // FlyoutPresenter 本体透明（WinUIEx 把弹窗底边钉在托盘图标矩形上沿，与任务栏零距离），
                // 视觉卡片由 TrayStatusControl 自绘：系统同款深色底 + 边框 + 圆角，
                // 底部留 16 DIP 间隙（实测系统通知卡片与任务栏的距离）。
                var flyout = new Flyout
                {
                    Content = statusControl,
                    ShowMode = FlyoutShowMode.Transient,
                    FlyoutPresenterStyle = CreateTrayFlyoutPresenterStyle()
                };
                flyout.Opened += (_, _) =>
                {
                    Log("Tray flyout opened");
                    StartTrayFlyoutNudge(statusControl);
                };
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

    /// <summary>
    /// 托盘弹窗宿主：FlyoutPresenter 背景为黑色（WinUIEx 宿主窗体是浅色白底，
    /// 透明会露出白条），卡片与任务栏之间 16 DIP 的黑带视觉上=系统通知的投影间隙。
    /// 卡片本体由 TrayStatusControl 自绘（强制 Dark 主题）。
    /// </summary>
    private static Style CreateTrayFlyoutPresenterStyle()
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(FlyoutPresenter.BackgroundProperty, new SolidColorBrush(Microsoft.UI.Colors.Black)));
        style.Setters.Add(new Setter(FlyoutPresenter.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(FlyoutPresenter.CornerRadiusProperty, new CornerRadius(0)));
        style.Setters.Add(new Setter(FlyoutPresenter.MinWidthProperty, 0.0));
        return style;
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _flyoutNudgeTimer;

    /// <summary>
    /// WinUIEx 把弹出窗口底边钉在托盘图标矩形上沿（与任务栏齐平）。
    /// 弹窗打开后在进程内找到该弹出窗口，整体上移 16 DIP（物理像素按缩放换算），
    /// 卡片与任务栏之间就是真实桌面间隙（系统通知同款）。
    /// </summary>
    private void StartTrayFlyoutNudge(TrayStatusControl statusControl)
    {
        _flyoutNudgeTimer?.Stop();
        var timer = DispatcherQueue.CreateTimer();
        var ticks = 0;
        timer.Interval = TimeSpan.FromMilliseconds(200);
        timer.Tick += (_, _) =>
        {
            ticks++;
            // 持续重申定位约 3 秒（XAML 可能在开场动画结束后回弹一次）。
            var applied = TryNudgeTrayFlyoutWindow(16);
            Log($"flyout nudge tick {ticks}: applied={applied}");
            if (ticks >= 15)
            {
                timer.Stop();
            }
        };
        timer.Start();
        _flyoutNudgeTimer = timer;
    }

    private static IntPtr FindFlyoutPopupWindow()
    {
        var pid = Environment.ProcessId;
        IntPtr found = IntPtr.Zero;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (found != IntPtr.Zero) return true;
            if (!NativeMethods.IsWindowVisible(hwnd)) return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid != pid) return true;
            var className = NativeMethods.GetClassName(hwnd);
            if (className != "Microsoft.UI.Content.PopupWindowSiteBridge") return true;
            if (!NativeMethods.GetWindowRect(hwnd, out var rect)) return true;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width is >= 400 and <= 900 && height is >= 150 and <= 900)
            {
                found = hwnd;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static bool TryNudgeTrayFlyoutWindow(int gapDip)
    {
        var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !NativeMethods.GetWindowRect(taskbar, out var taskbarRect))
        {
            return false;
        }

        var popup = FindFlyoutPopupWindow();
        if (popup == IntPtr.Zero)
        {
            AgentDockLog.Write("flyout nudge: popup window not found");
            return false;
        }
        var root = NativeMethods.GetAncestor(popup, 2 /* GA_ROOT */);
        var target = root != IntPtr.Zero ? root : popup;
        if (!NativeMethods.GetWindowRect(target, out var rect))
        {
            return false;
        }

        // XAML 弹出窗口底部自带约 31 DIP 的投影内边距（实测：窗口底边 1504，卡片可见底边 1457）。
        // 目标：卡片可见底边 = 任务栏上沿 - gapDip。窗口底边需再下探 shadowPadDip。
        const int ShadowPadDip = 31;
        var scale = NativeMethods.GetDpiForWindow(target) / 96.0;
        var targetBottom = (int)Math.Round(taskbarRect.Top - (gapDip - ShadowPadDip) * scale);
        var dy = targetBottom - rect.Bottom;
        if (dy == 0)
        {
            AgentDockLog.Write($"flyout nudge: already at target (bottom={rect.Bottom})");
            return true;
        }
        var ok = NativeMethods.SetWindowPos(target, IntPtr.Zero,
            rect.Left, rect.Top + dy, 0, 0,
            0x0001 | 0x0004 | 0x0010);
        AgentDockLog.Write($"flyout nudge: hwnd={target} dy={dy} ok={ok} bottom {rect.Bottom}->{rect.Bottom + dy}");
        return ok;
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
