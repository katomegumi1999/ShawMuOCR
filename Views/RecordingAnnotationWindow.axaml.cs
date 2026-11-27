using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using ShawMuOCR.Core.Capture;
using ShawMuOCR.Windows.Win32;

namespace ShawMuOCR.Views;

public enum ScreenAnnotationTool
{
    Pen = 0,
    Arrow = 1,
    Rectangle = 2,
    Ellipse = 3,
    Laser = 4,
    Text = 5
}

public sealed class ScreenAnnotationStroke
{
    public ScreenAnnotationTool Tool { get; init; }
    public Color Color { get; init; }
    public double StrokeWidth { get; init; }
    public List<Point> Points { get; } = new();
    public Point StartPoint { get; set; }
    public Point EndPoint { get; set; }
    public string? Text { get; set; }
    public double FontSize { get; set; } = 22.0;
    public double TextMaxWidth { get; set; } = double.PositiveInfinity;
    public TextAlignment TextAlign { get; set; } = TextAlignment.Left;
}

public partial class RecordingAnnotationWindow : Window
{
    private static RecordingAnnotationWindow? s_sharedOverlay;
    private static MuRecorder.ViewModels.RecordingViewModel? s_vm;

    private readonly AnnotationCanvasControl _canvas;
    private ScreenAnnotationTool _currentTool = ScreenAnnotationTool.Pen;
    private Color _currentColor = Color.FromRgb(255, 77, 79); // 鲜亮红
    private double _currentStrokeWidth = 4.0;
    private double _currentFontSize = 40.0;
    private bool _isClickThrough;
    private System.Threading.CancellationTokenSource? _clickMonitorCts;
    private bool _isLiveCursorActive;
    private static IntPtr s_overlayHwnd = IntPtr.Zero;
    private TextBox? _inlineTextBox;
    private readonly InlineTextOutlineControl _textOutline;
    private Point _textInsertPoint;
    // 文字框以鼠标点击点为中心展开；null = 按左上角定位
    private Point? _textCenterAnchor;
    private static readonly FontFamily s_textFontFamily = new("Microsoft YaHei, Segoe UI, sans-serif");

    /// <summary>文字描边的八个方向（单位向量），保证轮廓各向均匀。</summary>
    private static readonly (double X, double Y)[] s_textOutlineDirections =
    {
        (1, 0),
        (0.70710678, 0.70710678),
        (0, 1),
        (-0.70710678, 0.70710678),
        (-1, 0),
        (-0.70710678, -0.70710678),
        (0, -1),
        (0.70710678, -0.70710678),
    };

    private static double GetTextOutlineRadius(double fontSize) => Math.Clamp(fontSize * 0.045, 1.0, 2.5);

    private static Color GetTextOutlineColor(Color textColor)
    {
        double luminance = (0.2126 * textColor.R + 0.7152 * textColor.G + 0.0722 * textColor.B) / 255.0;
        return luminance >= 0.55
            ? Color.FromArgb(200, 0, 0, 0)
            : Color.FromArgb(200, 255, 255, 255);
    }

    public static bool IsOpen => s_sharedOverlay?.IsVisible == true;
    public static bool CurrentIsClickThrough => s_sharedOverlay?._isClickThrough ?? false;
    public static IntPtr OverlayHwnd => s_overlayHwnd;

    public RecordingAnnotationWindow()
    {
        InitializeComponent();

        _canvas = new AnnotationCanvasControl(this);
        _textOutline = new InlineTextOutlineControl(this);
        var root = this.FindControl<Panel>("RootPanel");
        if (root != null)
        {
            root.Children.Insert(0, _canvas);
            // 描边预览层放在已完成笔迹之上、输入框之下：文字填充由 TextBox 绘制，描边垫在它后面
            root.Children.Insert(1, _textOutline);
        }
        else
        {
            Content = _canvas;
        }

        _inlineTextBox = this.FindControl<TextBox>("InlineTextBox");
        if (_inlineTextBox != null)
        {
            _inlineTextBox.KeyDown += OnInlineTextBoxKeyDown;
            _inlineTextBox.LostFocus += OnInlineTextBoxLostFocus;
            _inlineTextBox.TextChanged += OnInlineTextBoxTextChanged;
            _inlineTextBox.GotFocus += (_, _) => _textOutline.InvalidateVisual();
            _inlineTextBox.LayoutUpdated += (_, _) => _textOutline.InvalidateVisual();
        }

        Opened += OnOpened;
        Deactivated += OnWindowDeactivated;
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        s_overlayHwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        ApplyWindowStyles();
        ReassertZOrder();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (s_overlayHwnd != IntPtr.Zero)
        {
            ReassertZOrder();
        }
    }

    public void BeginEditText(Point pt)
    {
        CommitInlineText();

        if (_inlineTextBox == null) return;

        _textCenterAnchor = pt;
        _inlineTextBox.Text = string.Empty;

        _inlineTextBox.FontSize = _currentFontSize;
        _inlineTextBox.FontWeight = _currentStrokeWidth <= 2.5 ? FontWeight.Normal : FontWeight.SemiBold;
        _inlineTextBox.FontFamily = new FontFamily("Microsoft YaHei, Segoe UI, sans-serif");

        var brush = new SolidColorBrush(_currentColor);
        _inlineTextBox.Foreground = brush;
        _inlineTextBox.CaretBrush = brush;

        // 先按内容算出尺寸，再以点击点为中心定位（框围绕光标向四周展开）
        AdjustInlineTextBoxSize();
        _inlineTextBox.IsVisible = true;
        _textOutline.IsVisible = true;
        _inlineTextBox.Focus();
        _textOutline.InvalidateVisual();
    }

