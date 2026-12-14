using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace AgentDock_App;

/// <summary>
/// 托盘弹窗：自建的无边框圆角悬浮窗口（不使用 Flyout）。
///
/// 为什么不用 Flyout：WinUI 的 Flyout 把弹出窗口底边钉死在锚定元素（托盘图标）上沿，
/// 且弹出窗口自带约 31 DIP 的底部投影内边距——"贴死任务栏"和"露出宿主底色黑块"
/// 这两个问题无论怎么打补丁都会反复出现。
///
/// 自建窗口的三条硬约束（都踩过坑）：
///   1. 位置用 SetWindowPos 绝对定位：底边 = 任务栏上沿 − 16 DIP，水平居中于托盘图标。
///   2. 外观：窗口无边框 + SetWindowRgn 裁出圆角矩形，卡片本身不做圆角、不画描边，
///      这样不会出现"窗口底色从卡片圆角外漏出来一圈白边"的方框观感。
///   3. 关闭：只在用户点窗口以外的地方时关闭；不用失焦事件（点托盘图标后焦点回到任务栏，
///      失焦会立刻关掉刚弹出的窗口，表现为"点了弹不出来"）。
/// </summary>
internal sealed class TrayFlyoutWindow
{
    /// <summary>卡片底边与任务栏上沿的间距（DIP）。实测 Windows 通知卡片为 16 DIP。</summary>
    private const int GapDip = 16;

    private const int WidthDip = 360;
    private const int InitialHeightDip = 320;
    private const int MaxHeightDip = 560;

