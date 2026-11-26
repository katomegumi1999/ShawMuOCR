using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShawMuOCR.Core.Ai;
using ShawMuOCR.Core.Capture;
using ShawMuOCR.Core.Clipboard;
using ShawMuOCR.Core.Editor;
using ShawMuOCR.Core.Logging;
using ShawMuOCR.Core.OCR;
using ShawMuOCR.Core.Services;
using ShawMuOCR.Core.Settings;
using ShawMuOCR.Core.Sorting;
using ShawMuOCR.Core.TextClean;
using ShawMuOCR.Core.Translation;
using ShawMuOCR.Views;
using ShawMuOCR.Windows.ScreenCapture;

namespace ShawMuOCR.Services;

public sealed class OcrCoordinator : IOcrCoordinator
{
    private readonly IScreenCaptureService _captureService;
    private readonly IScreenSelectionService _selectionService;
    private readonly IOcrEngineFactory _engineFactory;
    private readonly IClipboardService _clipboardService;
    private readonly ISettingsService _settingsService;
    private readonly ITranslationService _translationService;
    private readonly ILoggerService? _logger;

    private readonly object _stateLock = new();
    private readonly object _engineLock = new();

    // 引擎惰性实例化：PaddleOcrAll.LoadAsync 要同步加载 3 个 ONNX 会话（实测 250~350ms），
    // 若在构造期完成会直接推迟主窗口出现。这里推迟到「首次使用」或「首帧后的后台预载」。
    private IOcrEngine? _ocrEngine;
    private Task<IOcrEngine>? _engineReadyTask;
    private IIdleSleepService? _idleSleepService;
    private Task? _warmupTask;
    private OcrSession? _currentSession;
    private OcrState _currentState = OcrState.Idle;
    private string? _statusMessage = "就绪";
    private bool _disposed;
    private bool _annotationEditorWarmed;
    private TranslateFloatingWindow? _activeTranslateWindow;
    private TranslateFloatingWindow? _activeOcrPopupWindow;
    private CancellationTokenSource? _translateCts;
    private string _lastTranslateOcrText = string.Empty;

    public Action<ScreenRect>? RegionRecordingHandler { get; set; }

    /// <summary>当前正在跑的长截图采集器；非采集期间为 null。用于「再次按热键提前收尾」。</summary>
    private LongScreenshotCapturer? _longScreenshotCapturer;

    /// <summary>
    /// 最近一次截屏选区的物理屏幕坐标。
    /// 截图复制或截图识别时记录，供内嵌工作台（CapturePageView）贴图置顶或长截屏复用。
    /// </summary>
    private ScreenRect? _lastCaptureScreenBounds;
    public ScreenRect? LastCaptureScreenBounds => _lastCaptureScreenBounds;

    /// <summary>最近一次后台异步保存与会话更新任务（供测试与诊断等待）。</summary>
    public Task? LastBackgroundSaveTask { get; private set; }

    public OcrState CurrentState => _currentState;
    public OcrSession? CurrentSession => _currentSession;
    public string? StatusMessage => _statusMessage;
    public ITranslationService TranslationService => _translationService;

    public event Action<OcrState, string?>? StateChanged;
    public event Action<OcrSession>? SessionCompleted;
    public event Action? RequestShowMainWindow;

