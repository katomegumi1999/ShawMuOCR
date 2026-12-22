using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShawMuOCR.Core.Capture;
using ShawMuOCR.Core.Clipboard;
using ShawMuOCR.Core.Editor;
using ShawMuOCR.Core.Logging;
using ShawMuOCR.Core.OCR;
using ShawMuOCR.Core.Services;
using ShawMuOCR.Core.Settings;
using ShawMuOCR.Windows.Clipboard;
using ShawMuOCR.Windows.Win32;
using SkiaSharp;

namespace ShawMuOCR.Views.Components;

/// <summary>
/// 现代化全功能截图标注控件 (生命周期、自适应布局、DPI 计算、图元交互与全套两行悬浮工具栏)
/// 既可作为独立窗口 (ScreenshotEditorWindow) 的核心工作台，也可直接内嵌在截屏工具页面 (CapturePageView) 中。
/// </summary>
public partial class ScreenshotEditorControl : UserControl
{
    private enum EditorTool
    {
        Select,
        Crop,
        Text,
        Line,
        Arrow,
        Rectangle,
        Ellipse,
        Pen,
        Mosaic,
        Eraser
    }

    private enum TransformMode
    {
        None,
        Move,
        ResizeNW,
        ResizeNE,
        ResizeSE,
        ResizeSW,
        Rotate
    }

    private enum CropHandle
    {
        None,
        Inside,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left
    }

    private ImageDocument? _doc;
    private IClipboardService _clipboardService;
    private Func<OcrImage, Task>? _ocrCallback;
    private Func<OcrImage, ScreenRect, Task>? _translateCallback;
    private Func<ScreenRect, Task>? _longScreenshotCallback;
    private Func<ScreenRect, Task>? _regionRecordCallback;
    private ISettingsService? _settingsService;
    private ILoggerService? _logger;
    private ScreenRect? _selectionBounds;

    // 工具与渲染状态
    private EditorTool _currentTool = EditorTool.Select;
    private SKColor _currentColor = new SKColor(229, 57, 53); // 默认红色
    private float _currentStrokeWidth = 4f; // 默认粗细 (4px)
    private float? _customFontSize = null; // 默认为空，留空时使用默认 40f
    private double _displayScale = 1.0;

    private OcrImage? _fullScreenshot;
    private ScreenPoint? _cropOffset;
    private bool _isPrewarmInstance;

    // 窗口与嵌入模式事件
    public event EventHandler? RequestClose;
    public event EventHandler? RequestMinimize;
    public event EventHandler? RequestToggleMaximize;
    public event EventHandler<PointerPressedEventArgs>? RequestMoveDrag;
    public event EventHandler<bool>? RequestApplyDimensions;
    public event EventHandler? RequestClearImage;

    private bool _isEmbedded;
    public bool IsEmbedded
    {
        get => _isEmbedded;
        set
        {
            _isEmbedded = value;
            UpdateEmbeddedUiState();
        }
    }

    private bool _isLightMode;
    public bool IsLightMode
    {
        get => _isLightMode;
        set
        {
            _isLightMode = value;
            if (value)
            {
                if (!Classes.Contains("LightMode")) Classes.Add("LightMode");
            }
            else
            {
                Classes.Remove("LightMode");
            }
            UpdateThemeVisuals();
        }
    }

    private bool _isInPlaceMode;
    public bool IsInPlaceMode
    {
        get => _isInPlaceMode;
        set => _isInPlaceMode = value;
    }

    /// <summary>内联文字输入框是否正在编辑（此时 Esc 应交给文本框提交，而不是退出截图）。</summary>
    public bool IsInlineTextEditing => InlineTextBox?.IsVisible == true;

    private ScreenRect _inPlaceVirtualBounds;
    private double _inPlaceScaling = 1.0;
    private Rect _inPlaceSelRectDip;
    private InPlaceHitPart _inPlaceDraggingPart = InPlaceHitPart.None;
    private Point _inPlaceDragStartPt;
    private Rect _inPlaceDragStartRect;

    // 原位模式重新框选状态：复用同一层遮罩，直接拖拽出新选区
    private bool _isInPlaceReselecting;
    private bool _isInPlaceReselectDragging;
    private Point _inPlaceReselectStart;
    private Rect _inPlaceReselectOriginalRect;
    private DateTime _lastRightClickTime = DateTime.MinValue;
    private Point _lastRightClickPos;

    private enum InPlaceHitPart
    {
        None,
        Inside,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left
    }

    public bool ShouldCloseOnAction => !_isEmbedded;

    public ImageDocument? Document => _doc;
    public bool HasImage => _doc != null;
    public double DisplayScale => _displayScale;
    public ScreenRect? SelectionBounds => _selectionBounds;
    public OcrImage? FullScreenshot => _fullScreenshot;

    public ScreenshotEditorControl() : this((OcrImage?)null)
    {
    }

    public ScreenshotEditorControl(
        OcrImage? image,
        IClipboardService? clipboardService = null,
        Func<OcrImage, Task>? ocrCallback = null,
        Func<OcrImage, ScreenRect, Task>? translateCallback = null,
        ISettingsService? settingsService = null,
        ILoggerService? logger = null,
        ScreenRect? selectionBounds = null,
        OcrImage? fullScreenshot = null,
        ScreenPoint? cropOffset = null,
        bool isPrewarm = false,
        Func<ScreenRect, Task>? longScreenshotCallback = null,
        Func<ScreenRect, Task>? regionRecordCallback = null)
    {
        _doc = image != null ? new ImageDocument(image) : null;
        _clipboardService = clipboardService ?? new WindowsClipboardService();
        _ocrCallback = ocrCallback;
        _translateCallback = translateCallback;
        _longScreenshotCallback = longScreenshotCallback;
        _regionRecordCallback = regionRecordCallback;
        _settingsService = settingsService;
        _logger = logger;
        _selectionBounds = selectionBounds;
        _fullScreenshot = fullScreenshot;
        _cropOffset = cropOffset;
        _isPrewarmInstance = isPrewarm;

        InitializeComponent();
        InitZoomPanTransform();

        ApplySettingsConfig();

        if (_fullScreenshot == null && RestoreFullSnapshotBtn != null)
        {
            RestoreFullSnapshotBtn.IsVisible = false;
        }

        UpdateToolControlsState();

        string dimText = image != null ? $"{image.Width} × {image.Height}" : "-- × --";
        DimensionText.Text = dimText;
        if (EmbeddedDimensionText != null)
        {
            EmbeddedDimensionText.Text = dimText;
        }

        AddHandler(KeyDownEvent, OnControlKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnControlPointerPressedTunnel, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, OnControlDrop);
        AddHandler(DragDrop.DragOverEvent, OnControlDragOver);
    }

    public void Initialize(
        OcrImage? image,
        IClipboardService? clipboardService = null,
        Func<OcrImage, Task>? ocrCallback = null,
        Func<OcrImage, ScreenRect, Task>? translateCallback = null,
        ISettingsService? settingsService = null,
        ILoggerService? logger = null,
        ScreenRect? selectionBounds = null,
        OcrImage? fullScreenshot = null,
        ScreenPoint? cropOffset = null,
        bool isPrewarm = false,
        Func<ScreenRect, Task>? longScreenshotCallback = null,
        Func<ScreenRect, Task>? regionRecordCallback = null,
        bool isInPlace = false,
        ScreenRect? virtualBounds = null,
        double scaling = 1.0)
    {
        _isPrewarmInstance = isPrewarm;
        if (_doc != null
            && !ReferenceEquals(_doc.OriginalImage, image)
            && !ReferenceEquals(_doc.OriginalImage, fullScreenshot))
        {
            // 上一次文档与新传入的不是同一张位图才释放；
            // 否则先 Dispose 再包装同一实例会留下已释放的悬垂位图。
            _doc.Dispose();
        }

        // 先释放上一次持有的全屏快照，再建立新文档：
        // 原位模式下文档与新快照共享同一个 OcrImage，绝不能在建好文档之后把它 Dispose 掉。
        var previousFull = _fullScreenshot;
        _fullScreenshot = null;
        if (previousFull != null && !ReferenceEquals(previousFull, fullScreenshot))
        {
            previousFull.Dispose();
        }

        if (isInPlace && fullScreenshot != null)
        {
            // 原位模式：直接在全屏快照下编辑。文档与 _fullScreenshot 共享同一份位图，
            // 不再整屏复制一次（4K 下省约 33MB 内存与一次全屏拷贝）。
            // OcrImage.Dispose 幂等，DisposeResources 里重复释放是安全的。
            _doc = new ImageDocument(fullScreenshot);

            // 原位模式不使用框选小图，尽早释放，避免每次原位截图泄漏一份选区位图
            if (image != null && !ReferenceEquals(image, fullScreenshot))
            {
                image.Dispose();
            }
        }
        else
        {
            _doc = image != null ? new ImageDocument(image) : null;
        }
        if (clipboardService != null) _clipboardService = clipboardService;
        _ocrCallback = ocrCallback;
        _translateCallback = translateCallback;
        _longScreenshotCallback = longScreenshotCallback;
        _regionRecordCallback = regionRecordCallback;
        if (settingsService != null) _settingsService = settingsService;
        if (logger != null) _logger = logger;
        _selectionBounds = selectionBounds;
        _fullScreenshot = fullScreenshot;
        _cropOffset = cropOffset;

        ApplySettingsConfig();

        if (RestoreFullSnapshotBtn != null)
        {
            RestoreFullSnapshotBtn.IsVisible = _fullScreenshot != null;
        }

        UpdateToolControlsState();
        string dimText = selectionBounds.HasValue
            ? $"{selectionBounds.Value.Width} × {selectionBounds.Value.Height}"
            : (image != null ? $"{image.Width} × {image.Height}" : "-- × --");
        DimensionText.Text = dimText;
        if (EmbeddedDimensionText != null)
        {
            EmbeddedDimensionText.Text = dimText;
        }

        if (isInPlace && virtualBounds.HasValue && selectionBounds.HasValue)
        {
            SetupInPlaceLayout(virtualBounds.Value, selectionBounds.Value, scaling);
        }

        ApplyDimensions(recenter: true);
        RefreshDisplay();

        // 原位模式下底层快照图直接复用标注底图的同一个位图实例，
        // 避免同一张整屏图被转换成两份（4K 下每份约 33MB）。
        if (isInPlace && InPlaceFullScreenshotImage != null && BaseImageControl != null)
        {
            InPlaceFullScreenshotImage.Source = BaseImageControl.Source;
        }
    }

