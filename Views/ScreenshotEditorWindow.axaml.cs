using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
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

namespace ShawMuOCR.Views;

/// <summary>
/// 现代化全功能截图标注独立弹窗 (无边框、多屏自适应、置顶与操作系统窗口生命周期管理)
/// 内部核心标注图元绘制与全功能两行悬浮工具栏统一委托给 <see cref="Components.ScreenshotEditorControl"/>。
/// </summary>
public partial class ScreenshotEditorWindow : Window
{
    // 遮罩期预热的交接实例：只在「本次截图」的生命周期内存在——框选时隐形 Show 出来，松手后直接交付，
    // 用户关掉编辑器就真关闭，不跨截图常驻（隐形窗口仍带任务栏与前台实体，常驻方案已被否决）。
    private static ScreenshotEditorWindow? s_warmInstance;
    private static int s_warmMode = -1;

    // 停放期间的窗口状态：离屏 + 全透明 + 工具窗，看不见、点不到、不进任务栏
    private const int ParkOffset = -32000;
    private const double ParkWidth = 890;
    private const double ParkHeight = 480;

    private bool _isWarmInstance;
    private ISettingsService? _settingsService;
    private bool _isInPlace;
    private ScreenRect? _virtualBounds;
    private ScreenRect _inPlaceBounds;

    // 当前打开着的「全屏原位」遮罩窗口；再次触发截图时直接在它上面重新框选，而不是叠新遮罩
    private static ScreenshotEditorWindow? s_activeInPlaceWindow;

    /// <summary>
    /// 若原位遮罩已打开，则让它进入「在原遮罩上重新框选」状态并返回 true；
    /// 调用方据此跳过截图与新建窗口流程。必须在 UI 线程调用。
    /// </summary>
    public static bool TryBeginReselectOnActiveInPlace()
    {
        var win = s_activeInPlaceWindow;
        if (win == null || !win.IsVisible) return false;
        win.EditorControl.BeginInPlaceReselect();
        win.Activate();
        return true;
    }

    /// <summary>
    /// 遮罩期预热：按标注模式真实 Show 一个隐形离屏实例，把平台窗口创建、渲染表面分配、控件树首次布局
    /// 与字体/图标排版统统挪到用户松手之前。只构造不 Show 拿不到 HWND 与表面，等于没预热。
    /// <c>ShowActivated=false</c> 走 SW_SHOWNOACTIVATE 绝不抢前台焦点，工具窗样式保证任务栏与 Alt+Tab
    /// 里都不冒出来。实例只服务本次截图：交付后由用户真关闭，取消框选则立刻真关闭，不跨截图常驻。
    /// 必须在 UI 线程调用（非 UI 线程调用会自动转投）。返回值表示是否已有可用实例：
    /// 调用方据此决定「这一次预热机会是否已经用掉」，失败时不该把机会一起烧掉。
    /// </summary>
    public static bool Prewarm(
        ILoggerService? logger = null,
        string scene = "后台预热",
        int mode = 0,
        ScreenRect virtualBounds = default,
        ISettingsService? settingsService = null)
    {
        if (Avalonia.Application.Current == null)
        {
            return false;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Prewarm(logger, scene, mode, virtualBounds, settingsService), DispatcherPriority.Background);
            return false;
        }

        // 模式换了就得重建：两种模式的窗体样式与工具栏挂载位置不同，原位模式还依赖虚拟桌面边界装配布局
        if (s_warmInstance != null && s_warmMode != mode)
        {
            DisposeWarm();
        }

        if (s_warmInstance == null)
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                logger?.Info($"[{scene}] 正在预热截图标注窗口 (mode={(mode == 1 ? "原位" : "弹窗")})...");

                var warmBounds = ResolveVirtualBounds(virtualBounds);