    public OcrCoordinator(
        IScreenCaptureService captureService,
        IOcrEngineFactory engineFactory,
        IClipboardService clipboardService,
        ISettingsService settingsService,
        IScreenSelectionService? selectionService = null,
        ILoggerService? logger = null,
        ITranslationService? translationService = null,
        IIdleSleepService? idleSleepService = null,
        IAiQuotaService? aiQuota = null)
    {
        _captureService = captureService;
        _selectionService = selectionService ?? new AvaloniaScreenSelectionFallback();
        _engineFactory = engineFactory;
        _clipboardService = clipboardService;
        _settingsService = settingsService;
        _logger = logger;
        _translationService = translationService
                              ?? new TranslationService(settingsService, aiQuota: aiQuota ?? new AiQuotaService(settingsService));
        _idleSleepService = idleSleepService;

        // 引擎改为惰性 + 后台线程实例化：启动路径上不再同步加载 ONNX 会话，
        // 主窗口可以先呈现，引擎在首帧之后的空闲期由 PreloadEngineInBackground 完成加载与预热。
        // 配置快照仍需在构造期记录，用于 OnSettingsChanged 的变更比对。
        _cachedSettings = _settingsService.Current.Clone();

        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    public bool IsEngineFaulted => _ocrEngine is FaultedOcrEngine;

    /// <summary>
    /// 确保 OCR 引擎实例已就绪：首次调用在后台线程完成 ONNX 会话加载，之后复用同一实例。
    /// 加载失败返回 FaultedOcrEngine 占位（与原有失败语义一致），不向调用方抛出。
    /// </summary>
    private Task<IOcrEngine> EnsureEngineAsync()
    {
        lock (_engineLock)
        {
            if (_ocrEngine is { } ready)
            {
                return Task.FromResult(ready);
            }

            return _engineReadyTask ??= Task.Run(CreateEngineCore);
        }
    }

    private IOcrEngine CreateEngineCore()
    {
        var sw = Stopwatch.StartNew();
        var settings = _settingsService.Current.Clone();
        try
        {
            string originalModel = settings.Model;
            var engine = _engineFactory.Create(settings);
            if (!string.Equals(originalModel, settings.Model, StringComparison.OrdinalIgnoreCase))
            {
                _settingsService.Save(settings);
            }

            lock (_engineLock)
            {
                _ocrEngine = engine;
            }

            _logger?.Info($"[引擎] OCR 引擎实例化完成（{engine.ModelName}），耗时 {sw.ElapsedMilliseconds} ms（后台线程）");
            return engine;
        }
        catch (Exception ex)
        {
            _logger?.Error("启动初始化 OCR 模型引擎失败", ex);
            _statusMessage = $"⚠️ OCR 模型未就绪: {ex.Message}";
            var faulted = new FaultedOcrEngine(ex.Message);
            lock (_engineLock)
            {
                _ocrEngine = faulted;
            }
            return faulted;
        }
    }

    /// <summary>
    /// 启动后由 UI 侧在首帧呈现后调用：后台完成引擎实例化与预热，全程不阻塞界面。
    /// 若用户在预热完成前就按下热键，识别流程会等待同一次加载结束，不会重复加载模型。
    /// </summary>
    public void PreloadEngineInBackground(string scene = "启动预载", int delayMs = 0)
    {
        StartBackgroundWarmup(scene, delayMs);
    }

    /// <summary>
    /// 预热截图标注窗口：在截屏遮罩期间隐形 Show 一个待交付实例，把平台窗口、渲染表面与工具栏首帧布局
    /// 从「松手之后」挪到「之前」。协调器知道当前标注模式与虚拟桌面边界，故由这里统一下发。
    /// 一个进程只焐一次（见方法内注释）；实例只活在本次截图流程内，取消框选或流程异常都会立刻真关闭。
    /// </summary>
    public void PrewarmAnnotationEditor(string scene = "后台预热", ScreenRect? virtualBounds = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 只有第一次截图值得预热：建窗口那一下会把 Skia 字形缓存、渲染管线、图标与工具栏排版、
        // 相关 IL 全部焐热，之后同样板窗口的装配只剩几十毫秒。每次遮罩都预热是白占 UI 线程，
        // 还会把「隐形窗口 + 遮罩交接」这套易闪时序反复走一遍。
        if (_annotationEditorWarmed)
        {
            return;
        }

        int mode = _settingsService?.Current.ScreenshotAnnotationMode ?? 0;
        ScreenRect bounds;
        try
        {
            bounds = virtualBounds ?? _captureService.GetVirtualScreenBounds();
        }
        catch
        {
            bounds = default;
        }

        if (ScreenshotEditorWindow.Prewarm(_logger, scene, mode, bounds, _settingsService))
        {
            _annotationEditorWarmed = true;
        }
    }

    private bool TryRecoverFaultedEngine(out string errorMessage)
    {
        lock (_stateLock)
        {
            // 引擎尚未实例化（惰性加载中或还没轮到预载）不算故障，交由 EnsureEngineAsync 正常加载
            if (_ocrEngine is null or not FaultedOcrEngine)
            {
                errorMessage = string.Empty;
                return true;
            }

            try
            {
                var current = _settingsService.Current.Clone();
                string originalModel = current.Model;
                var newEngine = _engineFactory.Create(current);
                lock (_engineLock)
                {
                    _ocrEngine?.Dispose();
                    _ocrEngine = newEngine;
                }
                _cachedSettings = current;
                if (!string.Equals(originalModel, current.Model, StringComparison.OrdinalIgnoreCase))
                {
                    _settingsService.Save(current);
                }

                errorMessage = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                lock (_engineLock)
                {
                    _ocrEngine = new FaultedOcrEngine(ex.Message);
                }
                return false;
            }
        }
    }

    private sealed class FaultedOcrEngine(string errorMessage) : IOcrEngine
    {
        public string ModelName => "未检测到模型";

        public Task<OcrResult> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException($"OCR 引擎未就绪: {errorMessage}");

        public void Dispose()
        {
        }
    }

    public void AttachIdleSleepService(IIdleSleepService idleSleepService)
    {
        _idleSleepService = idleSleepService;
    }

    private void StartBackgroundWarmup(string scene, int delayMs = 0)
    {
        lock (_stateLock)
        {
            if (_disposed) return;

            _logger?.Info($"[{scene}] 正在后台异步加载并预热 OCR 引擎 (包含模型会话 / GPU Vulkan 着色器管线 / 内存池)...");
            _warmupTask = Task.Run(async () =>
            {
                try
                {
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs).ConfigureAwait(false);
                    }

                    var engine = await EnsureEngineAsync().ConfigureAwait(false);

                    // CPU 后端首次推理本身开销可控，且没有着色器管线要编译；故障占位也不需要预热
                    if (engine is FaultedOcrEngine ||
                        engine is ShawMuOCR.OCR.PaddleOcrV6Engine { ConfiguredBackend: Sdcb.SimdPaddleOCR.OcrBackend.Cpu })
                    {
                        return;
                    }

                    var sw = Stopwatch.StartNew();
                    await engine.WarmupAsync().ConfigureAwait(false);
                    sw.Stop();
                    _logger?.Info($"[{scene}] OCR 引擎预热就绪，耗时 {sw.ElapsedMilliseconds} ms");
                }
                catch (Exception ex)
                {
                    _logger?.Warn($"[{scene}] OCR 引擎预热异常: {ex.Message}");
                }
            });
        }
    }

    private void CheckAndTriggerWarmup()
    {
        if (_idleSleepService?.TryWakeUp() == true)
        {
            StartBackgroundWarmup("休眠唤醒");
        }
    }

    private async Task AwaitWarmupAsync()
    {
        Task? warmup;
        lock (_stateLock)
        {
            warmup = _warmupTask;
            _warmupTask = null;
        }

        if (warmup != null)
        {
            try
            {
                await warmup;
            }
            catch
            {
                // 预热异常已在内部消化，不影响正式流程
            }
        }
    }

    private AppSettings _cachedSettings;

    /// <summary>
    /// 判断 OCR 所选 AI 节点的连接参数是否发生变化。
    /// 只改节点 Id 的比对不够：用户可能就地编辑同一个节点的地址/密钥/模型。
    /// </summary>
    private static bool SelectedAiNodeChanged(AppSettings before, AppSettings after)
    {
        string? id = after.Ocr.AiProfileId;
        if (string.IsNullOrWhiteSpace(id)) return false;

        var a = before.Ai.Find(id);
        var b = after.Ai.Find(id);
        if (a == null && b == null) return false;
        if (a == null || b == null) return true;

        return !string.Equals(a.BaseUrl, b.BaseUrl, StringComparison.Ordinal)
               || !string.Equals(a.ApiKey, b.ApiKey, StringComparison.Ordinal)
               || !string.Equals(a.Model, b.Model, StringComparison.Ordinal);
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        lock (_stateLock)
        {
            if (_cachedSettings.ScanExternalModels != settings.ScanExternalModels ||
                _cachedSettings.Model != settings.Model ||
                _cachedSettings.UseExternalModel != settings.UseExternalModel ||
                _cachedSettings.EmbeddedModel != settings.EmbeddedModel ||
                _cachedSettings.ExternalModelType != settings.ExternalModelType ||
                _cachedSettings.ExternalModelPath != settings.ExternalModelPath ||
                _cachedSettings.ExternalApiUrl != settings.ExternalApiUrl ||
                _cachedSettings.Ocr.AiProfileId != settings.Ocr.AiProfileId ||
                _cachedSettings.Ocr.AiVisionPrompt != settings.Ocr.AiVisionPrompt ||
                _cachedSettings.Ocr.AiMaxConcurrency != settings.Ocr.AiMaxConcurrency ||
                _cachedSettings.Ocr.AiTimeoutSeconds != settings.Ocr.AiTimeoutSeconds ||
                _cachedSettings.Ocr.AiMaxImageSide != settings.Ocr.AiMaxImageSide ||
                _cachedSettings.Ocr.AiJpegQuality != settings.Ocr.AiJpegQuality ||
                SelectedAiNodeChanged(_cachedSettings, settings) ||
                _cachedSettings.EnableAngleDetection != settings.EnableAngleDetection ||
                _cachedSettings.MaxSideLen != settings.MaxSideLen ||
                !string.Equals(_cachedSettings.OcrBackend, settings.OcrBackend, StringComparison.OrdinalIgnoreCase) ||
                _cachedSettings.SelectedGpuIndex != settings.SelectedGpuIndex)
            {
                try
                {
                    var newEngine = _engineFactory.Create(settings);
                    lock (_engineLock)
                    {
                        _ocrEngine?.Dispose();
                        _ocrEngine = newEngine;
                    }
                    _cachedSettings = settings.Clone();

                    StartBackgroundWarmup("切换配置");
                }
                catch (Exception ex)
                {
                    _logger?.Error("OCR 模型加载失败", ex);
                    // 模型加载失败时维持原引擎
                }
            }
        }
    }

    public async Task StartScreenCaptureAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CheckAndTriggerWarmup();

        lock (_stateLock)
        {
            // 并发控制：如果正在框选或正在识别中，则忽略
            if (_currentState is OcrState.Selecting or OcrState.Recognizing)
            {
                return;
            }
            SetState(OcrState.Selecting, "正在框选截屏区域...");
        }

        try
        {
            // 立即销毁未消失的气泡通知，避免二次截屏时被截入画面或阻挡框选视线
            ToastNotificationWindow.Dismiss();

            // 1. 抓取物理全屏（包括所有显示器）
            var virtualBounds = _captureService.GetVirtualScreenBounds();
            var fullScreenshot = _captureService.CaptureVirtualScreen();

            // 2. 唤起全屏选择遮罩交互（带物理坐标）
            var selection = await _selectionService.SelectRegionExAsync(fullScreenshot, virtualBounds);

            // 3. 释放全屏快照原图（由于已获得裁剪后的局部图，原图不再保留）
            fullScreenshot.Dispose();

            if (selection == null)
            {
                // 用户按 ESC 或取消了截屏
                SetState(OcrState.Idle, "截屏已取消");
                return;
            }

            _lastCaptureScreenBounds = selection.ScreenBounds;

            // 4. 执行 OCR 识别
            await RunOcrAsync(selection.Image, selection.ScreenBounds);
        }
        catch (Exception ex)
        {
            _logger?.Error("屏幕截取流程失败", ex);
            SetState(OcrState.Failed, $"截屏错误: {ex.Message}");
        }
    }

    public async Task StartCaptureImageAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateLock)
        {
            if (_currentState is OcrState.Selecting or OcrState.Recognizing)
            {
                return;
            }
            SetState(OcrState.Selecting, "正在框选截屏区域...");
        }

        try
        {
            // 立即销毁未消失的气泡通知，避免二次截屏时被截入画面或阻挡框选视线
            ToastNotificationWindow.Dismiss();

            // 1. 抓取物理全屏（包括所有显示器）
            var virtualBounds = _captureService.GetVirtualScreenBounds();
            var fullScreenshot = _captureService.CaptureVirtualScreen();

            // 2. 唤起全屏选择遮罩交互
            var selection = await _selectionService.SelectRegionExAsync(fullScreenshot, virtualBounds);

            fullScreenshot.Dispose();

            if (selection == null)
            {
                SetState(OcrState.Idle, "截屏已取消");
                return;
            }

            // 3. 将截取的图片直接复制到系统剪贴板（最高优先级执行，毫秒级响应）
            bool copied = await _clipboardService.SetImageAsync(selection.Image);

            string status = copied ? "✓ 截图已复制到剪贴板" : "✕ 截图复制到剪贴板失败";
            SetState(copied ? OcrState.Success : OcrState.Failed, status);

            if (_settingsService.Current.ShowCaptureImageNotification)
            {
                ToastNotificationWindow.Show(
                    copied ? "图片已复制到剪贴板，可直接在软件中 Ctrl+V 粘贴" : "无法写入系统剪贴板",
                    TimeSpan.Zero,
                    copied ? "截图已复制到剪贴板" : "截图复制失败");
            }

            // 4. 非关键数据异步后台线程保存与会话更新，绝不阻塞用户剪贴板与弹窗主链路
            LastBackgroundSaveTask = Task.Run(() =>
            {
                try
                {
                    _lastCaptureScreenBounds = selection.ScreenBounds;
                    _currentSession?.Dispose();
                    _currentSession = new OcrSession(selection.Image, OcrResult.Empty(), selection.ScreenBounds);
                    SessionCompleted?.Invoke(_currentSession);

                    // 截图完成后轻量回收临时内存（涵盖 Gen 2 及 LOH 托管资源）
                    GC.Collect(2, GCCollectionMode.Optimized, false, false);
                }
                catch (Exception ex)
                {
                    _logger?.Warn($"截图复制后台会话同步异常: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            _logger?.Error("截图复制流程失败", ex);
            SetState(OcrState.Failed, $"截屏错误: {ex.Message}");
        }
    }

    /// <summary>
    /// 截图快存：框选区域后直接保存至目标目录，无有效路径时弹窗选择路径。保存成功弹出气泡，点击可直达目录。
    /// </summary>
    public async Task StartQuickSaveScreenshotAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateLock)
        {
            if (_currentState is OcrState.Selecting or OcrState.Recognizing)
            {
                return;
            }
            SetState(OcrState.Selecting, "正在框选快存截屏区域...");
        }

        try
        {
            // 立即销毁未消失的气泡通知，避免二次截屏时被截入画面或阻挡框选视线
            ToastNotificationWindow.Dismiss();

            // 1. 抓取物理全屏（包括所有显示器）
            var virtualBounds = _captureService.GetVirtualScreenBounds();
            var fullScreenshot = _captureService.CaptureVirtualScreen();

            // 2. 唤起全屏选择遮罩交互
            var cropImage = await _selectionService.SelectRegionAsync(fullScreenshot, virtualBounds);

            fullScreenshot.Dispose();

            if (cropImage == null)
            {
                SetState(OcrState.Idle, "截屏已取消");
                return;
            }

            // 3. 执行全局统一快存（与截图标注 100% 共享相同目录、格式及参数配置）
            var sessionImage = cropImage.Clone();
            string? filePath = await QuickSaveHelper.QuickSaveAsync(cropImage, _settingsService, successTitle: "✓ 截图快存成功");
            if (string.IsNullOrEmpty(filePath))
            {
                sessionImage.Dispose();
                cropImage.Dispose();
                SetState(OcrState.Idle, "截图快存已取消 (未选择路径)");
                return;
            }

            // 更新会话供主窗口预览
            _currentSession?.Dispose();
            _currentSession = new OcrSession(sessionImage, OcrResult.Empty());

            SetState(OcrState.Success, $"✓ 截图已快存至 {Path.GetFileName(filePath)}");
            SessionCompleted?.Invoke(_currentSession);

            GC.Collect(2, GCCollectionMode.Optimized, false, false);
        }
        catch (Exception ex)
        {
            _logger?.Error("截图快存流程失败", ex);
            SetState(OcrState.Failed, $"截屏快存错误: {ex.Message}");
            ToastNotificationWindow.Show($"快存失败: {ex.Message}", "截图快存");
        }
    }

    /// <summary>
    /// 长截图：框选一块区域后跟随用户手动滚动连续抓帧拼接，结果写入剪贴板并作为预览会话展示。
    /// 采集中再次触发则提前收尾。支持传入初始预设选区（如截图标注选区一键转入长截屏）。
    /// </summary>
    public async Task StartLongScreenshotAsync(ScreenRect? initialRegion = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 采集中再次按下热键 = 立即收尾，而不是开新任务
        if (_longScreenshotCapturer is { IsRunning: true } active)
        {
            active.RequestStop();
            SetState(OcrState.Recognizing, "长截图正在收尾...");
            return;
        }

        lock (_stateLock)
        {
            if (_currentState is OcrState.Selecting or OcrState.Recognizing)
            {
                return;
            }
            SetState(OcrState.Selecting, "正在框选长截图区域...");
        }

        ScreenRect targetBounds;
        var virtualBounds = _captureService.GetVirtualScreenBounds();

        try
        {
            // 立即销毁未消失的气泡通知，避免二次截屏时被截入画面或阻挡框选视线
            ToastNotificationWindow.Dismiss();

            if (initialRegion.HasValue && !initialRegion.Value.IsEmpty && initialRegion.Value.Width >= 10 && initialRegion.Value.Height >= 10)
            {
                targetBounds = initialRegion.Value;
            }
            else
            {
                // 1. 抓取物理全屏用于框选遮罩
                var fullScreenshot = _captureService.CaptureVirtualScreen();

                // 2. 框选，顺便拿到选区的物理屏幕坐标（采集器要按坐标反复重抓这一块）
                var selection = await _selectionService.SelectRegionExAsync(fullScreenshot, virtualBounds);

                fullScreenshot.Dispose();

                if (selection == null)
                {
                    SetState(OcrState.Idle, "长截图已取消");
                    return;
                }

                // 选区图只是框选那一刻的静态快照，采集器会自己重新抓帧，这里立即释放
                selection.Image.Dispose();
                targetBounds = selection.ScreenBounds;
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("长截图选区准备失败", ex);
            SetState(OcrState.Failed, $"长截图启动异常：{ex.Message}");
            return;
        }

        // 高度上限跟设置走（默认 16000 像素）。越界值由拼接器夹取，这里只负责读。
        var capturer = new LongScreenshotCapturer(
            _captureService,
            _settingsService.Current.LongScreenshotMaxHeight);
        _longScreenshotCapturer = capturer;

        SetState(OcrState.Recognizing, "长截图进行中，请滚动目标窗口");

        // 唤起遮罩层与悬浮面板（无头单元测试环境下 Application.Current 为空时安全跳过）
        LongScreenshotOverlayController? overlay = null;
        if (Application.Current != null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                overlay = LongScreenshotOverlayController.Show(
                    targetBounds,
                    virtualBounds,
                    onStop: () => capturer.RequestStop(),
                    onCancel: () => capturer.RequestCancel(),
                    onStartAutoScroll: () => capturer.StartAutoScroll(targetBounds));
            });
        }

        try
        {
            // 采集循环跑在线程池上，状态回调必须切回 UI 线程再改状态
            var result = await capturer.RunAsync(
                targetBounds,
                message => Dispatcher.UIThread.Post(() =>
                {
                    SetState(OcrState.Recognizing, message);
                    overlay?.UpdateStatus(message);
                }));

            if (result.Image is null)
            {
                SetState(OcrState.Idle, result.Status);
                if (_settingsService.Current.ShowCaptureImageNotification)
                {
                    ToastNotificationWindow.Show(result.Status, TimeSpan.Zero, "长截图未完成");
                }
                return;
            }

            // 拼接器返回的是裸位图，包一层 OcrImage 后才好复用剪贴板与会话（所有权随之移交）
            var longImage = new OcrImage(result.Image);

            // 3. 长图写入剪贴板
            bool copied = await _clipboardService.SetImageAsync(longImage);

            // 4. 更新当前会话供主窗口预览（图片所有权移交会话）
            _currentSession?.Dispose();
            _currentSession = new OcrSession(longImage, OcrResult.Empty());

            // 状态文案统一交给 LongScreenshotResult.Describe：截断（触到 16000 像素上限）时必须
            // 把「后续内容未收入」带出来。以前这里自己拼「✓ 已复制（N 帧 / M 像素高）」，
            // 把 capturer 里那句「达到高度上限」丢了 —— 用户只会看到图莫名短了一截。
            string status = result.Describe(copied);
            SetState(copied ? OcrState.Success : OcrState.Failed, status);

            if (_settingsService.Current.ShowCaptureImageNotification)
            {
                string title = result.Truncated
                    ? "长截图完成（已达高度上限）"
                    : (result.ReachedBottom ? "长截图完成（已滚动至底部自动停止）" : "长截图完成");

                ToastNotificationWindow.Show(
                    status,
                    TimeSpan.Zero,
                    title);
            }

            SessionCompleted?.Invoke(_currentSession);
        }
        catch (Exception ex)
        {
            _logger?.Error("长截图流程失败", ex);
            SetState(OcrState.Failed, $"长截图错误: {ex.Message}");
        }
        finally
        {
            _longScreenshotCapturer = null;
            if (overlay != null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => overlay.Close());
            }
        }
    }

    public async Task StartAnnotateScreenshotAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 原位遮罩已经铺在屏幕上：直接在原遮罩上重新框选，
        // 不再抓一张包含旧遮罩的第二张全屏图，也不再叠一层新遮罩/新标注窗口。
        if (Application.Current != null)
        {
            bool handedOff = Dispatcher.UIThread.CheckAccess()
                ? ScreenshotEditorWindow.TryBeginReselectOnActiveInPlace()
                : await Dispatcher.UIThread.InvokeAsync(ScreenshotEditorWindow.TryBeginReselectOnActiveInPlace);
            if (handedOff) return;
        }

        CheckAndTriggerWarmup();

        lock (_stateLock)
        {
            if (_currentState is OcrState.Selecting or OcrState.Recognizing)
            {
                return;
            }
            SetState(OcrState.Selecting, "正在框选截屏区域...");
        }

        try
        {
            // 标注模式要在框选前确定：原位模式下遮罩不能一松手就销毁，
            // 必须等原位标注窗口画出首帧后再退场，否则会露出一瞬未遮罩的桌面再重新盖上。
            int annotateMode = _settingsService?.Current.ScreenshotAnnotationMode ?? 0;
            bool isInPlace = annotateMode == 1;

            var virtualBounds = _captureService.GetVirtualScreenBounds();

            // 立即销毁未消失的气泡通知，避免二次截屏时被截入画面或阻挡框选视线
            ToastNotificationWindow.Dismiss();

            // 1. 抓取物理全屏（包括所有显示器）
            var fullScreenshot = _captureService.CaptureVirtualScreen();

            // 2. 唤起全屏选择遮罩交互，同时捕获裁剪图像与物理选区坐标
            var selectionTask = _selectionService.SelectRegionExAsync(fullScreenshot, virtualBounds, holdOverlayUntilReleased: isInPlace);

            // 遮罩线程已经跑起来了：它用自己的 STA 消息循环 + GDI 自绘，框选期间 UI 线程完全空闲。
            // 趁这段时间把标注窗口（含整条工具栏）隐形预热好，松手后只剩灌图与改几何。
            // 必须放在 SelectRegionExAsync 之后，否则预热的同步耗时会把遮罩的出现时间一起推迟。
            PrewarmAnnotationEditor("遮罩期预热", virtualBounds);

            var selection = await selectionTask;

            if (selection == null)
            {
                // 用户 Esc 取消：待命的预热窗口没有交付对象，必须立刻真关闭，不能留一个看不见的窗口占着任务栏
                ScreenshotEditorWindow.CancelPrewarm();
                fullScreenshot.Dispose();
                SetState(OcrState.Idle, "截屏已取消");
                return;
            }

            SetState(OcrState.Idle, "截图标注已打开");

            // 计算选区在全屏快照上的精确物理像素相对偏移量
            var cropOffset = new ScreenPoint(selection.ScreenBounds.X - virtualBounds.X, selection.ScreenBounds.Y - virtualBounds.Y);

            // 3. 在 UI 线程打开截图标注编辑器（将 fullScreenshot 的完整生命周期所有权交由编辑器闭环管理）
            void ShowEditor()
            {
                var openSw = System.Diagnostics.Stopwatch.StartNew();

                Func<OcrImage, Task> ocrCallback = async img => await RunOcrAsync(img);
                Func<OcrImage, ScreenRect, Task> translateCallback = async (img, bounds) => await PushTranslationPipelineAsync(img, bounds);
                Func<ScreenRect, Task> longScreenshotCallback = async bounds => await StartLongScreenshotAsync(bounds);
                Func<ScreenRect, Task> regionRecordCallback = bounds =>
                {
                    RegionRecordingHandler?.Invoke(bounds);
                    return Task.CompletedTask;
                };

                // 优先复用遮罩期预热好的窗口；没赶上（用户松手太快）才退回新建窗口
                var reused = ScreenshotEditorWindow.AcquirePrewarmed(annotateMode, _logger);
                ScreenshotEditorWindow editor;
                if (reused != null)
                {
                    editor = reused;
                    editor.PrepareForCapture(
                        selection.Image,
                        _clipboardService,
                        ocrCallback,
                        translateCallback,
                        _settingsService,
                        _logger,
                        selection.ScreenBounds,
                        fullScreenshot,
                        cropOffset,
                        longScreenshotCallback,
                        regionRecordCallback,
                        isInPlace,
                        virtualBounds);
                }
                else
                {
                    editor = new ScreenshotEditorWindow(
                        selection.Image,
                        _clipboardService,
                        ocrCallback,
                        translateCallback,
                        _settingsService,
                        _logger,
                        selection.ScreenBounds,
                        fullScreenshot: fullScreenshot,
                        cropOffset: cropOffset,
                        isPrewarm: false,
                        longScreenshotCallback: longScreenshotCallback,
                        regionRecordCallback: regionRecordCallback,
                        isInPlace: isInPlace,
                        virtualBounds: virtualBounds);
                    editor.Show();
                }
                long preparedMs = openSw.ElapsedMilliseconds;
                editor.Activate();
                long shownMs = openSw.ElapsedMilliseconds;
                _logger?.Info($"[截图标注] {(reused != null ? "复用预热窗口" : "新建窗口")}装配 {preparedMs} ms，激活 {shownMs - preparedMs} ms，合计 {shownMs} ms");

                // 首帧前的心跳探针：区分「UI 线程被占用」与「合成器/DWM 在等待」。
                // UI 线程若被占用，10ms 定时器会出现接近首帧时长的空档；若心跳均匀，则时间花在等待呈现上。
                int beats = 0;
                long lastBeat = openSw.ElapsedMilliseconds;
                long maxGap = 0;
                var probe = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Normal, (_, _) =>
                {
                    long now = openSw.ElapsedMilliseconds;
                    long gap = now - lastBeat;
                    if (gap > maxGap) maxGap = gap;
                    lastBeat = now;
                    beats++;
                });
                probe.Start();

                // 记录真正的首帧时刻：用户「感觉等了一会儿」通常就是这一段（Render 在 UI 线程上执行）
                editor.RequestAnimationFrame(_ =>
                {
                    long f1 = openSw.ElapsedMilliseconds;
                    editor.RequestAnimationFrame(_ =>
                    {
                        long f2 = openSw.ElapsedMilliseconds;
                        probe.Stop();
                        _logger?.Info($"[截图标注] 首帧渲染 {f1} ms，第二帧 {f2} ms（期间 UI 心跳 {beats} 次，最大间隔 {maxGap} ms）");
                    });
                });

                if (isInPlace)
                {
                    // 原位标注窗口本身就是一层覆盖整块虚拟屏幕的遮罩，且与原生遮罩画面一致。
                    // 让它真正画出首帧后再销毁原生遮罩，两层无缝交叠，用户全程只看到一层遮罩。
                    ScheduleHeldOverlayRelease(editor);
                }
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                ShowEditor();
            }
            else
            {
                await Dispatcher.UIThread.InvokeAsync(ShowEditor, DispatcherPriority.Send);
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("截图标注流程失败", ex);
            _selectionService.ReleaseSelectionOverlay();
            ScreenshotEditorWindow.CancelPrewarm();
            SetState(OcrState.Failed, $"截屏标注错误: {ex.Message}");
        }
    }

    /// <summary>
    /// 等原位标注窗口真正呈现首帧后再释放被保留的原生遮罩。
    /// 注意不能用「两帧回调」草草了事：遮罩期预热的窗口从一开始就在渲染，交付时只是改了尺寸与透明度，
    /// 帧回调会在状态真正合成出来之前就连着触发，遮罩提前销毁就露出未遮罩的桌面，随后标注遮罩再出现——
    /// 用户看到的正是「遮罩闪了两次」。这里连等三帧，多留一帧给新几何完成合成；
    /// 遮罩本身显示的就是同一张冻结画面，多留一帧不可见，抢跑一帧才可见，所以宁可偏晚。
    /// 超时只是渲染回调彻底不来时的兜底。
    /// </summary>
    private void ScheduleHeldOverlayRelease(TopLevel anchor)
    {
        var releaseSw = System.Diagnostics.Stopwatch.StartNew();
        const int framesToWait = 3;

        void Release(string reason)
        {
            try
            {
                _selectionService.ReleaseSelectionOverlay();
                _logger?.Info($"[截图标注] 已释放保留的原生遮罩（{reason}，交付后 {releaseSw.ElapsedMilliseconds} ms）");
            }
            catch (Exception ex)
            {
                _logger?.Warn($"释放原生遮罩失败: {ex.Message}");
            }
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        bool released = false;
        timer.Tick += (_, _) =>
        {
            if (released) return;
            released = true;
            Release("等帧超时");
        };
        timer.Start();

        void WaitForFrame(int remaining)
        {
            if (remaining <= 0)
            {
                if (released) return;
                released = true;
                timer.Stop();
                Release($"连等 {framesToWait} 帧");
                return;
            }

            try
            {
                anchor.RequestAnimationFrame(_ => WaitForFrame(remaining - 1));
            }
            catch (Exception ex)
            {
                if (released) return;
                released = true;
                _logger?.Warn($"等待标注窗口首帧失败，改为定时释放遮罩: {ex.Message}");
            }
        }

        WaitForFrame(framesToWait);
    }

    public async Task StartTranslateSelectionAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CheckAndTriggerWarmup();

        lock (_stateLock)
        {
            if (_currentState is OcrState.Selecting or OcrState.Recognizing)
            {
                return;
            }
            SetState(OcrState.Selecting, "正在框选翻译区域...");
        }

        try
        {
            // 立即销毁未消失的气泡通知，避免二次截屏时被截入画面或阻挡框选视线
            ToastNotificationWindow.Dismiss();

            // 1. 抓取物理全屏
            var virtualBounds = _captureService.GetVirtualScreenBounds();
            var fullScreenshot = _captureService.CaptureVirtualScreen();

            // 2. 唤起全屏遮罩并获得选区物理边界
            var selection = await _selectionService.SelectRegionExAsync(fullScreenshot, virtualBounds);

            fullScreenshot.Dispose();

            if (selection == null)
            {
                SetState(OcrState.Idle, "选区翻译已取消");
                return;
            }

            SetState(OcrState.Idle, "选区翻译已就绪");

            // 3. 执行数据流水线推送：浮窗 UI 保留不销毁重建，仅重新推送数据并重置位置
            await PushTranslationPipelineAsync(selection.Image, selection.ScreenBounds, selection.StartPoint);

            GC.Collect(2, GCCollectionMode.Optimized, false, false);
        }
        catch (Exception ex)
        {
            _logger?.Error("选区翻译流程失败", ex);
            SetState(OcrState.Failed, $"选区翻译错误: {ex.Message}");
        }
    }

    public async Task StartOcrPopupAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CheckAndTriggerWarmup();

        lock (_stateLock)
        {
            if (_currentState is OcrState.Selecting or OcrState.Recognizing)
            {
                return;
            }
            SetState(OcrState.Selecting, "正在框选 OCR 区域...");
        }

        try
        {
            ToastNotificationWindow.Dismiss();

            var virtualBounds = _captureService.GetVirtualScreenBounds();
            var fullScreenshot = _captureService.CaptureVirtualScreen();

            var selection = await _selectionService.SelectRegionExAsync(fullScreenshot, virtualBounds);

            fullScreenshot.Dispose();

            if (selection == null)
            {
                SetState(OcrState.Idle, "OCR 窗格已取消");
                return;
            }

            SetState(OcrState.Idle, "OCR 窗格已就绪");

            await PushOcrPopupPipelineAsync(selection.Image, selection.ScreenBounds, selection.StartPoint);

            GC.Collect(2, GCCollectionMode.Optimized, false, false);
        }
        catch (Exception ex)
        {
            _logger?.Error("OCR 窗格流程失败", ex);
            SetState(OcrState.Failed, $"OCR 窗格错误: {ex.Message}");
        }
    }

    public Task RunOcrAsync(OcrImage image) => RunOcrAsync(image, null);

    public async Task RunOcrAsync(OcrImage image, ScreenRect? screenBounds = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(image);

        if (!TryRecoverFaultedEngine(out string recoverError))
        {
            SetState(OcrState.Failed, $"⚠️ 未检测到 OCR 模型: {recoverError}");
            ToastNotificationWindow.Show(
                "未在 models 文件夹下检测到任何 OCR 模型！请将随程序分发的 models 文件夹放置在与主程序同一目录下。",
                TimeSpan.Zero,
                "⚠️ 缺少 OCR 模型");
            return;
        }

        lock (_stateLock)
        {
            SetState(OcrState.Recognizing, "正在识别文字...");
        }

        try
        {
            // 如果休眠唤醒时的后台预热尚未完成，平滑等待就绪，避免并发重入冲突
            await AwaitWarmupAsync();

            // 表格线检测只读像素、与 OCR 结果无关，因此和推理并行执行：
            // 5~15ms 的扫描耗时被数百毫秒的推理完全掩盖，相当于零额外成本。
            // 并发安全：推理侧对 image.Bitmap 只做 GetPixelSpan 只读访问或 DrawBitmap 拷贝，
            // 线检测侧也只 ReadPixel，双方都不会修改源位图。
            bool wantTableSplit = _settingsService.Current.AutoCopyTableAsCells;
            Task<(List<(int Left, int Right)>? Columns, string Info)>? lineTask = null;
            if (wantTableSplit)
            {
                lineTask = Task.Run<(List<(int Left, int Right)>? Columns, string Info)>(() =>
                    TableLineDetector.TryDetectColumns(image.Bitmap, out var detectedColumns, out string info)
                        ? (detectedColumns, info)
                        : (null, info));
            }

            // 执行后台推理（引擎可能在启动预载中，这里等待同一次加载完成）
            var ocrTask = Task.Run(async () =>
            {
                var engine = await EnsureEngineAsync().ConfigureAwait(false);
                return await engine.RecognizeAsync(image).ConfigureAwait(false);
            });

            List<(int Left, int Right)>? lineColumns = null;
            string lineInfo = string.Empty;

            if (lineTask is not null)
            {
                await Task.WhenAll(ocrTask, lineTask);
                lineColumns = lineTask.Result.Columns;
                lineInfo = lineTask.Result.Info;
            }

            var result = await ocrTask;

            if (_settingsService.Current.Ocr.TextClean.Enabled)
            {
                result = OcrTextCleaner.CleanResult(result, _settingsService.Current.Ocr.TextClean);
            }

            // 释放旧会话中的图片
            _currentSession?.Dispose();
            if (screenBounds != null)
            {
                _lastCaptureScreenBounds = screenBounds;
            }
            _currentSession = new OcrSession(image, result, screenBounds ?? _lastCaptureScreenBounds);

            if (result.IsSuccess)
            {
                // 表格智能分列：识别结果若呈表格结构（多行多列、检测框按几何对齐），
                // 剪贴板同时写入 HTML 表格（CF_HTML）与纯文本（CF_UNICODETEXT）两种格式：
                // - Excel / WPS / Word 等富文本目标优先采用 HTML，粘贴后直接落成单元格，合并表头保留 colspan；
                // - 聊天窗口、搜索框、记事本等纯文本目标只读纯文本，不会出现制表符造成的怪异空档。
                // 非表格内容仍只写纯文本，与改动前完全一致。
                string clipboardText = result.Text;
                string? clipboardHtml = null;
                int tableRowCount = 0;
                int tableColumnCount = 0;

                if (wantTableSplit && result.Blocks.Count > 0)
                {
                    // 线检测结果已在推理期间并行算好：有竖线按线分列（像素级稳定），无竖线才退回投影法
                    var layout = OcrTableLayoutBuilder.TryBuildWithColumns(result.Blocks, lineColumns, out string? tableReason);

                    if (!string.IsNullOrEmpty(lineInfo))
                    {
                        _logger?.Info($"[表格线] {lineInfo}");
                    }
                    if (layout != null)
                    {
                        clipboardHtml = layout.ToHtmlTable();
                        tableRowCount = layout.RowCount;
                        tableColumnCount = layout.ColumnCount;
                    }

                    if (!string.IsNullOrEmpty(tableReason))
                    {
                        _logger?.Info($"[表格分列] {tableReason}");
                    }
                }

                bool htmlApplied = false;
                bool copied = false;

                if (_settingsService.Current.AutoCopy && !string.IsNullOrWhiteSpace(clipboardText))
                {
                    if (clipboardHtml != null)
                    {
                        copied = await _clipboardService.SetTextWithHtmlAsync(clipboardText, clipboardHtml);
                        // 以剪贴板实际写入结果为准，避免「界面说已分列、粘出来还是一格」的假成功
                        htmlApplied = copied && _clipboardService.LastWriteIncludedHtml;

                        if (htmlApplied)
                        {
                            _logger?.Info($"[表格分列] 剪贴板已写入 CF_UNICODETEXT + HTML Format ({tableRowCount} 行 × {tableColumnCount} 列)");
                        }
                        else if (copied)
                        {
                            _logger?.Warn("[表格分列] HTML 格式写入剪贴板失败，已降级为纯文本；粘贴到 Excel / WPS 仍会挤在单个单元格。若反复出现请检查剪贴板是否被其他程序占用。");
                        }
                    }
                    else
                    {
                        copied = await _clipboardService.SetTextAsync(clipboardText);
                    }
                }

                string status = copied
                    ? (htmlApplied
                        ? $"✓ 已自动复制·表格已分列 ({tableRowCount} 行 × {tableColumnCount} 列, 耗时 {result.Elapsed.TotalMilliseconds:F0} ms)"
                        : $"✓ 已自动复制 (耗时 {result.Elapsed.TotalMilliseconds:F0} ms)")
                    : $"✓ 识别完成 (耗时 {result.Elapsed.TotalMilliseconds:F0} ms)";

                SetState(OcrState.Success, status);

                // 气泡提醒：如果在设置中开启，且识别成功，在屏幕底部中间弹出轻量气泡卡片
                if (_settingsService.Current.ShowOcrNotification)
                {
                    ToastNotificationWindow.Show(result.Text, result.Elapsed);
                }
            }
            else
            {
                _logger?.Warn($"OCR 文字识别返回失败: {result.ErrorMessage}");
                SetState(OcrState.Failed, $"✕ 识别失败: {result.ErrorMessage}");
            }

            SessionCompleted?.Invoke(_currentSession);

            // 静默模式控制：开启静默模式后不再弹出主界面
            bool shouldShowWindow = !_settingsService.Current.SilentMode && _settingsService.Current.ShowWindowAfterOcr;
            if (shouldShowWindow && RequestShowMainWindow != null)
            {
                try
                {
                    Dispatcher.UIThread.Post(() => RequestShowMainWindow?.Invoke());
                }
                catch
                {
                    RequestShowMainWindow?.Invoke();
                }
            }

            // 识别完成后轻量回收临时内存，防止多轮截屏内存堆积（涵盖 Gen 2 及 LOH 托管资源）
            GC.Collect(2, GCCollectionMode.Optimized, false, false);
        }
        catch (Exception ex)
        {
            _logger?.Error("OCR 运行流程异常", ex);
            SetState(OcrState.Failed, $"✕ OCR 异常: {ex.Message}");
        }
    }

    public async Task<OcrResult> RecognizeDirectAsync(OcrImage image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(image);

        if (!TryRecoverFaultedEngine(out string recoverError))
        {
            return OcrResult.Failed(recoverError, TimeSpan.Zero);
        }

        await AwaitWarmupAsync();

        return await Task.Run(async () =>
        {
            var engine = await EnsureEngineAsync().ConfigureAwait(false);
            var result = await engine.RecognizeAsync(image).ConfigureAwait(false);
            if (_settingsService.Current.Ocr.TextClean.Enabled)
            {
                result = OcrTextCleaner.CleanResult(result, _settingsService.Current.Ocr.TextClean);
            }
            return result;
        });
    }

    private void SetState(OcrState state, string message)
    {
        _currentState = state;
        _statusMessage = message;
        StateChanged?.Invoke(state, message);
    }

    #region 随动翻译浮窗数据流水线管理 (UI 与数据解耦)

    private TranslateFloatingWindow EnsureTranslateWindow()
    {
        if (_activeTranslateWindow == null || !_activeTranslateWindow.IsVisible)
        {
            _activeTranslateWindow = new TranslateFloatingWindow(
                _settingsService,
                _clipboardService,
                _translationService);

            _activeTranslateWindow.RetryRequested += OnTranslateWindowRetryRequested;
            _activeTranslateWindow.NewSessionRequested += OnTranslateWindowNewSessionRequested;
            _activeTranslateWindow.Closed += (_, _) =>
            {
                _activeTranslateWindow = null;
                CancelTranslatePipeline();
            };
        }
        return _activeTranslateWindow;
    }

    private void OnTranslateWindowNewSessionRequested()
    {
        _ = StartTranslateSelectionAsync();
    }

    public async Task TranslateImageAsync(OcrImage image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var virtualBounds = _captureService.GetVirtualScreenBounds();
        var bounds = new ScreenRect(virtualBounds.X + 150, virtualBounds.Y + 150, image.Width, image.Height);
        await PushTranslationPipelineAsync(image, bounds);
    }

    private async Task PushTranslationPipelineAsync(OcrImage image, ScreenRect bounds, ScreenPoint? startPoint = null)
    {
        CancelTranslatePipeline();
        _translateCts = new CancellationTokenSource();
        var ct = _translateCts.Token;

        // 无论浮窗是否已存在，均就地复用。
        // 若首次打开则计算选区旁边初始位置；若浮窗已在屏幕上，则保留用户当前位置，绝不重新位移！
        TranslateFloatingWindow win = null!;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            bool isNewWindow = (_activeTranslateWindow == null || !_activeTranslateWindow.IsVisible);
            win = EnsureTranslateWindow();
            if (isNewWindow)
            {
                win.InitializePosition(bounds, startPoint);
                win.Show();
            }
            else
            {
                win.BringToFront();
            }
            win.ShowLoading("正在 OCR 识别文字...");
            win.SetSourceText(string.Empty);
        });

        var totalSw = Stopwatch.StartNew();
        try
        {
            // 如果休眠唤醒时的后台预热尚未完成，平滑等待就绪
            await AwaitWarmupAsync();

            // 1. OCR 识别数据提取（提取完成后立刻释放图片，内存 0 泄露）
            OcrResult ocrResult;
            var engine = await EnsureEngineAsync();
            try
            {
                ocrResult = await engine.RecognizeAsync(image);
                if (_settingsService.Current.Ocr.TextClean.Enabled)
                {
                    ocrResult = OcrTextCleaner.CleanResult(ocrResult, _settingsService.Current.Ocr.TextClean);
                }
            }
            finally
            {
                image.Dispose();
            }

            if (ct.IsCancellationRequested) return;

            if (!ocrResult.IsSuccess || string.IsNullOrWhiteSpace(ocrResult.Text))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    string errMsg = !string.IsNullOrWhiteSpace(ocrResult.ErrorMessage)
                        ? $"OCR 提取失败: {ocrResult.ErrorMessage}"
                        : "未在选区中检测到可识别文字。";
                    win.SetError(errMsg, $"{totalSw.ElapsedMilliseconds} ms (OCR 提取未命中)");
                });
                return;
            }

            _lastTranslateOcrText = ocrResult.Text;

            // 推送 OCR 识别到的原文数据到 UI，并更新提示
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                win.SetSourceText(_lastTranslateOcrText);
                win.ShowLoading("文字提取成功，正在请求翻译...");
            });

            // 2. 翻译服务请求
            var s = _settingsService.Current;
            var transResult = await _translationService.TranslateAsync(
                _lastTranslateOcrText,
                s.TranslateSourceLang,
                s.TranslateTargetLang,
                ct);

            if (ct.IsCancellationRequested) return;
            totalSw.Stop();

            // 推送翻译结果数据到 UI
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (transResult.IsSuccess)
                {
                    string elapsedInfo = $"{totalSw.ElapsedMilliseconds} ms (OCR {ocrResult.Elapsed.TotalMilliseconds:F0}ms / 翻译 {transResult.Elapsed.TotalMilliseconds:F0}ms)";
                    string quotaInfo = FormatQuotaInfo(s.TranslateProvider);
                    win.SetSuccessResult(transResult.TranslatedText, elapsedInfo, quotaInfo);
                }
                else
                {
                    win.SetError(transResult.ErrorMessage ?? "翻译接口返回失败", $"{totalSw.ElapsedMilliseconds} ms (接口异常)");
                }
            });
        }
        catch (OperationCanceledException)
        {
            // 正常取消操作
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                win.SetError($"处理异常: {ex.Message}", $"{totalSw.ElapsedMilliseconds} ms (系统异常)");
            });
        }
    }

    private void OnTranslateWindowRetryRequested()
    {
        if (string.IsNullOrWhiteSpace(_lastTranslateOcrText) || _activeTranslateWindow == null) return;

        CancelTranslatePipeline();
        _translateCts = new CancellationTokenSource();
        var ct = _translateCts.Token;

        var win = _activeTranslateWindow;
        var s = _settingsService.Current;
        string providerName = TranslationProviders.GetDisplayName(s.TranslateProvider);
        win.ShowLoading($"正在请求 {providerName} 翻译...");

        Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var transResult = await _translationService.TranslateAsync(
                    _lastTranslateOcrText,
                    s.TranslateSourceLang,
                    s.TranslateTargetLang,
                    ct);

                if (ct.IsCancellationRequested) return;
                sw.Stop();

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (transResult.IsSuccess)
                    {
                        string elapsedInfo = $"{sw.ElapsedMilliseconds} ms (重试完成)";
                        string quotaInfo = FormatQuotaInfo(s.TranslateProvider);
                        win.SetSuccessResult(transResult.TranslatedText, elapsedInfo, quotaInfo);
                    }
                    else
                    {
                        win.SetError(transResult.ErrorMessage ?? "翻译接口返回失败", $"{sw.ElapsedMilliseconds} ms (请求异常)");
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    win.SetError($"重试异常: {ex.Message}", $"{sw.ElapsedMilliseconds} ms (系统异常)");
                });
            }
        }, ct);
    }

    private string FormatQuotaInfo(string provider)
    {
        var quota = _translationService.GetQuotaInfo(provider);
        return quota.MonthlyLimit > 0
            ? $"{quota.UsedThisMonth:N0} / {quota.MonthlyLimit:N0} {quota.UnitName} ({quota.Percentage:F1}%)"
            : $"{quota.UsedThisMonth:N0} {quota.UnitName}";
    }

    private void CancelTranslatePipeline()
    {
        _translateCts?.Cancel();
        _translateCts?.Dispose();
        _translateCts = null;
    }

    #endregion

    #region OCR 窗格数据流水线管理

    private TranslateFloatingWindow EnsureOcrPopupWindow()
    {
        if (_activeOcrPopupWindow == null || !_activeOcrPopupWindow.IsVisible)
        {
            _activeOcrPopupWindow = new TranslateFloatingWindow(
                _settingsService,
                _clipboardService,
                translationService: null,
                FloatingWindowMode.OcrPopup);

            _activeOcrPopupWindow.NewSessionRequested += OnOcrPopupNewSessionRequested;
            _activeOcrPopupWindow.Closed += (_, _) =>
            {
                _activeOcrPopupWindow = null;
            };
        }
        return _activeOcrPopupWindow;
    }

    private void OnOcrPopupNewSessionRequested()
    {
        _ = StartOcrPopupAsync();
    }

    private async Task PushOcrPopupPipelineAsync(OcrImage image, ScreenRect bounds, ScreenPoint? startPoint = null)
    {
        TranslateFloatingWindow win = null!;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            bool isNewWindow = (_activeOcrPopupWindow == null || !_activeOcrPopupWindow.IsVisible);
            win = EnsureOcrPopupWindow();
            if (isNewWindow)
            {
                win.InitializePosition(bounds, startPoint);
                win.Show();
            }
            else
            {
                win.BringToFront();
            }
            win.ShowLoading("正在 OCR 识别文字...");
        });

        var totalSw = Stopwatch.StartNew();
        try
        {
            await AwaitWarmupAsync();

            OcrResult ocrResult;
            var engine = await EnsureEngineAsync();
            try
            {
                ocrResult = await engine.RecognizeAsync(image);
                if (_settingsService.Current.Ocr.TextClean.Enabled)
                {
                    ocrResult = OcrTextCleaner.CleanResult(ocrResult, _settingsService.Current.Ocr.TextClean);
                }
            }
            finally
            {
                image.Dispose();
            }

            totalSw.Stop();

            if (!ocrResult.IsSuccess || string.IsNullOrWhiteSpace(ocrResult.Text))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    string errMsg = !string.IsNullOrWhiteSpace(ocrResult.ErrorMessage)
                        ? $"OCR 提取失败: {ocrResult.ErrorMessage}"
                        : "未在选区中检测到可识别文字。";
                    win.SetError(errMsg, $"{totalSw.ElapsedMilliseconds} ms (OCR 提取未命中)");
                });
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                string elapsedInfo = $"{totalSw.ElapsedMilliseconds} ms (OCR {ocrResult.Elapsed.TotalMilliseconds:F0}ms)";
                win.SetSuccessResult(ocrResult.Text, elapsedInfo, string.Empty);
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                win.SetError($"处理异常: {ex.Message}", $"{totalSw.ElapsedMilliseconds} ms (系统异常)");
            });
        }
    }

    #endregion

    /// <summary>
    /// 清空当前会话：释放会话图像并把状态复位为 Idle。
    /// </summary>
    /// <remarks>
    /// 必须连带清会话，不能只清 UI 侧缓存。<c>MainViewModel.Clear()</c> 只把自身的
    /// <c>_currentSkBitmap</c> 与 <c>PreviewImage</c> 置空，而
    /// <c>MainViewModel.GetCurrentSkBitmapCopy()</c> 在 <c>_currentSkBitmap</c> 为空时会兜底回读
    /// <c>CurrentSession.Image</c>；会话不清则兜底立刻把旧图取回来，由
    /// <c>CapturePageView.SyncCurrentImageFromViewModel</c> 重新 SetImage 灌回编辑器。
    /// 第一次点击必然踩中（<c>PreviewImage</c> 由非 null 变 null 会发通知），
    /// 第二次因 <c>SetProperty</c> 相等去重不再发通知而侥幸生效 —— 这正是「要点两次」的成因。
    /// </remarks>
    public void ClearCurrentSession()
    {
        if (_disposed) return;

        _currentSession?.Dispose();
        _currentSession = null;

        // 只复位状态字段，不触发 StateChanged：
        // MainViewModel.OnCoordinatorStateChanged 内是 Dispatcher.UIThread.Post（异步一帧），
        // 若在此处广播 Idle，会把 Clear() 刚写入的 StatusMessage="已清空" 覆盖成"就绪"。
        // 清空工作区是纯 UI 动作，状态文案由 MainViewModel 自己收口。
        _currentState = OcrState.Idle;
        _statusMessage = "就绪";
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _settingsService.SettingsChanged -= OnSettingsChanged;
            CancelTranslatePipeline();
            _activeTranslateWindow?.Close();
            _activeTranslateWindow = null;
            _activeOcrPopupWindow?.Close();
            _activeOcrPopupWindow = null;
            // 长截图采集循环是自持的，退出时必须显式叫停，否则会一直抓屏到帧数上限
            _longScreenshotCapturer?.RequestStop();
            _currentSession?.Dispose();
            _ocrEngine?.Dispose();
        }
    }
}

internal sealed class AvaloniaScreenSelectionFallback : IScreenSelectionService
{
    public Task<OcrImage?> SelectRegionAsync(OcrImage fullScreenshot, ScreenRect virtualBounds)
    {
        return Dispatcher.UIThread.InvokeAsync(() => OverlaySelectionWindow.ShowAndSelectAsync(fullScreenshot, virtualBounds));
    }
}
