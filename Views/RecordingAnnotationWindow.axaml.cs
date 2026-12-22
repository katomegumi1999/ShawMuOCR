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
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.VisualTree;
using SkiaSharp;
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
    Text = 5,
    /// <summary>未选中任何工具：选择模式，可拖拽/缩放已有标注元素。</summary>
    Select = 6
}

public sealed class ScreenAnnotationStroke
{
    public ScreenAnnotationTool Tool { get; init; }
    public Color Color { get; set; }
    public double StrokeWidth { get; set; }
    public List<Point> Points { get; } = new();
    public Point StartPoint { get; set; }
    public Point EndPoint { get; set; }
    public string? Text { get; set; }
    public double FontSize { get; set; } = 22.0;
    public double TextMaxWidth { get; set; } = double.PositiveInfinity;
    public TextAlignment TextAlign { get; set; } = TextAlignment.Left;
    // 用 Avalonia 输入层排版换算出 Skia 落笔所需的基线/行距比例（相对字号）
    public double TextBaselineRatio { get; set; } = 0.8;
    public double TextLineAdvanceRatio { get; set; } = 1.25;
    /// <summary>重新编辑期间隐藏原笔迹，避免与输入框中的文字重复显示。</summary>
    public bool IsHidden { get; set; }

    /// <summary>整体平移笔迹（画笔轨迹点与起止点同步移动）。</summary>
    public void MoveBy(double dx, double dy)
    {
        for (int i = 0; i < Points.Count; i++)
        {
            Points[i] = new Point(Points[i].X + dx, Points[i].Y + dy);
        }
        StartPoint = new Point(StartPoint.X + dx, StartPoint.Y + dy);
        EndPoint = new Point(EndPoint.X + dx, EndPoint.Y + dy);
    }
}

public partial class RecordingAnnotationWindow : Window
{
    private static RecordingAnnotationWindow? s_sharedOverlay;
    private static MuRecorder.ViewModels.RecordingViewModel? s_vm;

    private readonly AnnotationCanvasControl _canvas;
    private ScreenAnnotationTool _currentTool = ScreenAnnotationTool.Select;
    private Color _currentColor = Color.FromRgb(255, 77, 79); // 鲜亮红
    private double _currentStrokeWidth = 4.0;
    private double _currentFontSize = 40.0;
    private bool _isClickThrough;
    // 标注内容是否显示：关闭标注时仅暂停显示并保留笔迹，再次开启可继续编辑
    private bool _annotationsVisible;
    private System.Threading.CancellationTokenSource? _clickMonitorCts;
    private bool _isLiveCursorActive;
    private static IntPtr s_overlayHwnd = IntPtr.Zero;
    private TextBox? _inlineTextBox;
    private readonly InlineTextOutlineControl _textOutline;
    private Point _textInsertPoint;
    // 文字框以鼠标点击点为中心展开；null = 按左上角定位
    private Point? _textCenterAnchor;
    // 编辑既有文字时固定文字内容左边缘，保证左对齐下输入框不会整体右移
    private double? _textFixedLeft;
    // 当前输入内容的实际行宽（左对齐时用于让文字块仍围绕点击点展开）
    private double _inlineTextWidth;
    // 正在重新编辑的既有文字笔迹；null = 新建文字
    private ScreenAnnotationStroke? _editingStroke;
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

    /// <summary>按最终落笔使用的字体参数测量文字墨迹宽度（不限行宽、左对齐）。</summary>
    private static double GetTextInkWidth(string text, double fontSize, double strokeWidth)
    {
        var weight = strokeWidth <= 2.5 ? FontWeight.Normal : FontWeight.SemiBold;
        var typeface = new Typeface(s_textFontFamily, FontStyle.Normal, weight);
        using var layout = new TextLayout(
            text,
            typeface,
            fontSize,
            Brushes.White,
            TextAlignment.Left,
            TextWrapping.NoWrap,
            null,
            null,
            FlowDirection.LeftToRight,
            double.PositiveInfinity,
            double.PositiveInfinity,
            double.NaN,
            0,
            0,
            null,
            null,
            null);
        return layout.WidthIncludingTrailingWhitespace;
    }

