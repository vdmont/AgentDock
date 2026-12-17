using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace AgentDock_App;

/// <summary>
/// 托盘弹窗：自建的无边框悬浮窗口（不使用 Flyout）。
///
/// 为什么不用 Flyout：WinUI 的 Flyout 把弹出窗口底边钉死在锚定元素（托盘图标）上沿，
/// 且弹出窗口自带约 31 DIP 的底部投影内边距——"贴死任务栏"和"露出宿主底色黑块"
/// 这两个问题无论怎么打补丁都会反复出现。
///
/// 与系统弹层对齐的四条硬约束（都踩过坑）：
///   1. 位置用 SetWindowPos 绝对定位：底边 = 任务栏上沿 − 12 DIP，水平居中于光标。
///   2. 材质挂系统丙烯酸（DesktopAcrylicBackdrop，跟随系统主题），卡片自身不画底色；
///      圆角、投影、描边都交给 DWM 的标准框架（标题栏用 WM_NCCALCSIZE 抹掉）。
///      不用 SetWindowRgn（region 会吃掉投影并把圆角裁成锯齿），也不用 SetBorderAndTitleBar(false, false)
///      （它会摘掉 WS_THICKFRAME，圆角与投影一起没了）。
///   3. 高度按内容的"期望高度"测量（Measure + 无限高）。不能用 ActualHeight：卡片被窗口拉伸，
///      ActualHeight 恒等于窗口高度，窗口永远不会跟着内容长高，内容会被裁掉。
///   4. 关闭：轮询"窗口外左键按下" + Esc。不用失焦事件（点托盘图标后焦点回到任务栏，
///      失焦会立刻关掉刚弹出的窗口，表现为"点了弹不出来"）。
/// </summary>
internal sealed class TrayFlyoutWindow
{
    /// <summary>卡片底边与任务栏上沿的间距（DIP）。实测系统快速设置面板为 18 物理像素（150% DPI）= 12 DIP。</summary>
    private const int GapDip = 12;

    private const int WidthDip = 360;
    private const int InitialHeightDip = 240;
    private const int MinHeightDip = 120;
    private const int MaxHeightDip = 560;

    /// <summary>弹出/收起时的位移（DIP）：从任务栏方向滑入。</summary>
    private const int SlideDip = 16;
    private const int OpenDurationMs = 170;
    private const int CloseDurationMs = 90;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private static readonly IntPtr HwndTopMost = new(-1);

    private const int VkLeftButton = 0x01;
    private const int VkEscape = 0x1B;
    private const int WmKeyDown = 0x0100;
    private const int WmNcCalcSize = 0x0083;
    private const int WmNcHitTest = 0x0084;
    private const int WmSysCommand = 0x0112;
    private const int HtClient = 1;
    private const int ScSize = 0xF000;
    private const int ScMove = 0xF010;
    private const int ScMaximize = 0xF030;
    private const int GwlStyle = -16;
    private const int GwlWndProc = -4;
    private const long WsCaption = 0x00C00000;
    private const long WsSysMenu = 0x00080000;
    private const long WsMinimizeBox = 0x00020000;
    private const long WsMaximizeBox = 0x00010000;

    private const int DwmWindowCornerPreference = 33;
    private const int DwmWindowCornerRound = 2;
    private const int DwmBorderColor = 34;
    private const int DwmBorderColorDark = 0x003B3B3B;
    private const int DwmBorderColorLight = 0x00D2D2D2;
    private const int DwmExtendedFrameBounds = 9;

    /// <summary>托盘点击去抖窗口（毫秒）。一次物理点击可能触发多次 TrayIconSelected。</summary>
    private const int ToggleDebounceMs = 450;

    /// <summary>因"点击窗口外"关闭后，抑制同一次点击重新打开的窗口（毫秒）。</summary>
    private const int OutsideClickSuppressMs = 700;

    /// <summary>显示后忽略"窗口外点击"的宽限（毫秒）——点击托盘图标的那次按下会延续到窗口显示之后。</summary>
    private const int ShowGraceMs = 700;

    private const int OutsideClickPollMs = 40;

    private readonly Window _window;
    private readonly TrayStatusControl _content;
    private readonly Border _card;
    private readonly IntPtr _hwnd;
    private readonly WndProcDelegate? _wndProc;