    public void ConfigureServicesAndCallbacks(
        IOcrCoordinator coordinator,
        IClipboardService? clipboardService = null,
        ISettingsService? settingsService = null,
        ILoggerService? logger = null)
    {
        if (clipboardService != null) _clipboardService = clipboardService;
        if (settingsService != null) _settingsService = settingsService;
        if (logger != null) _logger = logger;

        _ocrCallback = async img => await coordinator.RunOcrAsync(img);
        _translateCallback = async (img, bounds) => await coordinator.TranslateImageAsync(img);
        _longScreenshotCallback = async bounds =>
        {
            if (bounds.Width > 20 && bounds.Height > 20)
            {
                await coordinator.StartLongScreenshotAsync(bounds);
            }
            else
            {
                await coordinator.StartLongScreenshotAsync();
            }
        };
        _regionRecordCallback = bounds =>
        {
            if (coordinator is ShawMuOCR.Services.OcrCoordinator oc)
            {
                oc.RegionRecordingHandler?.Invoke(bounds);
            }
            return Task.CompletedTask;
        };
    }

    private void ApplySettingsConfig()
    {
        if (_settingsService?.Current != null)
        {
            var s = _settingsService.Current;
            if (s.AnnotationStrokeWidth >= 1f && s.AnnotationStrokeWidth <= 32f)
            {
                _currentStrokeWidth = s.AnnotationStrokeWidth;
            }
            if (s.AnnotationFontSize >= 8f && s.AnnotationFontSize <= 200f)
            {
                _customFontSize = s.AnnotationFontSize;
            }
            IsLightMode = s.AnnotationToolbarTheme == 1;
        }
    }

    private void UpdateToolControlsState()
    {
        if (StrokeSlider != null)
        {
            StrokeSlider.Value = _currentStrokeWidth;
            if (StrokeValueLabel != null) StrokeValueLabel.Text = $"{_currentStrokeWidth:0}px";
        }
        if (_customFontSize.HasValue && FontSizeTextBox != null)
        {
            FontSizeTextBox.Text = _customFontSize.Value.ToString("0");
        }
    }