    // Skia 原生文字渲染使用的字体（与应用内 Microsoft YaHei 保持一致），进程内复用
    private static readonly SKTypeface s_skiaTextTypeface =
        SKTypeface.FromFamilyName("Microsoft YaHei", SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
        ?? SKTypeface.Default;

    private static readonly SKTypeface s_skiaTextTypefaceBold =
        SKTypeface.FromFamilyName("Microsoft YaHei", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
        ?? SKTypeface.Default;

    private static SKFont CreateSkFont(double fontSize, bool bold) =>
        new(bold ? s_skiaTextTypefaceBold : s_skiaTextTypeface, (float)Math.Max(1.0, fontSize));

    private static double GetSkiaBaselineOffset(double fontSize, bool bold)
    {
        using var font = CreateSkFont(fontSize, bold);
        return -font.Metrics.Ascent;
    }

    private static double GetSkiaLineAdvance(double fontSize, bool bold)
    {
        using var font = CreateSkFont(fontSize, bold);
        var metrics = font.Metrics;
        double advance = metrics.Descent - metrics.Ascent + metrics.Leading;
        return advance > 0 ? advance : fontSize * 1.25;
    }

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

        _editingStroke = null;
        _textCenterAnchor = pt;
        _textFixedLeft = null;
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

    /// <summary>
    /// 重新编辑已有文字笔迹：加载原文字、字号与颜色，并保持原左上角位置不动。
    /// </summary>
    public void BeginEditStroke(ScreenAnnotationStroke stroke)
    {
        if (stroke.Tool != ScreenAnnotationTool.Text) return;

        CommitInlineText();
        _canvas.ClearSelection();

        if (_inlineTextBox == null) return;

        _editingStroke = stroke;
        // 垂直方向沿用原文字块中心展开；水平方向固定回原落笔点，左对齐下输入框不会整体右移
        var inkBounds = _canvas.GetStrokeBounds(stroke);
        _textCenterAnchor = inkBounds.Width > 0 && inkBounds.Height > 0
            ? new Point(inkBounds.Center.X, inkBounds.Center.Y)
            : null;
        _textFixedLeft = stroke.StartPoint.X - 3;
        _textInsertPoint = stroke.StartPoint;

        // 编辑期间隐藏原笔迹，防止它与输入框中的文字同时显示（重影）
        stroke.IsHidden = true;
        _canvas.RefreshVisual();

        // 沿用被编辑文字的字号/颜色/粗细，保证输入预览与最终落笔一致
        _currentColor = stroke.Color;
        _currentStrokeWidth = Math.Clamp(stroke.StrokeWidth, 1.0, 32.0);
        _currentFontSize = stroke.FontSize > 0 ? stroke.FontSize : _currentFontSize;

        _inlineTextBox.Text = stroke.Text ?? string.Empty;
        _inlineTextBox.FontSize = _currentFontSize;
        _inlineTextBox.FontWeight = _currentStrokeWidth <= 2.5 ? FontWeight.Normal : FontWeight.SemiBold;
        _inlineTextBox.FontFamily = s_textFontFamily;

        var brush = new SolidColorBrush(_currentColor);
        _inlineTextBox.Foreground = brush;
        _inlineTextBox.CaretBrush = brush;

        AdjustInlineTextBoxSize();
        _inlineTextBox.IsVisible = true;
        _textOutline.IsVisible = true;
        _inlineTextBox.Focus();
        _inlineTextBox.CaretIndex = (_inlineTextBox.Text ?? string.Empty).Length;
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
            out startPoint, out textMaxWidth, out textAlign, out double baselineOffset, out double lineAdvance);

        _inlineTextBox.IsVisible = false;
        _textOutline.IsVisible = false;
        _textCenterAnchor = null;
        _textFixedLeft = null;

        // 编辑既有文字：原地更新内容/字号/颜色，文字清空则删除该标注
        if (_editingStroke != null)
        {
            var target = _editingStroke;
            _editingStroke = null;

            if (string.IsNullOrWhiteSpace(text))
            {
                _canvas.RemoveStroke(target);
            }
            else
            {
                target.IsHidden = false;
                target.Text = text;
                target.FontSize = _inlineTextBox.FontSize;
                target.Color = _currentColor;
                target.StrokeWidth = _currentStrokeWidth;
                _canvas.RefreshVisual();
            }
            return;
        }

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
            else if (!double.IsInfinity(textMaxWidth) && textMaxWidth > 0)
            {
                // TextBox 内文字按居/右对齐排版，而落笔统一左对齐：
                // 把对齐产生的水平偏移折算进起点，文字视觉位置保持不动（与截图标注落笔方式一致）
                double inkWidth = GetTextInkWidth(text, _inlineTextBox.FontSize, _currentStrokeWidth);
                startPoint = textAlign switch
                {
                    TextAlignment.Center => new Point(startPoint.X + (textMaxWidth - inkWidth) / 2.0, startPoint.Y),
                    TextAlignment.Right => new Point(startPoint.X + textMaxWidth - inkWidth, startPoint.Y),
                    _ => startPoint
                };
            }

            double fontSize = _inlineTextBox.FontSize;
            bool bold = _currentStrokeWidth > 2.5;
            if (!pinnedToLiveLayout || baselineOffset <= 0 || lineAdvance <= 0)
            {
                // 极端回退：用 Skia 字体度量得到基线与行距
                baselineOffset = GetSkiaBaselineOffset(fontSize, bold);
                lineAdvance = GetSkiaLineAdvance(fontSize, bold);
            }

            // 与截图标注完全一致：落笔统一左对齐、不限行宽，文字墨迹与选框天然重合
            var stroke = new ScreenAnnotationStroke
            {
                Tool = ScreenAnnotationTool.Text,
                Color = _currentColor,
                StrokeWidth = _currentStrokeWidth,
                StartPoint = startPoint,
                EndPoint = startPoint,
                Text = text,
                FontSize = fontSize,
                TextMaxWidth = double.PositiveInfinity,
                TextAlign = TextAlignment.Left,
                TextBaselineRatio = baselineOffset / fontSize,
                TextLineAdvanceRatio = lineAdvance / fontSize
            };
            _canvas.AddStroke(stroke);
        }
    }

    private void AdjustInlineTextBoxSize(string? displayText = null)
    {
        if (_inlineTextBox == null) return;
        // displayText 用于包含输入法组合串，避免组合过程中文字超出编辑框后被裁剪
        string text = displayText ?? _inlineTextBox.Text ?? string.Empty;
        // 统一 \r\n / \r 为 \n，避免行尾残留 \r 参与宽度估算
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        double fontSize = _inlineTextBox.FontSize;
        double lineH = fontSize * 1.35;

        // 用与最终渲染一致的字体度量真实行宽，避免长行超出编辑框导致填充被裁剪、只剩描边
        var fontWeight = _currentStrokeWidth <= 2.5 ? FontWeight.Normal : FontWeight.SemiBold;
        var typeface = new Typeface(_inlineTextBox.FontFamily, FontStyle.Normal, fontWeight);

        double maxLineLen = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            using var layout = new TextLayout(
                line,
                typeface,
                fontSize,
                Brushes.White,
                TextAlignment.Left,
                TextWrapping.NoWrap,
                null,
                null,
                FlowDirection.LeftToRight,
                double.PositiveInfinity,
                double.PositiveInfinity,
                double.NaN,
                0,
                0,
                null,
                null,
                null);
            maxLineLen = Math.Max(maxLineLen, layout.WidthIncludingTrailingWhitespace);
        }

        // 左对齐下不再为居中预留整字宽度：只留出光标与描边的余量，右侧边框紧贴光标
        double w = Math.Max(28, maxLineLen + 14);
        double h = Math.Max(fontSize * 1.4, lines.Length * lineH + 12);