    private IntPtr _originalWndProc;
    private bool _applyingSize;
    private bool _animating;
    private bool _closing;
    private DateTimeOffset _lastToggleAt = DateTimeOffset.MinValue;
    private DateTimeOffset _closedByOutsideClickAt = DateTimeOffset.MinValue;
    private DateTimeOffset _ignoreOutsideClickUntil = DateTimeOffset.MinValue;
    private DispatcherQueueTimer? _outsideClickTimer;
    private DispatcherQueueTimer? _animationTimer;

    private int _animX;
    private int _animFromY;
    private int _animToY;
    private int _animDurationMs;
    private bool _animOpening;
    private DateTimeOffset _animStart;
    private Action? _animCompleted;

    public TrayFlyoutWindow(AgentDockClient client)
    {
        _content = new TrayStatusControl(client);
        _content.OpenFullPanelRequested += () =>
        {
            Hide();
            FullPanelRequested?.Invoke();
        };
        _content.CloseRequested += Hide;
        _content.ContentChanged += ApplyContentSize;

        // 卡片填满整个窗口、不画底色：材质由窗口的系统丙烯酸提供，圆角与投影由 DWM 提供。
        _card = new Border
        {
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Child = _content
        };

        _window = new Window
        {
            Title = "AgentDock",
            Content = _card,
            ExtendsContentIntoTitleBar = true,
            SystemBackdrop = new DesktopAcrylicBackdrop()
        };
        _hwnd = WindowNative.GetWindowHandle(_window);

        // 不动演示器的边框/标题栏开关：圆角、投影、描边都靠 DWM 的标准框架，
        // 而 SetBorderAndTitleBar(false, false) 会连 WS_THICKFRAME 一起摘掉，这三样就全没了。
        // 标题栏与非客户区改在 WndProc 里用 WM_NCCALCSIZE 抹掉。
        ApplyDwmAppearance();
        ApplyWindowStyle();
        _window.AppWindow.Resize(new SizeInt32(DipToPx(WidthDip), DipToPx(InitialHeightDip)));

        _wndProc = OnWindowMessage;
        _originalWndProc = NativeMethods.SetWindowLongPtr(_hwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_wndProc));

        // 关闭策略：轮询检测"窗口外左键按下"。不装全局钩子，也不依赖失焦事件。
        _outsideClickTimer = _content.DispatcherQueue.CreateTimer();
        _outsideClickTimer.Interval = TimeSpan.FromMilliseconds(OutsideClickPollMs);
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
            _closing = false;
            StopAnimation();
            ApplyContentSize();

            var (x, y) = ComputeTargetPosition();
            var slide = DipToPx(SlideDip);
            // 置顶：系统弹层永远压在别的窗口上面，普通顶层窗口会被别的应用盖住。
            NativeMethods.SetWindowPos(_hwnd, HwndTopMost, x, y + slide, 0, 0, SwpNoSize | SwpNoActivate);
            _card.Opacity = 0;

            _window.AppWindow.Show();
            _window.Activate();
            ApplyDwmAppearance();
            ApplyWindowStyle();
            _ignoreOutsideClickUntil = DateTimeOffset.UtcNow.AddMilliseconds(ShowGraceMs);
            // 清掉弹出之前残留的 Esc 标记，否则刚弹出就被误关。
            _ = NativeMethods.GetAsyncKeyState(VkEscape);
            _outsideClickTimer?.Start();

            // 首次布局后内容高度才准确，再校正一次尺寸并开始滑入动画。
            DispatcherQueue().TryEnqueue(() =>
            {
                ApplyContentSize();
                var (finalX, finalY) = ComputeTargetPosition();
                StartAnimation(finalX, finalY + slide, finalY, OpenDurationMs, opening: true, onCompleted: null);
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
            if (_closing || !_window.AppWindow.IsVisible)
            {
                return;
            }

            _closing = true;
            StopAnimation();

            if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
            {
                FinishHide();
                return;
            }

            var slide = DipToPx(SlideDip) / 2;
            StartAnimation(rect.Left, rect.Top, rect.Top + slide, CloseDurationMs, opening: false, onCompleted: FinishHide);
        }
        catch (Exception ex)
        {
            AgentDockLog.Write("TrayFlyoutWindow.Hide failed: " + ex.Message);
        }
    }

    private void FinishHide()
    {
        _closing = false;
        _card.Opacity = 1;
        _window.AppWindow.Hide();
        Closed?.Invoke();
    }