    public void CommitInlineText()
    {
        if (_inlineTextBox == null || !_inlineTextBox.IsVisible) return;

        string text = (_inlineTextBox.Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
        Point? centerAnchor = _textCenterAnchor;

        // 输入时的可见位置就是最终位置：直接取 TextBox 内部 TextLayout 的原点与行宽，
        // 提交后不再用另一套估算重新摆字，避免文字跳一下。
        Point startPoint = _textInsertPoint;
        double textMaxWidth = double.PositiveInfinity;
        TextAlignment textAlign = TextAlignment.Left;
        bool pinnedToLiveLayout = _textOutline.TryGetCommittedTextLayout(
            out startPoint, out textMaxWidth, out textAlign);

        _inlineTextBox.IsVisible = false;
        _textOutline.IsVisible = false;
        _textCenterAnchor = null;

        if (!string.IsNullOrWhiteSpace(text))
        {
            if (!pinnedToLiveLayout && centerAnchor is Point anchor)
            {
                // 极端回退：取不到 TextBox 内部布局时，仍按字体度量围绕点击点居中
                var fontWeight = _currentStrokeWidth <= 2.5 ? FontWeight.Normal : FontWeight.SemiBold;
                var typeface = new Typeface(s_textFontFamily, FontStyle.Normal, fontWeight);
                var probe = new FormattedText(
                    text,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    _inlineTextBox.FontSize,
                    new SolidColorBrush(_currentColor));
                startPoint = new Point(anchor.X - probe.Width / 2.0, anchor.Y - probe.Height / 2.0);
            }

            var stroke = new ScreenAnnotationStroke
            {
                Tool = ScreenAnnotationTool.Text,
                Color = _currentColor,
                StrokeWidth = _currentStrokeWidth,
                StartPoint = startPoint,
                EndPoint = startPoint,
                Text = text,
                FontSize = _inlineTextBox.FontSize,
                TextMaxWidth = textMaxWidth,
                TextAlign = textAlign
            };
            _canvas.AddStroke(stroke);
        }
    }

    private void AdjustInlineTextBoxSize()
    {
        if (_inlineTextBox == null) return;
        string text = _inlineTextBox.Text ?? string.Empty;
        // 统一 \r\n / \r 为 \n，避免行尾残留 \r 参与宽度估算
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        double fontSize = _inlineTextBox.FontSize;
        double lineH = fontSize * 1.35;

        double maxLineLen = 0;
        foreach (var line in lines)
        {
            double lineW = 0;
            foreach (char ch in line)
            {
                lineW += (ch > 127) ? fontSize : (fontSize * 0.55);
            }
            if (lineW > maxLineLen) maxLineLen = lineW;
        }

        double w = Math.Max(50, maxLineLen + fontSize + 20);
        double h = Math.Max(fontSize * 1.4, lines.Length * lineH + 12);

        _inlineTextBox.Width = w;
        _inlineTextBox.Height = h;
        ApplyInlineTextBoxPosition();
    }

    /// <summary>
    /// 依据锚点定位内联文字框，并同步记录提交用的左上角坐标。
    /// 居中锚定：内容增长时框始终围绕鼠标点击点向四周对称展开。
    /// </summary>
    private void ApplyInlineTextBoxPosition()
    {
        if (_inlineTextBox == null) return;

        double left = _textInsertPoint.X;
        double top = _textInsertPoint.Y;
        if (_textCenterAnchor is Point center)
        {
            left = center.X - _inlineTextBox.Width / 2.0;
            top = center.Y - _inlineTextBox.Height / 2.0;
        }

        Canvas.SetLeft(_inlineTextBox, left);
        Canvas.SetTop(_inlineTextBox, top);
        _textInsertPoint = new Point(left, top);
    }

    private void OnInlineTextBoxTextChanged(object? sender, TextChangedEventArgs e)
    {
        AdjustInlineTextBoxSize();
        _textOutline.InvalidateVisual();
    }

    private void OnInlineTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        CommitInlineText();
    }