        _inlineTextWidth = maxLineLen;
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
            // 左对齐时按真实文字宽度居中，否则文字会整体偏到编辑框左侧
            left = _textFixedLeft ?? (center.X - _inlineTextWidth / 2.0 - 3.0);
            top = center.Y - _inlineTextBox.Height / 2.0;
        }
        else if (_textFixedLeft is double fixedLeft)
        {
            left = fixedLeft;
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
        // 文字输入中让 TextBox 自己处理退格；仅在选中标注元素时删除
        bool editingText = _inlineTextBox?.IsVisible == true;
        if (!editingText && e.Key is Key.Back or Key.Delete && _canvas.HasSelection)
        {
            _canvas.DeleteSelection();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_canvas.HasSelection)
            {
                _canvas.ClearSelection();
                e.Handled = true;
                return;
            }

            if (_currentTool != ScreenAnnotationTool.Select)
            {
                DeselectTool();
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
        // 恢复显示此前的标注笔迹（退出标注只是暂停显示，不清空内容）
        s_sharedOverlay._annotationsVisible = true;

        // 每次进入标注都回到“未选中任何工具”的选择模式：此时可直接拖拽/缩放已有标注元素
        s_sharedOverlay._currentTool = ScreenAnnotationTool.Select;
        s_sharedOverlay._canvas.ResetInteraction();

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
        if (s_sharedOverlay != null)
        {
            s_sharedOverlay._annotationsVisible = false;
            if (s_sharedOverlay.IsVisible)
            {
                s_sharedOverlay.StopClickMonitoring();
                s_sharedOverlay._isLiveCursorActive = false;
                s_sharedOverlay.Hide();
            }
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
            // 退出标注只是暂停显示：保留已绘制的标注内容，下次开启标注时继续可见/可编辑
            s_sharedOverlay._annotationsVisible = false;

            if (shouldKeepLive)
            {
                // 若仍在录屏，切回完全穿透模式继续展示光标特效并维持捕获表面，不关闭窗口
                SetClickThrough(true);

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
                // 非录制状态：仅隐藏窗口，保留笔迹，下次开启标注时原样恢复
                CommitActiveText();
                s_overlayHwnd = IntPtr.Zero;
                s_sharedOverlay.StopClickMonitoring();
                s_sharedOverlay._isLiveCursorActive = false;
                s_sharedOverlay.Hide();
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
        // 切换工具时清理激光/未完成笔迹与选区，避免选择手柄残留在新工具下
        s_sharedOverlay._canvas.ResetInteraction();
        // 选择任何画笔/文字工具时自动取消穿透
        SetClickThrough(false);
    }

    /// <summary>取消当前选中的标注工具，回到可拖拽/缩放的选择模式。</summary>
    public static void DeselectTool()
    {
        if (s_sharedOverlay == null) return;
        CommitActiveText();
        s_sharedOverlay._currentTool = ScreenAnnotationTool.Select;
        s_sharedOverlay._canvas.ResetInteraction();
        if (s_vm != null)
        {
            s_vm.SelectedAnnotationToolIndex = -1;
        }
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
        if (clickThrough)
        {
            // 进入穿透模式后无法再接收到选中元素的点击，必须立即清掉选中框，
            // 否则四角边框会一直停留在画面上
            s_sharedOverlay._canvas.ClearSelection();
        }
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

        private enum SelectionPart
        {
            None,
            Move,
            ResizeNW,
            ResizeNE,
            ResizeSE,
            ResizeSW
        }

        // 选择模式下被选中的标注元素及其拖拽/缩放状态（交互与截图标注保持一致）
        private ScreenAnnotationStroke? _selectedStroke;
        private SelectionPart _selectionPart = SelectionPart.None;
        private bool _isTransformingSelection;
        private bool _selectionMoved;
        // 再次点击已选中的文字标注时进入编辑（拖拽超过阈值则视为移动）
        private bool _reclickEditCandidate;
        private Point _transformStartPoint;
        private Point _transformLastPoint;
        private Rect _initialSelectionBounds;
        private List<Point> _initialPoints = new();
        private Point _initialStartPoint;
        private Point _initialEndPoint;
        private double _initialFontSize;
        private double _initialTextMaxWidth;
        private StandardCursorType _currentCursorType = StandardCursorType.Arrow;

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
            _selectedStroke = null;
            InvalidateVisual();
        }

        public void RemoveStroke(ScreenAnnotationStroke stroke)
        {
            if (_strokes.Remove(stroke))
            {
                if (ReferenceEquals(_selectedStroke, stroke))
                {
                    _selectedStroke = null;
                    _isTransformingSelection = false;
                    _selectionPart = SelectionPart.None;
                }
                InvalidateVisual();
            }
        }

        public void RefreshVisual() => InvalidateVisual();

        /// <summary>获取笔迹的视觉外接框（供文字编辑框定位等复用）。</summary>
        public Rect GetStrokeBounds(ScreenAnnotationStroke stroke) => GetSelectionBounds(stroke);

        public void Undo()
        {
            if (_strokes.Count > 0)
            {
                var last = _strokes[^1];
                _strokes.RemoveAt(_strokes.Count - 1);
                _redoStack.Push(last);
                if (ReferenceEquals(_selectedStroke, last))
                {
                    _selectedStroke = null;
                    _isTransformingSelection = false;
                    _selectionPart = SelectionPart.None;
                }
                InvalidateVisual();
            }
        }

        public void ClearLaser()
        {
            _isLaserActive = false;
            InvalidateVisual();
        }

        // ==========================================
        // 选择模式：命中检测、拖拽与四角缩放（与截图标注交互一致）
        // ==========================================

        public bool HasSelection => _selectedStroke != null;

        /// <summary>删除当前选中的标注（Backspace / Delete），返回是否执行了删除。</summary>
        public bool DeleteSelection()
        {
            if (_selectedStroke == null) return false;

            var stroke = _selectedStroke;
            _selectedStroke = null;
            _isTransformingSelection = false;
            _selectionPart = SelectionPart.None;
            _reclickEditCandidate = false;
            _strokes.Remove(stroke);
            InvalidateVisual();
            return true;
        }

        public void ClearSelection()
        {
            if (_selectedStroke == null) return;
            _selectedStroke = null;
            _isTransformingSelection = false;
            _selectionPart = SelectionPart.None;
            _reclickEditCandidate = false;
            InvalidateVisual();
        }

        /// <summary>切换工具/重新进入标注时清理未完成的笔迹与选区，避免状态残留。</summary>
        public void ResetInteraction()
        {
            _activeStroke = null;
            _isLaserActive = false;
            _selectedStroke = null;
            _isTransformingSelection = false;
            _selectionPart = SelectionPart.None;
            _reclickEditCandidate = false;
            UpdateCursor();
            InvalidateVisual();
        }

        private void SetCursor(StandardCursorType type)
        {
            if (_currentCursorType == type && Cursor != null) return;
            _currentCursorType = type;
            Cursor = new Cursor(type);
        }

        private void UpdateCursor(Point? hover = null)
        {
            if (_owner._currentTool == ScreenAnnotationTool.Select)
            {
                if (hover is Point pt)
                {
                    var part = HitTestSelectionHandles(pt);
                    SetCursor(part switch
                    {
                        SelectionPart.ResizeNW or SelectionPart.ResizeSE => StandardCursorType.TopLeftCorner,
                        SelectionPart.ResizeNE or SelectionPart.ResizeSW => StandardCursorType.TopRightCorner,
                        SelectionPart.Move => StandardCursorType.SizeAll,
                        _ => HitTestAnyStroke(pt) != null ? StandardCursorType.Hand : StandardCursorType.Arrow
                    });
                }
                else
                {
                    SetCursor(StandardCursorType.Arrow);
                }
                return;
            }

            SetCursor(_owner._currentTool == ScreenAnnotationTool.Text
                ? StandardCursorType.Ibeam
                : StandardCursorType.Cross);
        }

        private ScreenAnnotationStroke? HitTestAnyStroke(Point pt)
        {
            for (int i = _strokes.Count - 1; i >= 0; i--)
            {
                if (_strokes[i].IsHidden) continue;
                if (HitTestStroke(_strokes[i], pt)) return _strokes[i];
            }
            return null;
        }

        private ScreenAnnotationStroke? HitTestTextStroke(Point pt)
        {
            for (int i = _strokes.Count - 1; i >= 0; i--)
            {
                var stroke = _strokes[i];
                if (stroke.IsHidden) continue;
                if (stroke.Tool == ScreenAnnotationTool.Text && GetSelectionBounds(stroke).Contains(pt))
                {
                    return stroke;
                }
            }
            return null;
        }

        private static bool HitTestStroke(ScreenAnnotationStroke stroke, Point pt)
        {
            switch (stroke.Tool)
            {
                case ScreenAnnotationTool.Pen:
                    {
                        if (stroke.Points.Count == 1)
                        {
                            double tol = Math.Max(stroke.StrokeWidth + 4, 8);
                            return Distance(pt, stroke.Points[0]) <= tol;
                        }

                        double tolSeg = Math.Max(stroke.StrokeWidth + 4, 8);
                        for (int i = 0; i < stroke.Points.Count - 1; i++)
                        {
                            if (DistanceToSegment(pt, stroke.Points[i], stroke.Points[i + 1]) <= tolSeg)
                            {
                                return true;
                            }
                        }
                        return false;
                    }

                case ScreenAnnotationTool.Arrow:
                    {
                        double tol = Math.Max(stroke.StrokeWidth + 4, 10);
                        if (DistanceToSegment(pt, stroke.StartPoint, stroke.EndPoint) <= tol) return true;
                        return Distance(pt, stroke.EndPoint) <= tol * 2;
                    }

                case ScreenAnnotationTool.Rectangle:
                    {
                        var box = RectFromPoints(stroke.StartPoint, stroke.EndPoint);
                        double tol = Math.Max(stroke.StrokeWidth + 4, 8);
                        var outer = box.Inflate(tol);
                        if (!outer.Contains(pt)) return false;
                        if (box.Width <= tol * 2 || box.Height <= tol * 2) return true;
                        return !box.Deflate(tol).Contains(pt);
                    }

                case ScreenAnnotationTool.Ellipse:
                    {
                        var box = RectFromPoints(stroke.StartPoint, stroke.EndPoint);
                        if (box.Width <= 0 || box.Height <= 0) return false;

                        double tol = Math.Max(stroke.StrokeWidth + 4, 8);
                        if (!box.Inflate(tol).Contains(pt)) return false;

                        double cx = box.Center.X;
                        double cy = box.Center.Y;
                        double a = box.Width / 2.0;
                        double b = box.Height / 2.0;
                        if (a <= tol || b <= tol) return true;

                        double dx = pt.X - cx;
                        double dy = pt.Y - cy;
                        double outerA = a + tol;
                        double outerB = b + tol;
                        double innerA = Math.Max(1.0, a - tol);
                        double innerB = Math.Max(1.0, b - tol);

                        double distOuter = (dx * dx) / (outerA * outerA) + (dy * dy) / (outerB * outerB);
                        double distInner = (dx * dx) / (innerA * innerA) + (dy * dy) / (innerB * innerB);
                        return distOuter <= 1.0 && distInner >= 1.0;
                    }

                case ScreenAnnotationTool.Text:
                    return GetSelectionBounds(stroke).Contains(pt);
            }

            return false;
        }

        private static Rect RectFromPoints(Point p1, Point p2)
        {
            double x = Math.Min(p1.X, p2.X);
            double y = Math.Min(p1.Y, p2.Y);
            return new Rect(x, y, Math.Abs(p1.X - p2.X), Math.Abs(p1.Y - p2.Y));
        }

        private static double Distance(Point a, Point b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double DistanceToSegment(Point p, Point a, Point b)
        {
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 0.0001)
            {
                return Distance(p, a);
            }

            double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq;
            t = Math.Clamp(t, 0.0, 1.0);
            return Distance(p, new Point(a.X + dx * t, a.Y + dy * t));
        }

        private static Rect GetSelectionBounds(ScreenAnnotationStroke stroke)
        {
            switch (stroke.Tool)
            {
                case ScreenAnnotationTool.Pen:
                    {
                        if (stroke.Points.Count == 0) return default;
                        double minX = double.MaxValue, minY = double.MaxValue;
                        double maxX = double.MinValue, maxY = double.MinValue;
                        foreach (var p in stroke.Points)
                        {
                            if (p.X < minX) minX = p.X;
                            if (p.X > maxX) maxX = p.X;
                            if (p.Y < minY) minY = p.Y;
                            if (p.Y > maxY) maxY = p.Y;
                        }
                        double pad = Math.Max(stroke.StrokeWidth / 2.0, 3.0) + 2;
                        return new Rect(minX - pad, minY - pad, maxX - minX + pad * 2, maxY - minY + pad * 2);
                    }

                case ScreenAnnotationTool.Arrow:
                    {
                        double pad = Math.Max(stroke.StrokeWidth * 2.0, 14.0);
                        var r = RectFromPoints(stroke.StartPoint, stroke.EndPoint);
                        return r.Inflate(pad);
                    }

                case ScreenAnnotationTool.Rectangle:
                case ScreenAnnotationTool.Ellipse:
                    return RectFromPoints(stroke.StartPoint, stroke.EndPoint)
                        .Inflate(stroke.StrokeWidth / 2.0 + 2);

                case ScreenAnnotationTool.Text:
                    {
                        double fontSize = stroke.FontSize > 0 ? stroke.FontSize : 40.0;
                        if (string.IsNullOrEmpty(stroke.Text))
                        {
                            return new Rect(stroke.StartPoint, new Size(20, fontSize));
                        }

                        // 与 Skia 原生落笔完全一致的度量：选框、命中、拖动都贴住实际字形
                        bool bold = stroke.StrokeWidth > 2.5;
                        var lines = stroke.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                        using var font = CreateSkFont(fontSize, bold);

                        float textWidth = 0;
                        foreach (var line in lines)
                        {
                            textWidth = Math.Max(textWidth, font.MeasureText(line));
                        }

                        var metrics = font.Metrics;
                        // 描边按字号外扩一圈，选框需把描边范围一并包住
                        double outline = GetTextOutlineRadius(fontSize);
                        double lineAdvance = Math.Max(fontSize * 0.5, stroke.TextLineAdvanceRatio * fontSize);
                        double baselineOffset = Math.Max(0, stroke.TextBaselineRatio * fontSize);

                        double top = stroke.StartPoint.Y + baselineOffset + metrics.Ascent - outline;
                        double bottom = stroke.StartPoint.Y + baselineOffset + (lines.Length - 1) * lineAdvance + metrics.Descent + outline;
                        double width = Math.Max(textWidth, 8) + outline * 2;
                        return new Rect(
                            stroke.StartPoint.X - outline,
                            top,
                            width,
                            Math.Max(bottom - top, fontSize * 0.5));
                    }
            }

            return default;
        }

        private SelectionPart HitTestSelectionHandles(Point pt)
        {
            if (_selectedStroke == null) return SelectionPart.None;

            var box = GetSelectionBounds(_selectedStroke);
            if (box.Width <= 0.01 && box.Height <= 0.01) return SelectionPart.None;

            const double tol = 10.0;
            if (Math.Abs(pt.X - box.Left) <= tol && Math.Abs(pt.Y - box.Top) <= tol) return SelectionPart.ResizeNW;
            if (Math.Abs(pt.X - box.Right) <= tol && Math.Abs(pt.Y - box.Top) <= tol) return SelectionPart.ResizeNE;
            if (Math.Abs(pt.X - box.Right) <= tol && Math.Abs(pt.Y - box.Bottom) <= tol) return SelectionPart.ResizeSE;
            if (Math.Abs(pt.X - box.Left) <= tol && Math.Abs(pt.Y - box.Bottom) <= tol) return SelectionPart.ResizeSW;

            return box.Contains(pt) ? SelectionPart.Move : SelectionPart.None;
        }

        private void BeginSelectionTransform(SelectionPart part, Point pt)
        {
            if (_selectedStroke == null) return;

            _selectionPart = part;
            _isTransformingSelection = true;
            _selectionMoved = false;
            _transformStartPoint = pt;
            _transformLastPoint = pt;
            _initialSelectionBounds = GetSelectionBounds(_selectedStroke);
            _initialPoints = _selectedStroke.Points.ToList();
            _initialStartPoint = _selectedStroke.StartPoint;
            _initialEndPoint = _selectedStroke.EndPoint;
            _initialFontSize = _selectedStroke.FontSize;
            _initialTextMaxWidth = _selectedStroke.TextMaxWidth;
        }

        private void UpdateSelectionTransform(Point pt)
        {
            if (_selectedStroke == null || !_isTransformingSelection) return;

            if (_selectionPart == SelectionPart.Move)
            {
                double dx = pt.X - _transformLastPoint.X;
                double dy = pt.Y - _transformLastPoint.Y;
                if (dx != 0 || dy != 0)
                {
                    _selectedStroke.MoveBy(dx, dy);
                }
                double totalDx = pt.X - _transformStartPoint.X;
                double totalDy = pt.Y - _transformStartPoint.Y;
                if (totalDx * totalDx + totalDy * totalDy >= 16)
                {
                    _selectionMoved = true;
                }
                _transformLastPoint = pt;
                InvalidateVisual();
                return;
            }

            var init = _initialSelectionBounds;
            double initW = Math.Max(init.Width, 1);
            double initH = Math.Max(init.Height, 1);
            double aspect = initW / initH;
            double dxTotal = pt.X - _transformStartPoint.X;
            double dyTotal = pt.Y - _transformStartPoint.Y;

            double scale;
            switch (_selectionPart)
            {
                case SelectionPart.ResizeSE:
                    scale = Math.Abs(dxTotal) >= Math.Abs(dyTotal) * aspect
                        ? (initW + dxTotal) / initW
                        : (initH + dyTotal) / initH;
                    break;
                case SelectionPart.ResizeNW:
                    scale = Math.Abs(dxTotal) >= Math.Abs(dyTotal) * aspect
                        ? (initW - dxTotal) / initW
                        : (initH - dyTotal) / initH;
                    break;
                case SelectionPart.ResizeNE:
                    scale = Math.Abs(dxTotal) >= Math.Abs(dyTotal) * aspect
                        ? (initW + dxTotal) / initW
                        : (initH - dyTotal) / initH;
                    break;
                case SelectionPart.ResizeSW:
                    scale = Math.Abs(dxTotal) >= Math.Abs(dyTotal) * aspect
                        ? (initW - dxTotal) / initW
                        : (initH + dyTotal) / initH;
                    break;
                default:
                    return;
            }

            double minScale = Math.Max(10.0 / initW, 10.0 / initH);
            scale = Math.Max(minScale, scale);

            double newW = initW * scale;
            double newH = initH * scale;
            Rect newRect = _selectionPart switch
            {
                SelectionPart.ResizeSE => new Rect(init.Left, init.Top, newW, newH),
                SelectionPart.ResizeNW => new Rect(init.Right - newW, init.Bottom - newH, newW, newH),
                SelectionPart.ResizeNE => new Rect(init.Left, init.Bottom - newH, newW, newH),
                SelectionPart.ResizeSW => new Rect(init.Right - newW, init.Top, newW, newH),
                _ => init
            };

            ApplySelectionScale(newRect);
            InvalidateVisual();
        }

        /// <summary>按缩放后的外接矩形重排笔迹几何（画笔轨迹、起止点、文字字号同步缩放）。</summary>
        private void ApplySelectionScale(Rect newRect)
        {
            if (_selectedStroke == null) return;

            var init = _initialSelectionBounds;
            double sx = init.Width > 0.001 ? newRect.Width / init.Width : 1.0;
            double sy = init.Height > 0.001 ? newRect.Height / init.Height : 1.0;

            Point Map(Point p) => new(
                newRect.Left + (p.X - init.Left) * sx,
                newRect.Top + (p.Y - init.Top) * sy);

            if (_selectedStroke.Tool == ScreenAnnotationTool.Pen)
            {
                _selectedStroke.Points.Clear();
                foreach (var p in _initialPoints)
                {
                    _selectedStroke.Points.Add(Map(p));
                }
            }

            _selectedStroke.StartPoint = Map(_initialStartPoint);
            _selectedStroke.EndPoint = Map(_initialEndPoint);

            if (_selectedStroke.Tool == ScreenAnnotationTool.Text)
            {
                double scale = Math.Max(sx, sy);
                _selectedStroke.FontSize = Math.Clamp(_initialFontSize * scale, 8.0, 400.0);
                if (!double.IsInfinity(_initialTextMaxWidth) && _initialTextMaxWidth > 0)
                {
                    _selectedStroke.TextMaxWidth = _initialTextMaxWidth * sx;
                }
            }
        }

        private void EndSelectionTransform()
        {
            _isTransformingSelection = false;
            _selectionPart = SelectionPart.None;
        }

        public void Clear()
        {
            _strokes.Clear();
            _redoStack.Clear();
            _activeStroke = null;
            _isLaserActive = false;
            _selectedStroke = null;
            _isTransformingSelection = false;
            _selectionPart = SelectionPart.None;
            _reclickEditCandidate = false;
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
            else if (_owner._currentTool == ScreenAnnotationTool.Select)
            {
                UpdateCursor();
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_owner._isClickThrough) return;

            var ptProps = e.GetCurrentPoint(this).Properties;
            if (ptProps.IsRightButtonPressed)
            {
                // 如果当前正在使用激光笔，右键单击优先关闭激光笔并回到未选中工具的选择模式
                if (_owner._currentTool == ScreenAnnotationTool.Laser)
                {
                    DeselectTool();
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

            // 未选中任何工具：选择模式，拖拽已有标注或按四角手柄缩放
            if (_owner._currentTool == ScreenAnnotationTool.Select)
            {
                if (_owner._inlineTextBox != null && _owner._inlineTextBox.IsVisible)
                {
                    _owner.CommitInlineText();
                }

                e.Pointer.Capture(this);
                e.Handled = true;

                var hit = HitTestAnyStroke(pt);

                if (_selectedStroke != null)
                {
                    var handle = HitTestSelectionHandles(pt);
                    if (handle != SelectionPart.None)
                    {
                        // 落点在已选中文字内部（Move 命中）时，松开后进入编辑；
                        // 拖拽超过阈值则仍按移动处理
                        _reclickEditCandidate = handle == SelectionPart.Move
                            && hit != null
                            && hit.Tool == ScreenAnnotationTool.Text
                            && ReferenceEquals(hit, _selectedStroke);
                        BeginSelectionTransform(handle, pt);
                        return;
                    }
                }

                // 再次点击已选中的文字标注：松开时进入编辑（拖拽超过阈值则按移动处理）
                _reclickEditCandidate = hit != null
                    && hit.Tool == ScreenAnnotationTool.Text
                    && ReferenceEquals(hit, _selectedStroke);
                _selectedStroke = hit;
                if (hit != null)
                {
                    BeginSelectionTransform(SelectionPart.Move, pt);
                }
                else
                {
                    _isTransformingSelection = false;
                    _selectionPart = SelectionPart.None;
                }

                UpdateCursor(pt);
                InvalidateVisual();
                return;
            }

            if (_owner._currentTool == ScreenAnnotationTool.Text)
            {
                // 文字工具下点击已有文字直接进入编辑，否则在点击处新建文字
                var hitText = HitTestTextStroke(pt);
                if (hitText != null)
                {
                    _owner.BeginEditStroke(hitText);
                }
                else
                {
                    _owner.BeginEditText(pt);
                }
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

            if (_owner._currentTool == ScreenAnnotationTool.Select)
            {
                if (_isTransformingSelection)
                {
                    UpdateSelectionTransform(pt);
                    e.Handled = true;
                    return;
                }

                UpdateCursor(pt);
                return;
            }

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

            if (_owner._currentTool == ScreenAnnotationTool.Select)
            {
                e.Pointer.Capture(null);

                bool wasTransforming = _isTransformingSelection;
                bool shouldEditText = wasTransforming
                    && _selectionPart == SelectionPart.Move
                    && _reclickEditCandidate
                    && !_selectionMoved
                    && _selectedStroke != null;
                var editTarget = shouldEditText ? _selectedStroke : null;

                _reclickEditCandidate = false;
                EndSelectionTransform();

                if (editTarget != null)
                {
                    _owner.BeginEditStroke(editTarget);
                }

                if (wasTransforming)
                {
                    UpdateCursor(e.GetPosition(this));
                    e.Handled = true;
                }
                return;
            }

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

            // 标注内容仅在标注模式开启时绘制；退出标注 = 暂停显示但保留笔迹
            if (_owner._annotationsVisible)
            {
                // 1-2. 所有笔迹（含进行中的预览）统一交给 Skia 原生渲染：
                // 文字用 SKPaint StrokeAndFill 一次成笔，与截图标注的实现保持一致
                context.Custom(new SkiaStrokesDrawOperation(_strokes, _activeStroke, Bounds));

                // 3. 选择模式：绘制选中标注的外框与四角缩放手柄
                if (_selectedStroke != null && _owner._currentTool == ScreenAnnotationTool.Select)
                {
                    RenderSelection(context, _selectedStroke);
                }

                // 4. 绘制激光笔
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
            }

            // 5. 绘制桌面实时点击水波纹 (350ms 扩散淡出圆环)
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

            // 6. 绘制桌面实时流光光轨 (Cursor Trail - 连续圆润流光平滑曲线)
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

        private static void RenderSelection(DrawingContext context, ScreenAnnotationStroke stroke)
        {
            var box = GetSelectionBounds(stroke);
            if (box.Width <= 0 || box.Height <= 0) return;

            var accent = Color.FromRgb(64, 169, 255);
            var borderPen = new Pen(new SolidColorBrush(accent), 1.5);
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(20, 64, 169, 255)), borderPen, box, 2, 2);

            const double handleSize = 9.0;
            var handleFill = new SolidColorBrush(Colors.White);
            var handlePen = new Pen(new SolidColorBrush(Color.FromRgb(14, 99, 156)), 1.5);
            var corners = new[] { box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft };
            foreach (var corner in corners)
            {
                var handleRect = new Rect(
                    corner.X - handleSize / 2.0,
                    corner.Y - handleSize / 2.0,
                    handleSize,
                    handleSize);
                context.DrawRectangle(handleFill, handlePen, handleRect, 1.5, 1.5);
            }
        }

        /// <summary>
        /// 用 Skia 原生画布绘制所有标注笔迹。文字使用 StrokeAndFill 一次成笔（与截图标注一致），
        /// 不再依赖 Avalonia 的多层文字描边，从根本上避免描边层/填充层分离导致的异常。
        /// </summary>
        private sealed class SkiaStrokesDrawOperation : ICustomDrawOperation
        {
            private readonly StrokeSnapshot[] _strokes;
            private readonly Rect _bounds;

            public SkiaStrokesDrawOperation(IReadOnlyList<ScreenAnnotationStroke> strokes, ScreenAnnotationStroke? active, Rect bounds)
            {
                _bounds = bounds;
                var list = new List<StrokeSnapshot>(strokes.Count + 1);
                foreach (var stroke in strokes)
                {
                    if (stroke.IsHidden) continue;
                    list.Add(StrokeSnapshot.From(stroke));
                }
                if (active != null)
                {
                    list.Add(StrokeSnapshot.From(active));
                }
                _strokes = list.ToArray();
            }

            public Rect Bounds => _bounds;

            public bool HitTest(Point p) => false;

            public bool HitTest(Geometry geometry) => false;

            public bool Equals(ICustomDrawOperation? other) => false;

            public void Dispose()
            {
            }

            public void Render(ImmediateDrawingContext context)
            {
                if (_strokes.Length == 0) return;

                var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
                if (leaseFeature == null) return;

                using var lease = leaseFeature.Lease();
                var canvas = lease.SkCanvas;

                foreach (var stroke in _strokes)
                {
                    Draw(canvas, stroke);
                }
            }

            private static void Draw(SKCanvas canvas, StrokeSnapshot stroke)
            {
                using var paint = new SKPaint
                {
                    Color = stroke.Color,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = stroke.Width,
                    StrokeCap = SKStrokeCap.Round,
                    StrokeJoin = SKStrokeJoin.Round
                };

                switch (stroke.Tool)
                {
                    case ScreenAnnotationTool.Pen:
                        {
                            if (stroke.Points.Length == 0) return;
                            if (stroke.Points.Length == 1)
                            {
                                paint.Style = SKPaintStyle.Fill;
                                canvas.DrawCircle(stroke.Points[0], Math.Max(stroke.Width / 2.0f, 0.5f), paint);
                                return;
                            }

                            using var builder = new SKPathBuilder();
                            builder.MoveTo(stroke.Points[0]);
                            for (int i = 1; i < stroke.Points.Length; i++)
                            {
                                builder.LineTo(stroke.Points[i]);
                            }
                            using var path = builder.Detach();
                            canvas.DrawPath(path, paint);
                            return;
                        }

                    case ScreenAnnotationTool.Arrow:
                        DrawArrow(canvas, stroke, paint);
                        return;

                    case ScreenAnnotationTool.Rectangle:
                        {
                            var rect = SKRect.Create(
                                Math.Min(stroke.Start.X, stroke.End.X),
                                Math.Min(stroke.Start.Y, stroke.End.Y),
                                Math.Abs(stroke.End.X - stroke.Start.X),
                                Math.Abs(stroke.End.Y - stroke.Start.Y));
                            if (rect.Width < 1 && rect.Height < 1) return;
                            canvas.DrawRoundRect(rect, 4, 4, paint);
                            return;
                        }

                    case ScreenAnnotationTool.Ellipse:
                        {
                            float cx = (stroke.Start.X + stroke.End.X) / 2.0f;
                            float cy = (stroke.Start.Y + stroke.End.Y) / 2.0f;
                            float rx = Math.Abs(stroke.End.X - stroke.Start.X) / 2.0f;
                            float ry = Math.Abs(stroke.End.Y - stroke.Start.Y) / 2.0f;
                            if (rx < 1 && ry < 1) return;
                            canvas.DrawOval(new SKRect(cx - rx, cy - ry, cx + rx, cy + ry), paint);
                            return;
                        }

                    case ScreenAnnotationTool.Text:
                        DrawText(canvas, stroke);
                        return;
                }
            }

            private static void DrawArrow(SKCanvas canvas, StrokeSnapshot stroke, SKPaint paint)
            {
                float dx = stroke.End.X - stroke.Start.X;
                float dy = stroke.End.Y - stroke.Start.Y;
                float len = MathF.Sqrt(dx * dx + dy * dy);
                if (len < 4) return;

                canvas.DrawLine(stroke.Start, stroke.End, paint);

                float angle = MathF.Atan2(dy, dx);
                float headLength = Math.Clamp(len * 0.25f, 14f, 28f);
                float headAngle = MathF.PI / 6f;

                var p1 = new SKPoint(
                    stroke.End.X - headLength * MathF.Cos(angle - headAngle),
                    stroke.End.Y - headLength * MathF.Sin(angle - headAngle));
                var p2 = new SKPoint(
                    stroke.End.X - headLength * MathF.Cos(angle + headAngle),
                    stroke.End.Y - headLength * MathF.Sin(angle + headAngle));

                using var builder = new SKPathBuilder();
                builder.MoveTo(stroke.End);
                builder.LineTo(p1);
                builder.LineTo(p2);
                builder.Close();

                paint.Style = SKPaintStyle.StrokeAndFill;
                using var head = builder.Detach();
                canvas.DrawPath(head, paint);
            }

            private static void DrawText(SKCanvas canvas, StrokeSnapshot stroke)
            {
                if (string.IsNullOrEmpty(stroke.Text)) return;

                using var font = CreateSkFont(stroke.FontSize, stroke.Bold);
                var lines = stroke.Text.Split('\n');
                float baseline = stroke.Start.Y + stroke.FontSize * stroke.BaselineRatio;
                float advance = stroke.FontSize * stroke.LineAdvanceRatio;

                // 描边层：Skia 原生文字描边（对比色外扩一圈），
                // 浅色字配深色描边、深色字配浅色描边
                float radius = (float)GetTextOutlineRadius(stroke.FontSize);
                using (var outlinePaint = new SKPaint
                {
                    Color = stroke.OutlineColor,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = Math.Max(radius * 2f, 0.5f),
                    StrokeJoin = SKStrokeJoin.Round,
                    StrokeCap = SKStrokeCap.Round
                })
                {
                    float y = baseline;
                    foreach (var line in lines)
                    {
                        canvas.DrawText(line, stroke.Start.X, y, SKTextAlign.Left, font, outlinePaint);
                        y += advance;
                    }
                }

                // 填充层
                using var fillPaint = new SKPaint
                {
                    Color = stroke.Color,
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill
                };
                foreach (var line in lines)
                {
                    canvas.DrawText(line, stroke.Start.X, baseline, SKTextAlign.Left, font, fillPaint);
                    baseline += advance;
                }
            }

            private sealed class StrokeSnapshot
            {
                public ScreenAnnotationTool Tool;
                public SKColor Color;
                public SKColor OutlineColor;
                public float Width;
                public SKPoint[] Points = Array.Empty<SKPoint>();
                public SKPoint Start;
                public SKPoint End;
                public string Text = string.Empty;
                public float FontSize;
                public float BaselineRatio;
                public float LineAdvanceRatio;
                public bool Bold;

                public static StrokeSnapshot From(ScreenAnnotationStroke stroke)
                {
                    var outline = GetTextOutlineColor(stroke.Color);
                    var snapshot = new StrokeSnapshot
                    {
                        Tool = stroke.Tool,
                        Color = new SKColor(stroke.Color.R, stroke.Color.G, stroke.Color.B, stroke.Color.A),
                        OutlineColor = new SKColor(outline.R, outline.G, outline.B, outline.A),
                        Width = (float)stroke.StrokeWidth,
                        Start = new SKPoint((float)stroke.StartPoint.X, (float)stroke.StartPoint.Y),
                        End = new SKPoint((float)stroke.EndPoint.X, (float)stroke.EndPoint.Y),
                        Text = stroke.Text ?? string.Empty,
                        FontSize = (float)(stroke.FontSize > 0 ? stroke.FontSize : 40.0),
                        BaselineRatio = (float)stroke.TextBaselineRatio,
                        LineAdvanceRatio = (float)stroke.TextLineAdvanceRatio,
                        Bold = stroke.StrokeWidth > 2.5
                    };

                    if (stroke.Tool == ScreenAnnotationTool.Pen)
                    {
                        snapshot.Points = new SKPoint[stroke.Points.Count];
                        for (int i = 0; i < stroke.Points.Count; i++)
                        {
                            snapshot.Points[i] = new SKPoint((float)stroke.Points[i].X, (float)stroke.Points[i].Y);
                        }
                    }

                    return snapshot;
                }
            }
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

        /// <summary>
        /// 取提交后应沿用的文字原点、行宽、对齐方式，以及首行基线与行距（供 Skia 落笔使用），
        /// 保证输入层与最终笔迹完全重合。
        /// </summary>
        public bool TryGetCommittedTextLayout(
            out Point origin,
            out double maxWidth,
            out TextAlignment textAlign,
            out double baselineOffset,
            out double lineAdvance)
        {
            origin = default;
            maxWidth = double.PositiveInfinity;
            textAlign = TextAlignment.Left;
            baselineOffset = 0;
            lineAdvance = 0;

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

            double fontSize = _presenter.FontSize > 0 ? _presenter.FontSize : 40.0;
            if (layout.TextLines.Count > 0)
            {
                baselineOffset = layout.TextLines[0].Baseline;
                lineAdvance = layout.TextLines.Count > 1
                    ? layout.TextLines[1].Baseline - layout.TextLines[0].Baseline
                    : layout.TextLines[0].Height;
                if (lineAdvance <= 0)
                {
                    lineAdvance = fontSize * 1.25;
                }
            }
            else
            {
                baselineOffset = fontSize * 0.8;
                lineAdvance = fontSize * 1.25;
            }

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

            // 与 TextBox 自身一致的裁剪范围：万一还有超界（如极长组合串），
            // 也不会出现文字填充被裁掉、只剩白色描边的“幽灵文字”
            var boxOrigin = textBox.TranslatePoint(new Point(0, 0), this);
            if (boxOrigin is not Point clipOrigin)
            {
                return;
            }

            using (context.PushClip(new Rect(clipOrigin, textBox.Bounds.Size)))
            {
                foreach (var direction in s_textOutlineDirections)
                {
                    outline.Draw(
                        context,
                        new Point(
                            position.X + direction.X * radius,
                            position.Y + top + direction.Y * radius));
                }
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
                if (e.Property == TextPresenter.PreeditTextProperty && sender is TextPresenter presenter)
                {
                    // 组合串也要参与编辑框宽度计算，避免输入法候选文字超出边框
                    _owner.AdjustInlineTextBoxSize(GetDisplayText(presenter));
                }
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