    public void SetImage(SKBitmap bitmap, OcrImage? fullScreenshot = null, ScreenRect? selectionBounds = null)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        SetImage(new OcrImage(bitmap.Copy()), fullScreenshot, selectionBounds);
    }

    public void SetImage(OcrImage image, OcrImage? fullScreenshot = null, ScreenRect? selectionBounds = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        _selectionBounds = selectionBounds;
        _doc?.Dispose();
        _doc = new ImageDocument(image);
        _fullScreenshot?.Dispose();
        _fullScreenshot = fullScreenshot;
        _selectedElement = null;

        if (RestoreFullSnapshotBtn != null)
        {
            RestoreFullSnapshotBtn.IsVisible = _fullScreenshot != null;
            RestoreFullSnapshotBtn.IsEnabled = _fullScreenshot != null;
        }

        DimensionText.Text = $"{image.Width} × {image.Height}";
        if (EmbeddedDimensionText != null)
        {
            EmbeddedDimensionText.Text = $"{image.Width} × {image.Height}";
        }
        ApplyDimensions(recenter: true);
        RefreshDisplay();
    }

    private void UpdateEmbeddedUiState()
    {
        if (HeaderTitlePanel != null) HeaderTitlePanel.IsVisible = !_isEmbedded;
        if (OpenImageBtn != null) OpenImageBtn.IsVisible = _isEmbedded;
        if (PopoutEditorBtn != null) PopoutEditorBtn.IsVisible = _isEmbedded;
        if (ClearImageBtn != null) ClearImageBtn.IsVisible = _isEmbedded;
        if (EmbeddedDimensionBadge != null) EmbeddedDimensionBadge.IsVisible = _isEmbedded;
        if (EmbeddedDimensionText != null && DimensionText != null)
        {
            EmbeddedDimensionText.Text = DimensionText.Text;
        }
        if (HeaderMinBtn != null) HeaderMinBtn.IsVisible = !_isEmbedded;
        if (HeaderMaxBtn != null) HeaderMaxBtn.IsVisible = !_isEmbedded;
        if (HeaderCloseBtn != null) HeaderCloseBtn.IsVisible = !_isEmbedded;

        UpdateThemeVisuals();
        DragDrop.SetAllowDrop(this, _isEmbedded);
    }

    private void UpdateThemeVisuals()
    {
        if (_isLightMode)
        {
            if (BottomToolbarBorder != null)
            {
                // 柔和浅灰基调：避免大面积纯白刺眼，与亮色样式（#F2F4F7 / #F8F9FB）保持一致
                BottomToolbarBorder.Background = new SolidColorBrush(Color.Parse("#F2F4F7"));
                BottomToolbarBorder.BorderBrush = new SolidColorBrush(Color.Parse("#D7DCE2"));
                BottomToolbarBorder.BorderThickness = new Thickness(1);
                BottomToolbarBorder.BoxShadow = BoxShadows.Parse("0 8 30 0 #35000000");
            }
            if (_isEmbedded)
            {
                Background = Brushes.Transparent;
                if (WindowBorder != null)
                {
                    WindowBorder.Background = new SolidColorBrush(Color.Parse("#F2F4F7"));
                    WindowBorder.BorderBrush = new SolidColorBrush(Color.Parse("#D7DCE2"));
                    WindowBorder.BorderThickness = new Thickness(1);
                }
                if (TopBarBorder != null)
                {
                    TopBarBorder.Background = new SolidColorBrush(Color.Parse("#E9EDF2"));
                    TopBarBorder.BorderBrush = new SolidColorBrush(Color.Parse("#D7DCE2"));
                    TopBarBorder.BorderThickness = new Thickness(0, 0, 0, 1);
                }
                if (EditorCanvasHostBorder != null)
                {
                    EditorCanvasHostBorder.Background = new SolidColorBrush(Color.Parse("#E9EDF2"));
                    EditorCanvasHostBorder.BorderBrush = new SolidColorBrush(Color.Parse("#D7DCE2"));
                    EditorCanvasHostBorder.BorderThickness = new Thickness(1);
                }
            }
        }
        else
        {
            if (BottomToolbarBorder != null)
            {
                BottomToolbarBorder.Background = new SolidColorBrush(Color.Parse("#1E1E1E"));
                BottomToolbarBorder.BorderBrush = new SolidColorBrush(Color.Parse("#333333"));
                BottomToolbarBorder.BorderThickness = new Thickness(1);
                BottomToolbarBorder.BoxShadow = BoxShadows.Parse("0 8 28 0 #70000000");
            }
            if (_isEmbedded)
            {
                Background = Brushes.Transparent;
                if (WindowBorder != null)
                {
                    WindowBorder.Background = Brushes.Transparent;
                    WindowBorder.BorderBrush = null;
                    WindowBorder.BorderThickness = new Thickness(0);
                }
                if (TopBarBorder != null)
                {
                    TopBarBorder.Background = Brushes.Transparent;
                    TopBarBorder.BorderBrush = null;
                    TopBarBorder.BorderThickness = new Thickness(0);
                }
                if (EditorCanvasHostBorder != null)
                {
                    EditorCanvasHostBorder.Background = Brushes.Transparent;
                    EditorCanvasHostBorder.BorderBrush = null;
                    EditorCanvasHostBorder.BorderThickness = new Thickness(0);
                }
            }
            else
            {
                Background = new SolidColorBrush(Color.Parse("#181818"));
                if (WindowBorder != null)
                {
                    WindowBorder.Background = new SolidColorBrush(Color.Parse("#181818"));
                    WindowBorder.BorderBrush = new SolidColorBrush(Color.Parse("#383838"));
                    WindowBorder.BorderThickness = new Thickness(1);
                }
                if (TopBarBorder != null)
                {
                    TopBarBorder.Background = new SolidColorBrush(Color.Parse("#1E1E1E"));
                    TopBarBorder.BorderBrush = new SolidColorBrush(Color.Parse("#2C2C2C"));
                    TopBarBorder.BorderThickness = new Thickness(0, 0, 0, 1);
                }
                if (EditorCanvasHostBorder != null)
                {
                    EditorCanvasHostBorder.Background = new SolidColorBrush(Color.Parse("#121212"));
                    EditorCanvasHostBorder.BorderBrush = new SolidColorBrush(Color.Parse("#2A2A2A"));
                    EditorCanvasHostBorder.BorderThickness = new Thickness(1);
                }
            }
        }
    }

    public void SetupInPlaceLayout(ScreenRect virtualBounds, ScreenRect selectionBounds, double scaling)
    {
        if (scaling <= 0) scaling = 1.0;
        _isInPlaceMode = true;
        _inPlaceVirtualBounds = virtualBounds;
        _inPlaceScaling = scaling;

        if (_settingsService?.Current != null)
        {
            IsLightMode = _settingsService.Current.AnnotationToolbarTheme == 1;
        }
        else
        {
            IsLightMode = true;
        }

        if (WindowBorder != null) WindowBorder.IsVisible = false;
        if (InPlaceCanvas != null) InPlaceCanvas.IsVisible = true;

        double selDipX = (selectionBounds.X - virtualBounds.X) / scaling;
        double selDipY = (selectionBounds.Y - virtualBounds.Y) / scaling;
        double selDipW = selectionBounds.Width / scaling;
        double selDipH = selectionBounds.Height / scaling;

        double winDipW = virtualBounds.Width / scaling;
        double winDipH = virtualBounds.Height / scaling;

        _inPlaceSelRectDip = new Rect(selDipX, selDipY, selDipW, selDipH);

        // 1. 底层真实桌面快照大图 (1:1 覆盖整屏，杜绝任何死黑)
        //    位图来源先留空：RefreshDisplay 会把同一帧转换成 BaseImageControl 的底图，
        //    之后在这里复用同一个位图实例，避免同一张整屏图被转换两份（4K 下每份约 33MB）。
        if (_fullScreenshot != null && InPlaceFullScreenshotImage != null)
        {
            InPlaceFullScreenshotImage.Width = winDipW;
            InPlaceFullScreenshotImage.Height = winDipH;
            Canvas.SetLeft(InPlaceFullScreenshotImage, 0);
            Canvas.SetTop(InPlaceFullScreenshotImage, 0);
        }

        // 2. 将 CanvasContainer 挂载至 InPlaceCanvas 底层铺满全屏，直接在全屏快照上进行标注编辑
        if (CanvasContainer != null && InPlaceCanvas != null)
        {
            if (CanvasContainer.Parent is Panel oldParent)
            {
                oldParent.Children.Remove(CanvasContainer);
            }
            if (!InPlaceCanvas.Children.Contains(CanvasContainer))
            {
                // 必须插在全屏快照大图之上、遮罩之下。
                // 若插到最底层，不透明的全屏快照会把 CanvasContainer 整张盖住，
                // 标注预览和已提交图元全都看不见（导出的结果文件却是正确的）。
                int imageIndex = InPlaceFullScreenshotImage != null
                    ? InPlaceCanvas.Children.IndexOf(InPlaceFullScreenshotImage)
                    : -1;
                InPlaceCanvas.Children.Insert(imageIndex + 1, CanvasContainer);
            }

            CanvasContainer.Width = winDipW;
            CanvasContainer.Height = winDipH;
            Canvas.SetLeft(CanvasContainer, 0);
            Canvas.SetTop(CanvasContainer, 0);

            // 1:1 物理像素对齐全屏
            SetCanvasAndDisplayScale(winDipW, winDipH, 1.0 / scaling);
        }

        // 3. 原位模式下，二次裁切按钮变更为关闭按钮 ✕
        if (ToolCropBtn != null)
        {
            ToolCropBtn.Content = "✕";
            ToolTip.SetTip(ToolCropBtn, "关闭截图标注 (Esc / 双击)");
        }

        // 4. 将 BottomToolbarBorder 挂载至 InPlaceCanvas 并在选区下方/上方浮动
        if (BottomToolbarBorder != null && InPlaceCanvas != null)
        {
            if (BottomToolbarBorder.Parent is Panel oldToolbarParent)
            {
                oldToolbarParent.Children.Remove(BottomToolbarBorder);
            }
            if (!InPlaceCanvas.Children.Contains(BottomToolbarBorder))
            {
                InPlaceCanvas.Children.Add(BottomToolbarBorder);
            }
        }

        // 5. 更新原位全屏视觉（遮罩、边框、8把手、尺寸角标与工具栏位置）
        UpdateInPlaceVisuals(_inPlaceSelRectDip);
    }

    private void UpdateInPlaceVisuals(Rect selDipRect)
    {
        double winDipW = _inPlaceVirtualBounds.Width / _inPlaceScaling;
        double winDipH = _inPlaceVirtualBounds.Height / _inPlaceScaling;

        // 1. 生成带 EvenOdd 镂空遮罩 (选区外为半透明灰，选区内完全镂空透光)
        if (InPlaceMaskPath != null)
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                // 外层全屏矩形
                ctx.BeginFigure(new Point(0, 0), true);
                ctx.LineTo(new Point(winDipW, 0));
                ctx.LineTo(new Point(winDipW, winDipH));
                ctx.LineTo(new Point(0, winDipH));
                ctx.EndFigure(true);

                // 内层镂空选区
                ctx.BeginFigure(new Point(selDipRect.X, selDipRect.Y), true);
                ctx.LineTo(new Point(selDipRect.Right, selDipRect.Y));
                ctx.LineTo(new Point(selDipRect.Right, selDipRect.Bottom));
                ctx.LineTo(new Point(selDipRect.X, selDipRect.Bottom));
                ctx.EndFigure(true);
            }
            InPlaceMaskPath.Data = geom;
            // 与原生框选遮罩的暗化系数保持一致（120/256 ≈ 47% 亮度），
            // 这样遮罩与标注窗口交接时整屏亮度不跳变，视觉上始终只有一层遮罩。
            InPlaceMaskPath.Fill = new SolidColorBrush(Color.FromArgb(135, 0, 0, 0));
        }

        // 2. 选区边框与尺寸标签
        if (InPlaceSelectionBorder != null)
        {
            InPlaceSelectionBorder.Width = Math.Max(0, selDipRect.Width);
            InPlaceSelectionBorder.Height = Math.Max(0, selDipRect.Height);
            Canvas.SetLeft(InPlaceSelectionBorder, selDipRect.X);
            Canvas.SetTop(InPlaceSelectionBorder, selDipRect.Y);
        }

        // 3. 8 个自由拉伸裁切控制点
        const double offset = 5.0;
        double sx = selDipRect.X;
        double sy = selDipRect.Y;
        double sw = selDipRect.Width;
        double sh = selDipRect.Height;

        SetHandlePos(HandleNW, sx - offset, sy - offset);
        SetHandlePos(HandleN,  sx + sw / 2.0 - offset, sy - offset);
        SetHandlePos(HandleNE, sx + sw - offset, sy - offset);
        SetHandlePos(HandleE,  sx + sw - offset, sy + sh / 2.0 - offset);
        SetHandlePos(HandleSE, sx + sw - offset, sy + sh - offset);
        SetHandlePos(HandleS,  sx + sw / 2.0 - offset, sy + sh - offset);
        SetHandlePos(HandleSW, sx - offset, sy + sh - offset);
        SetHandlePos(HandleW,  sx - offset, sy + sh / 2.0 - offset);

        if (InPlaceDimensionBadge != null && InPlaceDimensionText != null)
        {
            int pxW = (int)Math.Round(selDipRect.Width * _inPlaceScaling);
            int pxH = (int)Math.Round(selDipRect.Height * _inPlaceScaling);
            InPlaceDimensionText.Text = $"{pxW} × {pxH}";
            Canvas.SetLeft(InPlaceDimensionBadge, selDipRect.X);
            double badgeY = selDipRect.Y >= 26 ? selDipRect.Y - 24 : selDipRect.Y + 4;
            Canvas.SetTop(InPlaceDimensionBadge, badgeY);
        }

        // 4. BottomToolbarBorder
        if (BottomToolbarBorder != null)
        {
            double tbW = 860;
            double tbLeft = selDipRect.X + (selDipRect.Width - tbW) / 2.0;
            tbLeft = Math.Clamp(tbLeft, 10, Math.Max(10, winDipW - tbW - 10));

            double tbTop = selDipRect.Bottom + 8;
            if (tbTop + 85 > winDipH)
            {
                tbTop = Math.Max(10, selDipRect.Y - 85);
            }

            Canvas.SetLeft(BottomToolbarBorder, tbLeft);
            Canvas.SetTop(BottomToolbarBorder, tbTop);
        }
    }

    private static void SetHandlePos(Control? handle, double x, double y)
    {
        if (handle == null) return;
        Canvas.SetLeft(handle, x);
        Canvas.SetTop(handle, y);
    }

    private InPlaceHitPart HitTestInPlaceHandles(Point pt)
    {
        const double tol = 8.0;
        var r = _inPlaceSelRectDip;

        // 角点优先
        if (Math.Abs(pt.X - r.X) <= tol && Math.Abs(pt.Y - r.Y) <= tol) return InPlaceHitPart.TopLeft;
        if (Math.Abs(pt.X - r.Right) <= tol && Math.Abs(pt.Y - r.Y) <= tol) return InPlaceHitPart.TopRight;
        if (Math.Abs(pt.X - r.Right) <= tol && Math.Abs(pt.Y - r.Bottom) <= tol) return InPlaceHitPart.BottomRight;
        if (Math.Abs(pt.X - r.X) <= tol && Math.Abs(pt.Y - r.Bottom) <= tol) return InPlaceHitPart.BottomLeft;

        // 边线中点/边线
        if (Math.Abs(pt.Y - r.Y) <= tol && pt.X >= r.X && pt.X <= r.Right) return InPlaceHitPart.Top;
        if (Math.Abs(pt.Y - r.Bottom) <= tol && pt.X >= r.X && pt.X <= r.Right) return InPlaceHitPart.Bottom;
        if (Math.Abs(pt.X - r.X) <= tol && pt.Y >= r.Y && pt.Y <= r.Bottom) return InPlaceHitPart.Left;
        if (Math.Abs(pt.X - r.Right) <= tol && pt.Y >= r.Y && pt.Y <= r.Bottom) return InPlaceHitPart.Right;

        if (r.Contains(pt)) return InPlaceHitPart.Inside;
        return InPlaceHitPart.None;
    }

    private void UpdateInPlaceCursor(InPlaceHitPart hit)
    {
        if (InPlaceCanvas == null) return;
        InPlaceCanvas.Cursor = hit switch
        {
            InPlaceHitPart.TopLeft or InPlaceHitPart.BottomRight => new Cursor(StandardCursorType.TopLeftCorner),
            InPlaceHitPart.TopRight or InPlaceHitPart.BottomLeft => new Cursor(StandardCursorType.TopRightCorner),
            InPlaceHitPart.Top or InPlaceHitPart.Bottom => new Cursor(StandardCursorType.SizeNorthSouth),
            InPlaceHitPart.Left or InPlaceHitPart.Right => new Cursor(StandardCursorType.SizeWestEast),
            InPlaceHitPart.Inside when _currentTool == EditorTool.Select => new Cursor(StandardCursorType.SizeAll),
            _ => Cursor.Default
        };
    }

    private void OnControlPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (!_isInPlaceMode) return;

        // 工具栏内部允许正常交互，不视为退出双击
        if (BottomToolbarBorder != null && BottomToolbarBorder.IsPointerOver)
        {
            return;
        }

        var props = e.GetCurrentPoint(this).Properties;
        var pt = e.GetPosition(this);

        // 1. 左键双击
        if (e.ClickCount >= 2)
        {
            RequestClose?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        // 2. 右键双击 (400ms 内两次点击)
        if (props.IsRightButtonPressed)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastRightClickTime).TotalMilliseconds <= 400 &&
                Math.Abs(pt.X - _lastRightClickPos.X) < 10 &&
                Math.Abs(pt.Y - _lastRightClickPos.Y) < 10)
            {
                RequestClose?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;
            }
            _lastRightClickTime = now;
            _lastRightClickPos = pt;
        }
    }

    private void OnInPlaceCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_isInPlaceMode) return;
        var pt = e.GetPosition(InPlaceCanvas);

        // 如果点击在工具栏内，不拦截
        if (BottomToolbarBorder != null && BottomToolbarBorder.IsPointerOver)
        {
            return;
        }

        var props = e.GetCurrentPoint(InPlaceCanvas).Properties;

        // 鼠标双击（左键双击或右键双击）直接关闭截图标注
        if (e.ClickCount >= 2 || props.IsRightButtonPressed)
        {
            if (props.IsRightButtonPressed)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastRightClickTime).TotalMilliseconds <= 400 &&
                    Math.Abs(pt.X - _lastRightClickPos.X) < 10 &&
                    Math.Abs(pt.Y - _lastRightClickPos.Y) < 10)
                {
                    RequestClose?.Invoke(this, EventArgs.Empty);
                    e.Handled = true;
                    return;
                }
                _lastRightClickTime = now;
                _lastRightClickPos = pt;
            }
            else
            {
                RequestClose?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;
            }
        }

        if (!props.IsLeftButtonPressed) return;

        // 重新框选：任意位置按下即开始拖出新选区，屏蔽移动/拉伸/绘图
        if (_isInPlaceReselecting)
        {
            _isInPlaceReselectDragging = true;
            _inPlaceReselectStart = pt;
            _inPlaceSelRectDip = new Rect(pt, new Size(0, 0));
            UpdateInPlaceVisuals(_inPlaceSelRectDip);
            e.Pointer.Capture(InPlaceCanvas);
            e.Handled = true;
            return;
        }

        var hit = HitTestInPlaceHandles(pt);
        if (hit != InPlaceHitPart.None)
        {
            // 选区内部：如果未选择绘图工具，按住直接移动整个选区！
            if (hit == InPlaceHitPart.Inside)
            {
                if (_currentTool == EditorTool.Select)
                {
                    _inPlaceDraggingPart = InPlaceHitPart.Inside;
                    _inPlaceDragStartPt = pt;
                    _inPlaceDragStartRect = _inPlaceSelRectDip;
                    e.Pointer.Capture(InPlaceCanvas);
                    e.Handled = true;
                    return;
                }
                // 已选择绘图工具时，不拦截，留给绘图引擎正常画标注
                return;
            }

            // 命中了 8 个拉伸把手或 4 条边框，直接进行拉伸
            _inPlaceDraggingPart = hit;
            _inPlaceDragStartPt = pt;
            _inPlaceDragStartRect = _inPlaceSelRectDip;
            e.Pointer.Capture(InPlaceCanvas);
            e.Handled = true;
            return;
        }

        // 移除了点击选区外部自动关闭：只能通过点击关闭、Esc、或鼠标双击来关闭
    }

    private void OnInPlaceCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isInPlaceMode) return;
        var pt = e.GetPosition(InPlaceCanvas);

        if (_isInPlaceReselecting)
        {
            if (_isInPlaceReselectDragging &&
                e.GetCurrentPoint(InPlaceCanvas).Properties.IsLeftButtonPressed)
            {
                _inPlaceSelRectDip = NormalizeInPlaceRect(_inPlaceReselectStart, pt);
                UpdateInPlaceVisuals(_inPlaceSelRectDip);
                e.Handled = true;
            }
            return;
        }

        if (_inPlaceDraggingPart != InPlaceHitPart.None)
        {
            double dx = pt.X - _inPlaceDragStartPt.X;
            double dy = pt.Y - _inPlaceDragStartPt.Y;
            var r = _inPlaceDragStartRect;

            double winDipW = _inPlaceVirtualBounds.Width / _inPlaceScaling;
            double winDipH = _inPlaceVirtualBounds.Height / _inPlaceScaling;

            double newL = r.X;
            double newT = r.Y;
            double newR = r.Right;
            double newB = r.Bottom;

            switch (_inPlaceDraggingPart)
            {
                case InPlaceHitPart.Inside:
                    // 按住框选区域直接平移！
                    double curW = r.Width;
                    double curH = r.Height;
                    newL = Math.Clamp(r.X + dx, 0, Math.Max(0, winDipW - curW));
                    newT = Math.Clamp(r.Y + dy, 0, Math.Max(0, winDipH - curH));
                    newR = newL + curW;
                    newB = newT + curH;
                    break;

                case InPlaceHitPart.TopLeft:
                    newL = Math.Min(r.Right - 20, r.X + dx);
                    newT = Math.Min(r.Bottom - 20, r.Y + dy);
                    break;
                case InPlaceHitPart.Top:
                    newT = Math.Min(r.Bottom - 20, r.Y + dy);
                    break;
                case InPlaceHitPart.TopRight:
                    newR = Math.Max(r.X + 20, r.Right + dx);
                    newT = Math.Min(r.Bottom - 20, r.Y + dy);
                    break;
                case InPlaceHitPart.Right:
                    newR = Math.Max(r.X + 20, r.Right + dx);
                    break;
                case InPlaceHitPart.BottomRight:
                    newR = Math.Max(r.X + 20, r.Right + dx);
                    newB = Math.Max(r.Y + 20, r.Bottom + dy);
                    break;
                case InPlaceHitPart.Bottom:
                    newB = Math.Max(r.Y + 20, r.Bottom + dy);
                    break;
                case InPlaceHitPart.BottomLeft:
                    newL = Math.Min(r.Right - 20, r.X + dx);
                    newB = Math.Max(r.Y + 20, r.Bottom + dy);
                    break;
                case InPlaceHitPart.Left:
                    newL = Math.Min(r.Right - 20, r.X + dx);
                    break;
            }

            if (_inPlaceDraggingPart != InPlaceHitPart.Inside)
            {
                newL = Math.Clamp(newL, 0, winDipW - 20);
                newT = Math.Clamp(newT, 0, winDipH - 20);
                newR = Math.Clamp(newR, newL + 20, winDipW);
                newB = Math.Clamp(newB, newT + 20, winDipH);
            }

            _inPlaceSelRectDip = new Rect(newL, newT, newR - newL, newB - newT);
            UpdateInPlaceVisuals(_inPlaceSelRectDip);
            e.Handled = true;
            return;
        }

        // 未在拖拽时，根据悬停位置更新光标
        var hoverHit = HitTestInPlaceHandles(pt);
        UpdateInPlaceCursor(hoverHit);
    }

    private void OnInPlaceCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isInPlaceMode) return;

        if (_isInPlaceReselecting)
        {
            if (_isInPlaceReselectDragging)
            {
                _isInPlaceReselectDragging = false;
                e.Pointer.Capture(null);
                e.Handled = true;
                CommitInPlaceReselect(e.GetPosition(InPlaceCanvas));
            }
            return;
        }

        if (_inPlaceDraggingPart != InPlaceHitPart.None)
        {
            _inPlaceDraggingPart = InPlaceHitPart.None;
            e.Pointer.Capture(null);
            UpdateInPlaceCursor(HitTestInPlaceHandles(e.GetPosition(InPlaceCanvas)));
            ApplyInPlaceSelectionBounds();
            e.Handled = true;
        }
    }

    /// <summary>
    /// 原位模式下重新触发截图：不新建遮罩/标注窗口，直接在当前遮罩上拖拽出新的选区。
    /// </summary>
    public void BeginInPlaceReselect()
    {
        if (!_isInPlaceMode) return;

        CommitInlineText();
        _selectedElement = null;
        UpdateSelectionHighlight();

        // 退出所有绘图工具，回到纯框选，避免与重新框选的拖拽抢指针
        ToolTextBtn.IsChecked = false;
        ToolLineBtn.IsChecked = false;
        ToolArrowBtn.IsChecked = false;
        ToolRectBtn.IsChecked = false;
        ToolEllipseBtn.IsChecked = false;
        ToolPenBtn.IsChecked = false;
        ToolMosaicBtn.IsChecked = false;
        ToolEraserBtn.IsChecked = false;
        ToolCropBtn.IsChecked = false;
        _currentTool = EditorTool.Select;
        UpdateCursor();

        _inPlaceDraggingPart = InPlaceHitPart.None;
        _isInPlaceReselectDragging = false;
        _inPlaceReselectStart = default;
        _inPlaceReselectOriginalRect = _inPlaceSelRectDip;
        _isInPlaceReselecting = true;

        if (InPlaceCanvas != null)
        {
            InPlaceCanvas.Focusable = true;
            InPlaceCanvas.Focus();
            InPlaceCanvas.Cursor = new Cursor(StandardCursorType.Cross);
        }
    }

    /// <summary>让原位遮罩接收键盘焦点，保证 Esc / 快捷键能送达本控件。</summary>
    public void FocusInPlaceSurface()
    {
        if (!_isInPlaceMode || InPlaceCanvas == null) return;
        InPlaceCanvas.Focusable = true;
        InPlaceCanvas.Focus();
    }

    private Rect NormalizeInPlaceRect(Point a, Point b)
    {
        double winDipW = _inPlaceVirtualBounds.Width / _inPlaceScaling;
        double winDipH = _inPlaceVirtualBounds.Height / _inPlaceScaling;
        double x1 = Math.Clamp(Math.Min(a.X, b.X), 0, winDipW);
        double y1 = Math.Clamp(Math.Min(a.Y, b.Y), 0, winDipH);
        double x2 = Math.Clamp(Math.Max(a.X, b.X), 0, winDipW);
        double y2 = Math.Clamp(Math.Max(a.Y, b.Y), 0, winDipH);
        return new Rect(x1, y1, x2 - x1, y2 - y1);
    }

    private void CommitInPlaceReselect(Point end)
    {
        var r = NormalizeInPlaceRect(_inPlaceReselectStart, end);

        // 几乎没拖动（单击落点）：视为放弃重选，恢复原选区
        if (r.Width < 8 || r.Height < 8)
        {
            _isInPlaceReselecting = false;
            _inPlaceSelRectDip = _inPlaceReselectOriginalRect;
            UpdateInPlaceVisuals(_inPlaceSelRectDip);
            UpdateInPlaceCursor(HitTestInPlaceHandles(end));
            return;
        }

        _isInPlaceReselecting = false;
        _inPlaceSelRectDip = r;
        UpdateInPlaceVisuals(r);
        ApplyInPlaceSelectionBounds();
        UpdateInPlaceCursor(HitTestInPlaceHandles(end));
    }

    /// <summary>把遮罩上的 DIP 选区换算成物理像素选区并刷新尺寸标签。</summary>
    private void ApplyInPlaceSelectionBounds()
    {
        int pxX = (int)Math.Round(_inPlaceVirtualBounds.X + _inPlaceSelRectDip.X * _inPlaceScaling);
        int pxY = (int)Math.Round(_inPlaceVirtualBounds.Y + _inPlaceSelRectDip.Y * _inPlaceScaling);
        int pxW = (int)Math.Round(_inPlaceSelRectDip.Width * _inPlaceScaling);
        int pxH = (int)Math.Round(_inPlaceSelRectDip.Height * _inPlaceScaling);

        _selectionBounds = new ScreenRect(pxX, pxY, pxW, pxH);
        DimensionText.Text = $"{pxW} × {pxH}";
        if (EmbeddedDimensionText != null) EmbeddedDimensionText.Text = $"{pxW} × {pxH}";
    }

    /// <summary>
    /// 获取当前截图标注的最终输出图像。
    /// 在全屏原位模式下，编辑管线直接在整张全屏快照上运行，最终输出时从合成图中精确截取框选区域；
    /// 在独立窗口模式下，输出当前完整文档图像。
    /// </summary>
    public OcrImage GetCurrentOutputImage()
    {
        if (_doc == null) throw new InvalidOperationException("当前暂无图片");
        var rendered = _doc.RenderToBitmap();
        if (_isInPlaceMode && _selectionBounds.HasValue && rendered != null)
        {
            var sel = _selectionBounds.Value;
            int x = Math.Clamp(sel.X - _inPlaceVirtualBounds.X, 0, rendered.Width);
            int y = Math.Clamp(sel.Y - _inPlaceVirtualBounds.Y, 0, rendered.Height);
            int w = Math.Clamp(sel.Width, 1, rendered.Width - x);
            int h = Math.Clamp(sel.Height, 1, rendered.Height - y);

            if (w > 0 && h > 0 && (w != rendered.Width || h != rendered.Height))
            {
                var cropRect = new SKRectI(x, y, x + w, y + h);
                var croppedBmp = new SKBitmap(w, h, rendered.Bitmap.ColorType, rendered.Bitmap.AlphaType);
                if (rendered.Bitmap.ExtractSubset(croppedBmp, cropRect))
                {
                    rendered.Dispose();
                    return new OcrImage(croppedBmp);
                }
                croppedBmp.Dispose();
            }
        }
        return rendered!;
    }

    private void OnPopoutEditorClick(object? sender, RoutedEventArgs e)
    {
        if (_doc == null)
        {
            ToastNotificationWindow.Show("当前暂无图片可弹出标注", "ℹ️ 提示");
            return;
        }

        try
        {
            CommitInlineText();
            using var rendered = _doc.RenderToBitmap();
            var bmpCopy = rendered?.Bitmap?.Copy();
            if (bmpCopy == null || bmpCopy.IsNull) return;

            User32.AllowSetForegroundWindow(User32.ASFW_ANY);
            var ocrImg = new OcrImage(bmpCopy);
            var editor = new ScreenshotEditorWindow(
                ocrImg,
                _clipboardService,
                _ocrCallback,
                _translateCallback,
                _settingsService,
                _logger,
                _selectionBounds ?? new ScreenRect(100, 100, bmpCopy.Width, bmpCopy.Height),
                fullScreenshot: _fullScreenshot?.Clone(),
                cropOffset: _cropOffset,
                longScreenshotCallback: _longScreenshotCallback,
                regionRecordCallback: _regionRecordCallback);

            editor.Show();
        }
        catch (Exception ex)
        {
            _logger?.Error("呼出弹窗标注窗口异常", ex);
        }
    }

    public void ResetToEmpty()
    {
        _doc?.Dispose();
        _doc = null;
        _fullScreenshot?.Dispose();
        _fullScreenshot = null;
        _selectionBounds = null;
        _selectedElement = null;

        if (RestoreFullSnapshotBtn != null)
        {
            RestoreFullSnapshotBtn.IsVisible = false;
            RestoreFullSnapshotBtn.IsEnabled = false;
        }

        if (DimensionText != null) DimensionText.Text = "-- × --";
        if (EmbeddedDimensionText != null) EmbeddedDimensionText.Text = "-- × --";

        ApplyDimensions(recenter: true);
        RefreshDisplay();
    }

    private void OnClearImageClick(object? sender, RoutedEventArgs e)
    {
        ResetToEmpty();
        RequestClearImage?.Invoke(this, EventArgs.Empty);
        // 清空是零耗时操作，第二个参数是「耗时文本」而非停留时长，
        // 传 TimeSpan.FromSeconds(2) 会让气泡右上角永远挂一行「时长: 2.0s」。
        // 停留时长走 displaySeconds（默认 1.5s），这里不需要改。
        ToastNotificationWindow.Show("已清空当前截屏工作区图片", "🗑️ 清空工作区");
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateEmbeddedUiState();

        if (_isEmbedded && EditorCanvasHostBorder != null)
        {
            EditorCanvasHostBorder.PropertyChanged += (s, args) =>
            {
                if (args.Property == BoundsProperty)
                {
                    ApplyDimensions(recenter: false);
                }
            };
        }

        ApplyDimensions(recenter: true);
        RefreshDisplay();
    }

    public void ApplyDimensions(bool recenter = false)
    {
        if (_doc == null)
        {
            if (CanvasContainer != null)
            {
                CanvasContainer.IsVisible = false;
                CanvasContainer.Width = 0;
                CanvasContainer.Height = 0;
            }
            if (BaseImageControl != null)
            {
                BaseImageControl.Source = null;
                BaseImageControl.Width = 0;
                BaseImageControl.Height = 0;
            }
            if (DrawingOverlayCanvas != null)
            {
                DrawingOverlayCanvas.Width = 0;
                DrawingOverlayCanvas.Height = 0;
            }
            if (EmptyPlaceholderPanel != null)
            {
                EmptyPlaceholderPanel.IsVisible = true;
            }
            if (BottomToolbarBorder != null)
            {
                BottomToolbarBorder.IsEnabled = false;
                BottomToolbarBorder.Opacity = 0.45;
            }
            if (ClearImageBtn != null) ClearImageBtn.IsEnabled = false;
            if (PopoutEditorBtn != null) PopoutEditorBtn.IsEnabled = false;
            if (DimensionText != null) DimensionText.Text = "-- × --";
            if (EmbeddedDimensionText != null) EmbeddedDimensionText.Text = "-- × --";
            return;
        }

        if (CanvasContainer != null) CanvasContainer.IsVisible = true;
        if (EmptyPlaceholderPanel != null) EmptyPlaceholderPanel.IsVisible = false;
        if (BottomToolbarBorder != null)
        {
            BottomToolbarBorder.IsEnabled = true;
            BottomToolbarBorder.Opacity = 1.0;
        }
        if (ClearImageBtn != null) ClearImageBtn.IsEnabled = true;
        if (PopoutEditorBtn != null) PopoutEditorBtn.IsEnabled = true;

        if (_isEmbedded)
        {
            double availW = EditorCanvasHostBorder?.Bounds.Width ?? 0;
            double availH = EditorCanvasHostBorder?.Bounds.Height ?? 0;

            if (availW <= 10 || availH <= 10)
            {
                availW = 860;
                availH = 380;
            }

            double imgW = _doc.OriginalImage.Width;
            double imgH = _doc.OriginalImage.Height;

            double maxW = Math.Max(50.0, availW - 24);
            double maxH = Math.Max(50.0, availH - 24);

            double fitScale = 1.0;
            if (imgW > maxW || imgH > maxH)
            {
                fitScale = Math.Min(maxW / imgW, maxH / imgH);
            }

            _displayScale = fitScale;

            double finalCanvasW = imgW * _displayScale;
            double finalCanvasH = imgH * _displayScale;

            if (CanvasContainer != null)
            {
                CanvasContainer.Width = finalCanvasW;
                CanvasContainer.Height = finalCanvasH;
            }
            if (BaseImageControl != null)
            {
                BaseImageControl.Width = finalCanvasW;
                BaseImageControl.Height = finalCanvasH;
            }
            if (DrawingOverlayCanvas != null)
            {
                DrawingOverlayCanvas.Width = finalCanvasW;
                DrawingOverlayCanvas.Height = finalCanvasH;
            }
            if (SkiaPreviewControl != null)
            {
                SkiaPreviewControl.Width = finalCanvasW;
                SkiaPreviewControl.Height = finalCanvasH;
            }

            if (recenter)
            {
                ResetZoomPan();
            }

            if (_currentTool == EditorTool.Crop && _activeCropHandle != CropHandle.None)
            {
                UpdateCropVisual();
            }
            return;
        }

        RequestApplyDimensions?.Invoke(this, recenter);
    }

    public void SetCanvasAndDisplayScale(double canvasW, double canvasH, double displayScale)
    {
        _displayScale = displayScale;
        if (CanvasContainer != null)
        {
            CanvasContainer.Width = canvasW;
            CanvasContainer.Height = canvasH;
        }
        if (BaseImageControl != null)
        {
            BaseImageControl.Width = canvasW;
            BaseImageControl.Height = canvasH;
        }
        if (DrawingOverlayCanvas != null)
        {
            DrawingOverlayCanvas.Width = canvasW;
            DrawingOverlayCanvas.Height = canvasH;
        }
        if (SkiaPreviewControl != null)
        {
            SkiaPreviewControl.Width = canvasW;
            SkiaPreviewControl.Height = canvasH;
        }

        if (_currentTool == EditorTool.Crop && _activeCropHandle != CropHandle.None)
        {
            UpdateCropVisual();
        }
    }

    public PixelPoint GetControlScreenPosition()
    {
        if (VisualRoot is Window win)
        {
            return win.Position;
        }
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel != null)
        {
            var p = this.TranslatePoint(new Point(0, 0), topLevel);
            if (p.HasValue)
            {
                return topLevel.PointToScreen(p.Value);
            }
        }
        return new PixelPoint(100, 100);
    }

    private void TryClose()
    {
        if (ShouldCloseOnAction)
        {
            RequestClose?.Invoke(this, EventArgs.Empty);
        }
    }

    private WindowState? GetHostWindowState() => (VisualRoot as Window)?.WindowState;

    private void SetHostWindowState(WindowState state)
    {
        if (VisualRoot is Window win)
        {
            win.WindowState = state;
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && !_isEmbedded)
        {
            RequestMoveDrag?.Invoke(this, e);
        }
    }

    private void OnHeaderMinimizeClick(object? sender, RoutedEventArgs e)
    {
        RequestMinimize?.Invoke(this, EventArgs.Empty);
    }

    private void OnHeaderMaximizeClick(object? sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void OnHeaderCloseClick(object? sender, RoutedEventArgs e)
    {
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    private async void OnOpenImageClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要标注的本地图片",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("图像文件 (*.png;*.jpg;*.jpeg;*.bmp;*.webp)")
                    {
                        Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.gif", "*.ico" }
                    }
                }
            });

            if (files != null && files.Count > 0)
            {
                string path = files[0].Path.LocalPath;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    var skBmp = await Task.Run(() => SKBitmap.Decode(path));
                    if (skBmp != null && !skBmp.IsNull)
                    {
                        SetImage(skBmp);
                        ToastNotificationWindow.Show(
                            $"已载入图像: {Path.GetFileName(path)}",
                            "📁 图片已载入标注画布");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("打开图片异常", ex);
        }
    }

    private void OnControlDragOver(object? sender, DragEventArgs e)
    {
        if (!_isEmbedded)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private async void OnControlDrop(object? sender, DragEventArgs e)
    {
        if (!_isEmbedded) return;
        if (!e.DataTransfer.Contains(DataFormat.File)) return;

        var storageItems = e.DataTransfer.TryGetFiles();
        if (storageItems == null || storageItems.Length == 0) return;

        var firstFile = storageItems.FirstOrDefault();
        if (firstFile == null) return;

        string path = firstFile.Path.LocalPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            var skBmp = await Task.Run(() => SKBitmap.Decode(path));
            if (skBmp != null && !skBmp.IsNull)
            {
                SetImage(skBmp);
                ToastNotificationWindow.Show(
                    $"已载入图像: {Path.GetFileName(path)}",
                    "📁 拖拽图片已载入标注画布");
                e.Handled = true;
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("拖入图片载入异常", ex);
        }
    }

    public async Task TryPasteImageFromClipboardAsync()
    {
        try
        {
            if (_clipboardService != null)
            {
                string? text = await _clipboardService.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    string cleanPath = text.Trim().Trim('\"');
                    if (File.Exists(cleanPath))
                    {
                        var skBmp = await Task.Run(() => SKBitmap.Decode(cleanPath));
                        if (skBmp != null && !skBmp.IsNull)
                        {
                            SetImage(skBmp);
                            ToastNotificationWindow.Show(
                                $"已载入图像: {Path.GetFileName(cleanPath)}",
                                "📋 剪贴板路径载入成功");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("从剪贴板粘贴载入图片异常", ex);
        }
    }

    private void ToggleMaximize()
    {
        if (_isEmbedded) return;
        RequestToggleMaximize?.Invoke(this, EventArgs.Empty);
        UpdateMaximizeButtonIcon();
        ReactivateWindowAndIme();
    }

    public void ReactivateWindowAndIme()
    {
        Focus();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var handle = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle();
                if (handle != null && handle.Handle != IntPtr.Zero)
                {
                    User32.SetForegroundWindow(handle.Handle);
                    User32.SetActiveWindow(handle.Handle);
                    User32.SetFocus(handle.Handle);

                    IntPtr hImc = Imm32.ImmGetContext(handle.Handle);
                    if (hImc != IntPtr.Zero)
                    {
                        Imm32.ImmSetOpenStatus(hImc, true);
                        if (Imm32.ImmGetConversionStatus(hImc, out uint conversion, out uint sentence))
                        {
                            Imm32.ImmSetConversionStatus(hImc, conversion | Imm32.IME_CMODE_NATIVE, sentence);
                        }
                        Imm32.ImmReleaseContext(handle.Handle, hImc);
                    }
                }
            }
        }
        catch { }
    }

    public void UpdateMaximizeButtonIcon()
    {
        if (HeaderMaxBtn != null)
        {
            if (GetHostWindowState() == WindowState.Maximized)
            {
                HeaderMaxBtn.Content = "🗗";
                ToolTip.SetTip(HeaderMaxBtn, "向下还原");
            }
            else
            {
                HeaderMaxBtn.Content = "🗖";
                ToolTip.SetTip(HeaderMaxBtn, "最大化");
            }
        }
    }

    public void RefreshDisplay()
    {
        if (_doc == null)
        {
            if (BaseImageControl != null) BaseImageControl.Source = null;
            if (DrawingOverlayCanvas != null)
            {
                var strayShapes = DrawingOverlayCanvas.Children.OfType<Avalonia.Controls.Shapes.Shape>().ToList();
                foreach (var s in strayShapes)
                {
                    DrawingOverlayCanvas.Children.Remove(s);
                }
                ClearSkiaPreview();
            }
            if (UndoBtn != null) UndoBtn.IsEnabled = false;
            return;
        }

        OcrImage rendered;
        bool shouldDispose = false;

        if (_doc.Elements.Count == 0 && _editingTextElement == null)
        {
            rendered = _doc.OriginalImage;
        }
        else
        {
            rendered = _doc.RenderToBitmap(skipElement: _editingTextElement);
            shouldDispose = true;
        }

        try
        {
            var wb = ConvertToBitmap(rendered);
            if (BaseImageControl != null)
            {
                BaseImageControl.Source = wb;
            }
        }
        finally
        {
            if (shouldDispose)
            {
                rendered.Dispose();
            }
        }

        if (UndoBtn != null)
        {
            UndoBtn.IsEnabled = _doc.UndoRedo.CanUndo;
        }

        if (!_isDrawing && DrawingOverlayCanvas != null)
        {
            var strayShapes = DrawingOverlayCanvas.Children.OfType<Avalonia.Controls.Shapes.Shape>().ToList();
            foreach (var s in strayShapes)
            {
                DrawingOverlayCanvas.Children.Remove(s);
            }
            ClearSkiaPreview();
        }

        UpdateSelectionHighlight();
    }

    private float GetCurrentFontSize() => _customFontSize ?? 40f;

    // ==========================================
    // 工具切换 (ToggleButtons, 支持反选返回 Select 模式)
    // ==========================================
    private void OnToolToggleClick(object? sender, RoutedEventArgs e)
    {
        CommitInlineText();

        var clickedBtn = sender as ToggleButton;
        if (_isInPlaceMode && clickedBtn == ToolCropBtn)
        {
            ToolCropBtn.IsChecked = false;
            RequestClose?.Invoke(this, EventArgs.Empty);
            return;
        }

        bool isNowChecked = clickedBtn?.IsChecked == true;

        if (_currentTool == EditorTool.Crop && clickedBtn != ToolCropBtn)
        {
            CancelCrop();
        }

        ToolTextBtn.IsChecked = (clickedBtn == ToolTextBtn && isNowChecked);
        ToolLineBtn.IsChecked = (clickedBtn == ToolLineBtn && isNowChecked);
        ToolArrowBtn.IsChecked = (clickedBtn == ToolArrowBtn && isNowChecked);
        ToolRectBtn.IsChecked = (clickedBtn == ToolRectBtn && isNowChecked);
        ToolEllipseBtn.IsChecked = (clickedBtn == ToolEllipseBtn && isNowChecked);
        ToolPenBtn.IsChecked = (clickedBtn == ToolPenBtn && isNowChecked);
        ToolMosaicBtn.IsChecked = (clickedBtn == ToolMosaicBtn && isNowChecked);
        ToolEraserBtn.IsChecked = (clickedBtn == ToolEraserBtn && isNowChecked);
        ToolCropBtn.IsChecked = (clickedBtn == ToolCropBtn && isNowChecked);

        if (!isNowChecked)
        {
            if (_currentTool == EditorTool.Crop)
            {
                CancelCrop();
            }
            _currentTool = EditorTool.Select;
        }
        else
        {
            if (clickedBtn == ToolTextBtn) _currentTool = EditorTool.Text;
            else if (clickedBtn == ToolLineBtn) _currentTool = EditorTool.Line;
            else if (clickedBtn == ToolArrowBtn) _currentTool = EditorTool.Arrow;
            else if (clickedBtn == ToolRectBtn) _currentTool = EditorTool.Rectangle;
            else if (clickedBtn == ToolEllipseBtn) _currentTool = EditorTool.Ellipse;
            else if (clickedBtn == ToolPenBtn) _currentTool = EditorTool.Pen;
            else if (clickedBtn == ToolMosaicBtn) _currentTool = EditorTool.Mosaic;
            else if (clickedBtn == ToolEraserBtn) _currentTool = EditorTool.Eraser;
            else if (clickedBtn == ToolCropBtn)
            {
                if (_zoomFactor > 1.001)
                {
                    ResetZoomPan();
                }
                _currentTool = EditorTool.Crop;
                StartCrop();
            }
        }

        if (_currentTool != EditorTool.Eraser && EraserIndicatorBorder != null)
        {
            EraserIndicatorBorder.IsVisible = false;
        }

        UpdateCursor();

        if (_currentTool != EditorTool.Select)
        {
            _selectedElement = null;
            UpdateSelectionHighlight();
        }
    }

    // ==========================================
    // 粗细、颜色、文字大小控制
    // ==========================================
    private void OnStrokeRadioClick(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tagStr && float.TryParse(tagStr, out float stroke))
        {
            _currentStrokeWidth = stroke;

            if (StrokeSlider != null && Math.Abs(StrokeSlider.Value - stroke) > 0.1)
            {
                StrokeSlider.Value = stroke;
            }
            if (StrokeValueLabel != null)
            {
                StrokeValueLabel.Text = $"{stroke:0}px";
            }

            if (_selectedElement != null)
            {
                if (_selectedElement is RectangleElement r) r.StrokeWidth = _currentStrokeWidth;
                else if (_selectedElement is LineElement l) l.StrokeWidth = _currentStrokeWidth;
                else if (_selectedElement is ArrowElement a) a.StrokeWidth = _currentStrokeWidth;
                else if (_selectedElement is PenElement p) p.StrokeWidth = _currentStrokeWidth;
                else if (_selectedElement is MosaicElement m) m.StrokeWidth = _currentStrokeWidth;

                RefreshDisplay();
                UpdateSelectionHighlight();
            }
        }
    }

    private void OnStrokeSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        float stroke = (float)Math.Round(e.NewValue);
        if (Math.Abs(stroke - _currentStrokeWidth) < 0.01f)
        {
            return;
        }

        _currentStrokeWidth = stroke;

        if (StrokeValueLabel != null)
        {
            StrokeValueLabel.Text = $"{stroke:0}px";
        }

        if (StrokeThinBtn != null && StrokeMediumBtn != null && StrokeThickBtn != null && StrokeExtraBtn != null)
        {
            StrokeThinBtn.IsChecked = Math.Abs(stroke - 2f) < 0.1f;
            StrokeMediumBtn.IsChecked = Math.Abs(stroke - 4f) < 0.1f;
            StrokeThickBtn.IsChecked = Math.Abs(stroke - 8f) < 0.1f;
            StrokeExtraBtn.IsChecked = Math.Abs(stroke - 14f) < 0.1f;
        }

        if (_selectedElement != null)
        {
            if (_selectedElement is RectangleElement r) r.StrokeWidth = _currentStrokeWidth;
            else if (_selectedElement is LineElement l) l.StrokeWidth = _currentStrokeWidth;
            else if (_selectedElement is ArrowElement a) a.StrokeWidth = _currentStrokeWidth;
            else if (_selectedElement is PenElement p) p.StrokeWidth = _currentStrokeWidth;
            else if (_selectedElement is MosaicElement m) m.StrokeWidth = _currentStrokeWidth;
            else if (_selectedElement is TextElement t)
            {
                t.StrokeWidth = _currentStrokeWidth;
                t.IsBold = _currentStrokeWidth > 2.5f;
            }

            RefreshDisplay();
            UpdateSelectionHighlight();
        }
    }

    private void OnColorPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string hexStr && SKColor.TryParse(hexStr, out var skColor))
        {
            ApplyColor(skColor);
        }
    }

    private void OnPaletteColorChanged(object? sender, ColorChangedEventArgs e)
    {
        var col = e.NewColor;
        var skColor = new SKColor(col.R, col.G, col.B, col.A);
        ApplyColor(skColor);
    }

    private void ApplyColor(SKColor color)
    {
        _currentColor = color;

        var avaloniaColor = Color.FromArgb(_currentColor.Alpha, _currentColor.Red, _currentColor.Green, _currentColor.Blue);
        if (InlineTextBox != null)
        {
            InlineTextBox.Foreground = new SolidColorBrush(avaloniaColor);
            InlineTextBox.CaretBrush = new SolidColorBrush(avaloniaColor);
        }

        if (_selectedElement != null)
        {
            if (_selectedElement is RectangleElement r) r.Color = _currentColor;
            else if (_selectedElement is EllipseElement el) el.Color = _currentColor;
            else if (_selectedElement is LineElement l) l.Color = _currentColor;
            else if (_selectedElement is ArrowElement a) a.Color = _currentColor;
            else if (_selectedElement is TextElement t) t.Color = _currentColor;
            else if (_selectedElement is PenElement p) p.Color = _currentColor;
            else if (_selectedElement is WatermarkElement wm) wm.Color = _currentColor;

            RefreshDisplay();
        }
    }

    private void OnFontSizeTextChanged(object? sender, TextChangedEventArgs e)
    {
        string text = FontSizeTextBox?.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            _customFontSize = null;
        }
        else if (float.TryParse(text, out float fs) && fs >= 1f)
        {
            _customFontSize = fs;
        }

        if (_selectedElement is TextElement textElem)
        {
            textElem.FontSize = GetCurrentFontSize();
            RefreshDisplay();
            UpdateSelectionHighlight();
        }

        SaveAnnotationSettings();
    }

    public void SaveAnnotationSettings()
    {
        if (_isPrewarmInstance || _settingsService == null) return;
        try
        {
            var cur = _settingsService.Current.Clone();
            cur.AnnotationStrokeWidth = _currentStrokeWidth;
            cur.AnnotationFontSize = GetCurrentFontSize();
            _settingsService.Save(cur);
        }
        catch { }
    }

    public void DisposeResources()
    {
        _doc?.Dispose();
        _fullScreenshot?.Dispose();

        // 一并释放显示用的 WriteableBitmap：窗口关闭后不该再养着一张截图那么大的像素内存。
        // 原位快照图与底图是同一个实例（Initialize 里直接赋值），所以先取出再断开两处引用。
        var displayBitmap = BaseImageControl?.Source as IDisposable;
        if (BaseImageControl != null) BaseImageControl.Source = null;
        if (InPlaceFullScreenshotImage != null) InPlaceFullScreenshotImage.Source = null;
        displayBitmap?.Dispose();

        _doc = null;
        _fullScreenshot = null;
    }

    private static WriteableBitmap ConvertToBitmap(OcrImage image)
    {
        var wb = new WriteableBitmap(
            new PixelSize(image.Width, image.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var fb = wb.Lock())
        {
            var bmp = image.Bitmap;
            if (bmp != null && !bmp.IsNull && bmp.Handle != IntPtr.Zero && fb.Address != IntPtr.Zero)
            {
                // 常见路径：GDI 抓屏产出的就是 Bgra8888/Premul，直接按行拷像素，
                // 比走 SkiaSurface（哪怕只是 blit）更快，整屏 4K 转换能省下可观时间。
                bool directCopy = bmp.ColorType == SKColorType.Bgra8888
                                  && bmp.AlphaType == SKAlphaType.Premul;

                if (directCopy)
                {
                    IntPtr pixels = bmp.GetPixels();
                    if (pixels == IntPtr.Zero) directCopy = false;
                    else
                    {
                        unsafe
                        {
                            int height = image.Height;
                            int srcRowBytes = bmp.RowBytes;
                            int dstRowBytes = fb.RowBytes;
                            int bytesPerRow = Math.Min(srcRowBytes, dstRowBytes);
                            byte* pSrc = (byte*)pixels;
                            byte* pDst = (byte*)fb.Address;
                            for (int y = 0; y < height; y++)
                            {
                                Buffer.MemoryCopy(pSrc + (y * srcRowBytes), pDst + (y * dstRowBytes), dstRowBytes, bytesPerRow);
                            }
                        }
                    }
                }

                if (!directCopy)
                {
                    var info = new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    using var surface = SKSurface.Create(info, fb.Address, fb.RowBytes);
                    if (surface != null)
                    {
                        surface.Canvas.DrawBitmap(bmp, 0, 0, SKSamplingOptions.Default);
                    }
                    else
                    {
                        IntPtr pixels = bmp.GetPixels();
                        if (pixels != IntPtr.Zero)
                        {
                            unsafe
                            {
                                int height = image.Height;
                                int srcRowBytes = bmp.RowBytes;
                                int dstRowBytes = fb.RowBytes;
                                int bytesPerRow = Math.Min(srcRowBytes, dstRowBytes);
                                byte* pSrc = (byte*)pixels;
                                byte* pDst = (byte*)fb.Address;
                                for (int y = 0; y < height; y++)
                                {
                                    Buffer.MemoryCopy(pSrc + (y * srcRowBytes), pDst + (y * dstRowBytes), dstRowBytes, bytesPerRow);
                                }
                            }
                        }
                    }
                }
            }
        }

        return wb;
    }

    // ── 首帧布局诊断（只记录真实窗口的第一次布局，预热实例不计） ──
    private static bool s_loggedFirstLiveMeasure;
    private static bool s_loggedFirstLiveArrange;

    protected override Size MeasureOverride(Size availableSize)
    {
        var sw = _isPrewarmInstance || _logger == null ? null : System.Diagnostics.Stopwatch.StartNew();
        Size size = base.MeasureOverride(availableSize);
        if (sw != null && !s_loggedFirstLiveMeasure)
        {
            s_loggedFirstLiveMeasure = true;
            _logger?.Info($"[截图标注] 首次 Measure 耗时 {sw.ElapsedMilliseconds} ms（可用 {availableSize.Width:0}×{availableSize.Height:0}）");
        }
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var sw = _isPrewarmInstance || _logger == null ? null : System.Diagnostics.Stopwatch.StartNew();
        Size size = base.ArrangeOverride(finalSize);
        if (sw != null && !s_loggedFirstLiveArrange)
        {
            s_loggedFirstLiveArrange = true;
            _logger?.Info($"[截图标注] 首次 Arrange 耗时 {sw.ElapsedMilliseconds} ms（最终 {finalSize.Width:0}×{finalSize.Height:0}）");
        }
        return size;
    }
}