    /// <summary>窗口圆角半径（DIP），Windows 通知卡片约 8。</summary>
    private const int CornerRadiusDip = 8;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const int VkLeftButton = 0x01;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmWindowCornerRound = 2;
    private const int DwmWindowBorderColor = 34;
    /// <summary>DWMWA_COLOR_NONE：让 DWM 不画窗口边框。</summary>
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);

    /// <summary>托盘点击去抖窗口（毫秒）。一次物理点击可能触发多次 TrayIconSelected。</summary>
    private const int ToggleDebounceMs = 450;

    /// <summary>因"点击窗口外"关闭后，抑制同一次点击重新打开的窗口（毫秒）。</summary>
    private const int OutsideClickSuppressMs = 700;

    /// <summary>显示后忽略"窗口外点击"的宽限（毫秒）——点击托盘图标的那次按下会延续到窗口显示之后。</summary>
    private const int ShowGraceMs = 700;

    private readonly Window _window;
    private readonly TrayStatusControl _content;
    private readonly Border _card;
    private readonly IntPtr _hwnd;

    private bool _applyingSize;
    private DateTimeOffset _lastToggleAt = DateTimeOffset.MinValue;
    private DateTimeOffset _closedByOutsideClickAt = DateTimeOffset.MinValue;
    private DateTimeOffset _ignoreOutsideClickUntil = DateTimeOffset.MinValue;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _outsideClickTimer;

    public TrayFlyoutWindow(AgentDockClient client)
    {
        _content = new TrayStatusControl(client);
        _content.OpenFullPanelRequested += () =>
        {
            Hide();
            FullPanelRequested?.Invoke();
        };
        _content.CloseRequested += Hide;

        // 卡片填满整个窗口：不做圆角、不画描边。圆角由窗口形状（SetWindowRgn）提供，
        // 否则卡片圆角外侧会露出窗口底色，观感像一个带白边的方框窗口。
        var cardBackground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xF5, 0x2A, 0x2A, 0x2C));
        _card = new Border
        {
            Background = cardBackground,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Child = _content
        };

        _window = new Window
        {
            Title = "AgentDock",
            Content = _card,
            ExtendsContentIntoTitleBar = true
        };
        _hwnd = WindowNative.GetWindowHandle(_window);

        if (_window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        // DWM 圆角（Windows 11）；同时用 SetWindowRgn 兜底，二者取更可靠的裁切效果。
        TryEnableDwmRoundedCorners();
        TryRemoveDwmBorder();

        _window.AppWindow.Resize(new SizeInt32(DipToPx(WidthDip), DipToPx(InitialHeightDip)));
        ApplyRoundedRegion();

        _card.SizeChanged += (_, _) => ApplyContentSize();

        // 关闭策略：轮询检测"窗口外左键按下"。不装全局钩子，也不依赖失焦事件。
        _outsideClickTimer = _content.DispatcherQueue.CreateTimer();
        _outsideClickTimer.Interval = TimeSpan.FromMilliseconds(110);
        _outsideClickTimer.Tick += (_, _) => PollOutsideClick();

        _window.AppWindow.Closing += (_, args) =>
        {
            args.Cancel = true;
            Hide();
        };
    }

    public event Action? FullPanelRequested;

    public event Action? Closed;

    public bool IsVisible => _window.AppWindow.IsVisible;

    public void Toggle()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastToggleAt < TimeSpan.FromMilliseconds(ToggleDebounceMs))
        {
            return;
        }
        _lastToggleAt = now;

        if (IsVisible)
        {
            Hide();
            return;
        }

        // 这次点击刚刚把弹窗关掉（点了窗口外），不再重新打开。
        if (now - _closedByOutsideClickAt < TimeSpan.FromMilliseconds(OutsideClickSuppressMs))
        {
            return;
        }

        Show();
    }

    public void Show()
    {
        try
        {
            ApplyContentSize();
            PositionAboveTaskbar();
            _window.AppWindow.Show();
            _window.Activate();
            _ignoreOutsideClickUntil = DateTimeOffset.UtcNow.AddMilliseconds(ShowGraceMs);
            _outsideClickTimer?.Start();

            // 首次布局后内容高度才准确，再校正一次尺寸与位置。
            DispatcherQueue().TryEnqueue(() =>
            {
                ApplyContentSize();
                PositionAboveTaskbar();
            });
        }
        catch (Exception ex)
        {
            AgentDockLog.Write("TrayFlyoutWindow.Show failed: " + ex);
        }
    }

    public void Hide()
    {
        try
        {
            _outsideClickTimer?.Stop();
            _window.AppWindow.Hide();
            Closed?.Invoke();
        }
        catch (Exception ex)
        {
            AgentDockLog.Write("TrayFlyoutWindow.Hide failed: " + ex.Message);
        }
    }

    /// <summary>轮询：左键按下且光标在窗口外 → 关闭。</summary>
    private void PollOutsideClick()
    {
        if (!IsVisible)
        {
            return;
        }
        if (DateTimeOffset.UtcNow < _ignoreOutsideClickUntil)
        {
            return;
        }
        if ((NativeMethods.GetAsyncKeyState(VkLeftButton) & 0x8000) == 0)
        {
            return;
        }
        if (!NativeMethods.GetCursorPos(out var cursor) || !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        var inside = cursor.X >= rect.Left && cursor.X < rect.Right
            && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
        if (inside)
        {
            return;
        }

        Hide();
        _closedByOutsideClickAt = DateTimeOffset.UtcNow;
    }

    private Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue() => _content.DispatcherQueue;

    private double Scale => _content.XamlRoot?.RasterizationScale ?? GetDpiScale(_hwnd);

    private int DipToPx(int dip) => (int)Math.Round(dip * Scale);

    /// <summary>按内容实测高度调整窗口高度；底边位置固定，改完高度后重新定位。</summary>
    private void ApplyContentSize()
    {
        if (_applyingSize)
        {
            return;
        }

        var actual = _card.ActualHeight;
        if (double.IsNaN(actual) || actual < 60)
        {
            return;
        }

        var targetHeightPx = DipToPx((int)Math.Round(Math.Clamp(actual, 120, MaxHeightDip)));
        if (Math.Abs(targetHeightPx - _window.AppWindow.Size.Height) <= 2)
        {
            return;
        }

        try
        {
            _applyingSize = true;
            _window.AppWindow.Resize(new SizeInt32(DipToPx(WidthDip), targetHeightPx));
            ApplyRoundedRegion();
            PositionAboveTaskbar();
        }
        catch (Exception ex)
        {
            AgentDockLog.Write("TrayFlyoutWindow.ApplyContentSize failed: " + ex.Message);
        }
        finally
        {
            _applyingSize = false;
        }
    }

    /// <summary>底边 = 任务栏上沿 − 16 DIP，水平居中于托盘图标（用光标位置近似）。</summary>
    private void PositionAboveTaskbar()
    {
        var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !NativeMethods.GetWindowRect(taskbar, out var taskbarRect))
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            cursor = new NativeMethods.POINT { X = taskbarRect.Right - 200, Y = taskbarRect.Top };
        }

        var size = _window.AppWindow.Size;
        var gapPx = (int)Math.Round(GapDip * Scale);

        var x = cursor.X - size.Width / 2;
        var y = taskbarRect.Top - gapPx - size.Height;

        var display = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        x = Math.Clamp(x, work.X + 8, Math.Max(work.X + 8, work.X + work.Width - size.Width - 8));
        y = Math.Max(work.Y + 8, y);

        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>把窗口形状裁成圆角矩形——这是"看起来像系统弹层"的关键，且不依赖主题底色。</summary>
    private void ApplyRoundedRegion()
    {
        try
        {
            var size = _window.AppWindow.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                return;
            }
            var radiusPx = Math.Max(2, DipToPx(CornerRadiusDip) * 2);
            // 右/下边界 +1 避免最后一列像素被裁掉。
            var region = NativeMethods.CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, radiusPx, radiusPx);
            if (region == IntPtr.Zero)
            {
                return;
            }
            if (NativeMethods.SetWindowRgn(_hwnd, region, true) == 0)
            {
                NativeMethods.DeleteObject(region);
            }
        }
        catch (Exception ex)
        {
            AgentDockLog.Write("TrayFlyoutWindow.ApplyRoundedRegion failed: " + ex.Message);
        }
    }

    private void TryEnableDwmRoundedCorners()
    {
        try
        {
            var preference = DwmWindowCornerRound;
            _ = NativeMethods.DwmSetWindowAttribute(_hwnd, DwmWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
            // 旧系统不支持时由 SetWindowRgn 兜底。
        }
    }

    /// <summary>
    /// 去掉 DWM 自己画的 1px 窗口边框。
    /// 深色卡片上这圈边框是浅色的（浅色主题下为 #F0F0F0），观感就是一个"白边方框窗口"。
    /// </summary>
    private void TryRemoveDwmBorder()
    {
        try
        {
            var none = DwmColorNone;
            _ = NativeMethods.DwmSetWindowAttribute(_hwnd, DwmWindowBorderColor, ref none, sizeof(int));
        }
        catch
        {
        }
    }

    private static double GetDpiScale(IntPtr hwnd)
    {
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string? className, string? windowName);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

        [DllImport("user32.dll")]
        public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        public struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        public struct POINT
        {
            public int X, Y;
        }
    }
}