    /// <summary>轮询：Esc，或左键按下且光标在窗口外 → 关闭。两者都走轮询，窗口没拿到焦点时照样生效。</summary>
    private void PollOutsideClick()
    {
        if (!IsVisible || _closing)
        {
            return;
        }

        // 用"上次查询以来按下过"的低位：一次快速点按在两次轮询之间就松开了，最高位会漏掉。
        if ((NativeMethods.GetAsyncKeyState(VkEscape) & 0x0001) != 0)
        {
            Hide();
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
        if (!NativeMethods.GetCursorPos(out var cursor) || !TryGetVisibleRect(out var rect))
        {
            return;
        }

        var inside = cursor.X >= rect.Left && cursor.X < rect.Right
            && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
        if (inside)
        {
            return;
        }

        _closedByOutsideClickAt = DateTimeOffset.UtcNow;
        Hide();
    }

    private Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue() => _content.DispatcherQueue;

    private double Scale => _content.XamlRoot?.RasterizationScale ?? GetDpiScale(_hwnd);

    private int DipToPx(int dip) => (int)Math.Round(dip * Scale);

    /// <summary>按内容期望高度调整窗口尺寸；底边位置固定，改完高度后重新定位。</summary>
    private void ApplyContentSize()
    {
        if (_applyingSize || _animating)
        {
            return;
        }

        var desired = MeasureContentHeightDip();
        if (double.IsNaN(desired) || desired < MinHeightDip / 2)
        {
            return;
        }

        // 标准框架带一圈看不见的调整边框（投影画在它上面），卡片要让开它，可见卡片才是 360 DIP 宽。
        var insets = GetFrameInsets();
        _card.Margin = new Thickness(insets.Left / Scale, insets.Top / Scale, insets.Right / Scale, insets.Bottom / Scale);

        var targetWidthPx = DipToPx(WidthDip) + insets.Left + insets.Right;
        var targetHeightPx = DipToPx((int)Math.Round(Math.Clamp(desired, MinHeightDip, MaxHeightDip)))
            + insets.Top + insets.Bottom;
        var size = _window.AppWindow.Size;
        if (Math.Abs(targetWidthPx - size.Width) <= 2 && Math.Abs(targetHeightPx - size.Height) <= 2)
        {
            return;
        }

        try
        {
            _applyingSize = true;
            _window.AppWindow.Resize(new SizeInt32(targetWidthPx, targetHeightPx));
            ApplyWindowStyle();
            if (!_animating && _window.AppWindow.IsVisible)
            {
                var (x, y) = ComputeTargetPosition();
                NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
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

    /// <summary>内容在无限高度下的期望高度（DIP）——窗口高度必须跟着它走，否则内容被裁。</summary>
    private double MeasureContentHeightDip()
    {
        _content.Measure(new Windows.Foundation.Size(WidthDip, double.PositiveInfinity));
        return _content.DesiredSize.Height;
    }

    /// <summary>底边 = 任务栏上沿 − 12 DIP，水平居中于光标（托盘图标位置）。</summary>
    private (int X, int Y) ComputeTargetPosition()
    {
        var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !NativeMethods.GetWindowRect(taskbar, out var taskbarRect))
        {
            var current = _window.AppWindow.Position;
            return (current.X, current.Y);
        }

        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            cursor = new NativeMethods.POINT { X = taskbarRect.Right - 200, Y = taskbarRect.Top };
        }

        var size = _window.AppWindow.Size;
        var insets = GetFrameInsets();
        var visibleWidth = size.Width - insets.Left - insets.Right;
        var visibleHeight = size.Height - insets.Top - insets.Bottom;
        var gapPx = (int)Math.Round(GapDip * Scale);

        var x = cursor.X - visibleWidth / 2 - insets.Left;
        var y = taskbarRect.Top - gapPx - visibleHeight - insets.Top;

        var display = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        x = Math.Clamp(x, work.X + 8 - insets.Left, Math.Max(work.X + 8 - insets.Left, work.X + work.Width - visibleWidth - 8 - insets.Left));
        y = Math.Max(work.Y + 8 - insets.Top, y);

        return (x, y);
    }

    private void StartAnimation(int x, int fromY, int toY, int durationMs, bool opening, Action? onCompleted)
    {
        _animX = x;
        _animFromY = fromY;
        _animToY = toY;
        _animDurationMs = durationMs;
        _animOpening = opening;
        _animStart = DateTimeOffset.UtcNow;
        _animCompleted = onCompleted;
        _animating = true;

        if (_animationTimer is null)
        {
            _animationTimer = _content.DispatcherQueue.CreateTimer();
            _animationTimer.Interval = TimeSpan.FromMilliseconds(16);
            _animationTimer.Tick += (_, _) => OnAnimationTick();
        }
        _animationTimer.Start();
    }

    private void OnAnimationTick()
    {
        var elapsed = (DateTimeOffset.UtcNow - _animStart).TotalMilliseconds;
        var t = Math.Clamp(elapsed / _animDurationMs, 0, 1);
        var eased = _animOpening ? 1 - Math.Pow(1 - t, 3) : t * t;

        var y = (int)Math.Round(_animFromY + (_animToY - _animFromY) * eased);
        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, _animX, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        _card.Opacity = _animOpening ? eased : 1 - eased;

        if (t < 1)
        {
            return;
        }

        var completed = _animCompleted;
        _animCompleted = null;
        StopAnimation();
        completed?.Invoke();
    }

    private void StopAnimation()
    {
        _animationTimer?.Stop();
        _animating = false;
        _animCompleted = null;
    }

    /// <summary>圆角与描边色：标准框架的窗口由 DWM 负责，这里只把圆角与主题描边色定死。</summary>
    private void ApplyDwmAppearance()
    {
        try
        {
            var corner = DwmWindowCornerRound;
            _ = NativeMethods.DwmSetWindowAttribute(_hwnd, DwmWindowCornerPreference, ref corner, sizeof(int));
            var border = Application.Current.RequestedTheme == ApplicationTheme.Dark
                ? DwmBorderColorDark
                : DwmBorderColorLight;
            _ = NativeMethods.DwmSetWindowAttribute(_hwnd, DwmBorderColor, ref border, sizeof(int));
        }
        catch (Exception ex)
        {
            AgentDockLog.Write("TrayFlyoutWindow.ApplyDwmAppearance failed: " + ex.Message);
        }
    }

    /// <summary>样式里留着标题栏时，DWM 会在右上角画系统按钮；只留 WS_THICKFRAME，圆角与投影照旧。</summary>
    private void ApplyWindowStyle()
    {
        try
        {
            var style = NativeMethods.GetWindowLongPtr(_hwnd, GwlStyle).ToInt64();
            var desired = style & ~(WsCaption | WsSysMenu | WsMinimizeBox | WsMaximizeBox);
            if (desired == style)
            {
                return;
            }

            NativeMethods.SetWindowLongPtr(_hwnd, GwlStyle, (IntPtr)desired);
            NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch (Exception ex)
        {
            AgentDockLog.Write("TrayFlyoutWindow.ApplyWindowStyle failed: " + ex.Message);
        }
    }

    /// <summary>窗口矩形相对可见矩形的四边内缩（像素）——位置与尺寸都按可见矩形算，否则会被框架带偏。</summary>
    private (int Left, int Top, int Right, int Bottom) GetFrameInsets()
    {
        if (!NativeMethods.GetWindowRect(_hwnd, out var window) || !TryGetVisibleRect(out var visible))
        {
            return (0, 0, 0, 0);
        }

        return (visible.Left - window.Left, visible.Top - window.Top, window.Right - visible.Right, window.Bottom - visible.Bottom);
    }

    private bool TryGetVisibleRect(out NativeMethods.RECT rect)
    {
        if (NativeMethods.DwmGetWindowAttribute(_hwnd, DwmExtendedFrameBounds, out rect, Marshal.SizeOf<NativeMethods.RECT>()) == 0
            && rect.Right > rect.Left
            && rect.Bottom > rect.Top)
        {
            return true;
        }

        return NativeMethods.GetWindowRect(_hwnd, out rect);
    }

    private IntPtr OnWindowMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            // 抹掉标题栏与非客户区：客户区铺满窗口矩形，圆角/投影/描边仍由 DWM 的标准框架负责。
            case WmNcCalcSize:
                return IntPtr.Zero;
            // 整窗都当客户区：标准框架不该带来拖动与拉伸。
            case WmNcHitTest:
                return (IntPtr)HtClient;
            case WmSysCommand when (wParam.ToInt32() & 0xFFF0) is ScSize or ScMove or ScMaximize:
                return IntPtr.Zero;
            case WmKeyDown when wParam.ToInt32() == VkEscape:
                Hide();
                return IntPtr.Zero;
            default:
                return NativeMethods.CallWindowProc(_originalWndProc, hWnd, msg, wParam, lParam);
        }
    }

    private static double GetDpiScale(IntPtr hwnd)
    {
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr newLong);

        [DllImport("user32.dll")]
        public static extern IntPtr CallWindowProc(IntPtr previousWndProc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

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