                // 原位模式给一份合成选区，只为把工具栏重挂到 InPlaceCanvas 并把全屏布局跑一遍。
                // dummy 的所有权属于窗口的文档，回收时才释放，这里不能提前 Dispose。
                var dummy = new OcrImage(new SKBitmap(64, 64));
                var window = new ScreenshotEditorWindow(
                    dummy,
                    settingsService: settingsService,
                    selectionBounds: mode == 1 ? new ScreenRect(warmBounds.X + 48, warmBounds.Y + 48, 640, 360) : null,
                    isPrewarm: true,
                    isInPlace: mode == 1,
                    virtualBounds: mode == 1 ? warmBounds : null);

                s_warmInstance = window;
                s_warmMode = mode;

                window.ShowActivated = false;
                window.Show();

                logger?.Info($"[{scene}] 预热窗口已呈现，耗时 {sw.ElapsedMilliseconds} ms");
                window.LogWarmupFrames(logger, scene, sw);
            }
            catch (Exception ex)
            {
                s_warmInstance = null;
                s_warmMode = -1;
                logger?.Warn($"[{scene}] 截图标注窗口预热异常: {ex.Message}");
            }
        }

        return s_warmInstance != null;
    }

    /// <summary>
    /// 取出遮罩期预热的实例交付本次截图。模式不符或实例已被真关闭时返回 null，调用方回退到新建窗口。
    /// 必须在 UI 线程调用。
    /// </summary>
    public static ScreenshotEditorWindow? AcquirePrewarmed(int mode, ILoggerService? logger = null)
    {
        var window = s_warmInstance;
        if (window == null || s_warmMode != mode)
        {
            return null;
        }

        // 被外部途径真关闭过（Alt+F4、取消流程）的实例已经不能再交付
        bool alive = Avalonia.Application.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
            && desktop.Windows.Contains(window);
        if (!alive)
        {
            return null;
        }

        s_warmInstance = null;
        s_warmMode = -1;
        logger?.Info("[截图标注] 命中遮罩期预热实例");
        return window;
    }

    /// <summary>
    /// 取消框选、流程异常时调用：真关闭还在待命的预热实例，绝不能留下一个看不见却占着任务栏的窗口。
    /// </summary>
    public static void CancelPrewarm()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(CancelPrewarm, DispatcherPriority.Send);
            return;
        }

        DisposeWarm();
    }

    private static void DisposeWarm()
    {
        var window = s_warmInstance;
        s_warmInstance = null;
        s_warmMode = -1;
        if (window == null)
        {
            return;
        }

        try
        {
            window.Close();
        }
        catch
        {
            // 预热实例销毁失败不影响主流程
        }
    }

    /// <summary>
    /// 原位模式在启动阶段拿不到真实虚拟桌面边界时给个占位值，尺寸与位置都会在正式取用时重算。
    /// </summary>
    private static ScreenRect ResolveVirtualBounds(ScreenRect reported)
    {
        if (reported.Width > 0 && reported.Height > 0)
        {
            return reported;
        }
        return new ScreenRect(0, 0, 1920, 1080);
    }

    /// <summary>
    /// 把遮罩期预热的隐形实例正式交付给本次截图：灌入真实位图、切到本模式的窗口几何与样式，最后才解除透明。
    /// 顺序刻意是「先尺寸位置、后 Opacity=1」，让新状态在同一帧内生效。
    /// </summary>
    public void PrepareForCapture(
        OcrImage image,
        IClipboardService? clipboardService,
        Func<OcrImage, Task>? ocrCallback,
        Func<OcrImage, ScreenRect, Task>? translateCallback,
        ISettingsService? settingsService,
        ILoggerService? logger,
        ScreenRect? selectionBounds,
        OcrImage? fullScreenshot,
        ScreenPoint? cropOffset,
        Func<ScreenRect, Task>? longScreenshotCallback,
        Func<ScreenRect, Task>? regionRecordCallback,
        bool isInPlace,
        ScreenRect? virtualBounds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        _settingsService = settingsService;
        _isInPlace = isInPlace;
        _virtualBounds = virtualBounds;

        double scaling = GetScreenScaling();
        if (scaling <= 0) scaling = 1.0;

        EditorControl.Initialize(
            image,
            clipboardService,
            ocrCallback,
            translateCallback,
            settingsService,
            logger,
            selectionBounds,
            fullScreenshot,
            cropOffset,
            isPrewarm: false,
            longScreenshotCallback,
            regionRecordCallback,
            isInPlace: isInPlace,
            virtualBounds: virtualBounds,
            scaling: scaling);

        if (isInPlace)
        {
            s_activeInPlaceWindow = this;
            if (!IsVisible) Show();
            SetInPlaceBounds(virtualBounds, selectionBounds, scaling);
            SetTaskbarPresence(false);
            Topmost = true;
            ActivateInPlaceSurface();
        }
        else
        {
            ApplyDimensions(recenter: true);
            // 弹窗模式照旧进任务栏与 Alt+Tab：Avalonia 的 ShowInTaskbar 只在平台窗口创建时生效，
            // 预热期是工具窗，交付时要直接改扩展样式（与录屏覆盖层的 ApplyWindowStyles 同一套路）。
            bool taskbarChanged = SetTaskbarPresence(true);
            if (!IsVisible)
            {
                Show();
            }
            else if (taskbarChanged)
            {
                // 已可见的窗口改样式后任务栏按钮未必补上，靠一次隐藏/重显刷新。此刻仍是全透明离屏态，用户看不见。
                Hide();
                Show();
            }
            Topmost = true;
        }

        Opacity = 1;
        logger?.Info($"[截图标注] 预热实例装配 {sw.ElapsedMilliseconds} ms（复用遮罩期窗口，无窗口创建）");
    }

    private void LogWarmupFrames(ILoggerService? logger, string scene, System.Diagnostics.Stopwatch sw)
    {
        try
        {
            RequestAnimationFrame(_ => RequestAnimationFrame(_ =>
                logger?.Info($"[{scene}] 截图标注窗口预热完成，首帧合计 {sw.ElapsedMilliseconds} ms（隐形待交付）")));
        }
        catch (Exception ex)
        {
            logger?.Warn($"[{scene}] 预热窗口首帧回调不可用: {ex.Message}");
        }
    }

    public ScreenshotEditorWindow() : this((OcrImage?)null)
    {
    }

    public ScreenshotEditorWindow(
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
        ScreenRect? virtualBounds = null)
    {
        _isWarmInstance = isPrewarm;
        _settingsService = settingsService;
        _isInPlace = isInPlace;
        _virtualBounds = virtualBounds;

        InitializeComponent();

        double scaling = GetScreenScaling();
        if (scaling <= 0) scaling = 1.0;

        EditorControl.Initialize(
            image,
            clipboardService,
            ocrCallback,
            translateCallback,
            settingsService,
            logger,
            selectionBounds,
            fullScreenshot,
            cropOffset,
            isPrewarm,
            longScreenshotCallback,
            regionRecordCallback,
            isInPlace: isInPlace,
            virtualBounds: virtualBounds,
            scaling: scaling);

        EditorControl.RequestClose += (_, _) => Close();
        EditorControl.RequestMinimize += (_, _) => WindowState = WindowState.Minimized;
        EditorControl.RequestToggleMaximize += (_, _) => ToggleMaximize();
        EditorControl.RequestMoveDrag += (_, e) => BeginMoveDrag(e);
        EditorControl.RequestApplyDimensions += (_, recenter) => ApplyDimensions(recenter);

        if (_isInPlace)
        {
            CanResize = false;
            ShowInTaskbar = false;
            Background = Avalonia.Media.Brushes.Transparent;

            // Esc 直接退出原位截图：不依赖焦点落在哪个子控件上
            AddHandler(KeyDownEvent, OnInPlaceKeyDown, RoutingStrategies.Tunnel);
            ResolveInPlaceBounds(_virtualBounds, selectionBounds);
        }

        if (_isWarmInstance)
        {
            // 预热实例先按「隐形离屏小窗」停放，松手交付时才换成真实几何
            ApplyParkGeometry();
        }
        else if (_isInPlace)
        {
            Topmost = true;
            s_activeInPlaceWindow = this;

            var vBounds = _inPlaceBounds;
            Position = new PixelPoint(vBounds.X, vBounds.Y);
            Width = vBounds.Width / scaling;
            Height = vBounds.Height / scaling;

            Opened += (_, _) => ActivateInPlaceSurface();
        }
        else
        {
            ApplyDimensions(recenter: true);
        }

        PropertyChanged += (s, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                EditorControl.UpdateMaximizeButtonIcon();
                ApplyDimensions(recenter: false);
                EditorControl.RefreshDisplay();
            }
        };

        Closed += (s, e) => EditorControl.SaveAnnotationSettings();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        EditorControl.UpdateMaximizeButtonIcon();
        EditorControl.ReactivateWindowAndIme();
    }

    private Screen? GetTargetScreen()
    {
        try
        {
            var bounds = EditorControl.SelectionBounds;
            if (bounds.HasValue && Screens != null)
            {
                var centerPt = new PixelPoint(
                    bounds.Value.X + bounds.Value.Width / 2,
                    bounds.Value.Y + bounds.Value.Height / 2);
                var screen = Screens.ScreenFromPoint(centerPt);
                if (screen != null) return screen;
            }
            return Screens?.Primary ?? Screens?.All.FirstOrDefault();
        }
        catch
        {
            return Screens?.Primary;
        }
    }

    private double GetScreenScaling()
    {
        var targetScreen = GetTargetScreen();
        if (targetScreen != null && targetScreen.Scaling > 0)
        {
            return targetScreen.Scaling;
        }

        if (DesktopScaling > 0 && Math.Abs(DesktopScaling - 1.0) > 0.001)
        {
            return DesktopScaling;
        }

        try
        {
            var handle = TryGetPlatformHandle();
            if (handle != null && handle.Handle != IntPtr.Zero)
            {
                uint dpi = User32.GetDpiForWindow(handle.Handle);
                if (dpi > 0) return dpi / 96.0;
            }
        }
        catch { }

        try
        {
            uint sysDpi = User32.GetDpiForSystem();
            if (sysDpi > 0) return sysDpi / 96.0;
        }
        catch { }

        return 1.0;
    }

    private void ApplyDimensions(bool recenter = false)
    {
        if (_isInPlace) return;
        var targetScreen = GetTargetScreen();
        double scaling = GetScreenScaling();
        if (scaling <= 0) scaling = 1.0;

        int workX = targetScreen?.WorkingArea.X ?? 0;
        int workY = targetScreen?.WorkingArea.Y ?? 0;
        double workingW = targetScreen?.WorkingArea.Width ?? (1920 * scaling);
        double workingH = targetScreen?.WorkingArea.Height ?? (1080 * scaling);

        const double ChromeExtraHeight = 150.0;
        const double ChromeExtraWidth = 32.0;

        double availDipW;
        double availDipH;

        if (WindowState == WindowState.Maximized)
        {
            double maxWinW = Bounds.Width > 100 ? Bounds.Width : (workingW / scaling);
            double maxWinH = Bounds.Height > 100 ? Bounds.Height : (workingH / scaling);
            availDipW = Math.Max(100.0, maxWinW - ChromeExtraWidth);
            availDipH = Math.Max(100.0, maxWinH - ChromeExtraHeight);
        }
        else
        {
            availDipW = Math.Max(100.0, (workingW / scaling) - ChromeExtraWidth);
            availDipH = Math.Max(100.0, (workingH / scaling) - ChromeExtraHeight);
        }

        double maxW = availDipW * 0.94;
        double maxH = availDipH * 0.92;

        if (EditorControl.Document == null) return;

        double imgW = EditorControl.Document.OriginalImage.Width;
        double imgH = EditorControl.Document.OriginalImage.Height;

        double dipW = imgW / scaling;
        double dipH = imgH / scaling;

        double fitScale = 1.0;
        if (dipW > maxW || dipH > maxH)
        {
            fitScale = Math.Min(maxW / dipW, maxH / dipH);
        }

        double displayScale = (1.0 / scaling) * fitScale;

        double finalCanvasW = imgW * displayScale;
        double finalCanvasH = imgH * displayScale;

        EditorControl.SetCanvasAndDisplayScale(finalCanvasW, finalCanvasH, displayScale);

        if (WindowState != WindowState.Maximized)
        {
            double totalDipW = Math.Clamp(Math.Max(finalCanvasW + ChromeExtraWidth, 890.0), 890.0, workingW / scaling);
            double totalDipH = Math.Clamp(Math.Max(finalCanvasH + ChromeExtraHeight, 480.0), 480.0, workingH / scaling);

            Width = totalDipW;
            Height = totalDipH;

            if (recenter)
            {
                int totalPxW = (int)Math.Round(totalDipW * scaling);
                int totalPxH = (int)Math.Round(totalDipH * scaling);

                int posX;
                int posY;

                bool forceCenter = _settingsService?.Current.CenterScreenshotAnnotationWindow ?? false;
                var sel = EditorControl.SelectionBounds;
                if (!forceCenter && sel.HasValue)
                {
                    int selCenterX = sel.Value.X + sel.Value.Width / 2;
                    int selCenterY = sel.Value.Y + sel.Value.Height / 2;

                    posX = selCenterX - (totalPxW / 2);
                    posY = selCenterY - (totalPxH / 2);

                    int minX = workX + 10;
                    int maxX = workX + (int)workingW - totalPxW - 10;
                    int minY = workY + 10;
                    int maxY = workY + (int)workingH - totalPxH - 10;

                    if (maxX < minX) posX = minX;
                    else posX = Math.Clamp(posX, minX, maxX);

                    if (maxY < minY) posY = minY;
                    else posY = Math.Clamp(posY, minY, maxY);
                }
                else
                {
                    posX = workX + (int)((workingW - totalPxW) / 2);
                    posY = workY + (int)((workingH - totalPxH) / 2);
                }

                Position = new PixelPoint(posX, posY);

                try
                {
                    var handle = TryGetPlatformHandle();
                    if (handle != null && handle.Handle != IntPtr.Zero)
                    {
                        User32.SetWindowPos(
                            handle.Handle,
                            IntPtr.Zero,
                            posX,
                            posY,
                            totalPxW,
                            totalPxH,
                            User32.SWP_NOZORDER | User32.SWP_NOACTIVATE);
                    }
                }
                catch { }
            }
        }
    }

    private void OnInPlaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        // 内联文字编辑中：Esc 交给文本框提交文字，不直接退出
        if (EditorControl.IsInlineTextEditing) return;

        e.Handled = true;
        Close();
    }

    private void ApplyParkGeometry()
    {
        ShowInTaskbar = false;
        Opacity = 0;
        Topmost = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = ParkWidth;
        Height = ParkHeight;
        Position = new PixelPoint(ParkOffset, ParkOffset);
    }

    private ScreenRect ResolveInPlaceBounds(ScreenRect? virtualBounds, ScreenRect? selectionBounds)
    {
        _inPlaceBounds = virtualBounds
            ?? selectionBounds
            ?? new ScreenRect(0, 0, 1920, 1080);
        return _inPlaceBounds;
    }

    /// <summary>
    /// 把原位实例铺满虚拟桌面，并用一次 SetWindowPos 同时敲定位置、尺寸与置顶，
    /// 避免 Avalonia 逐属性下发多次窗口消息。
    /// </summary>
    private void SetInPlaceBounds(ScreenRect? virtualBounds, ScreenRect? selectionBounds, double scaling)
    {
        var vBounds = ResolveInPlaceBounds(virtualBounds, selectionBounds);

        Position = new PixelPoint(vBounds.X, vBounds.Y);
        Width = vBounds.Width / scaling;
        Height = vBounds.Height / scaling;

        try
        {
            var handle = TryGetPlatformHandle();
            if (handle != null && handle.Handle != IntPtr.Zero)
            {
                User32.SetWindowPos(
                    handle.Handle,
                    IntPtr.Zero,
                    vBounds.X,
                    vBounds.Y,
                    vBounds.Width,
                    vBounds.Height,
                    User32.SWP_NOZORDER | User32.SWP_NOACTIVATE);
            }
        }
        catch { }
    }

    /// <summary>
    /// 遮罩是 Topmost 无边框窗口：强行置顶并让标注面拿到键盘焦点，
    /// 否则 Esc 等按键事件根本到不了编辑控件。预热实例不会再触发 Opened，故由交付路径直接调用。
    /// </summary>
    private void ActivateInPlaceSurface()
    {
        var vBounds = _inPlaceBounds;
        try
        {
            var handle = TryGetPlatformHandle();
            if (handle != null && handle.Handle != IntPtr.Zero)
            {
                User32.SetWindowPos(
                    handle.Handle,
                    User32.HWND_TOPMOST,
                    vBounds.X,
                    vBounds.Y,
                    vBounds.Width,
                    vBounds.Height,
                    User32.SWP_SHOWWINDOW);
            }
        }
        catch { }

        Activate();
        EditorControl.FocusInPlaceSurface();
        Dispatcher.UIThread.Post(() =>
        {
            Activate();
            EditorControl.FocusInPlaceSurface();
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// 运行期切换窗口在任务栏 / Alt+Tab 中的可见性，返回样式是否真的发生改动。<br/>
    /// Avalonia 的 <see cref="Window.ShowInTaskbar"/> 只在平台窗口创建时下发一次，待命期是工具窗，
    /// 交付时要改归属只能自己动 WS_EX_TOOLWINDOW（录屏覆盖层的 ApplyWindowStyles 同理）。
    /// 没变化时必须提前返回：`SWP_FRAMECHANGED` 会让可见窗口重算非客户区并整屏重画，
    /// 原位模式下那就是一次肉眼可见的遮罩闪动。
    /// </summary>
    private bool SetTaskbarPresence(bool inTaskbar)
    {
        ShowInTaskbar = inTaskbar;

        try
        {
            var handle = TryGetPlatformHandle();
            if (handle == null || handle.Handle == IntPtr.Zero) return false;

            long exStyle = User32.GetWindowLongPtr(handle.Handle, User32.GWL_EXSTYLE).ToInt64();
            bool alreadyInTaskbar = (exStyle & User32.WS_EX_TOOLWINDOW) == 0
                                    && (exStyle & User32.WS_EX_APPWINDOW) != 0;
            if (inTaskbar == alreadyInTaskbar)
            {
                return false;
            }

            if (inTaskbar)
            {
                // 两个标志互斥：进任务栏要摘掉工具窗样式，并显式按上 APPWINDOW
                exStyle &= ~User32.WS_EX_TOOLWINDOW;
                exStyle |= User32.WS_EX_APPWINDOW;
            }
            else
            {
                exStyle &= ~User32.WS_EX_APPWINDOW;
                exStyle |= User32.WS_EX_TOOLWINDOW;
            }

            User32.SetWindowLongPtr(handle.Handle, User32.GWL_EXSTYLE, new IntPtr(exStyle));
            User32.SetWindowPos(
                handle.Handle,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOZORDER | User32.SWP_NOACTIVATE | User32.SWP_FRAMECHANGED);
            return true;
        }
        catch
        {
            return false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (ReferenceEquals(s_activeInPlaceWindow, this)) s_activeInPlaceWindow = null;
        // 真关闭必须把预热槽位摘掉，否则下一次会取到已释放的窗口
        if (ReferenceEquals(s_warmInstance, this))
        {
            s_warmInstance = null;
            s_warmMode = -1;
        }
        EditorControl.DisposeResources();
    }
}