    private void OnInlineTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            CommitInlineText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CommitInlineText();
            e.Handled = true;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_currentTool == ScreenAnnotationTool.Laser)
            {
                _canvas.ClearLaser();
                _currentTool = ScreenAnnotationTool.Pen;
                if (s_vm != null)
                {
                    s_vm.SelectedAnnotationToolIndex = 0;
                }
                e.Handled = true;
                return;
            }

            ExitAnnotation();
            e.Handled = true;
        }
        else if (e.Key == Key.Z && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            Undo();
            e.Handled = true;
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        e.Cancel = true;
        StopClickMonitoring();
        ExitAnnotation();
    }

    private void ApplyWindowStyles()
    {
        var handle = TryGetPlatformHandle();
        if (handle == null) return;

        var exStyle = User32.GetWindowLongPtr(handle.Handle, User32.GWL_EXSTYLE);
        long newExStyle = exStyle.ToInt64() | User32.WS_EX_TOOLWINDOW | User32.WS_EX_LAYERED | User32.WS_EX_TOPMOST;

        if (_isClickThrough)
        {
            // 穿透模式：必须同时具备 WS_EX_LAYERED 与 WS_EX_TRANSPARENT，Windows 才会把鼠标事件完全穿透到底层窗口
            newExStyle |= (User32.WS_EX_TRANSPARENT | User32.WS_EX_NOACTIVATE);
            IsHitTestVisible = false;
        }
        else
        {
            // 绘制模式：移除穿透与不激活，保留 WS_EX_LAYERED 分层特性，允许接收鼠标绘制与键盘事件
            newExStyle &= ~(User32.WS_EX_TRANSPARENT | User32.WS_EX_NOACTIVATE);
            IsHitTestVisible = true;
        }

        User32.SetWindowLongPtr(handle.Handle, User32.GWL_EXSTYLE, new IntPtr(newExStyle));

        // 强行指定 HWND_TOPMOST 并移除 SWP_NOZORDER，确保无论怎么切换穿透或退出标注，
        // 透明图层都绝对居于所有常规前台窗口的最顶层
        User32.SetWindowPos(handle.Handle, User32.HWND_TOPMOST, 0, 0, 0, 0,
            User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE | User32.SWP_FRAMECHANGED);

        Topmost = true;
    }

    /// <summary>
    /// 将透明光轨/标注图层强行置于所有常规桌面应用窗口最前端。
    /// </summary>
    public static void BringToFront()
    {
        var handle = s_overlayHwnd != IntPtr.Zero
            ? s_overlayHwnd
            : (s_sharedOverlay?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);

        if (handle != IntPtr.Zero)
        {
            User32.SetWindowPos(handle, User32.HWND_TOPMOST, 0, 0, 0, 0,
                User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// 强行将标注图层与悬浮控制条均钉在 Windows 最前端 (HWND_TOPMOST)，确保点击任何底层应用都不被遮挡。
    /// 纯粹基于 Win32 原生句柄，绝不调用任何 UI 线程相关对象，线程安全。
    /// </summary>
    public static void ReassertZOrder()
    {
        var overlay = s_overlayHwnd;
        if (overlay != IntPtr.Zero)
        {
            User32.SetWindowPos(overlay, User32.HWND_TOPMOST, 0, 0, 0, 0,
                User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE);
        }

        var floating = RecordingFloatingWindow.FloatingHwnd;
        if (floating != IntPtr.Zero)
        {
            User32.SetWindowPos(floating, User32.HWND_TOPMOST, 0, 0, 0, 0,
                User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// 开启桌面实时鼠标波纹特效（完全穿透模式，不干扰日常桌面操作）。
    /// </summary>
    public static void StartLiveCursorEffect(ScreenRect bounds, MuRecorder.ViewModels.RecordingViewModel? vm = null)
    {
        if (vm != null)
        {
            s_vm = vm;
        }

        if (s_sharedOverlay == null)
        {
            s_sharedOverlay = new RecordingAnnotationWindow();
        }

        var screen = s_sharedOverlay.Screens.ScreenFromPoint(new PixelPoint(bounds.X, bounds.Y))
            ?? s_sharedOverlay.Screens.Primary;
        double scaling = screen?.Scaling ?? 1.0;
        s_sharedOverlay.Position = new PixelPoint(bounds.X, bounds.Y);
        s_sharedOverlay.Width = bounds.Width / scaling;
        s_sharedOverlay.Height = bounds.Height / scaling;

        s_sharedOverlay._isLiveCursorActive = true;

        // 若当前未在使用标注画笔工具，则保持穿透模式，保证 0 延迟穿透到任何底层软件
        if (s_vm?.IsAnnotationActive != true)
        {
            s_sharedOverlay._isClickThrough = true;
        }

        if (!s_sharedOverlay.IsVisible)
        {
            s_sharedOverlay.Show();
        }

        s_sharedOverlay.ApplyWindowStyles();
        s_sharedOverlay.StartClickMonitoring(bounds, scaling);
    }

    /// <summary>
    /// 停止桌面实时鼠标波纹特效。
    /// </summary>
    public static void StopLiveCursorEffect()
    {
        if (s_sharedOverlay != null)
        {
            s_sharedOverlay._isLiveCursorActive = false;
            s_sharedOverlay.StopClickMonitoring();
            s_sharedOverlay._canvas.ClearLiveEffects();

            // 若当前未在使用屏幕标注画笔且未在录屏中，则隐藏窗口
            if (s_vm?.IsAnnotationActive != true && s_vm?.IsRecording != true)
            {
                s_sharedOverlay.Hide();
            }
        }
    }

    /// <summary>
    /// 确保涂鸦/光标透明覆盖窗口已创建并保持在最顶层穿透态（供窗口录制多源 WGC 抓取 HWND）。
    /// </summary>
    public static IntPtr EnsureInitialized(ScreenRect bounds, MuRecorder.ViewModels.RecordingViewModel? vm = null)
    {
        if (vm != null)
        {
            s_vm = vm;
        }

        if (s_sharedOverlay == null)
        {
            s_sharedOverlay = new RecordingAnnotationWindow();
        }

        var screen = s_sharedOverlay.Screens.ScreenFromPoint(new PixelPoint(bounds.X, bounds.Y))
            ?? s_sharedOverlay.Screens.Primary;
        double scaling = screen?.Scaling ?? 1.0;
        s_sharedOverlay.Position = new PixelPoint(bounds.X, bounds.Y);
        s_sharedOverlay.Width = bounds.Width / scaling;
        s_sharedOverlay.Height = bounds.Height / scaling;

        // 默认进入穿透模式：透明、不干扰任何底层点击
        if (s_vm?.IsAnnotationActive != true)
        {
            s_sharedOverlay._isClickThrough = true;
        }

        if (!s_sharedOverlay.IsVisible)
        {
            s_sharedOverlay.Show();
        }

        s_sharedOverlay.ApplyWindowStyles();

        var handle = s_sharedOverlay.TryGetPlatformHandle();
        return handle?.Handle ?? IntPtr.Zero;
    }

    /// <summary>
    /// 显示并定位透明屏幕标注层。
    /// </summary>
    public static void ShowOverlay(ScreenRect bounds, MuRecorder.ViewModels.RecordingViewModel? vm = null)
    {
        if (vm != null)
        {
            s_vm = vm;
        }

        if (s_sharedOverlay == null)
        {
            s_sharedOverlay = new RecordingAnnotationWindow();
        }

        var screen = s_sharedOverlay.Screens.ScreenFromPoint(new PixelPoint(bounds.X, bounds.Y))
            ?? s_sharedOverlay.Screens.Primary;
        double scaling = screen?.Scaling ?? 1.0;
        s_sharedOverlay.Position = new PixelPoint(bounds.X, bounds.Y);
        s_sharedOverlay.Width = bounds.Width / scaling;
        s_sharedOverlay.Height = bounds.Height / scaling;

        // 进入标注绘制模式：取消穿透，使窗口能够接收画笔拖拽
        s_sharedOverlay._isClickThrough = false;

        if (!s_sharedOverlay.IsVisible)
        {
            s_sharedOverlay.Show();
        }

        s_sharedOverlay.Activate();
        s_sharedOverlay.Focus();
        s_overlayHwnd = s_sharedOverlay.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        s_sharedOverlay.ApplyWindowStyles();
        ReassertZOrder();

        // 标注开启期间持续启动后台监测线程，保证在穿透模式或点击其它窗口时毫秒级维持 HWND_TOPMOST 绝不被遮盖
        s_sharedOverlay.StartClickMonitoring(bounds, scaling);
    }

    /// <summary>
    /// 隐藏屏幕标注层并清空笔迹。
    /// </summary>
    public static void HideOverlay()
    {
        s_overlayHwnd = IntPtr.Zero;
        if (s_sharedOverlay != null && s_sharedOverlay.IsVisible)
        {
            s_sharedOverlay.StopClickMonitoring();
            s_sharedOverlay._isLiveCursorActive = false;
            s_sharedOverlay.Hide();
            Clear();
        }
    }

    /// <summary>
    /// 安全退出屏幕标注模式并同步 ViewModel 状态。
    /// 若处于录制中且开启了桌面实时特效（波纹或光轨），则无缝切回穿透模式继续展示特效，绝不关闭窗口或销毁监测线程。
    /// </summary>
    public static void ExitAnnotation()
    {
        bool shouldKeepLive = (s_sharedOverlay?._isLiveCursorActive == true) ||
                              (s_vm?.IsRecording == true);

        if (s_sharedOverlay != null)
        {
            if (shouldKeepLive)
            {
                // 若仍在录屏，切回完全穿透模式继续展示光标特效并维持捕获表面，清空墨迹但不关闭窗口
                SetClickThrough(true);
                Clear();

                // 确保点击与光轨后台监控线程保持运行（若开启了实时光标特效）
                if (s_sharedOverlay._clickMonitorCts == null && s_vm != null &&
                    (s_vm.LiveCursorEffect || s_vm.CursorTrail))
                {
                    var bounds = s_vm.GetAnnotationBounds();
                    var screen = s_sharedOverlay.Screens.ScreenFromPoint(new PixelPoint(bounds.X, bounds.Y)) ?? s_sharedOverlay.Screens.Primary;
                    double scaling = screen?.Scaling ?? 1.0;
                    s_sharedOverlay.StartClickMonitoring(bounds, scaling);
                }
            }
            else
            {
                HideOverlay();
            }
        }
        if (s_vm != null)
        {
            s_vm.IsAnnotationActive = false;
            s_vm.IsAnnotationClickThrough = false;
            s_vm.StatusMessage = "已退出屏幕标注模式";
        }
        RecordingFloatingWindow.BringToFront();
    }

    private void StartClickMonitoring(ScreenRect bounds, double scaling)
    {
        StopClickMonitoring();
        var cts = new System.Threading.CancellationTokenSource();
        _clickMonitorCts = cts;
        var token = cts.Token;

        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                bool wasLDown = false;
                bool wasRDown = false;
                int lastPtX = int.MinValue;
                int lastPtY = int.MinValue;
                IntPtr lastFg = IntPtr.Zero;

                while (!token.IsCancellationRequested)
                {
                    // 读取鼠标左键 (0x01) 与右键 (0x02) 的瞬时物理状态
                    bool isLDown = (User32.GetAsyncKeyState(0x01) & 0x8000) != 0;
                    bool isRDown = (User32.GetAsyncKeyState(0x02) & 0x8000) != 0;

                    // 核心防护：当用户在穿透模式或后台点击了其它窗口，Windows 会将新窗口推向 Z 轴顶层。
                    // 仅使用 Win32 原生句柄重置 HWND_TOPMOST，绝不跨线程访问任何 Avalonia UI 属性
                    IntPtr currentFg = User32.GetForegroundWindow();
                    bool clickOccurred = (isLDown && !wasLDown) || (isRDown && !wasRDown);
                    if (lastFg == IntPtr.Zero)
                    {
                        lastFg = currentFg;
                    }
                    else if (currentFg != lastFg || clickOccurred)
                    {
                        lastFg = currentFg;
                        ReassertZOrder();
                    }

                    if (User32.GetCursorPos(out var pt))
                    {
                        double localX = (pt.x - bounds.X) / scaling;
                        double localY = (pt.y - bounds.Y) / scaling;
                        bool inBounds = localX >= 0 && localX <= bounds.Width / scaling &&
                                        localY >= 0 && localY <= bounds.Height / scaling;

                        // 上升沿检测：从未按下变为按下瞬间（点击波纹）
                        if (s_vm?.CursorClickEffect != false && clickOccurred)
                        {
                            bool isRight = isRDown && !wasRDown;
                            if (inBounds)
                            {
                                var clickPt = new Point(localX, localY);
                                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                                {
                                    _canvas.AddClickRipple(clickPt, isRight);
                                }, Avalonia.Threading.DispatcherPriority.Input);
                            }
                        }

                        // 实时光轨采集：开启光轨且光标在目标录屏区域内移动
                        if (s_vm?.CursorTrail == true && inBounds)
                        {
                            if (pt.x != lastPtX || pt.y != lastPtY)
                            {
                                lastPtX = pt.x;
                                lastPtY = pt.y;
                                var trailPt = new Point(localX, localY);
                                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                                {
                                    _canvas.AddTrailPoint(trailPt);
                                }, Avalonia.Threading.DispatcherPriority.Input);
                            }
                        }
                    }

                    wasLDown = isLDown;
                    wasRDown = isRDown;

                    try
                    {
                        // 8ms 轮询周期 (~125 Hz)，兼顾实时光轨高帧率追踪与按键响应，CPU 占用极低 (<0.02%)
                        System.Threading.Thread.Sleep(8);
                    }
                    catch
                    {
                        break;
                    }
                }
            }
            catch
            {
                // 守护线程安全退出，严禁向外抛出任何未捕获异常导致宿主进程崩溃
            }
        })
        {
            IsBackground = true,
            Name = "LiveCursorEffectMonitor"
        };
        thread.Start();
    }

    private void StopClickMonitoring()
    {
        if (_clickMonitorCts != null)
        {
            _clickMonitorCts.Cancel();
            _clickMonitorCts.Dispose();
            _clickMonitorCts = null;
        }
    }

    public static void CommitActiveText()
    {
        s_sharedOverlay?.CommitInlineText();
    }

    public static void SetTool(ScreenAnnotationTool tool)
    {
        if (s_sharedOverlay == null) return;
        CommitActiveText();
        s_sharedOverlay._currentTool = tool;
        s_sharedOverlay._canvas.ClearLaser();
        // 选择任何画笔/文字工具时自动取消穿透
        SetClickThrough(false);
    }

    public static void SetFontSize(double fontSize)
    {
        if (s_sharedOverlay == null) return;
        s_sharedOverlay._currentFontSize = Math.Clamp(fontSize, 12.0, 96.0);
        if (s_sharedOverlay._inlineTextBox != null && s_sharedOverlay._inlineTextBox.IsVisible)
        {
            s_sharedOverlay._inlineTextBox.FontSize = s_sharedOverlay._currentFontSize;
            s_sharedOverlay.AdjustInlineTextBoxSize();
            s_sharedOverlay._textOutline.InvalidateVisual();
        }
    }

    public static void SetColor(Color color)
    {
        if (s_sharedOverlay == null) return;
        s_sharedOverlay._currentColor = color;
        if (s_sharedOverlay._inlineTextBox != null && s_sharedOverlay._inlineTextBox.IsVisible)
        {
            var brush = new SolidColorBrush(color);
            s_sharedOverlay._inlineTextBox.Foreground = brush;
            s_sharedOverlay._inlineTextBox.CaretBrush = brush;
            s_sharedOverlay._textOutline.InvalidateVisual();
        }
    }

    public static void SetStrokeWidth(double width)
    {
        if (s_sharedOverlay == null) return;
        s_sharedOverlay._currentStrokeWidth = Math.Clamp(width, 1.0, 32.0);
        if (s_sharedOverlay._inlineTextBox != null && s_sharedOverlay._inlineTextBox.IsVisible)
        {
            s_sharedOverlay._inlineTextBox.FontWeight =
                s_sharedOverlay._currentStrokeWidth <= 2.5 ? FontWeight.Normal : FontWeight.SemiBold;
            s_sharedOverlay.AdjustInlineTextBoxSize();
            s_sharedOverlay._textOutline.InvalidateVisual();
        }
    }

    public static void SetClickThrough(bool clickThrough)
    {
        if (s_sharedOverlay == null) return;
        CommitActiveText();
        s_sharedOverlay._isClickThrough = clickThrough;
        s_sharedOverlay.ApplyWindowStyles();
        ReassertZOrder();

        if (clickThrough && s_sharedOverlay._clickMonitorCts == null && s_vm != null)
        {
            var bounds = s_vm.GetAnnotationBounds();
            var screen = s_sharedOverlay.Screens.ScreenFromPoint(new PixelPoint(bounds.X, bounds.Y)) ?? s_sharedOverlay.Screens.Primary;
            double scaling = screen?.Scaling ?? 1.0;
            s_sharedOverlay.StartClickMonitoring(bounds, scaling);
        }
    }

    public static void Undo()
    {
        CommitActiveText();
        s_sharedOverlay?._canvas.Undo();
    }

    public static void Clear()
    {
        CommitActiveText();
        s_sharedOverlay?._canvas.Clear();
    }

    private double GetCurrentScreenScaling()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        return screen?.Scaling ?? 1.0;
    }

    /// <summary>
    /// 内部高性能 Skia / Direct3D 向量绘制控件
    /// </summary>
    private sealed class AnnotationCanvasControl : Control, Avalonia.Rendering.ICustomHitTest
    {
        private readonly RecordingAnnotationWindow _owner;
        private readonly List<ScreenAnnotationStroke> _strokes = new();
        private readonly Stack<ScreenAnnotationStroke> _redoStack = new();

        private ScreenAnnotationStroke? _activeStroke;
        private Point _laserPosition;
        private bool _isLaserActive;

        private sealed class ClickRippleItem
        {
            public Point Center { get; }
            public long StartTime { get; }
            public bool IsRightClick { get; }

            public ClickRippleItem(Point center, long startTime, bool isRightClick)
            {
                Center = center;
                StartTime = startTime;
                IsRightClick = isRightClick;
            }
        }

        private sealed class TrailPointItem
        {
            public Point Center { get; }
            public long Timestamp { get; }

            public TrailPointItem(Point center, long timestamp)
            {
                Center = center;
                Timestamp = timestamp;
            }
        }

        private readonly List<ClickRippleItem> _activeRipples = new();
        private readonly List<TrailPointItem> _activeTrail = new();
        private Avalonia.Threading.DispatcherTimer? _effectTimer;

        public void AddClickRipple(Point pt, bool isRightClick)
        {
            lock (_activeRipples)
            {
                _activeRipples.Add(new ClickRippleItem(pt, System.Diagnostics.Stopwatch.GetTimestamp(), isRightClick));
            }

            EnsureEffectTimer();
            InvalidateVisual();
        }

        public void AddTrailPoint(Point pt)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_activeTrail)
            {
                if (_activeTrail.Count > 0)
                {
                    var last = _activeTrail[^1];
                    double dx = pt.X - last.Center.X;
                    double dy = pt.Y - last.Center.Y;
                    if (dx * dx + dy * dy < 2.0) return; // 距离微小则跳过，避免点位扎堆
                }
                _activeTrail.Add(new TrailPointItem(pt, now));
                if (_activeTrail.Count > 40)
                {
                    _activeTrail.RemoveAt(0);
                }
            }

            EnsureEffectTimer();
            InvalidateVisual();
        }

        private void EnsureEffectTimer()
        {
            if (_effectTimer == null)
            {
                _effectTimer = new Avalonia.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(16) // ~60fps 平滑补间
                };
                _effectTimer.Tick += OnEffectTimerTick;
                _effectTimer.Start();
            }
        }

        private void OnEffectTimerTick(object? sender, EventArgs e)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double freq = System.Diagnostics.Stopwatch.Frequency;
            bool hasRipples = false;
            bool hasTrail = false;

            lock (_activeRipples)
            {
                // 350ms 扩散生命周期
                _activeRipples.RemoveAll(r => (now - r.StartTime) / freq > 0.35);
                hasRipples = _activeRipples.Count > 0;
            }

            double trailLifetime = (s_vm != null && s_vm.CursorTrailMs > 0 ? s_vm.CursorTrailMs : 200) / 1000.0;
            lock (_activeTrail)
            {
                _activeTrail.RemoveAll(t => (now - t.Timestamp) / freq > trailLifetime);
                hasTrail = _activeTrail.Count > 0;
            }

            if (!hasRipples && !hasTrail)
            {
                _effectTimer?.Stop();
                _effectTimer = null;
            }

            InvalidateVisual();
        }

        public void ClearLiveEffects()
        {
            lock (_activeRipples)
            {
                _activeRipples.Clear();
            }
            lock (_activeTrail)
            {
                _activeTrail.Clear();
            }
            _effectTimer?.Stop();
            _effectTimer = null;
            InvalidateVisual();
        }

        public AnnotationCanvasControl(RecordingAnnotationWindow owner)
        {
            _owner = owner;
            ClipToBounds = true;
            Focusable = true;
        }

        public bool HitTest(Point point)
        {
            return !_owner._isClickThrough && new Rect(Bounds.Size).Contains(point);
        }

        public void AddStroke(ScreenAnnotationStroke stroke)
        {
            _strokes.Add(stroke);
            _redoStack.Clear();
            InvalidateVisual();
        }

        public void Undo()
        {
            if (_strokes.Count > 0)
            {
                var last = _strokes[^1];
                _strokes.RemoveAt(_strokes.Count - 1);
                _redoStack.Push(last);
                InvalidateVisual();
            }
        }

        public void ClearLaser()
        {
            _isLaserActive = false;
            InvalidateVisual();
        }

        public void Clear()
        {
            _strokes.Clear();
            _redoStack.Clear();
            _activeStroke = null;
            _isLaserActive = false;
            lock (_activeRipples)
            {
                _activeRipples.Clear();
            }
            lock (_activeTrail)
            {
                _activeTrail.Clear();
            }
            _effectTimer?.Stop();
            _effectTimer = null;
            InvalidateVisual();
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            if (_owner._currentTool == ScreenAnnotationTool.Laser && _isLaserActive)
            {
                _isLaserActive = false;
                InvalidateVisual();
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_owner._isClickThrough) return;

            var ptProps = e.GetCurrentPoint(this).Properties;
            if (ptProps.IsRightButtonPressed)
            {
                // 如果当前正在使用激光笔，右键单击优先关闭激光笔并切回画笔
                if (_owner._currentTool == ScreenAnnotationTool.Laser)
                {
                    _isLaserActive = false;
                    _owner._currentTool = ScreenAnnotationTool.Pen;
                    if (s_vm != null)
                    {
                        s_vm.SelectedAnnotationToolIndex = 0;
                    }
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                // 鼠标右键单击：快速退出屏幕标注模式，一键恢复普通桌面鼠标操作
                ExitAnnotation();
                e.Handled = true;
                return;
            }

            if (!ptProps.IsLeftButtonPressed) return;

            var pt = e.GetPosition(this);

            if (_owner._currentTool == ScreenAnnotationTool.Text)
            {
                _owner.BeginEditText(pt);
                e.Handled = true;
                return;
            }

            if (_owner._inlineTextBox != null && _owner._inlineTextBox.IsVisible)
            {
                _owner.CommitInlineText();
            }

            e.Pointer.Capture(this);

            if (_owner._currentTool == ScreenAnnotationTool.Laser)
            {
                _laserPosition = pt;
                _isLaserActive = true;
                InvalidateVisual();
                return;
            }

            _activeStroke = new ScreenAnnotationStroke
            {
                Tool = _owner._currentTool,
                Color = _owner._currentColor,
                StrokeWidth = _owner._currentStrokeWidth,
                StartPoint = pt,
                EndPoint = pt
            };
            _activeStroke.Points.Add(pt);
            _redoStack.Clear();

            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_owner._isClickThrough || _owner._currentTool == ScreenAnnotationTool.Text) return;

            var pt = e.GetPosition(this);

            if (_owner._currentTool == ScreenAnnotationTool.Laser)
            {
                _laserPosition = pt;
                _isLaserActive = true;
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_activeStroke != null)
            {
                _activeStroke.EndPoint = pt;
                if (_activeStroke.Tool == ScreenAnnotationTool.Pen)
                {
                    _activeStroke.Points.Add(pt);
                }
                InvalidateVisual();
                e.Handled = true;
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_owner._isClickThrough || _owner._currentTool == ScreenAnnotationTool.Text) return;

            e.Pointer.Capture(null);

            if (_owner._currentTool == ScreenAnnotationTool.Laser)
            {
                _isLaserActive = false;
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_activeStroke != null)
            {
                var pt = e.GetPosition(this);
                _activeStroke.EndPoint = pt;
                if (_activeStroke.Tool == ScreenAnnotationTool.Pen)
                {
                    _activeStroke.Points.Add(pt);
                }

                _strokes.Add(_activeStroke);
                _activeStroke = null;
                InvalidateVisual();
                e.Handled = true;
            }
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);

            // 绘制极低透明度像素（Alpha=1），确保整个画布几何区域常驻 Avalonia 命中测试渲染树
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), null, new Rect(Bounds.Size));

            // 1. 绘制历史所有已完成笔迹
            foreach (var stroke in _strokes)
            {
                RenderStroke(context, stroke);
            }

            // 2. 绘制当前正在拖拽的笔迹预览
            if (_activeStroke != null)
            {
                RenderStroke(context, _activeStroke);
            }

            // 3. 绘制激光笔
            if (_isLaserActive && _owner._currentTool == ScreenAnnotationTool.Laser)
            {
                // 红色发光外光圈
                var glowBrush = new SolidColorBrush(Color.FromArgb(80, 255, 77, 79));
                context.DrawEllipse(glowBrush, null, _laserPosition, 16, 16);

                // 核心纯红亮点
                var coreBrush = new SolidColorBrush(Color.FromRgb(255, 77, 79));
                context.DrawEllipse(coreBrush, null, _laserPosition, 5, 5);

                // 中心白芯
                var whiteBrush = new SolidColorBrush(Color.FromRgb(255, 255, 255));
                context.DrawEllipse(whiteBrush, null, _laserPosition, 2, 2);
            }

            // 4. 绘制桌面实时点击水波纹 (350ms 扩散淡出圆环)
            lock (_activeRipples)
            {
                if (_activeRipples.Count > 0)
                {
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    double freq = System.Diagnostics.Stopwatch.Frequency;

                    foreach (var ripple in _activeRipples)
                    {
                        double elapsed = (now - ripple.StartTime) / freq;
                        if (elapsed < 0 || elapsed > 0.35) continue;

                        double t = Math.Clamp(elapsed / 0.35, 0.0, 1.0);
                        // 4px -> 24px ease-out 紧凑平滑扩散曲线（直径 48px，与 Rust 核心保持绝对一致）
                        double easeOut = 1.0 - Math.Pow(1.0 - t, 2.0);
                        double radius = 4.0 + 20.0 * easeOut;
                        double alpha = 1.0 - t;

                        // 双层描边设计：浅色背景有深色描边衬托，深色背景有亮色主体发光，任何场景均清晰可辨
                        byte darkAlpha = (byte)(alpha * 140);
                        byte mainAlpha = (byte)(alpha * 240);

                        // 外层对比深色圈 (半径 r，笔宽 2.8)
                        var darkPen = new Pen(new SolidColorBrush(Color.FromArgb(darkAlpha, 0, 0, 0)), 2.8);
                        context.DrawEllipse(null, darkPen, ripple.Center, radius, radius);

                        // 内层亮色主体圈 (半径 r，笔宽 1.6)
                        // 左键为科技青蓝 (#00E5FF)，右键为活力金黄 (#FFB300)
                        Color mainCol = ripple.IsRightClick
                            ? Color.FromArgb(mainAlpha, 255, 179, 0)
                            : Color.FromArgb(mainAlpha, 0, 229, 255);
                        var mainPen = new Pen(new SolidColorBrush(mainCol), 2.0);
                        context.DrawEllipse(null, mainPen, ripple.Center, radius, radius);
                    }
                }
            }

            // 5. 绘制桌面实时流光光轨 (Cursor Trail - 连续圆润流光平滑曲线)
            lock (_activeTrail)
            {
                if (_activeTrail.Count >= 2)
                {
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    double freq = System.Diagnostics.Stopwatch.Frequency;
                    double lifetime = (s_vm != null && s_vm.CursorTrailMs > 0 ? s_vm.CursorTrailMs : 200) / 1000.0;

                    // 1. 过滤有效时间内的采样点，并去除微小抖动的密邻点 (距离 < 3px)
                    var rawPoints = new List<(Point Pos, double NormA)>(_activeTrail.Count);
                    for (int i = 0; i < _activeTrail.Count; i++)
                    {
                        var p = _activeTrail[i];
                        double elapsed = (now - p.Timestamp) / freq;
                        if (elapsed < 0 || elapsed > lifetime) continue;

                        double remain = Math.Clamp(1.0 - (elapsed / lifetime), 0.0, 1.0);
                        double normA = Math.Pow(remain, 1.5);
                        if (normA <= 0.02) continue;

                        if (rawPoints.Count > 0)
                        {
                            var prev = rawPoints[^1].Pos;
                            double dx = p.Center.X - prev.X;
                            double dy = p.Center.Y - prev.Y;
                            if (dx * dx + dy * dy < 9.0) continue;
                        }
                        rawPoints.Add((p.Center, normA));
                    }

                    if (rawPoints.Count >= 2)
                    {
                        // 2. 使用 Chaikin 拐角细分算法生成无折线、无自交的自然平滑曲线节点
                        var smoothPts = rawPoints;
                        if (smoothPts.Count >= 3)
                        {
                            for (int round = 0; round < 2; round++)
                            {
                                var next = new List<(Point Pos, double NormA)>(smoothPts.Count * 2);
                                next.Add(smoothPts[0]); // 保持尾梢起点
                                for (int i = 0; i < smoothPts.Count - 1; i++)
                                {
                                    var p0 = smoothPts[i];
                                    var p1 = smoothPts[i + 1];

                                    var qPos = new Point(0.75 * p0.Pos.X + 0.25 * p1.Pos.X, 0.75 * p0.Pos.Y + 0.25 * p1.Pos.Y);
                                    double qA = 0.75 * p0.NormA + 0.25 * p1.NormA;
                                    next.Add((qPos, qA));

                                    var rPos = new Point(0.25 * p0.Pos.X + 0.75 * p1.Pos.X, 0.25 * p0.Pos.Y + 0.75 * p1.Pos.Y);
                                    double rA = 0.25 * p0.NormA + 0.75 * p1.NormA;
                                    next.Add((rPos, rA));
                                }
                                next.Add(smoothPts[^1]); // 保持指针头部终点
                                smoothPts = next;
                            }
                        }

                        // 3. 将平滑节点分成 3~5 段连续整条的 StreamGeometry 矢量路径绘制
                        // 严禁对每个微小线段独立调用 DrawLine（否则大量端点半透明 Round Cap 会叠加形成密密麻麻的点）
                        int numSections = Math.Clamp(smoothPts.Count / 4, 2, 5);
                        var sectionGeoms = new List<(StreamGeometry Geom, Pen GlowPen, Pen CorePen)>(numSections);

                        for (int s = 0; s < numSections; s++)
                        {
                            int idxStart = s * (smoothPts.Count - 1) / numSections;
                            int idxEnd = (s + 1) * (smoothPts.Count - 1) / numSections;
                            if (idxEnd <= idxStart) continue;

                            double normA = smoothPts[idxEnd].NormA;
                            if (normA <= 0.02) continue;

                            double glowWidth = 1.6 + 5.0 * normA;
                            double coreWidth = 0.8 + 2.0 * normA;

                            byte glowAlpha = (byte)Math.Clamp(normA * 190.0, 0, 255);
                            byte coreAlpha = (byte)Math.Clamp(normA * 245.0, 0, 255);

                            var glowPen = new Pen(
                                new SolidColorBrush(Color.FromArgb(glowAlpha, 0, 229, 255)),
                                glowWidth,
                                lineCap: PenLineCap.Round,
                                lineJoin: PenLineJoin.Round);

                            var corePen = new Pen(
                                new SolidColorBrush(Color.FromArgb(coreAlpha, 255, 255, 255)),
                                coreWidth,
                                lineCap: PenLineCap.Round,
                                lineJoin: PenLineJoin.Round);

                            var geom = new StreamGeometry();
                            using (var ctx = geom.Open())
                            {
                                ctx.BeginFigure(smoothPts[idxStart].Pos, false);
                                for (int k = idxStart + 1; k <= idxEnd; k++)
                                {
                                    ctx.LineTo(smoothPts[k].Pos);
                                }
                            }

                            sectionGeoms.Add((geom, glowPen, corePen));
                        }

                        // 第一遍：绘制所有连续区段的外层青蓝发光 (#00E5FF)
                        foreach (var item in sectionGeoms)
                        {
                            context.DrawGeometry(null, item.GlowPen, item.Geom);
                        }

                        // 第二遍：在上层绘制所有连续区段的高亮纯白核心 (#FFFFFF)
                        foreach (var item in sectionGeoms)
                        {
                            context.DrawGeometry(null, item.CorePen, item.Geom);
                        }
                    }
                }
            }
        }

        private static void RenderStroke(DrawingContext context, ScreenAnnotationStroke stroke)
        {
            var brush = new SolidColorBrush(stroke.Color);
            var pen = new Pen(brush, stroke.StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

            switch (stroke.Tool)
            {
                case ScreenAnnotationTool.Pen:
                    DrawPen(context, pen, stroke.Points);
                    break;
                case ScreenAnnotationTool.Arrow:
                    DrawArrow(context, pen, brush, stroke.StartPoint, stroke.EndPoint);
                    break;
                case ScreenAnnotationTool.Rectangle:
                    DrawRectangle(context, pen, stroke.StartPoint, stroke.EndPoint);
                    break;
                case ScreenAnnotationTool.Ellipse:
                    DrawEllipse(context, pen, stroke.StartPoint, stroke.EndPoint);
                    break;
                case ScreenAnnotationTool.Text:
                    DrawText(context, stroke);
                    break;
            }
        }

        private static readonly FontFamily s_fontFamily = new("Microsoft YaHei, Segoe UI, sans-serif");

        private static void DrawText(DrawingContext context, ScreenAnnotationStroke stroke)
        {
            if (string.IsNullOrEmpty(stroke.Text)) return;

            double fontSize = stroke.FontSize > 0 ? stroke.FontSize : 40.0;
            var fontWeight = stroke.StrokeWidth <= 2.5 ? FontWeight.Normal : FontWeight.SemiBold;
            var typeface = new Typeface(s_fontFamily, FontStyle.Normal, fontWeight);

            // 八向描边代替投影：不产生偏移阴影，同时保留任意背景上的可读性。
            // 浅色文字用深色描边，深色文字用浅色描边，避免描边在同色背景上消失。
            double outlineRadius = GetTextOutlineRadius(fontSize);
            var outlineBrush = new SolidColorBrush(GetTextOutlineColor(stroke.Color));
            var mainBrush = new SolidColorBrush(stroke.Color);
            double maxWidth = !double.IsInfinity(stroke.TextMaxWidth) && stroke.TextMaxWidth > 0
                ? stroke.TextMaxWidth
                : double.PositiveInfinity;

            // 与内联编辑时的 TextBox 使用同一套 TextLayout 参数（NoWrap + 相同行宽/对齐），
            // 输入层与提交后的笔迹不会因换行策略不同而错位。
            // 注意：TextRunCache 只按文本起始索引缓存字形、不区分前景色，两个 TextLayout 绝不能共用，
            // 否则填充层会复用描边层的画刷，提交后文字会整段变成描边色。一次性绘制直接用独立缓存（null）。
            using var outlineText = new TextLayout(
                stroke.Text,
                typeface,
                fontSize,
                outlineBrush,
                stroke.TextAlign,
                TextWrapping.NoWrap,
                null,
                null,
                FlowDirection.LeftToRight,
                maxWidth,
                double.PositiveInfinity,
                double.NaN,
                0,
                0,
                null,
                null,
                null);

            using var mainText = new TextLayout(
                stroke.Text,
                typeface,
                fontSize,
                mainBrush,
                stroke.TextAlign,
                TextWrapping.NoWrap,
                null,
                null,
                FlowDirection.LeftToRight,
                maxWidth,
                double.PositiveInfinity,
                double.NaN,
                0,
                0,
                null,
                null,
                null);

            foreach (var direction in s_textOutlineDirections)
            {
                outlineText.Draw(
                    context,
                    new Point(
                        stroke.StartPoint.X + direction.X * outlineRadius,
                        stroke.StartPoint.Y + direction.Y * outlineRadius));
            }

            mainText.Draw(context, stroke.StartPoint);
        }

        private static void DrawPen(DrawingContext context, Pen pen, IReadOnlyList<Point> points)
        {
            if (points.Count == 0) return;
            if (points.Count == 1)
            {
                context.DrawEllipse(pen.Brush, null, points[0], pen.Thickness / 2, pen.Thickness / 2);
                return;
            }

            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(points[0], false);
                for (int i = 1; i < points.Count; i++)
                {
                    ctx.LineTo(points[i]);
                }
                ctx.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geom);
        }

        private static void DrawArrow(DrawingContext context, Pen pen, Brush brush, Point start, Point end)
        {
            double dx = end.X - start.X;
            double dy = end.Y - start.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 4) return;

            // 绘制主干线
            context.DrawLine(pen, start, end);

            // 绘制端点箭头头
            double angle = Math.Atan2(dy, dx);
            double headLength = Math.Clamp(len * 0.25, 14, 28);
            double headAngle = Math.PI / 6; // 30度角

            Point p1 = new(
                end.X - headLength * Math.Cos(angle - headAngle),
                end.Y - headLength * Math.Sin(angle - headAngle));
            Point p2 = new(
                end.X - headLength * Math.Cos(angle + headAngle),
                end.Y - headLength * Math.Sin(angle + headAngle));

            var headGeom = new StreamGeometry();
            using (var ctx = headGeom.Open())
            {
                ctx.BeginFigure(end, true);
                ctx.LineTo(p1);
                ctx.LineTo(p2);
                ctx.EndFigure(true);
            }
            context.DrawGeometry(brush, pen, headGeom);
        }

        private static void DrawRectangle(DrawingContext context, Pen pen, Point p1, Point p2)
        {
            double x = Math.Min(p1.X, p2.X);
            double y = Math.Min(p1.Y, p2.Y);
            double w = Math.Abs(p1.X - p2.X);
            double h = Math.Abs(p1.Y - p2.Y);
            if (w < 1 && h < 1) return;

            var rect = new Rect(x, y, w, h);
            context.DrawRectangle(null, pen, rect, 4, 4);
        }

        private static void DrawEllipse(DrawingContext context, Pen pen, Point p1, Point p2)
        {
            double cx = (p1.X + p2.X) / 2.0;
            double cy = (p1.Y + p2.Y) / 2.0;
            double rx = Math.Abs(p1.X - p2.X) / 2.0;
            double ry = Math.Abs(p1.Y - p2.Y) / 2.0;
            if (rx < 1 && ry < 1) return;

            context.DrawEllipse(null, pen, new Point(cx, cy), rx, ry);
        }
    }

    /// <summary>
    /// 内联文字输入时的描边预览层。垫在 TextBox 下方、已完成笔迹上方：
    /// TextBox 仍负责光标、选区与输入法，这里只用它真实的 TextLayout 位置绘制八向描边，
    /// 让输入中的文字与提交后的效果一致（编辑框本身透明，不产生额外底色/边框）。
    /// </summary>
    private sealed class InlineTextOutlineControl : Control
    {
        private readonly RecordingAnnotationWindow _owner;
        private TextPresenter? _presenter;

        public InlineTextOutlineControl(RecordingAnnotationWindow owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            IsVisible = false;
        }

        /// <summary>取提交后应沿用的文字原点与行布局，保证输入层与最终笔迹完全重合。</summary>
        public bool TryGetCommittedTextLayout(out Point origin, out double maxWidth, out TextAlignment textAlign)
        {
            origin = default;
            maxWidth = double.PositiveInfinity;
            textAlign = TextAlignment.Left;

            var textBox = _owner._inlineTextBox;
            if (textBox == null || !textBox.IsVisible)
            {
                return false;
            }

            EnsurePresenter();
            if (_presenter == null)
            {
                return false;
            }

            var layout = _presenter.TextLayout;
            var translated = _presenter.TranslatePoint(new Point(0, 0), _owner._canvas);
            if (translated is not Point position)
            {
                return false;
            }

            origin = new Point(position.X, position.Y + GetTextTop(_presenter, layout));
            maxWidth = layout.MaxWidth;
            textAlign = _presenter.TextAlignment;
            return true;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);

            if (!IsVisible)
            {
                return;
            }

            var textBox = _owner._inlineTextBox;
            if (textBox == null || !textBox.IsVisible)
            {
                return;
            }

            // 先还原编辑框原来的深色底与蓝色描边，再在其上绘制文字描边；
            // TextBox 本身透明，文字填充/光标仍由它绘制，因此层级是 底色 → 描边 → 文字。
            DrawChrome(context, textBox);

            EnsurePresenter();
            var presenter = _presenter;
            if (presenter == null)
            {
                return;
            }

            var layout = presenter.TextLayout;
            var translated = presenter.TranslatePoint(new Point(0, 0), this);
            if (translated is not Point position)
            {
                return;
            }

            string text = GetDisplayText(presenter);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var typeface = new Typeface(
                presenter.FontFamily,
                presenter.FontStyle,
                presenter.FontWeight,
                presenter.FontStretch,
                presenter.FontVariations);

            // 直接沿用 TextBox 内部的排版参数，使描边与文字填充逐行同基线、同字距。
            using var outline = new TextLayout(
                text,
                typeface,
                presenter.FontSize,
                new SolidColorBrush(GetTextOutlineColor(_owner._currentColor)),
                presenter.TextAlignment,
                presenter.TextWrapping,
                null,
                null,
                presenter.FlowDirection,
                layout.MaxWidth,
                layout.MaxHeight,
                layout.LineHeight,
                layout.LetterSpacing,
                0,
                presenter.FontFeatures,
                null,
                null);

            double top = GetTextTop(presenter, layout);
            double radius = GetTextOutlineRadius(presenter.FontSize);

            foreach (var direction in s_textOutlineDirections)
            {
                outline.Draw(
                    context,
                    new Point(
                        position.X + direction.X * radius,
                        position.Y + top + direction.Y * radius));
            }
        }

        private void DrawChrome(DrawingContext context, TextBox textBox)
        {
            var position = textBox.TranslatePoint(new Point(0, 0), this);
            if (position is not Point origin)
            {
                return;
            }

            var size = textBox.Bounds.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                return;
            }

            // 原编辑框配色：基础态 #35000000 / #CC40A9FF，聚焦态 #45000000 / #FF40A9FF。
            bool focused = textBox.IsFocused;
            var background = new SolidColorBrush(focused
                ? Color.FromArgb(0x45, 0, 0, 0)
                : Color.FromArgb(0x35, 0, 0, 0));
            var border = new SolidColorBrush(focused
                ? Color.FromArgb(0xFF, 0x40, 0xA9, 0xFF)
                : Color.FromArgb(0xCC, 0x40, 0xA9, 0xFF));
            double thickness = focused ? 1.5 : 1.0;

            context.DrawRectangle(background, new Pen(border, thickness), new Rect(origin, size), 3, 3);
        }

        private void EnsurePresenter()
        {
            if (_presenter != null)
            {
                return;
            }

            var textBox = _owner._inlineTextBox;
            if (textBox == null)
            {
                return;
            }

            _presenter = textBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
            if (_presenter != null)
            {
                _presenter.PropertyChanged += OnPresenterPropertyChanged;
            }
        }

        private void OnPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            // 输入法组合串不属于 TextBox.Text，TextChanged 不会触发；单独跟着 PreeditText 刷新。
            if (e.Property == TextPresenter.PreeditTextProperty || e.Property == TextPresenter.CaretIndexProperty)
            {
                InvalidateVisual();
            }
        }

        private static string GetDisplayText(TextPresenter presenter)
        {
            string text = presenter.Text ?? string.Empty;
            string? preedit = presenter.PreeditText;
            if (string.IsNullOrEmpty(preedit))
            {
                return text;
            }

            int caret = Math.Clamp(presenter.CaretIndex, 0, text.Length);
            return text[..caret] + preedit + text[caret..];
        }

        private static double GetTextTop(TextPresenter presenter, TextLayout layout)
        {
            if (presenter.Bounds.Height >= layout.Height)
            {
                return 0;
            }

            return presenter.VerticalAlignment switch
            {
                VerticalAlignment.Center => (presenter.Bounds.Height - layout.Height) / 2,
                VerticalAlignment.Bottom => presenter.Bounds.Height - layout.Height,
                _ => 0,
            };
        }
    }
}
