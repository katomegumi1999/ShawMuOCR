using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShawMuOCR.Core.Hotkey;
using ShawMuOCR.Core.Logging;
using ShawMuOCR.Core.OCR;
using ShawMuOCR.Core.Settings;
using ShawMuOCR.Core.Sorting;
using ShawMuOCR.Core.TextClean;
using ShawMuOCR.Core.Translation;
using ShawMuOCR.OCR;
using ShawMuOCR.Windows.Clipboard;
using MuClip.Services;

namespace ShawMuOCR.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settingsService;
    private readonly IStartupService _startupService;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly IOcrModelProvider _modelProvider;
    private readonly ILoggerService? _loggerService;
    private readonly Func<AboutViewModel>? _aboutVmFactory;
    private readonly Func<bool?>? _muClipEncryptionProbe;
    private readonly IMuClipService? _muClipService;
    private bool _isInitializing = true;
    private bool _isSaving;
    private CancellationTokenSource? _autoSaveCts;

    [ObservableProperty]
    private string _hotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingHotkey;

    [ObservableProperty]
    private string _captureImageHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingCaptureImageHotkey;

    [ObservableProperty]
    private string _annotateHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingAnnotateHotkey;

    [ObservableProperty]
    private string _quickSaveHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingQuickSaveHotkey;

    [ObservableProperty]
    private string _longScreenshotHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingLongScreenshotHotkey;

    [ObservableProperty]
    private string _recordingHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingRecordingHotkey;

    [ObservableProperty]
    private string _translateHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingTranslateHotkey;

    [ObservableProperty]
    private string _ocrPopupHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingOcrPopupHotkey;

    [ObservableProperty]
    private string _quickNoteHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingQuickNoteHotkey;

    [ObservableProperty]
    private bool _isResetConfirmOpen;

    [ObservableProperty]
    private bool _resetClearApiCredentials;

    [ObservableProperty]
    private string _clipboardPanelHotkey;

    [ObservableProperty]
    private string _phrasesPanelHotkey;

    [ObservableProperty]
    private string _clipboardPanelBackground;

    [ObservableProperty]
    private bool _enableClipboardAutoBackup = true;

    [ObservableProperty]
    private int _clipboardAutoBackupKeep = 7;

    [ObservableProperty]
    private int _clipboardAutoBackupIntervalHours = 24;

    [ObservableProperty]
    private bool _enableClipboard;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingClipboardPanelHotkey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingAnyHotkey))]
    private bool _isRecordingPhrasesPanelHotkey;

    public bool IsRecordingAnyHotkey => IsRecordingHotkey || IsRecordingCaptureImageHotkey || IsRecordingAnnotateHotkey || IsRecordingQuickSaveHotkey || IsRecordingLongScreenshotHotkey || IsRecordingRecordingHotkey || IsRecordingTranslateHotkey || IsRecordingOcrPopupHotkey || IsRecordingQuickNoteHotkey || IsRecordingClipboardPanelHotkey || IsRecordingPhrasesPanelHotkey;

    // ==========================================
    // 翻译服务配置属性
    // ==========================================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TranslateProvider))]
    private TranslationProviderItem _selectedTranslateProvider;

    public string TranslateProvider
    {
        get => SelectedTranslateProvider?.Id ?? "Baidu";
        set
        {
            var item = AvailableTranslateProviders.FirstOrDefault(p => string.Equals(p.Id, value, StringComparison.OrdinalIgnoreCase))
                       ?? AvailableTranslateProviders[0];
            SelectedTranslateProvider = item;
        }
    }

    [ObservableProperty]
    private LanguageItem _selectedTranslateSourceLang;

    [ObservableProperty]
    private LanguageItem _selectedTranslateTargetLang;

    public IReadOnlyList<LanguageItem> TranslateSourceLanguages { get; } = TranslationLanguages.All;
    public IReadOnlyList<LanguageItem> TranslateTargetLanguages { get; } = TranslationLanguages.AllTargets;

    /// <summary>
    /// 翻译提供商列表 = 内置云厂商 + AI 节点池中的节点。
    /// 用 ObservableCollection 而非只读列表，节点增删后要能同步刷新。
    /// </summary>
    public ObservableCollection<TranslationProviderItem> AvailableTranslateProviders { get; } =
        new(TranslationProviders.All);

    // 百度翻译
    [ObservableProperty]
    private string _baiduAppId = string.Empty;

    [ObservableProperty]
    private string _baiduSecretKey = string.Empty;

    [ObservableProperty]
    private string _baiduApiKey = string.Empty;

    [ObservableProperty]
    private int _baiduMonthlyLimit = 1000000;

    [ObservableProperty]
    private int _baiduUsedCount = 0;

    // 谷歌翻译
    [ObservableProperty]
    private string _googleApiKey = string.Empty;

    [ObservableProperty]
    private int _googleMonthlyLimit = 500000;

    [ObservableProperty]
    private int _googleUsedCount = 0;

    // OpenAI
    [ObservableProperty]
    private string _openAiApiEndpoint = "https://api.openai.com/v1/chat/completions";

    [ObservableProperty]
    private string _openAiApiKey = string.Empty;

    [ObservableProperty]
    private string _openAiModel = "gpt-4o-mini";

    [ObservableProperty]
    private int _openAiMonthlyLimit = 200000;

    [ObservableProperty]
    private int _openAiUsedCount = 0;

    // 火山引擎翻译
    [ObservableProperty]
    private string _volcengineAccessKey = string.Empty;

    [ObservableProperty]
    private string _volcengineSecretKey = string.Empty;

    [ObservableProperty]
    private string _volcengineRegion = "cn-north-1";

    [ObservableProperty]
    private int _volcengineMonthlyLimit = 2000000;

    [ObservableProperty]
    private int _volcengineUsedCount = 0;

    // 阿里云机器翻译
    [ObservableProperty]
    private string _aliyunAccessKeyId = string.Empty;

    [ObservableProperty]
    private string _aliyunAccessKeySecret = string.Empty;

    [ObservableProperty]
    private string _aliyunApiEndpoint = "http://mt.cn-hangzhou.aliyuncs.com/api/translate/web/general";

    [ObservableProperty]
    private int _aliyunMonthlyLimit = 1000000;

    [ObservableProperty]
    private int _aliyunUsedCount = 0;

    [ObservableProperty]
    private bool _autoCopy;

    /// <summary>
    /// 表格智能分列复制：识别到表格时，剪贴板改用 TSV 写入，粘贴到 Excel/WPS 自动拆入单元格
    /// </summary>
    [ObservableProperty]
    private bool _autoCopyTableAsCells = true;

    [ObservableProperty]
    private bool _silentMode;

    [ObservableProperty]
    private bool _silentStartup;

    [ObservableProperty]
    private bool _showOcrNotification;

    [ObservableProperty]
    private bool _showCaptureImageNotification;

    public bool ShowNotificationBadge
    {
        get => ShowOcrNotification;
        set
        {
            ShowOcrNotification = value;
            ShowCaptureImageNotification = value;
        }
    }

    [ObservableProperty]
    private bool _showWindowAfterOcr;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _centerScreenshotAnnotationWindow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStandaloneAnnotationMode))]
    [NotifyPropertyChangedFor(nameof(IsFullscreenInPlaceAnnotationMode))]
    private int _screenshotAnnotationMode;

    public bool IsStandaloneAnnotationMode
    {
        get => ScreenshotAnnotationMode == 0;
        set { if (value) ScreenshotAnnotationMode = 0; }
    }

    public bool IsFullscreenInPlaceAnnotationMode
    {
        get => ScreenshotAnnotationMode == 1;
        set { if (value) ScreenshotAnnotationMode = 1; }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToolbarThemeLight))]
    [NotifyPropertyChangedFor(nameof(IsToolbarThemeDark))]
    private int _annotationToolbarTheme;

    public bool IsToolbarThemeLight
    {
        get => AnnotationToolbarTheme == 1;
        set { if (value) AnnotationToolbarTheme = 1; }
    }

    public bool IsToolbarThemeDark
    {
        get => AnnotationToolbarTheme == 0;
        set { if (value) AnnotationToolbarTheme = 0; }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedEmbeddedModel))]
    private string _selectedModel = "PP-OCRv6_small";

    public string SelectedEmbeddedModel
    {
        get => SelectedModel;
        set => SelectedModel = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelSelectionHint))]
    [NotifyPropertyChangedFor(nameof(UseExternalModel))]
    [NotifyPropertyChangedFor(nameof(IsEmbeddedSelected))]
    private bool _scanExternalModels;

    partial void OnScanExternalModelsChanged(bool value)
    {
        LoadModels();
        OnPropertyChanged(nameof(ModelSelectionHint));
        OnPropertyChanged(nameof(UseExternalModel));
        OnPropertyChanged(nameof(IsEmbeddedSelected));
    }

    public bool UseExternalModel
    {
        get => ScanExternalModels;
        set => ScanExternalModels = value;
    }

    public bool HasNoModels => AvailableModels.Count == 0;

    public bool HasAvailableModels => AvailableModels.Count > 0;

    public string ModelSelectionHint => HasNoModels
        ? "⚠️ 未在同级 models 文件夹下检测到任何可用模型！请放入模型后点击右侧 🔄 重新扫描"
        : $"已从同级 models 文件夹加载 {AvailableModels.Count} 个实际可用模型（选择后自动记录至 settings.json）";

    public bool IsEmbeddedSelected => true;
    public bool IsExternalLocalSelected => false;
    public bool IsExternalWebApiSelected => false;

    [ObservableProperty]
    private string _selectedExternalModelTypeDisplay = "外部本地目录 (ONNX)";

    /// <summary>
    /// 是否启用 AI 视觉接口作为 OCR 引擎（替代本地 PaddleOCR 模型）
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedExternalModelType))]
    [NotifyPropertyChangedFor(nameof(ShowAiOcrSettings))]
    [NotifyPropertyChangedFor(nameof(ShowNoModelsWarning))]
    private bool _useAiApiOcr;

    public bool ShowAiOcrSettings => UseAiApiOcr;

    /// <summary>
    /// 选择 AI 引擎时不再提示"未检测到本地模型"，因为该模式下根本不需要本地模型文件
    /// </summary>
    public bool ShowNoModelsWarning => HasNoModels && !UseAiApiOcr;

    // ==========================================
    // 统一 AI 接口池（翻译与 OCR 共用）
    // ==========================================

    /// <summary>全部节点，设置页直接编辑</summary>
    public ObservableCollection<AiNodeViewModel> AiNodes { get; } = new();

    /// <summary>支持图片输入的节点子集，供 OCR 引擎选择</summary>
    public ObservableCollection<AiNodeViewModel> VisionAiNodes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedAiNode))]
    private AiNodeViewModel? _selectedAiNode;

    public bool HasSelectedAiNode => SelectedAiNode != null;

    /// <summary>OCR 当前使用的节点</summary>
    [ObservableProperty]
    private AiNodeViewModel? _selectedOcrAiNode;

    /// <summary>
    /// 识别提示词。默认只做文字识别，用户可改为表格提取、公式转写等任务描述。
    /// </summary>
    [ObservableProperty]
    private string _aiVisionPromptText = AiOcrPrompt.Default;

    /// <summary>
    /// AI 翻译提示词模板。默认通用翻译模板，支持用户自定义与宏替换。
    /// </summary>
    [ObservableProperty]
    private string _aiTranslatePromptText = AiTranslatePrompt.Default;

    public bool HasAiNodes => AiNodes.Count > 0;
    public bool HasVisionAiNodes => VisionAiNodes.Count > 0;

    public string SelectedExternalModelType
    {
        get
        {
            if (UseAiApiOcr) return "AiApi";
            return SelectedExternalModelTypeDisplay.Contains("Web API", StringComparison.OrdinalIgnoreCase) ? "WebApi" : "LocalDirectory";
        }
        set
        {
            UseAiApiOcr = string.Equals(value, "AiApi", StringComparison.OrdinalIgnoreCase);
            SelectedExternalModelTypeDisplay = string.Equals(value, "WebApi", StringComparison.OrdinalIgnoreCase)
                ? "外部 Web API 接口 (HTTP)"
                : "外部本地目录 (ONNX)";
        }
    }

    [ObservableProperty]
    private string _externalModelPath = "models/v6";

    [ObservableProperty]
    private string _externalApiUrl = "http://127.0.0.1:8080/ocr";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedOcrBackendOption))]
    [NotifyPropertyChangedFor(nameof(OcrBackendHint))]
    [NotifyPropertyChangedFor(nameof(IsAutoBackendSelected))]
    [NotifyPropertyChangedFor(nameof(AutoResolvedBackendText))]
    [NotifyPropertyChangedFor(nameof(AutoResolvedReasonText))]
    [NotifyPropertyChangedFor(nameof(ShowGpuDeviceSelector))]
    private string _ocrBackend = "Auto";

    public IReadOnlyList<OcrBackendOption> AvailableOcrBackends { get; } =
    [
        new("Auto", "自动选择最优 (Auto - 智能优选 GPU/CPU)"),
        new("GPU", "GPU 加速 (Vulkan)"),
        new("CPU", "纯 CPU (AVX2 SIMD)")
    ];

    public OcrBackendOption SelectedOcrBackendOption
    {
        get
        {
            string normalized = NormalizeBackendValue(OcrBackend);
            return AvailableOcrBackends.FirstOrDefault(x => string.Equals(x.Value, normalized, StringComparison.OrdinalIgnoreCase))
                   ?? AvailableOcrBackends[0];
        }
        set
        {
            if (value != null && !string.Equals(OcrBackend, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                OcrBackend = value.Value;
            }
        }
    }

    public bool IsAutoBackendSelected =>
        string.Equals(NormalizeBackendValue(OcrBackend), "Auto", StringComparison.OrdinalIgnoreCase);

    public string AutoResolvedBackendText =>
        IsAutoBackendSelected
            ? ShawMuOCR.OCR.PaddleOcrV6Engine.ProbeBackendInfo().AutoResolvedDisplayText
            : string.Empty;

    public string AutoResolvedReasonText =>
        IsAutoBackendSelected
            ? ShawMuOCR.OCR.PaddleOcrV6Engine.ProbeBackendInfo().AutoDecisionReason
            : string.Empty;

    public string OcrBackendHint => NormalizeBackendValue(OcrBackend) switch
    {
        "GPU" => "强制使用纯 C# Vulkan GPU 硬件加速推理（DET + CLS + REC）",
        "Auto" => "自动选择最优后端：支持硬件协作矩阵 (CoopMatrix) 或子群并行 (AMD Wave32/Wave64, SubgroupMin≥64) 时自动启用 Vulkan，否则走 CPU AVX2 SIMD",
        _ => "默认使用纯托管 CPU SIMD (AVX2 / AVX-512) 向量指令加速，无首次编译开销且完全不占用 GPU"
    };

    // ==========================================
    // 物理显卡选择 (独显 / 核显)
    // ==========================================
    private IReadOnlyList<DiscoveredGpuDevice> _discoveredGpus = [];
    private readonly object _gpuProbeLock = new();
    private bool _gpuProbeStarted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedGpuDeviceOption))]
    [NotifyPropertyChangedFor(nameof(AutoResolvedBackendText))]
    [NotifyPropertyChangedFor(nameof(AutoResolvedReasonText))]
    [NotifyPropertyChangedFor(nameof(ShowGpuDeviceSelector))]
    private int _selectedGpuIndex = -1;

    partial void OnSelectedGpuIndexChanged(int value)
    {
        if (!_isInitializing)
        {
            try
            {
                ShawMuOCR.OCR.PaddleOcrV6Engine.SetSelectedGpuIndex(value);
                OnPropertyChanged(nameof(AutoResolvedBackendText));
                OnPropertyChanged(nameof(AutoResolvedReasonText));
                OnPropertyChanged(nameof(ShowGpuDeviceSelector));
            }
            catch (Exception ex)
            {
                StatusMessage = $"⚠️ 切换 GPU 设备失败: {ex.Message}";
            }
        }
    }

    public IReadOnlyList<GpuDeviceOption> AvailableGpuDevices { get; private set; } = [];

    public GpuDeviceOption SelectedGpuDeviceOption
    {
        get => AvailableGpuDevices.FirstOrDefault(x => x.Index == SelectedGpuIndex)
               ?? (AvailableGpuDevices.Count > 0 ? AvailableGpuDevices[0] : new GpuDeviceOption(-1, "自动选择 (默认 · 优先独立显卡)"));
        set
        {
            if (value != null && SelectedGpuIndex != value.Index)
            {
                SelectedGpuIndex = value.Index;
            }
        }
    }

    public bool HasMultipleGpus => _discoveredGpus.Count >= 2;

    public bool ShowGpuDeviceSelector
    {
        get
        {
            if (_discoveredGpus.Count == 0)
            {
                return false;
            }

            string normalized = NormalizeBackendValue(OcrBackend);
            if (string.Equals(normalized, "GPU", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(normalized, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                return ShawMuOCR.OCR.PaddleOcrV6Engine.ProbeBackendInfo().AutoSelectsGpu;
            }

            return false;
        }
    }

    private static string NormalizeBackendValue(string? backend)
    {
        if (string.IsNullOrWhiteSpace(backend)) return "Auto";
        if (backend.Equals("Auto", StringComparison.OrdinalIgnoreCase)) return "Auto";
        if (backend.Equals("GPU", StringComparison.OrdinalIgnoreCase) ||
            backend.Equals("Vulkan", StringComparison.OrdinalIgnoreCase)) return "GPU";
        return "CPU";
    }

    [ObservableProperty]
    private bool _enableAngleDetection = true;

    /// <summary>
    /// 当前生效的排版解析方案（稳定键名）。保存时写入 <c>Ocr.TextLayoutMode</c>。
    /// </summary>
    [ObservableProperty]
    private string _textLayoutMode = OcrTextLayoutModes.DefaultKey;

    /// <summary>
    /// 下拉框选中项。它和 <see cref="TextLayoutMode"/> 是一体两面：
    /// 界面改这个，字符串随之更新；外部配置变更时先写字符串再同步这个。
    /// </summary>
    [ObservableProperty]
    private OcrTextLayoutOption? _selectedTextLayoutOption;

    partial void OnSelectedTextLayoutOptionChanged(OcrTextLayoutOption? value)
    {
        OnPropertyChanged(nameof(SelectedTextLayoutModeDescription));

        // 只在真正变化时回写，避免 Load / Reload 里同步选中项时反而覆盖刚读出来的配置
        if (value is not null && !string.Equals(TextLayoutMode, value.Key, StringComparison.Ordinal))
        {
            TextLayoutMode = value.Key;
        }
    }

    /// <summary>下拉项说明，随选择实时更新，避免用户不知道几个模式差在哪。</summary>
    public string SelectedTextLayoutModeDescription =>
        SelectedTextLayoutOption?.Description
        ?? OcrTextLayoutModes.GetDescription(OcrTextLayoutMode.SmartParagraph);

    [ObservableProperty]
    private int _maxSideLen;

    /// <summary>长截图拼接高度上限（像素）。UI 用 ComboBox 给固定档位，避免用户手填越界值。</summary>
    [ObservableProperty]
    private int _longScreenshotMaxHeight = ShawMuOCR.Core.Capture.LongScreenshotStitcher.DefaultMaxHeight;

    [ObservableProperty]
    private bool _enableIdleSleep;

    [ObservableProperty]
    private int _idleSleepMinutes;

    [ObservableProperty]
    private bool _enableLogging;

    [ObservableProperty]
    private bool _enableLogAutoClean;

    [ObservableProperty]
    private int _logRetentionDays = 7;

    // ==========================================
    // OCR 文本后清洗设置
    // ==========================================

    [ObservableProperty]
    private bool _enableTextClean;

    [ObservableProperty]
    private TextCleanMode _textCleanMode = TextCleanMode.Keep;

    [ObservableProperty]
    private bool _textCleanChinese = true;

    [ObservableProperty]
    private bool _textCleanEnglish = true;

    [ObservableProperty]
    private bool _textCleanNumber = true;

    [ObservableProperty]
    private bool _textCleanSpace = true;

    [ObservableProperty]
    private bool _textCleanFullWidthPunctuation = true;

    [ObservableProperty]
    private bool _textCleanHalfWidthPunctuation = true;

    [ObservableProperty]
    private bool _textCleanLineBreak = true;

    [ObservableProperty]
    private bool _textCleanTab = true;

    public bool IsTextCleanKeepMode
    {
        get => TextCleanMode == TextCleanMode.Keep;
        set
        {
            if (value && TextCleanMode != TextCleanMode.Keep)
            {
                TextCleanMode = TextCleanMode.Keep;
                OnPropertyChanged(nameof(IsTextCleanKeepMode));
                OnPropertyChanged(nameof(IsTextCleanRemoveMode));
                UpdateTextCleanPreview();
            }
        }
    }

    public bool IsTextCleanRemoveMode
    {
        get => TextCleanMode == TextCleanMode.Remove;
        set
        {
            if (value && TextCleanMode != TextCleanMode.Remove)
            {
                TextCleanMode = TextCleanMode.Remove;
                OnPropertyChanged(nameof(IsTextCleanKeepMode));
                OnPropertyChanged(nameof(IsTextCleanRemoveMode));
                UpdateTextCleanPreview();
            }
        }
    }

    [ObservableProperty]
    private string _cleanPreviewInput = "Hello 世界！123 \t\n@#￥%";

    [ObservableProperty]
    private string _cleanPreviewOutput = string.Empty;

    public void UpdateTextCleanPreview()
    {
        var settings = new TextCleanSettings
        {
            Enabled = true,
            Mode = TextCleanMode,
            Chinese = TextCleanChinese,
            English = TextCleanEnglish,
            Number = TextCleanNumber,
            Space = TextCleanSpace,
            FullWidthPunctuation = TextCleanFullWidthPunctuation,
            HalfWidthPunctuation = TextCleanHalfWidthPunctuation,
            LineBreak = TextCleanLineBreak,
            Tab = TextCleanTab
        };
        CleanPreviewOutput = OcrTextCleaner.Clean(CleanPreviewInput, settings);
    }

    public string SettingsFilePath => _settingsService.SettingsFilePath;
    public string AppDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShawMuOCR");
    public string MuClipDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShawMuOCR", "Muclip");

    /// <summary>小沐剪贴板本地库文件路径（与核心默认路径一致）。</summary>
    public string MuClipDatabasePath => Path.Combine(MuClipDataDirectory, "muclip.db");

    /// <summary>本地库加密状态的一行结论，直接绑到设置页。</summary>
    [ObservableProperty]
    private string _muClipEncryptionStatus = "检测中…";

    /// <summary>结论的依据（核心实测 / 文件头回退 / 文件不存在），避免只给结论不给来源。</summary>
    [ObservableProperty]
    private string _muClipEncryptionDetail = string.Empty;

    public string LogDirectory => _loggerService?.LogDirectory ?? string.Empty;
    public string CurrentLogFilePath => _loggerService?.CurrentLogFilePath ?? string.Empty;

    [ObservableProperty]
    private string _statusMessage = "就绪：所有配置项均实时自动保存";

    public ObservableCollection<string> AvailableModels { get; } = new();
    public ObservableCollection<string> AvailableEmbeddedModels { get; } = new();
    public ObservableCollection<string> AvailableExternalModelTypes { get; } = new()
    {
        "外部本地目录 (ONNX)",
        "外部 Web API 接口 (HTTP)"
    };
    public ObservableCollection<int> AvailableMaxSideLens { get; } = new();

    /// <summary>
    /// 排版解析方案下拉项。顺序即展示顺序：智能分段排第一，因为它是绝大多数截图场景的最优解。
    /// </summary>
    public ObservableCollection<OcrTextLayoutOption> AvailableTextLayoutModes { get; } = new()
    {
        new OcrTextLayoutOption(OcrTextLayoutMode.SmartParagraph),
        new OcrTextLayoutOption(OcrTextLayoutMode.PreserveLines),
        new OcrTextLayoutOption(OcrTextLayoutMode.SingleLine),
        new OcrTextLayoutOption(OcrTextLayoutMode.CodeBlock),
        new OcrTextLayoutOption(OcrTextLayoutMode.None)
    };
    public ObservableCollection<int> AvailableLongScreenshotHeights { get; } = new();
    public ObservableCollection<int> AvailableIdleSleepMinutes { get; } = new();
    public ObservableCollection<int> AvailableLogRetentionDays { get; } = new();
    public ObservableCollection<int> AvailableClipboardAutoBackupIntervalHours { get; } = new();
    public ObservableCollection<int> AvailableClipboardAutoBackupKeeps { get; } = new();
    public string MuClipAutoBackupDirectory => Path.Combine(MuClipDataDirectory, "auto-backup");

    public event Action? RequestClose;
    public event Action<AboutViewModel>? RequestOpenAbout;
    public event Func<Task<string?>>? RequestPickModelFolder;

    public SettingsViewModel(
        ISettingsService settingsService,
        IStartupService startupService,
        IGlobalHotkeyService hotkeyService,
        IOcrModelProvider modelProvider,
        Func<AboutViewModel>? aboutVmFactory = null,
        ILoggerService? loggerService = null,
        Func<bool?>? muClipEncryptionProbe = null,
        IMuClipService? muClipService = null)
    {
        _settingsService = settingsService;
        _startupService = startupService;
        _hotkeyService = hotkeyService;
        _modelProvider = modelProvider;
        _aboutVmFactory = aboutVmFactory;
        _loggerService = loggerService;
        _muClipEncryptionProbe = muClipEncryptionProbe;
        _muClipService = muClipService;

        var current = _settingsService.Current;
        _hotkey = current.Hotkey;
        _captureImageHotkey = current.CaptureImageHotkey;
        _annotateHotkey = current.AnnotateHotkey;
        _quickSaveHotkey = current.QuickSaveHotkey;
        _longScreenshotHotkey = current.LongScreenshotHotkey;
        _recordingHotkey = current.RecordingHotkey;
        _autoCopy = current.AutoCopy;
        _autoCopyTableAsCells = current.AutoCopyTableAsCells;
        _silentMode = current.SilentMode;
        _silentStartup = current.SilentStartup;
        _showOcrNotification = current.ShowOcrNotification;
        _showCaptureImageNotification = current.ShowCaptureImageNotification;
        _showWindowAfterOcr = current.ShowWindowAfterOcr;
        _startWithWindows = _startupService.IsEnabled();
        _centerScreenshotAnnotationWindow = current.CenterScreenshotAnnotationWindow;
        _screenshotAnnotationMode = current.ScreenshotAnnotationMode;
        _annotationToolbarTheme = current.AnnotationToolbarTheme;
        // AI / WebApi 模式下 Model 是带前缀的伪标识（External:AiApi (...)），
        // 不能直接塞进本地模型下拉框，否则会把用户选择的本地模型覆盖成 null
        bool isRemoteEngine = string.Equals(current.ExternalModelType, "AiApi", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(current.ExternalModelType, "WebApi", StringComparison.OrdinalIgnoreCase);
        _selectedModel = isRemoteEngine ? current.EmbeddedModel : current.Model;
        _scanExternalModels = current.ScanExternalModels;
        _externalModelPath = current.ExternalModelPath;
        _externalApiUrl = current.ExternalApiUrl;
        SelectedExternalModelType = current.ExternalModelType;

        // 统一 AI 节点池
        // 重建会换掉节点对象，所以先记下"用户当前正在看哪一条"，重载后按 Id 还原；
        // 否则后台额度记账触发重载时，选中项会被悄悄跳到第一个节点。
        string keepAiNodeId = _selectedAiNode?.Id ?? string.Empty;
        ResetNodes(current.Ai.Profiles);
        _aiVisionPromptText = current.Ocr.AiVisionPrompt;
        _aiTranslatePromptText = current.Translation.AiTranslatePromptText;
        _selectedOcrAiNode = VisionAiNodes.FirstOrDefault(n => string.Equals(n.Id, current.Ocr.AiProfileId, StringComparison.Ordinal))
                             ?? VisionAiNodes.FirstOrDefault();
        _selectedAiNode = AiNodes.FirstOrDefault(n => string.Equals(n.Id, keepAiNodeId, StringComparison.Ordinal))
                          ?? AiNodes.FirstOrDefault();
        RefreshTranslateProviderItems();
        _ocrBackend = NormalizeBackendValue(current.OcrBackend);
        _selectedGpuIndex = current.SelectedGpuIndex;
        InitializeGpuDevices();
        _enableAngleDetection = current.EnableAngleDetection;
        _textLayoutMode = string.IsNullOrWhiteSpace(current.Ocr.TextLayoutMode)
            ? OcrTextLayoutModes.DefaultKey
            : current.Ocr.TextLayoutMode;
        _selectedTextLayoutOption = AvailableTextLayoutModes.FirstOrDefault(o =>
                                        string.Equals(o.Key, _textLayoutMode, StringComparison.Ordinal))
                                    ?? AvailableTextLayoutModes[0];
        _maxSideLen = current.MaxSideLen;
        _longScreenshotMaxHeight = current.LongScreenshotMaxHeight > 0
            ? current.LongScreenshotMaxHeight
            : ShawMuOCR.Core.Capture.LongScreenshotStitcher.DefaultMaxHeight;
        _enableIdleSleep = current.EnableIdleSleep;
        _idleSleepMinutes = current.IdleSleepMinutes;
        _enableLogging = current.EnableLogging;
        _enableLogAutoClean = current.EnableLogAutoClean;
        _logRetentionDays = current.LogRetentionDays > 0 ? current.LogRetentionDays : 7;

        var tc = current.Ocr.TextClean;
        _enableTextClean = tc.Enabled;
        _textCleanMode = tc.Mode;
        _textCleanChinese = tc.Chinese;
        _textCleanEnglish = tc.English;
        _textCleanNumber = tc.Number;
        _textCleanSpace = tc.Space;
        _textCleanFullWidthPunctuation = tc.FullWidthPunctuation;
        _textCleanHalfWidthPunctuation = tc.HalfWidthPunctuation;
        _textCleanLineBreak = tc.LineBreak;
        _textCleanTab = tc.Tab;
        UpdateTextCleanPreview();

        _translateHotkey = current.TranslateHotkey;
        _ocrPopupHotkey = current.OcrPopupHotkey;
        _quickNoteHotkey = current.QuickNoteHotkey;
        _enableClipboard = current.EnableClipboard;
        _clipboardPanelHotkey = current.ClipboardPanelHotkey;
        _phrasesPanelHotkey = current.PhrasesPanelHotkey;
        _clipboardPanelBackground = current.ClipboardPanelBackground;
        _enableClipboardAutoBackup = current.EnableClipboardAutoBackup;
        _clipboardAutoBackupKeep = current.ClipboardAutoBackupKeep > 0 ? current.ClipboardAutoBackupKeep : 7;
        _clipboardAutoBackupIntervalHours = current.ClipboardAutoBackupIntervalHours >= 0 ? current.ClipboardAutoBackupIntervalHours : 24;
        _selectedTranslateProvider = AvailableTranslateProviders.FirstOrDefault(p => string.Equals(p.Id, current.TranslateProvider, StringComparison.OrdinalIgnoreCase)) ?? AvailableTranslateProviders[0];
        _selectedTranslateSourceLang = TranslateSourceLanguages.FirstOrDefault(x => x.Code == current.TranslateSourceLang) ?? TranslateSourceLanguages[0];
        _selectedTranslateTargetLang = TranslateTargetLanguages.FirstOrDefault(x => x.Code == current.TranslateTargetLang) ?? TranslateTargetLanguages[0];

        _baiduAppId = current.BaiduAppId;
        _baiduSecretKey = current.BaiduSecretKey;
        _baiduApiKey = current.BaiduApiKey;
        _baiduMonthlyLimit = current.BaiduMonthlyLimit;
        _baiduUsedCount = current.BaiduUsedCount;

        _googleApiKey = current.GoogleApiKey;
        _googleMonthlyLimit = current.GoogleMonthlyLimit;
        _googleUsedCount = current.GoogleUsedCount;

        _openAiApiEndpoint = current.OpenAiApiEndpoint;
        _openAiApiKey = current.OpenAiApiKey;
        _openAiModel = current.OpenAiModel;
        _openAiMonthlyLimit = current.OpenAiMonthlyLimit;
        _openAiUsedCount = current.OpenAiUsedCount;

        _volcengineAccessKey = current.VolcengineAccessKey;
        _volcengineSecretKey = current.VolcengineSecretKey;
        _volcengineRegion = current.VolcengineRegion;
        _volcengineMonthlyLimit = current.VolcengineMonthlyLimit;
        _volcengineUsedCount = current.VolcengineUsedCount;

        _aliyunAccessKeyId = current.AliyunAccessKeyId;
        _aliyunAccessKeySecret = current.AliyunAccessKeySecret;
        _aliyunApiEndpoint = current.AliyunApiEndpoint;
        _aliyunMonthlyLimit = current.AliyunMonthlyLimit;
        _aliyunUsedCount = current.AliyunUsedCount;

        LoadModels();
        LoadMaxSideLens();
        LoadLongScreenshotHeights();
        LoadIdleSleepMinutes();
        LoadLogRetentionDays();
        LoadClipboardAutoBackupOptions();
        RefreshMuClipEncryptionStatus();
        _settingsService.SettingsChanged += OnExternalSettingsChanged;
        StatusMessage = HasNoModels
            ? "⚠️ 未在 models 目录下检测到任何 OCR 模型，请将 models 文件夹放入程序目录后点击刷新"
            : "⚡ 修改设置后将实时自动保存";
        _isInitializing = false;
    }

    private void OnExternalSettingsChanged(AppSettings settings)
    {
        if (_isSaving || _isInitializing || IsRecordingAnyHotkey) return;

        // 额度记账会频繁触发保存。若节点池除用量外没有任何变化，只回填数字，
        // 不重建节点对象 —— 否则用户在设置页输入到一半，焦点与光标会被整体重置。
        if (TryRefreshAiUsageOnly(settings)) return;

        ReloadSettings();
    }

    /// <summary>
    /// 外部保存若只改了各节点的用量，就地更新数字而不重载整页。
    /// 返回 false 表示确有结构性变化，需要走完整重载。
    /// </summary>
    private bool TryRefreshAiUsageOnly(AppSettings settings)
    {
        if (AiNodes.Count != settings.Ai.Profiles.Count) return false;

        for (int i = 0; i < AiNodes.Count; i++)
        {
            var vm = AiNodes[i];
            var p = settings.Ai.Profiles[i];

            if (!string.Equals(vm.Id, p.Id, StringComparison.Ordinal) ||
                !string.Equals(vm.Name, p.Name, StringComparison.Ordinal) ||
                !string.Equals(vm.BaseUrl, p.BaseUrl, StringComparison.Ordinal) ||
                !string.Equals(vm.ApiKey, p.ApiKey, StringComparison.Ordinal) ||
                !string.Equals(vm.Model, p.Model, StringComparison.Ordinal) ||
                vm.SupportsVision != p.SupportsVision ||
                vm.MonthlyTokenLimit != p.MonthlyTokenLimit)
            {
                return false;
            }
        }

        for (int i = 0; i < AiNodes.Count; i++)
        {
            AiNodes[i].UsedTokens = settings.Ai.Profiles[i].UsedTokens;
        }

        return true;
    }

    /// <summary>
    /// 物理显卡枚举要加载 Vulkan loader 并逐个查询设备，实测首次约 70~90ms。
    /// 这是启动路径上最后一个大项，因此构造期只放占位项，真正的枚举放到后台线程，
    /// 完成后再回到 UI 线程回填（此时设置页通常还没被打开，用户完全无感）。
    /// </summary>
    private void InitializeGpuDevices()
    {
        AvailableGpuDevices = [new GpuDeviceOption(-1, "自动选择 (默认 · 优先独立显卡)")];
        EnsureGpuDevicesLoaded();
    }

    /// <summary>后台枚举物理显卡并回填列表；幂等，可重复调用（首次调用才会真正枚举）。</summary>
    public void EnsureGpuDevicesLoaded()
    {
        lock (_gpuProbeLock)
        {
            if (_gpuProbeStarted) return;
            _gpuProbeStarted = true;
        }

        Task.Run(() =>
        {
            IReadOnlyList<DiscoveredGpuDevice> gpus;
            try
            {
                gpus = ShawMuOCR.OCR.PaddleOcrV6Engine.EnumerateAllGpuDevices();
            }
            catch
            {
                gpus = [];
            }

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _discoveredGpus = gpus;

                var gpuOptions = new List<GpuDeviceOption>
                {
                    new(-1, "自动选择 (默认 · 优先独立显卡)")
                };
                foreach (var g in gpus)
                {
                    gpuOptions.Add(new(g.Index, g.DisplayName));
                }
                AvailableGpuDevices = gpuOptions;
                _loggerService?.Info($"[设置] 物理显卡枚举完成（{gpus.Count} 张），显卡选择器数据已就绪");

                // 显卡列表同时决定「选择物理显卡」下拉框的可见性、可用项与后端解析文案，
                // 回填后必须逐个通知，否则设置页会停留在「只有自动选择」的初始态
                OnPropertyChanged(nameof(AvailableGpuDevices));
                OnPropertyChanged(nameof(SelectedGpuDeviceOption));
                OnPropertyChanged(nameof(HasMultipleGpus));
                OnPropertyChanged(nameof(ShowGpuDeviceSelector));
                OnPropertyChanged(nameof(AutoResolvedBackendText));
                OnPropertyChanged(nameof(AutoResolvedReasonText));
            });
        });
    }

    private void LoadIdleSleepMinutes()
    {
        AvailableIdleSleepMinutes.Clear();
        AvailableIdleSleepMinutes.Add(1);
        AvailableIdleSleepMinutes.Add(2);
        AvailableIdleSleepMinutes.Add(3);
        AvailableIdleSleepMinutes.Add(5);
        AvailableIdleSleepMinutes.Add(10);
        AvailableIdleSleepMinutes.Add(15);

        if (!AvailableIdleSleepMinutes.Contains(IdleSleepMinutes))
        {
            IdleSleepMinutes = 3;
        }
    }

    private void LoadClipboardAutoBackupOptions()
    {
        AvailableClipboardAutoBackupIntervalHours.Clear();
        AvailableClipboardAutoBackupIntervalHours.Add(6);
        AvailableClipboardAutoBackupIntervalHours.Add(12);
        AvailableClipboardAutoBackupIntervalHours.Add(24);
        AvailableClipboardAutoBackupIntervalHours.Add(72);
        AvailableClipboardAutoBackupIntervalHours.Add(168);

        if (!AvailableClipboardAutoBackupIntervalHours.Contains(ClipboardAutoBackupIntervalHours))
        {
            AvailableClipboardAutoBackupIntervalHours.Add(ClipboardAutoBackupIntervalHours);
        }

        AvailableClipboardAutoBackupKeeps.Clear();
        AvailableClipboardAutoBackupKeeps.Add(3);
        AvailableClipboardAutoBackupKeeps.Add(7);
        AvailableClipboardAutoBackupKeeps.Add(14);
        AvailableClipboardAutoBackupKeeps.Add(30);
        AvailableClipboardAutoBackupKeeps.Add(60);

        if (!AvailableClipboardAutoBackupKeeps.Contains(ClipboardAutoBackupKeep))
        {
            AvailableClipboardAutoBackupKeeps.Add(ClipboardAutoBackupKeep);
        }
    }

    private void LoadLogRetentionDays()
    {
        AvailableLogRetentionDays.Clear();
        AvailableLogRetentionDays.Add(3);
        AvailableLogRetentionDays.Add(7);
        AvailableLogRetentionDays.Add(14);
        AvailableLogRetentionDays.Add(30);
        AvailableLogRetentionDays.Add(60);

        if (!AvailableLogRetentionDays.Contains(LogRetentionDays))
        {
            AvailableLogRetentionDays.Add(LogRetentionDays);
        }
    }

    private void LoadMaxSideLens()
    {
        AvailableMaxSideLens.Clear();
        AvailableMaxSideLens.Add(960);
        AvailableMaxSideLens.Add(1024);
        AvailableMaxSideLens.Add(1280);
        AvailableMaxSideLens.Add(1600);
        AvailableMaxSideLens.Add(2000);

        if (!AvailableMaxSideLens.Contains(MaxSideLen))
        {
            MaxSideLen = 1280;
        }
    }

    /// <summary>
    /// 长截图高度档位。只给固定档位而不是让用户手填：上限直接决定内存占用
    /// （16000 × 1920 宽 ≈ 123 MB，32000 翻倍），给个滑块容易随手拉到头。
    /// </summary>
    private void LoadLongScreenshotHeights()
    {
        AvailableLongScreenshotHeights.Clear();
        AvailableLongScreenshotHeights.Add(12_000);
        AvailableLongScreenshotHeights.Add(16_000);
        AvailableLongScreenshotHeights.Add(24_000);
        AvailableLongScreenshotHeights.Add(32_000);

        if (!AvailableLongScreenshotHeights.Contains(LongScreenshotMaxHeight))
        {
            LongScreenshotMaxHeight = ShawMuOCR.Core.Capture.LongScreenshotStitcher.DefaultMaxHeight;
        }
    }

    private void LoadModels()
    {
        string previousSelection = SelectedModel;
        var models = _modelProvider.GetAvailableModels();

        bool listChanged = AvailableModels.Count != models.Count;
        if (!listChanged)
        {
            for (int i = 0; i < models.Count; i++)
            {
                if (!string.Equals(AvailableModels[i], models[i], StringComparison.OrdinalIgnoreCase))
                {
                    listChanged = true;
                    break;
                }
            }
        }

        bool wasInitializing = _isInitializing;
        _isInitializing = true;
        try
        {
            if (listChanged)
            {
                AvailableModels.Clear();
                AvailableEmbeddedModels.Clear();
                foreach (var m in models)
                {
                    AvailableModels.Add(m);
                    AvailableEmbeddedModels.Add(m);
                }
            }

            if (AvailableModels.Count > 0)
            {
                var matched = AvailableModels.FirstOrDefault(m => string.Equals(m, previousSelection, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    SelectedModel = matched;
                }
                else
                {
                    var fallback = AvailableModels.FirstOrDefault(m => m.Contains("small", StringComparison.OrdinalIgnoreCase))
                                   ?? AvailableModels[0];
                    SelectedModel = fallback;
                    // 若当前配置中的模型在磁盘上不存在，自动将实际选中的模型写入 settings.json
                    if (!string.Equals(_settingsService.Current.Model, fallback, StringComparison.OrdinalIgnoreCase))
                    {
                        var updated = _settingsService.Current.Clone();
                        updated.Model = fallback;
                        updated.EmbeddedModel = fallback;
                        _isSaving = true;
                        try
                        {
                            _settingsService.Save(updated);
                        }
                        finally
                        {
                            _isSaving = false;
                        }
                    }
                }
            }
            else
            {
                SelectedModel = string.Empty;
            }
        }
        finally
        {
            _isInitializing = wasInitializing;
        }

        OnPropertyChanged(nameof(HasNoModels));
        OnPropertyChanged(nameof(HasAvailableModels));
        OnPropertyChanged(nameof(ShowNoModelsWarning));
        OnPropertyChanged(nameof(ModelSelectionHint));
    }

    [RelayCommand]
    public void RefreshModels()
    {
        LoadModels();
        StatusMessage = HasNoModels
            ? "⚠️ 未在 models 文件夹下检测到任何可用模型，请确认模型已放入同级 models 目录"
            : $"✓ 模型列表已刷新，共加载 {AvailableModels.Count} 个可用模型 (当前生效: {SelectedModel})";
    }

    [RelayCommand]
    public void ResetAiOcrPrompt()
    {
        AiVisionPromptText = AiOcrPrompt.Default;
        StatusMessage = "✓ AI 识别提示词已恢复为默认文字识别模板";
    }

    [RelayCommand]
    public void ResetAiTranslatePrompt()
    {
        AiTranslatePromptText = AiTranslatePrompt.Default;
        StatusMessage = "✓ AI 翻译提示词已恢复为默认模板";
    }

    [RelayCommand]
    public void AddAiNode()
    {
        var node = AiNodeViewModel.CreateDefault(AiNodes.Count + 1);
        AttachNode(node);
        AiNodes.Add(node);
        SelectedAiNode = node;
        RebuildVisionNodes();
        RefreshTranslateProviderItems();
        OnPropertyChanged(nameof(HasAiNodes));
        StatusMessage = "✓ 已添加 AI 节点，填写地址、模型与密钥后即可在翻译与 OCR 中选用";
        TriggerAutoSave();
    }

    [RelayCommand]
    public void RemoveAiNode(AiNodeViewModel? node)
    {
        var target = node ?? SelectedAiNode;
        if (target == null) return;

        DetachNode(target);
        AiNodes.Remove(target);
        SelectedAiNode = AiNodes.FirstOrDefault();
        RebuildVisionNodes();
        RefreshTranslateProviderItems();
        OnPropertyChanged(nameof(HasAiNodes));
        StatusMessage = $"✓ 已删除节点「{target.Name}」";
        TriggerAutoSave();
    }

    /// <summary>
    /// 重建"支持图片输入"的节点列表。
    /// 清空集合会把 ComboBox 的 SelectedItem 置为 null（docs/agents.md 3.2 的坑），
    /// 必须先记住再恢复，否则会静默把 OCR 选择的节点写成空。
    /// </summary>
    private void RebuildVisionNodes()
    {
        var previous = SelectedOcrAiNode;

        VisionAiNodes.Clear();
        foreach (var node in AiNodes.Where(n => n.SupportsVision))
        {
            VisionAiNodes.Add(node);
        }

        SelectedOcrAiNode = previous != null && VisionAiNodes.Contains(previous)
            ? previous
            : VisionAiNodes.FirstOrDefault();

        OnPropertyChanged(nameof(HasVisionAiNodes));
    }

    /// <summary>
    /// 订阅节点的字段变更。不订阅会有两个实际故障：
    /// 1) 用户的节点默认不勾"支持图片输入"，勾上后 OCR 的可选列表仍然是空的，功能等于不可用；
    /// 2) 编辑密钥/地址/模型不会触发落盘，改完直接关窗口就丢了。
    /// </summary>
    private void AttachNode(AiNodeViewModel node) => node.PropertyChanged += OnNodePropertyChanged;

    private void DetachNode(AiNodeViewModel node) => node.PropertyChanged -= OnNodePropertyChanged;

    /// <summary>整池替换：旧节点必须退订，否则已删除的节点仍会拖住本 ViewModel 并被自动保存写回。</summary>
    private void ResetNodes(IEnumerable<AiApiProfile> profiles)
    {
        foreach (var node in AiNodes)
        {
            DetachNode(node);
        }

        AiNodes.Clear();
        foreach (var profile in profiles)
        {
            var node = new AiNodeViewModel(profile);
            AttachNode(node);
            AiNodes.Add(node);
        }

        OnPropertyChanged(nameof(HasAiNodes));
        RebuildVisionNodes();
    }

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 加载/重置期间属性是代码在写，不是用户在编辑，不能触发自动保存
        if (_isInitializing) return;

        // 用量是额度服务写进来的显示值，不该由界面回写（会与并发记账互相覆盖）
        if (e.PropertyName == nameof(AiNodeViewModel.UsedTokens)) return;

        switch (e.PropertyName)
        {
            case nameof(AiNodeViewModel.SupportsVision):
                RebuildVisionNodes();
                break;

            // 下拉框里显示的是"名称 · 模型"，两者变化都要重建翻译提供商项
            case nameof(AiNodeViewModel.Name):
            case nameof(AiNodeViewModel.Model):
                RefreshTranslateProviderItems();
                break;
        }

        TriggerAutoSave(debounce: true);
    }

    /// <summary>
    /// 重建翻译提供商列表中的 AI 节点项，并按 Id 恢复当前选择。
    /// </summary>
    private void RefreshTranslateProviderItems()
    {
        string currentId = TranslateProvider;

        for (int i = AvailableTranslateProviders.Count - 1; i >= 0; i--)
        {
            if (AvailableTranslateProviders[i].Id.StartsWith(AiSettings.TranslateProviderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                AvailableTranslateProviders.RemoveAt(i);
            }
        }

        foreach (var node in AiNodes)
        {
            AvailableTranslateProviders.Add(new TranslationProviderItem(
                AiSettings.TranslateProviderPrefix + node.Id,
                node.DisplayName));
        }

        var restored = AvailableTranslateProviders.FirstOrDefault(
            p => string.Equals(p.Id, currentId, StringComparison.OrdinalIgnoreCase));

        // 当前选中的节点已被删除：退回第一个可用提供商。
        // 若不退回，设置里会留下指向已删节点的 "ai:xxx"，之后每次翻译都报「节点已被删除」，
        // 而用户在下拉框里已看不到那一项，无从改回。
        if (restored == null && AvailableTranslateProviders.Count > 0)
        {
            restored = AvailableTranslateProviders[0];
        }

        if (restored != null)
        {
            SelectedTranslateProvider = restored;
        }
    }

    [RelayCommand]
    public void OpenModelsFolder()
    {
        try
        {
            string dir = _modelProvider.BaseModelsDirectory;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开 models 目录失败: {ex.Message}";
        }
    }

    private static bool IsDisabledHotkey(string? hk) =>
        string.IsNullOrWhiteSpace(hk) || hk.Equals("无", StringComparison.OrdinalIgnoreCase) || hk.Equals("None", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void StartRecordHotkey()
    {
        _hotkeyService.IsPaused = true;
        IsRecordingCaptureImageHotkey = false;
        IsRecordingAnnotateHotkey = false;
        IsRecordingHotkey = true;
        StatusMessage = "请按下【截图 OCR】快捷键 (按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingHotkey = false;
        _hotkeyService.IsPaused = false;
        Hotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置截图 OCR 快捷键: {Hotkey}";
    }

    [RelayCommand]
    private void ClearHotkey()
    {
        IsRecordingHotkey = false;
        _hotkeyService.IsPaused = false;
        Hotkey = "无";
        StatusMessage = "截图 OCR 快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordCaptureImageHotkey()
    {
        _hotkeyService.IsPaused = true;
        IsRecordingHotkey = false;
        IsRecordingAnnotateHotkey = false;
        IsRecordingCaptureImageHotkey = true;
        StatusMessage = "请按下【截图复制】快捷键 (按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnCaptureImageHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingCaptureImageHotkey = false;
        _hotkeyService.IsPaused = false;
        CaptureImageHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置截图复制快捷键: {CaptureImageHotkey}";
    }

    [RelayCommand]
    private void ClearCaptureImageHotkey()
    {
        IsRecordingCaptureImageHotkey = false;
        _hotkeyService.IsPaused = false;
        CaptureImageHotkey = "无";
        StatusMessage = "截图复制快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordAnnotateHotkey()
    {
        _hotkeyService.IsPaused = true;
        IsRecordingHotkey = false;
        IsRecordingCaptureImageHotkey = false;
        IsRecordingAnnotateHotkey = true;
        StatusMessage = "请按下【截图标注】快捷键 (按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnAnnotateHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingAnnotateHotkey = false;
        _hotkeyService.IsPaused = false;
        AnnotateHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置截图标注快捷键: {AnnotateHotkey}";
    }

    [RelayCommand]
    private void ClearAnnotateHotkey()
    {
        IsRecordingAnnotateHotkey = false;
        _hotkeyService.IsPaused = false;
        AnnotateHotkey = "无";
        StatusMessage = "截图标注快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordQuickSaveHotkey()
    {
        _hotkeyService.IsPaused = true;
        CancelRecordingInternal();
        IsRecordingQuickSaveHotkey = true;
        StatusMessage = "请按下【截图快存】快捷键 (默认 Alt+S，按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnQuickSaveHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingQuickSaveHotkey = false;
        _hotkeyService.IsPaused = false;
        QuickSaveHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置截图快存快捷键: {QuickSaveHotkey}";
    }

    [RelayCommand]
    private void ClearQuickSaveHotkey()
    {
        IsRecordingQuickSaveHotkey = false;
        _hotkeyService.IsPaused = false;
        QuickSaveHotkey = "无";
        StatusMessage = "截图快存快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordLongScreenshotHotkey()
    {
        _hotkeyService.IsPaused = true;
        CancelRecordingInternal();
        IsRecordingLongScreenshotHotkey = true;
        StatusMessage = "请按下【长截屏】快捷键 (默认 Alt+L，按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnLongScreenshotHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingLongScreenshotHotkey = false;
        _hotkeyService.IsPaused = false;
        LongScreenshotHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置长截屏快捷键: {LongScreenshotHotkey}";
    }

    [RelayCommand]
    private void ClearLongScreenshotHotkey()
    {
        IsRecordingLongScreenshotHotkey = false;
        _hotkeyService.IsPaused = false;
        LongScreenshotHotkey = "无";
        StatusMessage = "长截屏快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordRecordingHotkey()
    {
        _hotkeyService.IsPaused = true;
        CancelRecordingInternal();
        IsRecordingRecordingHotkey = true;
        StatusMessage = "请按下【录屏桌面悬浮栏】快捷键 (默认 Alt+R，按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnRecordingHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingRecordingHotkey = false;
        _hotkeyService.IsPaused = false;
        RecordingHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置屏幕录制快捷键: {RecordingHotkey}";
    }

    [RelayCommand]
    private void ClearRecordingHotkey()
    {
        IsRecordingRecordingHotkey = false;
        _hotkeyService.IsPaused = false;
        RecordingHotkey = "无";
        StatusMessage = "屏幕录制快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordTranslateHotkey()
    {
        _hotkeyService.IsPaused = true;
        CancelRecordingInternal();
        IsRecordingTranslateHotkey = true;
        StatusMessage = "请按下【选区翻译】快捷键 (按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnTranslateHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingTranslateHotkey = false;
        _hotkeyService.IsPaused = false;
        TranslateHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置选区翻译快捷键: {TranslateHotkey}";
    }

    [RelayCommand]
    private void ClearTranslateHotkey()
    {
        IsRecordingTranslateHotkey = false;
        _hotkeyService.IsPaused = false;
        TranslateHotkey = "无";
        StatusMessage = "选区翻译快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordOcrPopupHotkey()
    {
        _hotkeyService.IsPaused = true;
        IsRecordingHotkey = false;
        IsRecordingCaptureImageHotkey = false;
        IsRecordingAnnotateHotkey = false;
        IsRecordingTranslateHotkey = false;
        IsRecordingOcrPopupHotkey = true;
        StatusMessage = "请按下【OCR 窗格】快捷键 (按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnOcrPopupHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingOcrPopupHotkey = false;
        _hotkeyService.IsPaused = false;
        OcrPopupHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置 OCR 窗格快捷键: {OcrPopupHotkey}";
    }

    [RelayCommand]
    private void ClearOcrPopupHotkey()
    {
        IsRecordingOcrPopupHotkey = false;
        _hotkeyService.IsPaused = false;
        OcrPopupHotkey = "无";
        StatusMessage = "OCR 窗格快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordQuickNoteHotkey()
    {
        _hotkeyService.IsPaused = true;
        IsRecordingHotkey = false;
        IsRecordingCaptureImageHotkey = false;
        IsRecordingAnnotateHotkey = false;
        IsRecordingTranslateHotkey = false;
        IsRecordingOcrPopupHotkey = false;
        IsRecordingQuickNoteHotkey = true;
        IsRecordingClipboardPanelHotkey = false;
        IsRecordingPhrasesPanelHotkey = false;
        StatusMessage = "请按下【随手便笺】快捷键 (默认 Alt+N，按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnQuickNoteHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingQuickNoteHotkey = false;
        _hotkeyService.IsPaused = false;
        QuickNoteHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置随手便笺快捷键: {QuickNoteHotkey}";
    }

    [RelayCommand]
    private void ClearQuickNoteHotkey()
    {
        IsRecordingQuickNoteHotkey = false;
        _hotkeyService.IsPaused = false;
        QuickNoteHotkey = "无";
        StatusMessage = "随手便笺快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordClipboardPanelHotkey()
    {
        _hotkeyService.IsPaused = true;
        IsRecordingHotkey = false;
        IsRecordingCaptureImageHotkey = false;
        IsRecordingAnnotateHotkey = false;
        IsRecordingTranslateHotkey = false;
        IsRecordingOcrPopupHotkey = false;
        IsRecordingClipboardPanelHotkey = true;
        IsRecordingPhrasesPanelHotkey = false;
        StatusMessage = "请按下【剪贴板快捷面板】快捷键 (默认 Alt+Q，按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnClipboardPanelHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingClipboardPanelHotkey = false;
        _hotkeyService.IsPaused = false;
        ClipboardPanelHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置剪贴板快捷键: {ClipboardPanelHotkey}";
    }

    [RelayCommand]
    private void ClearClipboardPanelHotkey()
    {
        IsRecordingClipboardPanelHotkey = false;
        _hotkeyService.IsPaused = false;
        ClipboardPanelHotkey = "无";
        StatusMessage = "剪贴板快捷键已清空(已禁用)";
    }

    [RelayCommand]
    private void StartRecordPhrasesPanelHotkey()
    {
        _hotkeyService.IsPaused = true;
        IsRecordingHotkey = false;
        IsRecordingCaptureImageHotkey = false;
        IsRecordingAnnotateHotkey = false;
        IsRecordingTranslateHotkey = false;
        IsRecordingOcrPopupHotkey = false;
        IsRecordingClipboardPanelHotkey = false;
        IsRecordingPhrasesPanelHotkey = true;
        StatusMessage = "请按下【常用语快捷呼出】快捷键 (默认 Alt+W，按 Backspace 清空，按 Esc 取消)...";
    }

    public void OnPhrasesPanelHotkeyRecorded(HotkeyGesture gesture)
    {
        IsRecordingPhrasesPanelHotkey = false;
        _hotkeyService.IsPaused = false;
        PhrasesPanelHotkey = gesture.ToString();
        StatusMessage = $"✓ 已设置常用语快捷键: {PhrasesPanelHotkey}";
    }

    [RelayCommand]
    private void ClearPhrasesPanelHotkey()
    {
        IsRecordingPhrasesPanelHotkey = false;
        _hotkeyService.IsPaused = false;
        PhrasesPanelHotkey = "无";
        StatusMessage = "常用语快捷键已清空(已禁用)";
    }

    [RelayCommand]
    public void ResetBaiduUsedCount()
    {
        BaiduUsedCount = 0;
        TriggerAutoSave(debounce: false);
        StatusMessage = "已重置百度翻译当月已用字符计数";
    }

    [RelayCommand]
    public void ResetGoogleUsedCount()
    {
        GoogleUsedCount = 0;
        TriggerAutoSave(debounce: false);
        StatusMessage = "已重置谷歌翻译当月已用字符计数";
    }

    [RelayCommand]
    public void ResetOpenAiUsedCount()
    {
        OpenAiUsedCount = 0;
        TriggerAutoSave(debounce: false);
        StatusMessage = "已重置 OpenAI 当月已用 Token 计数";
    }

    [RelayCommand]
    public void ResetVolcengineUsedCount()
    {
        VolcengineUsedCount = 0;
        TriggerAutoSave(debounce: false);
        StatusMessage = "已重置火山引擎翻译当月已用字符计数";
    }

    [RelayCommand]
    public void ResetAliyunUsedCount()
    {
        AliyunUsedCount = 0;
        TriggerAutoSave(debounce: false);
        StatusMessage = "已重置阿里云机器翻译当月已用字符计数";
    }

    private void CancelRecordingInternal()
    {
        IsRecordingHotkey = false;
        IsRecordingCaptureImageHotkey = false;
        IsRecordingAnnotateHotkey = false;
        IsRecordingQuickSaveHotkey = false;
        IsRecordingLongScreenshotHotkey = false;
        IsRecordingRecordingHotkey = false;
        IsRecordingTranslateHotkey = false;
        IsRecordingOcrPopupHotkey = false;
        IsRecordingQuickNoteHotkey = false;
        IsRecordingClipboardPanelHotkey = false;
        IsRecordingPhrasesPanelHotkey = false;
    }

    [RelayCommand]
    public void CancelRecording()
    {
        CancelRecordingInternal();
        _hotkeyService.IsPaused = false;
        StatusMessage = "已取消快捷键录制";
    }

    [RelayCommand]
    public async Task BrowseExternalModelPathAsync()
    {
        if (RequestPickModelFolder != null)
        {
            var folder = await RequestPickModelFolder();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                ExternalModelPath = folder;
                StatusMessage = $"已选择模型目录: {folder}";
            }
        }
    }

    [RelayCommand]
    public async Task TestExternalApiAsync()
    {
        if (string.IsNullOrWhiteSpace(ExternalApiUrl))
        {
            StatusMessage = "请输入有效的 Web API 接口地址！";
            return;
        }

        try
        {
            StatusMessage = "正在测试连接外部接口...";
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync(ExternalApiUrl);
            StatusMessage = $"接口响应成功 (HTTP {(int)response.StatusCode})";
        }
        catch (Exception ex)
        {
            StatusMessage = $"连接失败: {ex.Message}";
        }
    }

    public void FlushAutoSave()
    {
        if (_autoSaveCts != null)
        {
            _autoSaveCts.Cancel();
            _autoSaveCts.Dispose();
            _autoSaveCts = null;
            SaveInternal(isAutoSave: true);
        }
    }

    private void TriggerAutoSave(bool debounce = false)
    {
        if (_isInitializing || IsRecordingAnyHotkey) return;

        if (debounce)
        {
            _autoSaveCts?.Cancel();
            _autoSaveCts?.Dispose();
            _autoSaveCts = new CancellationTokenSource();
            var token = _autoSaveCts.Token;

            _ = Task.Delay(400, token).ContinueWith(t =>
            {
                if (!t.IsCanceled)
                {
                    try
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (!_isInitializing && !IsRecordingAnyHotkey)
                            {
                                SaveInternal(isAutoSave: true);
                            }
                        });
                    }
                    catch
                    {
                        if (!_isInitializing && !IsRecordingAnyHotkey)
                        {
                            SaveInternal(isAutoSave: true);
                        }
                    }
                }
            }, TaskScheduler.Default);
        }
        else
        {
            SaveInternal(isAutoSave: true);
        }
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (_isInitializing || IsRecordingAnyHotkey) return;

        switch (e.PropertyName)
        {
            // 即时自动保存：开关项、下拉项、快捷键
            case nameof(AutoCopy):
            case nameof(AutoCopyTableAsCells):
            case nameof(SilentMode):
            case nameof(SilentStartup):
            case nameof(ShowOcrNotification):
            case nameof(ShowCaptureImageNotification):
            case nameof(ShowWindowAfterOcr):
            case nameof(StartWithWindows):
            case nameof(CenterScreenshotAnnotationWindow):
            case nameof(ScreenshotAnnotationMode):
            case nameof(AnnotationToolbarTheme):
            case nameof(ScanExternalModels):
            case nameof(OcrBackend):
            case nameof(SelectedGpuIndex):
            case nameof(EnableAngleDetection):
            case nameof(TextLayoutMode):
            case nameof(MaxSideLen):
            case nameof(LongScreenshotMaxHeight):
            case nameof(EnableIdleSleep):
            case nameof(IdleSleepMinutes):
            case nameof(EnableLogging):
            case nameof(EnableLogAutoClean):
            case nameof(LogRetentionDays):
            case nameof(EnableTextClean):
            case nameof(TextCleanMode):
            case nameof(TextCleanChinese):
            case nameof(TextCleanEnglish):
            case nameof(TextCleanNumber):
            case nameof(TextCleanSpace):
            case nameof(TextCleanFullWidthPunctuation):
            case nameof(TextCleanHalfWidthPunctuation):
            case nameof(TextCleanLineBreak):
            case nameof(TextCleanTab):
                UpdateTextCleanPreview();
                TriggerAutoSave(debounce: false);
                break;

            case nameof(CleanPreviewInput):
                UpdateTextCleanPreview();
                break;
            case nameof(SelectedExternalModelTypeDisplay):
            case nameof(UseAiApiOcr):
            case nameof(TranslateProvider):
            case nameof(SelectedTranslateProvider):
            case nameof(SelectedTranslateSourceLang):
            case nameof(SelectedTranslateTargetLang):
            case nameof(Hotkey):
            case nameof(CaptureImageHotkey):
            case nameof(AnnotateHotkey):
            case nameof(QuickSaveHotkey):
            case nameof(LongScreenshotHotkey):
            case nameof(RecordingHotkey):
            case nameof(TranslateHotkey):
            case nameof(OcrPopupHotkey):
            case nameof(EnableClipboard):
            case nameof(ClipboardPanelHotkey):
            case nameof(PhrasesPanelHotkey):
            case nameof(ClipboardPanelBackground):
            case nameof(EnableClipboardAutoBackup):
            case nameof(ClipboardAutoBackupKeep):
            case nameof(ClipboardAutoBackupIntervalHours):
                TriggerAutoSave(debounce: false);
                break;

            case nameof(SelectedModel):
                if (string.IsNullOrWhiteSpace(SelectedModel))
                {
                    if (AvailableModels.Count > 0)
                    {
                        var currentSaved = _settingsService.Current.Model;
                        SelectedModel = AvailableModels.FirstOrDefault(m => string.Equals(m, currentSaved, StringComparison.OrdinalIgnoreCase))
                                        ?? AvailableModels[0];
                    }
                    return;
                }
                TriggerAutoSave(debounce: false);
                break;

            // 防抖自动保存：文本输入项
            case nameof(BaiduAppId):
            case nameof(BaiduSecretKey):
            case nameof(BaiduApiKey):
            case nameof(BaiduMonthlyLimit):
            case nameof(GoogleApiKey):
            case nameof(GoogleMonthlyLimit):
            case nameof(OpenAiApiEndpoint):
            case nameof(OpenAiApiKey):
            case nameof(OpenAiModel):
            case nameof(OpenAiMonthlyLimit):
            case nameof(VolcengineAccessKey):
            case nameof(VolcengineSecretKey):
            case nameof(VolcengineRegion):
            case nameof(VolcengineMonthlyLimit):
            case nameof(AliyunAccessKeyId):
            case nameof(AliyunAccessKeySecret):
            case nameof(AliyunApiEndpoint):
            case nameof(AliyunMonthlyLimit):
            case nameof(ExternalModelPath):
            case nameof(ExternalApiUrl):
            case nameof(AiVisionPromptText):
            case nameof(AiTranslatePromptText):
            case nameof(SelectedOcrAiNode):
                TriggerAutoSave(debounce: true);
                break;

            // 节点编辑是即时动作，直接落盘
            case nameof(SelectedAiNode):
                TriggerAutoSave(debounce: false);
                break;
        }
    }

    private bool SaveInternal(bool isAutoSave)
    {
        if (_isInitializing) return false;

        _hotkeyService.IsPaused = false;

        // 1. 快捷键冲突互斥检查
        var activeHotkeys = new List<(string Name, string Value)>();
        if (!IsDisabledHotkey(Hotkey)) activeHotkeys.Add(("截图 OCR", Hotkey));
        if (!IsDisabledHotkey(CaptureImageHotkey)) activeHotkeys.Add(("截图复制", CaptureImageHotkey));
        if (!IsDisabledHotkey(AnnotateHotkey)) activeHotkeys.Add(("截图标注", AnnotateHotkey));
        if (!IsDisabledHotkey(QuickSaveHotkey)) activeHotkeys.Add(("截图快存", QuickSaveHotkey));
        if (!IsDisabledHotkey(LongScreenshotHotkey)) activeHotkeys.Add(("长截屏", LongScreenshotHotkey));
        if (!IsDisabledHotkey(RecordingHotkey)) activeHotkeys.Add(("屏幕录制", RecordingHotkey));
        if (!IsDisabledHotkey(TranslateHotkey)) activeHotkeys.Add(("选区翻译", TranslateHotkey));
        if (!IsDisabledHotkey(OcrPopupHotkey)) activeHotkeys.Add(("OCR 窗格", OcrPopupHotkey));
        if (!IsDisabledHotkey(QuickNoteHotkey)) activeHotkeys.Add(("随手便笺", QuickNoteHotkey));
        if (EnableClipboard)
        {
            if (!IsDisabledHotkey(ClipboardPanelHotkey)) activeHotkeys.Add(("剪贴板面板", ClipboardPanelHotkey));
            if (!IsDisabledHotkey(PhrasesPanelHotkey)) activeHotkeys.Add(("常用语面板", PhrasesPanelHotkey));
        }

        for (int i = 0; i < activeHotkeys.Count; i++)
        {
            for (int j = i + 1; j < activeHotkeys.Count; j++)
            {
                if (string.Equals(activeHotkeys[i].Value, activeHotkeys[j].Value, StringComparison.OrdinalIgnoreCase))
                {
                    StatusMessage = $"⚠️【{activeHotkeys[i].Name}】与【{activeHotkeys[j].Name}】快捷键冲突，请重新录制！";
                    return false;
                }
            }
        }

        // 2. 格式校验
        if (!IsDisabledHotkey(Hotkey) && !HotkeyGesture.TryParse(Hotkey, out _))
        {
            StatusMessage = "⚠️ 截图 OCR 快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(CaptureImageHotkey) && !HotkeyGesture.TryParse(CaptureImageHotkey, out _))
        {
            StatusMessage = "⚠️ 截图复制快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(AnnotateHotkey) && !HotkeyGesture.TryParse(AnnotateHotkey, out _))
        {
            StatusMessage = "⚠️ 截图标注快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(QuickSaveHotkey) && !HotkeyGesture.TryParse(QuickSaveHotkey, out _))
        {
            StatusMessage = "⚠️ 截图快存快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(LongScreenshotHotkey) && !HotkeyGesture.TryParse(LongScreenshotHotkey, out _))
        {
            StatusMessage = "⚠️ 长截屏快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(RecordingHotkey) && !HotkeyGesture.TryParse(RecordingHotkey, out _))
        {
            StatusMessage = "⚠️ 屏幕录制快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(TranslateHotkey) && !HotkeyGesture.TryParse(TranslateHotkey, out _))
        {
            StatusMessage = "⚠️ 选区翻译快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(OcrPopupHotkey) && !HotkeyGesture.TryParse(OcrPopupHotkey, out _))
        {
            StatusMessage = "⚠️ OCR 窗格快捷键格式无效！";
            return false;
        }
        if (!IsDisabledHotkey(QuickNoteHotkey) && !HotkeyGesture.TryParse(QuickNoteHotkey, out _))
        {
            StatusMessage = "⚠️ 随手便笺快捷键格式无效！";
            return false;
        }
        if (EnableClipboard)
        {
            if (!IsDisabledHotkey(ClipboardPanelHotkey) && !HotkeyGesture.TryParse(ClipboardPanelHotkey, out _))
            {
                StatusMessage = "⚠️ 剪贴板快捷键格式无效！";
                return false;
            }
            if (!IsDisabledHotkey(PhrasesPanelHotkey) && !HotkeyGesture.TryParse(PhrasesPanelHotkey, out _))
            {
                StatusMessage = "⚠️ 常用语快捷键格式无效！";
                return false;
            }
        }

        // 3. 更新并持久化设置
        var current = _settingsService.Current;
        var newSettings = current.Clone();
        newSettings.Hotkey = Hotkey;
        newSettings.CaptureImageHotkey = CaptureImageHotkey;
        newSettings.AnnotateHotkey = AnnotateHotkey;
        newSettings.QuickSaveHotkey = QuickSaveHotkey;
        newSettings.LongScreenshotHotkey = LongScreenshotHotkey;
        newSettings.RecordingHotkey = RecordingHotkey;
        newSettings.TranslateHotkey = TranslateHotkey;
        newSettings.OcrPopupHotkey = OcrPopupHotkey;
        newSettings.QuickNoteHotkey = QuickNoteHotkey;
        newSettings.EnableClipboard = EnableClipboard;
        newSettings.ClipboardPanelHotkey = ClipboardPanelHotkey;
        newSettings.PhrasesPanelHotkey = PhrasesPanelHotkey;
        newSettings.ClipboardPanelBackground = ClipboardPanelBackground;
        newSettings.EnableClipboardAutoBackup = EnableClipboardAutoBackup;
        newSettings.ClipboardAutoBackupKeep = ClipboardAutoBackupKeep;
        newSettings.ClipboardAutoBackupIntervalHours = ClipboardAutoBackupIntervalHours;
        newSettings.TranslateProvider = TranslateProvider;
        newSettings.TranslateSourceLang = SelectedTranslateSourceLang?.Code ?? "auto";
        newSettings.TranslateTargetLang = SelectedTranslateTargetLang?.Code ?? "zh";
        newSettings.TranslationUsageMonth = current.TranslationUsageMonth;

        newSettings.BaiduAppId = BaiduAppId?.Trim() ?? string.Empty;
        newSettings.BaiduSecretKey = BaiduSecretKey?.Trim() ?? string.Empty;
        newSettings.BaiduApiKey = BaiduApiKey?.Trim() ?? string.Empty;
        newSettings.BaiduMonthlyLimit = BaiduMonthlyLimit;
        newSettings.BaiduUsedCount = BaiduUsedCount;

        newSettings.GoogleApiKey = GoogleApiKey?.Trim() ?? string.Empty;
        newSettings.GoogleMonthlyLimit = GoogleMonthlyLimit;
        newSettings.GoogleUsedCount = GoogleUsedCount;

        newSettings.OpenAiApiEndpoint = OpenAiApiEndpoint?.Trim() ?? "https://api.openai.com/v1/chat/completions";
        newSettings.OpenAiApiKey = OpenAiApiKey?.Trim() ?? string.Empty;
        newSettings.OpenAiModel = OpenAiModel?.Trim() ?? "gpt-4o-mini";
        newSettings.OpenAiMonthlyLimit = OpenAiMonthlyLimit;
        newSettings.OpenAiUsedCount = OpenAiUsedCount;

        newSettings.VolcengineAccessKey = VolcengineAccessKey?.Trim() ?? string.Empty;
        newSettings.VolcengineSecretKey = VolcengineSecretKey?.Trim() ?? string.Empty;
        newSettings.VolcengineRegion = VolcengineRegion?.Trim() ?? "cn-north-1";
        newSettings.VolcengineMonthlyLimit = VolcengineMonthlyLimit;
        newSettings.VolcengineUsedCount = VolcengineUsedCount;

        newSettings.AliyunAccessKeyId = AliyunAccessKeyId?.Trim() ?? string.Empty;
        newSettings.AliyunAccessKeySecret = AliyunAccessKeySecret?.Trim() ?? string.Empty;
        newSettings.AliyunApiEndpoint = AliyunApiEndpoint?.Trim() ?? "http://mt.cn-hangzhou.aliyuncs.com/api/translate/web/general";
        newSettings.AliyunMonthlyLimit = AliyunMonthlyLimit;
        newSettings.AliyunUsedCount = AliyunUsedCount;

        newSettings.AutoCopy = AutoCopy;
        newSettings.AutoCopyTableAsCells = AutoCopyTableAsCells;
        newSettings.SilentMode = SilentMode;
        newSettings.SilentStartup = SilentStartup;
        newSettings.ShowOcrNotification = ShowOcrNotification;
        newSettings.ShowCaptureImageNotification = ShowCaptureImageNotification;
        newSettings.ShowWindowAfterOcr = ShowWindowAfterOcr;
        newSettings.StartWithWindows = StartWithWindows;
        newSettings.CenterScreenshotAnnotationWindow = CenterScreenshotAnnotationWindow;
        newSettings.ScreenshotAnnotationMode = ScreenshotAnnotationMode;
        newSettings.AnnotationToolbarTheme = AnnotationToolbarTheme;
        if (!string.IsNullOrWhiteSpace(SelectedModel))
        {
            newSettings.Model = SelectedModel;
            newSettings.EmbeddedModel = SelectedModel;
        }
        newSettings.ScanExternalModels = true;
        newSettings.UseExternalModel = true;
        newSettings.ExternalModelType = SelectedExternalModelType;
        newSettings.ExternalModelPath = ExternalModelPath;
        newSettings.ExternalApiUrl = ExternalApiUrl;

        // 节点池整体回写：列表中每个节点都要落盘，删除的节点自然消失。
        // 用量除外 —— 它由 IAiQuotaService 记账并即时落盘，本页持有的是加载时的快照，
        // 直接回写会把期间翻译/OCR 产生的用量覆盖掉（设置页开着时必现）。
        newSettings.Ai.Profiles = AiNodes.Select(n =>
        {
            var profile = n.ToProfile();
            profile.UsedTokens = current.Ai.Find(profile.Id)?.UsedTokens ?? profile.UsedTokens;
            return profile;
        }).ToList();
        newSettings.Ocr.AiProfileId = SelectedOcrAiNode?.Id ?? string.Empty;
        newSettings.Ocr.AiVisionPrompt = string.IsNullOrWhiteSpace(AiVisionPromptText)
            ? AiOcrPrompt.Default
            : AiVisionPromptText;
        newSettings.Translation.AiTranslatePromptText = string.IsNullOrWhiteSpace(AiTranslatePromptText)
            ? AiTranslatePrompt.Default
            : AiTranslatePromptText;
        newSettings.OcrBackend = NormalizeBackendValue(OcrBackend);
        newSettings.SelectedGpuIndex = SelectedGpuIndex;
        newSettings.EnableAngleDetection = EnableAngleDetection;
        newSettings.Ocr.TextLayoutMode = string.IsNullOrWhiteSpace(TextLayoutMode)
            ? OcrTextLayoutModes.DefaultKey
            : TextLayoutMode;
        newSettings.MaxSideLen = MaxSideLen;
        newSettings.LongScreenshotMaxHeight = LongScreenshotMaxHeight;
        newSettings.EnableIdleSleep = EnableIdleSleep;
        newSettings.IdleSleepMinutes = IdleSleepMinutes;
        newSettings.EnableLogging = EnableLogging;
        newSettings.EnableLogAutoClean = EnableLogAutoClean;
        newSettings.LogRetentionDays = LogRetentionDays;

        newSettings.Ocr.TextClean.Enabled = EnableTextClean;
        newSettings.Ocr.TextClean.Mode = TextCleanMode;
        newSettings.Ocr.TextClean.Chinese = TextCleanChinese;
        newSettings.Ocr.TextClean.English = TextCleanEnglish;
        newSettings.Ocr.TextClean.Number = TextCleanNumber;
        newSettings.Ocr.TextClean.Space = TextCleanSpace;
        newSettings.Ocr.TextClean.FullWidthPunctuation = TextCleanFullWidthPunctuation;
        newSettings.Ocr.TextClean.HalfWidthPunctuation = TextCleanHalfWidthPunctuation;
        newSettings.Ocr.TextClean.LineBreak = TextCleanLineBreak;
        newSettings.Ocr.TextClean.Tab = TextCleanTab;

        _isSaving = true;
        try
        {
            _settingsService.Save(newSettings);
        }
        finally
        {
            _isSaving = false;
        }
        _startupService.SetEnabled(StartWithWindows);
        _muClipService?.UpdateAutoBackupSettings(EnableClipboardAutoBackup, ClipboardAutoBackupKeep, ClipboardAutoBackupIntervalHours);

        StatusMessage = isAutoSave ? "✓ 设置已自动保存" : "✓ 设置已保存";
        return true;
    }

    [RelayCommand]
    private void Save()
    {
        _autoSaveCts?.Cancel();
        _autoSaveCts?.Dispose();
        _autoSaveCts = null;
        SaveInternal(isAutoSave: false);
    }

    [RelayCommand]
    private void Cancel()
    {
        _hotkeyService.IsPaused = false;
        _autoSaveCts?.Cancel();
        _autoSaveCts?.Dispose();
        _autoSaveCts = null;
        ReloadSettings();
        StatusMessage = "已还原为已保存设置";
        RequestClose?.Invoke();
    }

    [RelayCommand]
    public void ShowResetConfirmDialog()
    {
        ResetClearApiCredentials = false;
        IsResetConfirmOpen = true;
    }

    [RelayCommand]
    public void CancelResetConfirmDialog()
    {
        IsResetConfirmOpen = false;
    }

    [RelayCommand]
    public void ConfirmResetDefaults()
    {
        IsResetConfirmOpen = false;
        ExecuteResetDefaults(ResetClearApiCredentials);
    }

    public void ExecuteResetDefaults(bool clearApi)
    {
        _autoSaveCts?.Cancel();
        _autoSaveCts?.Dispose();
        _autoSaveCts = null;

        var defaultSettings = new AppSettings();

        if (!clearApi)
        {
            var cur = _settingsService.Current;
            defaultSettings.BaiduAppId = cur.BaiduAppId;
            defaultSettings.BaiduSecretKey = cur.BaiduSecretKey;
            defaultSettings.BaiduApiKey = cur.BaiduApiKey;
            defaultSettings.BaiduMonthlyLimit = cur.BaiduMonthlyLimit;
            defaultSettings.BaiduUsedCount = cur.BaiduUsedCount;

            defaultSettings.GoogleApiKey = cur.GoogleApiKey;
            defaultSettings.GoogleMonthlyLimit = cur.GoogleMonthlyLimit;
            defaultSettings.GoogleUsedCount = cur.GoogleUsedCount;

            defaultSettings.OpenAiApiEndpoint = cur.OpenAiApiEndpoint;
            defaultSettings.OpenAiApiKey = cur.OpenAiApiKey;
            defaultSettings.OpenAiModel = cur.OpenAiModel;
            defaultSettings.OpenAiMonthlyLimit = cur.OpenAiMonthlyLimit;
            defaultSettings.OpenAiUsedCount = cur.OpenAiUsedCount;

            defaultSettings.VolcengineAccessKey = cur.VolcengineAccessKey;
            defaultSettings.VolcengineSecretKey = cur.VolcengineSecretKey;
            defaultSettings.VolcengineRegion = cur.VolcengineRegion;
            defaultSettings.VolcengineMonthlyLimit = cur.VolcengineMonthlyLimit;
            defaultSettings.VolcengineUsedCount = cur.VolcengineUsedCount;

            defaultSettings.AliyunAccessKeyId = cur.AliyunAccessKeyId;
            defaultSettings.AliyunAccessKeySecret = cur.AliyunAccessKeySecret;
            defaultSettings.AliyunApiEndpoint = cur.AliyunApiEndpoint;
            defaultSettings.AliyunMonthlyLimit = cur.AliyunMonthlyLimit;
            defaultSettings.AliyunUsedCount = cur.AliyunUsedCount;

            defaultSettings.TranslationUsageMonth = cur.TranslationUsageMonth;
        }

        _settingsService.Save(defaultSettings);
        ReloadSettings();

        StatusMessage = clearApi
            ? "✓ 已完全恢复为出厂默认设置 (含 API 清除)"
            : "✓ 已恢复默认设置 (已保留 API 密钥)";
    }

    private void ReloadSettings()
    {
        _isInitializing = true;
        try
        {
            var current = _settingsService.Current;
            Hotkey = current.Hotkey;
            CaptureImageHotkey = current.CaptureImageHotkey;
            AnnotateHotkey = current.AnnotateHotkey;
            QuickSaveHotkey = current.QuickSaveHotkey;
            LongScreenshotHotkey = current.LongScreenshotHotkey;
            RecordingHotkey = current.RecordingHotkey;
            TranslateHotkey = current.TranslateHotkey;
            OcrPopupHotkey = current.OcrPopupHotkey;
            QuickNoteHotkey = current.QuickNoteHotkey;
            EnableClipboard = current.EnableClipboard;
            ClipboardPanelHotkey = current.ClipboardPanelHotkey;
            PhrasesPanelHotkey = current.PhrasesPanelHotkey;
            ClipboardPanelBackground = current.ClipboardPanelBackground;
            EnableClipboardAutoBackup = current.EnableClipboardAutoBackup;
            ClipboardAutoBackupKeep = current.ClipboardAutoBackupKeep;
            ClipboardAutoBackupIntervalHours = current.ClipboardAutoBackupIntervalHours;
            AutoCopy = current.AutoCopy;
            AutoCopyTableAsCells = current.AutoCopyTableAsCells;
            SilentMode = current.SilentMode;
            SilentStartup = current.SilentStartup;
            ShowOcrNotification = current.ShowOcrNotification;
            ShowCaptureImageNotification = current.ShowCaptureImageNotification;
            ShowWindowAfterOcr = current.ShowWindowAfterOcr;
            StartWithWindows = _startupService.IsEnabled();
            CenterScreenshotAnnotationWindow = current.CenterScreenshotAnnotationWindow;
            ScreenshotAnnotationMode = current.ScreenshotAnnotationMode;
            AnnotationToolbarTheme = current.AnnotationToolbarTheme;
            SelectedModel = current.Model;
            ScanExternalModels = current.ScanExternalModels;
            LoadModels();
            ExternalModelPath = current.ExternalModelPath;
            ExternalApiUrl = current.ExternalApiUrl;
            SelectedExternalModelType = current.ExternalModelType;

            string keepAiNodeId = SelectedAiNode?.Id ?? string.Empty;
            ResetNodes(current.Ai.Profiles);
            AiVisionPromptText = current.Ocr.AiVisionPrompt;
            AiTranslatePromptText = current.Translation.AiTranslatePromptText;
            SelectedOcrAiNode = VisionAiNodes.FirstOrDefault(n => string.Equals(n.Id, current.Ocr.AiProfileId, StringComparison.Ordinal))
                                ?? VisionAiNodes.FirstOrDefault();
            SelectedAiNode = AiNodes.FirstOrDefault(n => string.Equals(n.Id, keepAiNodeId, StringComparison.Ordinal))
                             ?? AiNodes.FirstOrDefault();
            RefreshTranslateProviderItems();
            OcrBackend = NormalizeBackendValue(current.OcrBackend);
            SelectedGpuIndex = current.SelectedGpuIndex;
            EnableAngleDetection = current.EnableAngleDetection;
            TextLayoutMode = string.IsNullOrWhiteSpace(current.Ocr.TextLayoutMode)
                ? OcrTextLayoutModes.DefaultKey
                : current.Ocr.TextLayoutMode;
            SelectedTextLayoutOption = AvailableTextLayoutModes.FirstOrDefault(o =>
                                           string.Equals(o.Key, TextLayoutMode, StringComparison.Ordinal))
                                       ?? AvailableTextLayoutModes[0];
            MaxSideLen = current.MaxSideLen;
            LongScreenshotMaxHeight = current.LongScreenshotMaxHeight > 0
                ? current.LongScreenshotMaxHeight
                : ShawMuOCR.Core.Capture.LongScreenshotStitcher.DefaultMaxHeight;
            EnableIdleSleep = current.EnableIdleSleep;
            IdleSleepMinutes = current.IdleSleepMinutes;
            EnableLogging = current.EnableLogging;
            EnableLogAutoClean = current.EnableLogAutoClean;
            LogRetentionDays = current.LogRetentionDays > 0 ? current.LogRetentionDays : 7;

            var tc = current.Ocr.TextClean;
            EnableTextClean = tc.Enabled;
            TextCleanMode = tc.Mode;
            TextCleanChinese = tc.Chinese;
            TextCleanEnglish = tc.English;
            TextCleanNumber = tc.Number;
            TextCleanSpace = tc.Space;
            TextCleanFullWidthPunctuation = tc.FullWidthPunctuation;
            TextCleanHalfWidthPunctuation = tc.HalfWidthPunctuation;
            TextCleanLineBreak = tc.LineBreak;
            TextCleanTab = tc.Tab;
            OnPropertyChanged(nameof(IsTextCleanKeepMode));
            OnPropertyChanged(nameof(IsTextCleanRemoveMode));
            UpdateTextCleanPreview();

            TranslateProvider = current.TranslateProvider;
            SelectedTranslateSourceLang = TranslateSourceLanguages.FirstOrDefault(x => x.Code == current.TranslateSourceLang) ?? TranslateSourceLanguages[0];
            SelectedTranslateTargetLang = TranslateTargetLanguages.FirstOrDefault(x => x.Code == current.TranslateTargetLang) ?? TranslateTargetLanguages[0];

            BaiduAppId = current.BaiduAppId;
            BaiduSecretKey = current.BaiduSecretKey;
            BaiduApiKey = current.BaiduApiKey;
            BaiduMonthlyLimit = current.BaiduMonthlyLimit;
            BaiduUsedCount = current.BaiduUsedCount;

            GoogleApiKey = current.GoogleApiKey;
            GoogleMonthlyLimit = current.GoogleMonthlyLimit;
            GoogleUsedCount = current.GoogleUsedCount;

            OpenAiApiEndpoint = current.OpenAiApiEndpoint;
            OpenAiApiKey = current.OpenAiApiKey;
            OpenAiModel = current.OpenAiModel;
            OpenAiMonthlyLimit = current.OpenAiMonthlyLimit;
            OpenAiUsedCount = current.OpenAiUsedCount;

            VolcengineAccessKey = current.VolcengineAccessKey;
            VolcengineSecretKey = current.VolcengineSecretKey;
            VolcengineRegion = current.VolcengineRegion;
            VolcengineMonthlyLimit = current.VolcengineMonthlyLimit;
            VolcengineUsedCount = current.VolcengineUsedCount;

            AliyunAccessKeyId = current.AliyunAccessKeyId;
            AliyunAccessKeySecret = current.AliyunAccessKeySecret;
            AliyunApiEndpoint = current.AliyunApiEndpoint;
            AliyunMonthlyLimit = current.AliyunMonthlyLimit;
            AliyunUsedCount = current.AliyunUsedCount;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    [RelayCommand]
    private void OpenAbout()
    {
        if (_aboutVmFactory != null)
        {
            var vm = _aboutVmFactory();
            RequestOpenAbout?.Invoke(vm);
        }
    }

    [RelayCommand]
    public void OpenSettingsFolder()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开配置目录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public void OpenSettingsFile()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                _settingsService.Save(_settingsService.Current);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = SettingsFilePath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开配置文件失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public void OpenAppDataFolder()
    {
        try
        {
            if (!Directory.Exists(AppDataDirectory))
            {
                Directory.CreateDirectory(AppDataDirectory);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = AppDataDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开软件数据目录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task CopyAppDataPathAsync()
    {
        try
        {
            await WindowsClipboardService.Shared.SetTextAsync(AppDataDirectory);
            StatusMessage = "✓ 软件数据路径已复制到剪贴板";
        }
        catch
        {
            StatusMessage = "复制路径失败";
        }
    }

    [RelayCommand]
    public void OpenMuClipAutoBackupFolder()
    {
        try
        {
            if (!Directory.Exists(MuClipAutoBackupDirectory))
            {
                Directory.CreateDirectory(MuClipAutoBackupDirectory);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = MuClipAutoBackupDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开自动备份目录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public void TriggerMuClipAutoBackup()
    {
        if (_muClipService == null)
        {
            StatusMessage = "⚠️ 小沐剪贴板后台服务未运行，无法执行备份";
            return;
        }

        try
        {
            // 手动触发快照时将 intervalHours 传 0，避免因距上次快照不足时间间隔被 Rust 核心跳过
            var res = _muClipService.TriggerAutoBackup(ClipboardAutoBackupKeep, intervalHours: 0);
            if (string.IsNullOrEmpty(res.Error) && (res.Created || !string.IsNullOrEmpty(res.Path)))
            {
                string fileName = Path.GetFileName(res.Path ?? string.Empty);
                string cleanInfo = res.Pruned > 0 ? $"，并清理了 {res.Pruned} 份旧快照" : string.Empty;
                StatusMessage = $"✓ 快照已生成: {fileName}（当前保留 {res.Kept} 份{cleanInfo}）";
            }
            else if (res.Skipped)
            {
                StatusMessage = "ℹ️ 距离上次备份时间过短，本次已跳过";
            }
            else
            {
                StatusMessage = $"⚠️ 自动备份快照失败: {res.Error}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"⚠️ 执行自动备份异常: {ex.Message}";
        }
    }

    [RelayCommand]
    public void OpenMuClipDataFolder()
    {
        try
        {
            if (!Directory.Exists(MuClipDataDirectory))
            {
                Directory.CreateDirectory(MuClipDataDirectory);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = MuClipDataDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开小沐剪贴板数据目录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task CopyMuClipDataPathAsync()
    {
        try
        {
            await WindowsClipboardService.Shared.SetTextAsync(MuClipDataDirectory);
            StatusMessage = "✓ 小沐剪贴板数据路径已复制到剪贴板";
        }
        catch
        {
            StatusMessage = "复制路径失败";
        }
    }

    /// <summary>
    /// 刷新「本地库加密状态」。优先问核心（<c>PRAGMA cipher_version</c> 实测，权威），
    /// 核心未初始化时退回读库文件头 —— 两种情况都写清依据，避免界面给一个无来源的结论。
    /// </summary>
    [RelayCommand]
    public void RefreshMuClipEncryptionStatus()
    {
        bool? fromCore = null;
        try
        {
            fromCore = _muClipEncryptionProbe?.Invoke();
        }
        catch (Exception ex)
        {
            _loggerService?.Warn($"读取本地库加密状态失败: {ex.Message}");
        }

        if (fromCore.HasValue)
        {
            MuClipEncryptionStatus = fromCore.Value ? "🔒 已加密（SQLCipher）" : "⚠️ 未加密（明文存储）";
            MuClipEncryptionDetail = "由 Rust 核心实测（PRAGMA cipher_version），非按构建配置推断";
            return;
        }

        try
        {
            string dbPath = MuClipDatabasePath;
            if (!File.Exists(dbPath))
            {
                MuClipEncryptionStatus = "— 数据库尚未创建";
                MuClipEncryptionDetail = "首次启动小沐剪贴板后会在数据目录生成本地库";
                return;
            }

            // SQLite 明文库的固定魔数；被 SQLCipher 加密后首部 16 字节整体是密文，不会匹配。
            Span<byte> head = stackalloc byte[16];
            using (FileStream fs = new(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (read < head.Length)
                {
                    MuClipEncryptionStatus = "— 无法判断";
                    MuClipEncryptionDetail = $"库文件过短（{read} 字节），可能正在写入";
                    return;
                }
            }

            bool plaintext = IsPlaintextSqliteHeader(head) == true;
            MuClipEncryptionStatus = plaintext ? "⚠️ 未加密（明文存储）" : "🔒 已加密（密文库）";
            MuClipEncryptionDetail = "核心未运行，按库文件头判断（不含 SQLite 明文标识即为密文）";
        }
        catch (Exception ex)
        {
            MuClipEncryptionStatus = "— 无法判断";
            MuClipEncryptionDetail = ex.Message;
        }
    }

    /// <summary>
    /// 判断 16 字节文件头是否属于 SQLite 明文库。
    /// </summary>
    /// <returns>
    /// <c>true</c> 明文、<c>false</c> 非明文（密文或别的东西）、<c>null</c> 长度不足无法判断。
    /// </returns>
    public static bool? IsPlaintextSqliteHeader(ReadOnlySpan<byte> head)
    {
        ReadOnlySpan<byte> sqliteMagic = "SQLite format 3\0"u8;
        if (head.Length < sqliteMagic.Length) return null;
        return head[..sqliteMagic.Length].SequenceEqual(sqliteMagic);
    }

    [RelayCommand]
    public void OpenLogFolder()
    {
        try
        {
            string dir = LogDirectory;
            if (!string.IsNullOrEmpty(dir))
            {
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开日志目录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public void CleanExpiredLogs()
    {
        if (_loggerService == null)
        {
            StatusMessage = "⚠️ 未启用日志服务，无法执行清理";
            return;
        }

        try
        {
            int days = LogRetentionDays > 0 ? LogRetentionDays : 7;
            int count = _loggerService.CleanOldLogs(days);
            StatusMessage = count > 0
                ? $"✓ 已成功清理 {count} 个过期日志文件（保留 {days} 天内）"
                : $"✓ 历史日志检查完成，暂无超过 {days} 天的过期日志";
        }
        catch (Exception ex)
        {
            StatusMessage = $"清理日志失败: {ex.Message}";
        }
    }
}

public sealed record OcrBackendOption(string Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record GpuDeviceOption(int Index, string DisplayName)
{
    public override string ToString() => DisplayName;
}
