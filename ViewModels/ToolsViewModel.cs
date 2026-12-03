using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShawMuOCR.Core.Logging;
using ShawMuOCR.Core.Scheduling;
using ShawMuOCR.Core.Tools;
using ShawMuOCR.Services.Tools;

namespace ShawMuOCR.ViewModels;

public enum ToolSubPage
{
    Home,
    ImageConvert,
    PdfConvert,
    VideoCut,
    VideoMerge
}

/// <summary>
/// 文件列表中单项实体
/// </summary>
public partial class ToolFileItem : ObservableObject
{
    [ObservableProperty] private string _filePath = string.Empty;
    [ObservableProperty] private string _fileName = string.Empty;
    [ObservableProperty] private string _fileSizeText = string.Empty;
    [ObservableProperty] private string _statusText = "就绪";
    [ObservableProperty] private bool _isSuccess = true;

    /// <summary>视频首帧缩略图（拼接时间轴列表使用，异步加载）。</summary>
    [ObservableProperty] private Bitmap? _thumbnail;

    public bool HasThumbnail => Thumbnail != null;

    partial void OnThumbnailChanged(Bitmap? value) => OnPropertyChanged(nameof(HasThumbnail));

    public ToolFileItem(string path)
    {
        FilePath = path;
        FileName = Path.GetFileName(path);
        try
        {
            var fi = new FileInfo(path);
            long bytes = fi.Length;
            FileSizeText = bytes switch
            {
                >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F2} MB",
                >= 1024 => $"{bytes / 1024.0:F1} KB",
                _ => $"{bytes} B"
            };
        }
        catch
        {
            FileSizeText = "--";
        }
    }
}

/// <summary>
/// 视频切分标记点（队列中可直接编辑时间、单独移除）
/// </summary>
public partial class VideoMarkerItem : ObservableObject
{
    public VideoMarkerItem(double seconds)
    {
        TimeSeconds = seconds;
        _timeText = NativeVideoPlayer.FormatSeconds(seconds);
    }

    /// <summary>标记时间（秒）。</summary>
    public double TimeSeconds { get; private set; }

    /// <summary>界面输入框中的时间文本，提交时再解析。</summary>
    [ObservableProperty] private string _timeText;

    /// <summary>将合法时间回填到标记并规范显示文本。</summary>
    public void SetTimeSeconds(double seconds)
    {
        TimeSeconds = seconds;
        TimeText = NativeVideoPlayer.FormatSeconds(seconds);
    }
}

/// <summary>
/// 实用工具箱主视图模型
/// </summary>
public partial class ToolsViewModel : ObservableObject
{
    private readonly ILoggerService? _logger;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// 当前宿主计算机的最大 CPU 逻辑核心总数（用于绑定界面滑块 Maximum）
    /// </summary>
    public int MaxSystemCpuCores => CpuSchedulingHelper.SystemCoreCount;

    // 当前子页面：Home / ImageConvert / PdfConvert / VideoCut / VideoMerge
    [ObservableProperty] private ToolSubPage _currentSubPage = ToolSubPage.Home;

    public bool IsSubPageHome => CurrentSubPage == ToolSubPage.Home;
    public bool IsSubPageImageConvert => CurrentSubPage == ToolSubPage.ImageConvert;
    public bool IsSubPagePdfConvert => CurrentSubPage == ToolSubPage.PdfConvert;
    public bool IsSubPageVideoCut => CurrentSubPage == ToolSubPage.VideoCut;
    public bool IsSubPageVideoMerge => CurrentSubPage == ToolSubPage.VideoMerge;

    partial void OnCurrentSubPageChanged(ToolSubPage value)
    {
        OnPropertyChanged(nameof(IsSubPageHome));
        OnPropertyChanged(nameof(IsSubPageImageConvert));
        OnPropertyChanged(nameof(IsSubPagePdfConvert));
        OnPropertyChanged(nameof(IsSubPageVideoCut));
        OnPropertyChanged(nameof(IsSubPageVideoMerge));

        if (value == ToolSubPage.VideoCut || value == ToolSubPage.VideoMerge)
        {
            // 两个视频页各自有一个预览宿主，切页时把播放器迁移到当前页的宿主上
            if (value == ToolSubPage.VideoMerge
                && SelectedMergeVideoFile == null
                && MergeVideoFiles.Count > 0)
            {
                SelectedMergeVideoFile = MergeVideoFiles[0];
            }
            ActivatePreviewHost(value);
            return;
        }

        if (IsPlayerPlaying)
        {
            _videoPlayer?.Pause();
            IsPlayerPlaying = false;
        }
        StopPlayerTimer();
    }

    // ==========================================
    // 模块 1：图片转换与压缩
    // ==========================================
    public ObservableCollection<ToolFileItem> ImageFiles { get; } = new();

    [ObservableProperty] private string _selectedImageFormat = "JPG";
    public string[] AvailableImageFormats { get; } = new[] { "JPG", "PNG", "WEBP", "BMP", "ICO" };

    [ObservableProperty] private int _imageQuality = 85;
    [ObservableProperty] private int _imageScalePercent = 100;
    [ObservableProperty] private int _imageMaxWidth = 0;
    [ObservableProperty] private int _imageMaxHeight = 0;

    // 输出规则配置
    [ObservableProperty] private bool _imageOutputToSourceDir = true;
    [ObservableProperty] private string? _imageCustomOutputDir;
    [ObservableProperty] private string _imageSuffix = "";
    [ObservableProperty] private bool _imageOverwrite = false;
    [ObservableProperty] private int _imageCpuCores = CpuSchedulingHelper.DefaultConcurrency;

    [ObservableProperty] private bool _isImageConverting = false;
    [ObservableProperty] private double _imageProgress = 0.0;
    [ObservableProperty] private string _imageStatusText = "就绪，请拖入图片或点击上方添加图片";

    // ==========================================
    // 模块 2：PDF 转换与压缩
    // ==========================================
    public ObservableCollection<ToolFileItem> PdfFiles { get; } = new();

    // 0: PDF 转图片; 1: 图片转 PDF; 2: PDF 压缩; 3: PDF 分页拆分
    [ObservableProperty] private int _pdfMode = 0;

    public bool IsPdfToImageMode => PdfMode == 0;
    public bool IsImageToPdfMode => PdfMode == 1;
    public bool IsPdfCompressMode => PdfMode == 2;
    public bool IsPdfSplitMode => PdfMode == 3;
    public bool CanShowSplitInterval => PdfMode == 3;

    partial void OnPdfModeChanged(int value)
    {
        OnPropertyChanged(nameof(IsPdfToImageMode));
        OnPropertyChanged(nameof(IsImageToPdfMode));
        OnPropertyChanged(nameof(IsPdfCompressMode));
        OnPropertyChanged(nameof(IsPdfSplitMode));
        OnPropertyChanged(nameof(CanShowSplitInterval));
    }

    [ObservableProperty] private int _pdfSplitInterval = 1;

    /// <summary>PDF 任务完成后自动移除列表中已成功的文件（默认开启）</summary>
    [ObservableProperty] private bool _autoRemoveCompletedPdfFiles = true;

    public string PdfSplitIntervalSummary => PdfSplitInterval switch
    {
        <= 0 => "不拆分 (保持整份)",
        1 => "单页拆分 (每 1 页一份)",
        _ => $"每 {PdfSplitInterval} 页一份"
    };

    partial void OnPdfSplitIntervalChanged(int value)
    {
        OnPropertyChanged(nameof(PdfSplitIntervalSummary));
    }

    [ObservableProperty] private string _selectedPdfTargetFormat = "PNG";
    public string[] AvailablePdfTargetFormats { get; } = new[] { "PNG", "JPG", "WEBP" };

    [ObservableProperty] private int _pdfQuality = 90;
    [ObservableProperty] private bool _mergeImagesToSinglePdf = true;
    [ObservableProperty] private string _mergedPdfFileName = "Merged_Document.pdf";

    // 输出规则配置
    [ObservableProperty] private bool _pdfOutputToSourceDir = true;
    [ObservableProperty] private string? _pdfCustomOutputDir;
    [ObservableProperty] private string _pdfSuffix = "";
    [ObservableProperty] private bool _pdfOverwrite = false;
    [ObservableProperty] private int _pdfCpuCores = CpuSchedulingHelper.DefaultConcurrency;

    [ObservableProperty] private bool _isPdfConverting = false;
    [ObservableProperty] private double _pdfProgress = 0.0;
    [ObservableProperty] private string _pdfStatusText = "就绪，请拖入文件或点击上方添加文件";

    // 实用工具通用日志集合（在 UI 实时展示报错与执行记录）
    public ObservableCollection<string> ToolLogs { get; } = new();
    public bool HasLogs => ToolLogs.Count > 0;

    public void AddLog(string message, bool isError = false)
    {
        string time = DateTime.Now.ToString("HH:mm:ss");
        string tag = isError ? "❌ [错误]" : "ℹ️ [信息]";
        string line = $"[{time}] {tag} {message}";

        Dispatcher.UIThread.Post(() =>
        {
            ToolLogs.Add(line);
            OnPropertyChanged(nameof(HasLogs));
        });

        if (isError)
        {
            _logger?.Error(message);
        }
        else
        {
            _logger?.Info(message);
        }
    }

    [RelayCommand]
    public void ClearLogs()
    {
        ToolLogs.Clear();
        OnPropertyChanged(nameof(HasLogs));
    }

    public ToolsViewModel(ILoggerService? logger = null)
    {
        _logger = logger;
        MergeVideoFiles.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMergeVideoFiles));
            OnPropertyChanged(nameof(MergeSummaryText));
        };
    }

    // ==========================================
    // 导航与全局文件拖拽处理
    // ==========================================
    /// <summary>
    /// 处理拖拽到实用工具模块的文件（智能按当前子页面或文件类型分流，绝不跳转至 OCR 识别页）
    /// </summary>
    public void HandleDroppedFiles(IEnumerable<string> paths)
    {
        var list = paths.Where(File.Exists).ToList();
        if (list.Count == 0) return;

        switch (CurrentSubPage)
        {
            case ToolSubPage.ImageConvert:
                AddImageFiles(list);
                break;

            case ToolSubPage.PdfConvert:
                AddPdfFiles(list);
                break;

            case ToolSubPage.VideoCut:
                AddVideoFiles(list);
                break;

            case ToolSubPage.VideoMerge:
                AddMergeVideoFiles(list);
                break;

            case ToolSubPage.Home:
            default:
                bool hasVideo = list.Any(f =>
                {
                    var ext = Path.GetExtension(f);
                    return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase);
                });

                if (hasVideo)
                {
                    CurrentSubPage = ToolSubPage.VideoCut;
                    AddVideoFiles(list);
                    return;
                }

                bool hasPdf = list.Any(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
                if (hasPdf)
                {
                    CurrentSubPage = ToolSubPage.PdfConvert;
                    AddPdfFiles(list);
                    return;
                }

                CurrentSubPage = ToolSubPage.ImageConvert;
                AddImageFiles(list);
                break;
        }
    }

    [RelayCommand]
    public void OpenImageConvert() => CurrentSubPage = ToolSubPage.ImageConvert;

    [RelayCommand]
    public void OpenPdfConvert() => CurrentSubPage = ToolSubPage.PdfConvert;

    [RelayCommand]
    public void OpenVideoCut() => CurrentSubPage = ToolSubPage.VideoCut;

    [RelayCommand]
    public void OpenVideoMerge() => CurrentSubPage = ToolSubPage.VideoMerge;

    [RelayCommand]
    public void BackToHome() => CurrentSubPage = ToolSubPage.Home;

    // ==========================================
    // 图片转换操作命令
    // ==========================================
    public void AddImageFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (File.Exists(p) && !ImageFiles.Any(f => f.FilePath.Equals(p, StringComparison.OrdinalIgnoreCase)))
            {
                ImageFiles.Add(new ToolFileItem(p));
            }
        }
        ImageStatusText = $"共添加 {ImageFiles.Count} 个图片文件";
    }

    [RelayCommand]
    public void RemoveImageFile(ToolFileItem? item)
    {
        if (item != null) ImageFiles.Remove(item);
    }

    [RelayCommand]
    public void ClearImageFiles()
    {
        ImageFiles.Clear();
        ImageProgress = 0.0;
        ImageStatusText = "已清空图片列表";
    }

    [RelayCommand]
    public async Task StartImageConvertAsync()
    {
        if (ImageFiles.Count == 0 || IsImageConverting) return;

        IsImageConverting = true;
        ImageProgress = 0.0;
        ImageStatusText = "正在启动转换...";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        var options = new ImageConvertOptions
        {
            TargetFormat = SelectedImageFormat.ToLowerInvariant(),
            Quality = Math.Clamp(ImageQuality, 1, 100),
            ScalePercent = Math.Clamp(ImageScalePercent, 10, 200),
            MaxWidth = ImageMaxWidth,
            MaxHeight = ImageMaxHeight,
            OutputConfig = new ToolOutputConfig
            {
                OutputToSourceDirectory = ImageOutputToSourceDir,
                CustomOutputDir = ImageCustomOutputDir,
                Suffix = ImageSuffix,
                OverwriteExisting = ImageOverwrite,
                MaxCores = CpuSchedulingHelper.ClampCores(ImageCpuCores)
            }
        };

        var progress = new Progress<ToolTaskProgress>(p =>
        {
            ImageProgress = p.ProgressPercentage;
            ImageStatusText = p.StatusText;
            var match = ImageFiles.FirstOrDefault(f => Path.GetFileName(f.FilePath).Equals(p.CurrentFileName, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                match.StatusText = p.IsSuccess ? "✓ 完成" : $"✕ 失败: {p.ErrorMessage}";
                match.IsSuccess = p.IsSuccess;
            }
        });

        try
        {
            var files = ImageFiles.Select(f => f.FilePath).ToList();
            await ImageConversionService.ConvertBatchAsync(files, options, progress, _cts.Token);
            ImageStatusText = $"转换完成！共处理 {files.Count} 个文件";
            ImageProgress = 100.0;
        }
        catch (OperationCanceledException)
        {
            ImageStatusText = "转换已取消";
        }
        catch (Exception ex)
        {
            _logger?.Error("图片批量转换异常", ex);
            ImageStatusText = $"转换异常: {ex.Message}";
        }
        finally
        {
            IsImageConverting = false;
        }
    }

    [RelayCommand]
    public void CancelImageConvert() => _cts?.Cancel();

    // ==========================================
    // PDF 转换操作命令
    // ==========================================
    public void AddPdfFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (File.Exists(p) && !PdfFiles.Any(f => f.FilePath.Equals(p, StringComparison.OrdinalIgnoreCase)))
            {
                PdfFiles.Add(new ToolFileItem(p));
            }
        }
        PdfStatusText = $"共添加 {PdfFiles.Count} 个文件";
    }

    [RelayCommand]
    public void RemovePdfFile(ToolFileItem? item)
    {
        if (item != null) PdfFiles.Remove(item);
    }

    [RelayCommand]
    public void MovePdfFileUp(ToolFileItem? item)
    {
        if (item == null) return;
        int idx = PdfFiles.IndexOf(item);
        if (idx > 0)
        {
            PdfFiles.Move(idx, idx - 1);
        }
    }

    [RelayCommand]
    public void MovePdfFileDown(ToolFileItem? item)
    {
        if (item == null) return;
        int idx = PdfFiles.IndexOf(item);
        if (idx >= 0 && idx < PdfFiles.Count - 1)
        {
            PdfFiles.Move(idx, idx + 1);
        }
    }

    [RelayCommand]
    public void ClearPdfFiles()
    {
        PdfFiles.Clear();
        PdfProgress = 0.0;
        PdfStatusText = "已清空文件列表";
    }

    [RelayCommand]
    public async Task StartPdfConvertAsync()
    {
        if (PdfFiles.Count == 0 || IsPdfConverting) return;

        IsPdfConverting = true;
        PdfProgress = 0.0;
        PdfStatusText = "正在启动 PDF 任务...";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        var options = new PdfConvertOptions
        {
            TargetImageFormat = SelectedPdfTargetFormat.ToLowerInvariant(),
            Quality = Math.Clamp(PdfQuality, 1, 100),
            MergeImagesToSinglePdf = MergeImagesToSinglePdf,
            MergedPdfFileName = string.IsNullOrWhiteSpace(MergedPdfFileName) ? "Merged_Document.pdf" : MergedPdfFileName,
            SplitInterval = Math.Max(0, PdfSplitInterval),
            OutputConfig = new ToolOutputConfig
            {
                OutputToSourceDirectory = PdfOutputToSourceDir,
                CustomOutputDir = PdfCustomOutputDir,
                Suffix = PdfSuffix,
                OverwriteExisting = PdfOverwrite,
                MaxCores = CpuSchedulingHelper.ClampCores(PdfCpuCores)
            }
        };

        var progress = new Progress<ToolTaskProgress>(p =>
        {
            PdfProgress = p.ProgressPercentage;
            PdfStatusText = p.StatusText;
            if (!p.IsSuccess)
            {
                AddLog(p.StatusText + (string.IsNullOrEmpty(p.ErrorMessage) ? "" : $" -> {p.ErrorMessage}"), isError: true);
            }
        });

        string modeName = PdfMode switch
        {
            0 => "PDF 转图片",
            1 => "图片转 PDF",
            2 => "PDF 瘦身压缩",
            3 => "PDF 分页拆分",
            _ => "PDF 工具处理"
        };
        AddLog($"=== 开始执行 {modeName} (待处理: {PdfFiles.Count} 个文件, 并发核心: {options.OutputConfig.MaxCores}) ===");

        try
        {
            var files = PdfFiles.Select(f => f.FilePath).ToList();

            if (PdfMode == 0)
            {
                // PDF 转图片
                for (int i = 0; i < files.Count; i++)
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    var file = files[i];
                    PdfFiles[i].StatusText = "正在逐页导出...";
                    AddLog($"正在处理文件 [{i + 1}/{files.Count}]: {Path.GetFileName(file)}");
                    try
                    {
                        await PdfConversionService.ConvertPdfToImagesAsync(file, options, progress, _cts.Token);
                        PdfFiles[i].IsSuccess = true;
                        PdfFiles[i].StatusText = "✓ 导出完成";
                        AddLog($"成功: {Path.GetFileName(file)} 全部页面导出完成！");
                    }
                    catch (Exception ex)
                    {
                        PdfFiles[i].IsSuccess = false;
                        PdfFiles[i].StatusText = $"✕ 失败: {ex.Message}";
                        AddLog($"处理失败 [{Path.GetFileName(file)}]: {ex.Message}", isError: true);
                        if (ex is AggregateException agg)
                        {
                            foreach (var inner in agg.InnerExceptions)
                            {
                                AddLog($"  • {inner.Message}", isError: true);
                            }
                        }
                    }
                }
                PdfStatusText = "PDF 转图片处理完成！";
            }
            else if (PdfMode == 1)
            {
                // 图片转 PDF
                try
                {
                    await PdfConversionService.ConvertImagesToPdfAsync(files, options, progress, _cts.Token);
                    PdfStatusText = "图片转 PDF 完成！";
                    AddLog($"图片转 PDF 完成，共成功排版合成 {files.Count} 张图片！");
                }
                catch (Exception ex)
                {
                    AddLog($"图片转 PDF 失败: {ex.Message}", isError: true);
                    throw;
                }
            }
            else if (PdfMode == 2)
            {
                // PDF 压缩
                for (int i = 0; i < files.Count; i++)
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    var file = files[i];
                    PdfFiles[i].StatusText = "正在压缩...";
                    try
                    {
                        var result = await PdfConversionService.CompressPdfAsync(files[i], options, progress, _cts.Token);
                        PdfFiles[i].IsSuccess = true;
                        if (result.KeptOriginal)
                        {
                            PdfFiles[i].StatusText = $"✓ 已是最优体积 ({FormatSize(result.OutputBytes)})";
                            AddLog($"压缩未减小体积，已保留原文件: {Path.GetFileName(file)} ({FormatSize(result.SourceBytes)})");
                        }
                        else
                        {
                            PdfFiles[i].StatusText = $"✓ 压缩完成 {FormatSize(result.SourceBytes)} → {FormatSize(result.OutputBytes)}";
                            AddLog($"成功压缩: {Path.GetFileName(file)} ({FormatSize(result.SourceBytes)} → {FormatSize(result.OutputBytes)})");
                        }
                    }
                    catch (Exception ex)
                    {
                        PdfFiles[i].IsSuccess = false;
                        PdfFiles[i].StatusText = $"✕ 失败: {ex.Message}";
                        AddLog($"压缩失败 [{Path.GetFileName(file)}]: {ex.Message}", isError: true);
                    }
                }
                PdfStatusText = "PDF 压缩处理完成！";
            }
            else if (PdfMode == 3)
            {
                // PDF 分页拆分
                for (int i = 0; i < files.Count; i++)
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    var file = files[i];
                    string splitDesc = options.SplitInterval > 0 ? $"每 {options.SplitInterval} 页一份" : "不拆分";
                    PdfFiles[i].StatusText = "正在拆分...";
                    AddLog($"正在拆分 PDF [{i + 1}/{files.Count}]: {Path.GetFileName(file)} (拆分间隔: {splitDesc})");
                    try
                    {
                        var parts = await PdfConversionService.SplitPdfAsync(file, options, progress, _cts.Token);
                        PdfFiles[i].IsSuccess = true;
                        PdfFiles[i].StatusText = $"✓ 拆分完成(共 {parts.Count} 卷)";
                        AddLog($"成功拆分: {Path.GetFileName(file)} -> 共输出 {parts.Count} 份分卷 PDF！");
                    }
                    catch (Exception ex)
                    {
                        PdfFiles[i].IsSuccess = false;
                        PdfFiles[i].StatusText = $"✕ 失败: {ex.Message}";
                        AddLog($"拆分失败 [{Path.GetFileName(file)}]: {ex.Message}", isError: true);
                    }
                }
                PdfStatusText = "PDF 分页拆分处理完成！";
            }
            PdfProgress = 100.0;
            AddLog("=== PDF 处理任务结束 ===");

            // 全部任务正常结束后按开关自动移除已成功的文件，失败项保留便于重试（取消/异常时不动列表）
            if (AutoRemoveCompletedPdfFiles && PdfFiles.Count > 0)
            {
                var completedItems = PdfFiles.Where(f => f.IsSuccess).ToList();
                foreach (var item in completedItems)
                {
                    PdfFiles.Remove(item);
                }

                if (completedItems.Count > 0)
                {
                    AddLog($"已自动移除 {completedItems.Count} 个已完成文件");
                    PdfStatusText = PdfFiles.Count == 0
                        ? "任务完成，已自动移除全部已完成文件"
                        : $"任务完成，已移除 {completedItems.Count} 个已完成文件，剩余 {PdfFiles.Count} 个待处理";
                }
            }
        }
        catch (OperationCanceledException)
        {
            PdfStatusText = "操作已取消";
            AddLog("用户取消了当前操作", isError: true);
        }
        catch (Exception ex)
        {
            _logger?.Error("PDF 工具操作异常", ex);
            PdfStatusText = $"执行失败: {ex.Message}";
            AddLog($"执行异常: {ex.Message}", isError: true);
        }
        finally
        {
            IsPdfConverting = false;
        }
    }

    [RelayCommand]
    public void CancelPdfConvert() => _cts?.Cancel();

    // ==========================================
    // 模块 3：视频切分（Rust 零重编码极速秒切）
    // ==========================================
    public ObservableCollection<ToolFileItem> VideoFiles { get; } = new();

    // ==========================================
    // 模块 4：视频无损拼接（按时间轴顺序串接）
    // ==========================================
    public ObservableCollection<ToolFileItem> MergeVideoFiles { get; } = new();

    [ObservableProperty] private string _videoStartTime = "00:00:00";
    [ObservableProperty] private string _videoEndTime = "00:01:00";
    [ObservableProperty] private uint _videoFps = 30;

    // 播放器状态与硬件句柄
    private NativeVideoPlayer? _videoPlayer;
    private DispatcherTimer? _playerTimer;
    private DispatcherTimer? _videoRestoreTimer;
    private double _restoreSeekSeconds;
    private bool _restorePlayAfterSeek;
    private IntPtr _previewHwnd = IntPtr.Zero;
    private bool _isUpdatingFromTimer = false;

    [ObservableProperty] private ToolFileItem? _selectedVideoFile;

    /// <summary>视频拼接页当前选中的片段（用于上方预览）。</summary>
    [ObservableProperty] private ToolFileItem? _selectedMergeVideoFile;
    [ObservableProperty] private bool _isPlayerPlaying = false;
    [ObservableProperty] private double _playerCurrentTime = 0.0;
    [ObservableProperty] private double _playerDuration = 0.0;
    [ObservableProperty] private string _playerTimeText = "00:00:00.000 / 00:00:00.000";
    [ObservableProperty] private bool _hasLoadedVideo = false;

    // 标记模式：开启后按标记点把视频切成多段；关闭时仍按开始/结束时间单段截取
    [ObservableProperty] private bool _isMarkerMode;

    [ObservableProperty] private bool _isVideoMerging;
    [ObservableProperty] private string _videoMergeFileName = string.Empty;

    /// <summary>默认文件名是否先移除源文件名中已有的时间戳。</summary>
    [ObservableProperty] private bool _removeSourceTimestamp = true;

    private string? _autoMergeFileName;
    private readonly SemaphoreSlim _thumbnailSemaphore = new(2, 2);

    public bool HasMergeVideoFiles => MergeVideoFiles.Count > 0;

    public string MergeSummaryText => MergeVideoFiles.Count == 0
        ? "把视频拖到下方列表，或点击「添加视频」加入拼接队列"
        : $"列表共 {MergeVideoFiles.Count} 段，将按从上到下的顺序无损拼接";

    /// <summary>当前视频的切分标记（秒，按时间升序）。</summary>
    public ObservableCollection<double> VideoMarkers { get; } = new();

    /// <summary>已标记点队列（按时间升序，界面可直接编辑时间或单独移除）。</summary>
    public ObservableCollection<VideoMarkerItem> VideoMarkerItems { get; } = new();

    public bool HasVideoMarkers => VideoMarkers.Count > 0;

    public string MarkerSummaryText => VideoMarkers.Count == 0
        ? "点击时间轴可直接定位画面；添加标记后按标记点切分，0 秒与视频结尾自动作为首尾边界"
        : $"共 {VideoMarkers.Count} 个标记 → 预计输出 {VideoMarkers.Count + 1} 段视频";

    partial void OnPlayerCurrentTimeChanged(double value)
    {
        if (!_isUpdatingFromTimer && _videoPlayer != null && HasLoadedVideo)
        {
            _videoPlayer.Seek(value);
            UpdatePlayerTimeDisplay();
        }
    }

    [RelayCommand]
    public void AddVideoMarker()
    {
        if (!HasLoadedVideo || PlayerDuration <= 0)
        {
            VideoStatusText = "请先加载视频并等待时长解析完成后再添加标记";
            return;
        }

        double time = Math.Clamp(PlayerCurrentTime, 0, PlayerDuration);
        if (time <= 0.05 || time >= PlayerDuration - 0.05)
        {
            VideoStatusText = "标记不能位于视频开头或结尾（这两处已自动作为切分边界）";
            return;
        }

        if (VideoMarkers.Any(m => Math.Abs(m - time) < 0.05))
        {
            VideoStatusText = $"该时刻已有标记: {NativeVideoPlayer.FormatSeconds(time)}";
            return;
        }

        VideoMarkerItems.Add(new VideoMarkerItem(time));
        IsMarkerMode = true;
        RebuildVideoMarkers();
        VideoStatusText = $"已添加标记 {NativeVideoPlayer.FormatSeconds(time)}，共 {VideoMarkers.Count} 个";
    }

    [RelayCommand]
    public void RemoveLastVideoMarker()
    {
        if (VideoMarkerItems.Count == 0) return;

        VideoMarkerItems.RemoveAt(VideoMarkerItems.Count - 1);
        RebuildVideoMarkers();
        VideoStatusText = VideoMarkers.Count == 0
            ? "已清除全部标记"
            : $"已撤销最后一个标记，剩余 {VideoMarkers.Count} 个";
    }

    [RelayCommand]
    public void RemoveVideoMarker(VideoMarkerItem? item)
    {
        if (item == null || !VideoMarkerItems.Remove(item)) return;

        RebuildVideoMarkers();
        VideoStatusText = VideoMarkers.Count == 0
            ? "已移除全部标记"
            : $"已移除标记 {NativeVideoPlayer.FormatSeconds(item.TimeSeconds)}，剩余 {VideoMarkers.Count} 个";
    }

    /// <summary>提交队列中输入框的标记时间：解析、校验、去重后回填并重新排序。</summary>
    [RelayCommand]
    public void CommitVideoMarkerTime(VideoMarkerItem? item)
    {
        if (item == null || !VideoMarkerItems.Contains(item)) return;

        string raw = item.TimeText;
        if (!VideoCutService.TryParseTimeToMicroseconds(raw, out ulong microseconds))
        {
            item.SetTimeSeconds(item.TimeSeconds);
            VideoStatusText = $"标记时间格式无效: \"{raw}\"（示例: 00:00:10 或 10.5）";
            return;
        }

        double time = microseconds / 1_000_000.0;
        if (time <= 0.05 || (PlayerDuration > 0 && time >= PlayerDuration - 0.05))
        {
            item.SetTimeSeconds(item.TimeSeconds);
            VideoStatusText = "标记不能位于视频开头或结尾（这两处已自动作为切分边界）";
            return;
        }

        if (VideoMarkerItems.Any(m => !ReferenceEquals(m, item) && Math.Abs(m.TimeSeconds - time) < 0.05))
        {
            item.SetTimeSeconds(item.TimeSeconds);
            VideoStatusText = $"该时刻已有标记: {NativeVideoPlayer.FormatSeconds(time)}";
            return;
        }

        item.SetTimeSeconds(time);
        RebuildVideoMarkers();
        VideoStatusText = $"标记时间已更新为 {NativeVideoPlayer.FormatSeconds(time)}";
    }

    [RelayCommand]
    public void ClearVideoMarkers()
    {
        if (VideoMarkerItems.Count == 0) return;

        VideoMarkerItems.Clear();
        RebuildVideoMarkers();
        IsMarkerMode = false;
        VideoStatusText = "已清除全部标记";
    }

    /// <summary>以队列为准重建按时间升序的标记集合（供时间轴与切分逻辑使用）。</summary>
    private void RebuildVideoMarkers()
    {
        var ordered = VideoMarkerItems.OrderBy(m => m.TimeSeconds).ToList();
        if (!ordered.SequenceEqual(VideoMarkerItems))
        {
            VideoMarkerItems.Clear();
            foreach (var marker in ordered)
            {
                VideoMarkerItems.Add(marker);
            }
        }

        VideoMarkers.Clear();
        foreach (var marker in ordered)
        {
            VideoMarkers.Add(marker.TimeSeconds);
        }
        NotifyMarkerStateChanged();
    }

    private void NotifyMarkerStateChanged()
    {
        OnPropertyChanged(nameof(HasVideoMarkers));
        OnPropertyChanged(nameof(MarkerSummaryText));
    }

    // 输出规则配置
    [ObservableProperty] private bool _videoOutputToSourceDir = true;
    [ObservableProperty] private string? _videoCustomOutputDir;
    [ObservableProperty] private string _videoSuffix = "_cut";
    [ObservableProperty] private bool _videoOverwrite = false;
    [ObservableProperty] private int _videoCpuCores = CpuSchedulingHelper.DefaultConcurrency;

    /// <summary>切分/拼接成功后自动把已完成的视频从队列中移除（失败项保留便于重试）。</summary>
    [ObservableProperty] private bool _autoRemoveCompletedVideoFiles = true;

    [ObservableProperty] private bool _isVideoCutting = false;
    [ObservableProperty] private double _videoProgress = 0.0;
    [ObservableProperty] private string _videoStatusText = "就绪，请拖入 MP4/MOV 视频文件";

    // 独立浮动窗口状态与 HWND 登记（切分页与拼接页各有一个预览宿主）
    [ObservableProperty] private bool _isWindowPoppedOut = false;
    private IntPtr _mainHwnd = IntPtr.Zero;
    private IntPtr _floatingHwnd = IntPtr.Zero;
    private IntPtr _cutPreviewHwnd = IntPtr.Zero;
    private IntPtr _mergePreviewHwnd = IntPtr.Zero;

    /// <summary>当前页面应当预览的片段。</summary>
    private ToolFileItem? ActiveVideoItem =>
        CurrentSubPage == ToolSubPage.VideoMerge ? SelectedMergeVideoFile : SelectedVideoFile;

    public event Action? RequestPopOutWindow;
    public event Action? RequestPopInWindow;

    [RelayCommand]
    public void PopOutVideoWindow()
    {
        if (!HasLoadedVideo) return;
        RequestPopOutWindow?.Invoke();
    }

    [RelayCommand]
    public void PopInVideoWindow()
    {
        RequestPopInWindow?.Invoke();
    }

    public void RegisterCutPreviewHwnd(IntPtr hwnd) =>
        RegisterPreviewHwnd(hwnd, ToolSubPage.VideoCut);

    public void RegisterMergePreviewHwnd(IntPtr hwnd) =>
        RegisterPreviewHwnd(hwnd, ToolSubPage.VideoMerge);

    private void RegisterPreviewHwnd(IntPtr hwnd, ToolSubPage page)
    {
        IntPtr previous = page == ToolSubPage.VideoCut ? _cutPreviewHwnd : _mergePreviewHwnd;
        if (page == ToolSubPage.VideoCut)
        {
            _cutPreviewHwnd = hwnd;
        }
        else
        {
            _mergePreviewHwnd = hwnd;
        }

        if (IsWindowPoppedOut) return;

        if (hwnd == IntPtr.Zero)
        {
            // 只释放正在使用的宿主，隐藏页宿主销毁时不要误伤另一页的播放器
            if (_previewHwnd == previous)
            {
                AttachVideoPlayerHwnd(IntPtr.Zero);
            }
            return;
        }

        if (CurrentSubPage == page)
        {
            ActivatePreviewHost(page);
        }
    }

    /// <summary>把播放器迁移到当前页面自己的预览宿主上。</summary>
    private void ActivatePreviewHost(ToolSubPage page)
    {
        IntPtr hwnd = page switch
        {
            ToolSubPage.VideoCut => _cutPreviewHwnd,
            ToolSubPage.VideoMerge => _mergePreviewHwnd,
            _ => IntPtr.Zero
        };

        if (hwnd == IntPtr.Zero)
        {
            // 新页面宿主尚未创建，等它的 HwndCreated 回调到达后会再次激活
            return;
        }

        _mainHwnd = hwnd;
        if (IsWindowPoppedOut) return;

        if (_previewHwnd == hwnd && _videoPlayer != null)
        {
            var item = ActiveVideoItem;
            if (item != null)
            {
                if (!HasLoadedVideo)
                {
                    LoadSelectedVideo(item.FilePath, clearMarkers: false);
                }
            }
            else
            {
                ClearLoadedVideo(clearMarkers: false);
            }
            return;
        }

        AttachVideoPlayerHwnd(hwnd);
    }

    public void RegisterFloatingHwnd(IntPtr hwnd)
    {
        _floatingHwnd = hwnd;
        if (IsWindowPoppedOut && hwnd != IntPtr.Zero)
        {
            SwitchHwnd(hwnd);
        }
    }

    public void ReturnToMainHwnd()
    {
        IsWindowPoppedOut = false;
        if (_mainHwnd != IntPtr.Zero)
        {
            SwitchHwnd(_mainHwnd);
        }
        else
        {
            // 主界面宿主当前不可用（例如已切走页面）：先销毁绑定在独立窗口上的播放器，
            // 等主界面 HWND 重新注册时再按当前选中项重建，避免画面卡死在已关闭的窗口上。
            StopRestoreTimer();
            StopPlayerTimer();
            IsPlayerPlaying = false;
            _videoPlayer?.Dispose();
            _videoPlayer = null;
            _previewHwnd = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 在主窗口与独立浮动窗口之间平滑迁移视频画面并保持当前播放进度与状态
    /// </summary>
    public void SwitchHwnd(IntPtr newHwnd)
    {
        if (newHwnd == IntPtr.Zero || newHwnd == _previewHwnd) return;

        double curTime = PlayerCurrentTime;
        bool wasPlaying = IsPlayerPlaying;

        StopRestoreTimer();
        StopPlayerTimer();
        _videoPlayer?.Dispose();
        _previewHwnd = newHwnd;

        _videoPlayer = new NativeVideoPlayer();
        bool ok = _videoPlayer.Initialize(newHwnd);
        var activeItem = ActiveVideoItem;
        if (ok && activeItem != null && File.Exists(activeItem.FilePath))
        {
            _videoPlayer.Open(activeItem.FilePath);
            IsPlayerPlaying = wasPlaying;

            // Media Foundation 的 SetSource/Load 是异步的，加载完成前 Seek 会被丢弃；
            // 等时长就绪后再恢复进度，否则继续播放会从 0 开始。
            if (curTime > 0 || wasPlaying)
            {
                BeginRestorePlayback(curTime, wasPlaying);
            }
            _videoPlayer.UpdateWindow();
        }
        else
        {
            IsPlayerPlaying = false;
            if (activeItem == null)
            {
                ClearLoadedVideo(clearMarkers: false);
            }
        }
    }

    /// <summary>
    /// 等待新宿主上的播放器完成异步加载后恢复播放进度。
    /// </summary>
    private void BeginRestorePlayback(double seconds, bool playAfterSeek)
    {
        StopRestoreTimer();
        _restoreSeekSeconds = seconds;
        _restorePlayAfterSeek = playAfterSeek;

        int attempts = 0;
        int seekFailures = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _videoRestoreTimer = timer;
        timer.Tick += (s, e) =>
        {
            attempts++;
            var player = _videoPlayer;
            if (!ReferenceEquals(_videoRestoreTimer, timer) || player == null || !player.IsInitialized)
            {
                StopRestoreTimer();
                return;
            }

            // 等待 Media Foundation 解析出时长（最多约 2 秒），未就绪时 Seek 不会生效
            if (player.GetDuration() <= 0 && attempts < 50)
            {
                return;
            }

            if (_restoreSeekSeconds > 0 && !player.Seek(_restoreSeekSeconds) && ++seekFailures < 10)
            {
                return;
            }

            StopRestoreTimer();

            if (_restorePlayAfterSeek)
            {
                if (player.Play())
                {
                    IsPlayerPlaying = true;
                    StartPlayerTimer();
                }
                else
                {
                    IsPlayerPlaying = false;
                }
            }
        };
        timer.Start();
    }

    private void StopRestoreTimer()
    {
        if (_videoRestoreTimer != null)
        {
            _videoRestoreTimer.Stop();
            _videoRestoreTimer = null;
        }
    }

    public void AttachVideoPlayerHwnd(IntPtr hwnd)
    {
        StopRestoreTimer();
        _previewHwnd = hwnd;
        if (hwnd != IntPtr.Zero)
        {
            _videoPlayer?.Dispose();
            _videoPlayer = new NativeVideoPlayer();
            _videoPlayer.Initialize(hwnd);

            var item = ActiveVideoItem;
            if (item != null)
            {
                LoadSelectedVideo(item.FilePath, clearMarkers: false);
            }
            else
            {
                ClearLoadedVideo(clearMarkers: false);
            }
        }
        else
        {
            StopPlayerTimer();
            _videoPlayer?.Dispose();
            _videoPlayer = null;
        }
    }

    /// <summary>
    /// 当宿主画框大小或视口改变时通知播放器自适应刷新渲染
    /// </summary>
    public void UpdateVideoPlayerWindow()
    {
        if (_videoPlayer != null && _videoPlayer.IsInitialized)
        {
            _videoPlayer.UpdateWindow();
        }
    }

    partial void OnSelectedVideoFileChanged(ToolFileItem? value)
    {
        // 不在切分页时，切分列表的选中变化不应打断拼接页的预览
        if (CurrentSubPage != ToolSubPage.VideoCut) return;
        if (!IsWindowPoppedOut && _previewHwnd != _cutPreviewHwnd) return;

        if (value != null)
        {
            LoadSelectedVideo(value.FilePath);
        }
        else
        {
            ClearLoadedVideo();
        }
    }

    partial void OnSelectedMergeVideoFileChanged(ToolFileItem? value)
    {
        if (CurrentSubPage != ToolSubPage.VideoMerge) return;
        if (!IsWindowPoppedOut && _previewHwnd != _mergePreviewHwnd) return;

        if (value != null)
        {
            LoadSelectedVideo(value.FilePath, clearMarkers: false);
        }
        else
        {
            ClearLoadedVideo(clearMarkers: false);
        }
    }

    /// <summary>清空当前播放状态（列表项被移除/清空时调用，避免仍显示并占用已移除的视频）。</summary>
    private void ClearLoadedVideo(bool clearMarkers = true)
    {
        StopRestoreTimer();
        StopPlayerTimer();
        _videoPlayer?.Pause();
        IsPlayerPlaying = false;
        HasLoadedVideo = false;

        if (clearMarkers && VideoMarkerItems.Count > 0)
        {
            VideoMarkerItems.Clear();
            RebuildVideoMarkers();
            IsMarkerMode = false;
        }

        _isUpdatingFromTimer = true;
        try
        {
            PlayerCurrentTime = 0.0;
            PlayerDuration = 0.0;
        }
        finally
        {
            _isUpdatingFromTimer = false;
        }

        VideoStartTime = "00:00:00";
        VideoEndTime = "00:01:00";
        UpdatePlayerTimeDisplay();
    }

    private void LoadSelectedVideo(string path, bool clearMarkers = true)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        StopRestoreTimer();
        // 切换视频时清空上一份视频的标记，避免标记被误用到新视频；
        // 仅在拼接页预览时保留切分页已有的标记。
        if (clearMarkers && VideoMarkerItems.Count > 0)
        {
            VideoMarkerItems.Clear();
            RebuildVideoMarkers();
            IsMarkerMode = false;
        }
        HasLoadedVideo = true;

        if (_videoPlayer == null && _previewHwnd != IntPtr.Zero)
        {
            _videoPlayer = new NativeVideoPlayer();
            _videoPlayer.Initialize(_previewHwnd);
        }

        if (_videoPlayer != null && _videoPlayer.IsInitialized)
        {
            _videoPlayer.Open(path);
            IsPlayerPlaying = false;
            StopPlayerTimer();
            PlayerCurrentTime = 0.0;
            PlayerDuration = 0.0;
            VideoStartTime = "00:00:00.000";
            UpdatePlayerTimeDisplay();

            // 循环探测元数据与时长，直到 Media Foundation 解析出真实的 dur > 0（支持几百毫秒至几秒的短视频）
            int attempts = 0;
            DispatcherTimer? metaTimer = null;
            metaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            metaTimer.Tick += (s, e) =>
            {
                attempts++;
                if (_videoPlayer == null || !_videoPlayer.IsInitialized || attempts > 30)
                {
                    metaTimer?.Stop();
                    return;
                }

                double dur = _videoPlayer.GetDuration();
                if (dur > 0 && !double.IsNaN(dur) && !double.IsInfinity(dur))
                {
                    PlayerDuration = dur;
                    VideoEndTime = NativeVideoPlayer.FormatSeconds(dur);
                    UpdatePlayerTimeDisplay();
                    _videoPlayer.UpdateWindow();
                    metaTimer?.Stop();
                }
            };
            metaTimer.Start();
        }
    }

    [RelayCommand]
    public void TogglePlayerPlay()
    {
        if (_videoPlayer == null || !HasLoadedVideo) return;

        if (IsPlayerPlaying)
        {
            _videoPlayer.Pause();
            _restorePlayAfterSeek = false;
            IsPlayerPlaying = false;
            StopPlayerTimer();
        }
        else
        {
            // 切换宿主后的进度恢复尚未完成：等加载就绪并 Seek 后再播放，避免从 0 开始
            if (_videoRestoreTimer != null)
            {
                _restorePlayAfterSeek = true;
                IsPlayerPlaying = true;
                return;
            }

            // 如果已经在视频末尾（尤其是短视频播放完毕后），点击播放时自动 Seek(0) 循环重播
            if (PlayerDuration > 0 && (PlayerCurrentTime >= PlayerDuration - 0.05 || _videoPlayer.IsEnded()))
            {
                PlayerCurrentTime = 0.0;
                _videoPlayer.Seek(0.0);
            }

            _videoPlayer.Play();
            IsPlayerPlaying = true;
            StartPlayerTimer();
        }
    }

    [RelayCommand]
    public void SeekPlayer(double timeSec)
    {
        if (_videoPlayer == null || !HasLoadedVideo) return;
        _videoPlayer.Seek(timeSec);
        PlayerCurrentTime = timeSec;
        UpdatePlayerTimeDisplay();
    }

    [RelayCommand]
    public void SetCurrentTimeToStart()
    {
        VideoStartTime = NativeVideoPlayer.FormatSeconds(PlayerCurrentTime);
    }

    [RelayCommand]
    public void SetCurrentTimeToEnd()
    {
        VideoEndTime = NativeVideoPlayer.FormatSeconds(PlayerCurrentTime);
    }

    private void StartPlayerTimer()
    {
        StopPlayerTimer();
        // 采用 30ms 高频刷新（约 33fps），对于短视频（1~3 秒）也能流畅细腻地推进进度条
        _playerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _playerTimer.Tick += (s, e) =>
        {
            if (_videoPlayer != null && IsPlayerPlaying)
            {
                double cur = _videoPlayer.GetCurrentTime();
                double dur = _videoPlayer.GetDuration();

                if (dur > 0 && (PlayerDuration <= 0 || Math.Abs(PlayerDuration - dur) > 0.05))
                {
                    PlayerDuration = dur;
                    if (string.IsNullOrWhiteSpace(VideoEndTime) || VideoEndTime == "00:01:00")
                    {
                        VideoEndTime = NativeVideoPlayer.FormatSeconds(dur);
                    }
                }

                // 检查是否播放到了末尾（支持短视频即时停播重置）
                bool ended = _videoPlayer.IsEnded() || (PlayerDuration > 0 && cur >= PlayerDuration - 0.03);
                if (ended)
                {
                    _isUpdatingFromTimer = true;
                    try
                    {
                        PlayerCurrentTime = PlayerDuration > 0 ? PlayerDuration : cur;
                        UpdatePlayerTimeDisplay();
                    }
                    finally
                    {
                        _isUpdatingFromTimer = false;
                    }

                    IsPlayerPlaying = false;
                    StopPlayerTimer();
                    return;
                }

                _isUpdatingFromTimer = true;
                try
                {
                    PlayerCurrentTime = cur;
                    UpdatePlayerTimeDisplay();
                }
                finally
                {
                    _isUpdatingFromTimer = false;
                }
            }
        };
        _playerTimer.Start();
    }

    private void StopPlayerTimer()
    {
        if (_playerTimer != null)
        {
            _playerTimer.Stop();
            _playerTimer = null;
        }
    }

    private void UpdatePlayerTimeDisplay()
    {
        string curStr = NativeVideoPlayer.FormatSeconds(PlayerCurrentTime);
        string durStr = NativeVideoPlayer.FormatSeconds(PlayerDuration);
        PlayerTimeText = $"{curStr} / {durStr}";
    }

    public void AddVideoFiles(IEnumerable<string> paths)
    {
        var firstAdded = string.Empty;
        foreach (var p in paths)
        {
            if (File.Exists(p) && !VideoFiles.Any(f => string.Equals(f.FilePath, p, StringComparison.OrdinalIgnoreCase)))
            {
                var item = new ToolFileItem(p);
                VideoFiles.Add(item);
                if (string.IsNullOrEmpty(firstAdded)) firstAdded = p;
            }
        }
        if (VideoFiles.Count > 0)
        {
            if (SelectedVideoFile == null)
            {
                SelectedVideoFile = VideoFiles[0];
            }
            else if (!string.IsNullOrEmpty(firstAdded) && !HasLoadedVideo)
            {
                LoadSelectedVideo(firstAdded);
            }
            if (!IsVideoCutting && !IsVideoMerging)
            {
                VideoStatusText = $"已添加 {VideoFiles.Count} 个视频文件";
            }
        }
    }

    [RelayCommand]
    public void RemoveVideoFile(ToolFileItem item)
    {
        if (item == null) return;

        // 移除的正是当前播放项时先退出选中，触发播放状态清理
        if (ReferenceEquals(SelectedVideoFile, item))
        {
            SelectedVideoFile = null;
        }
        VideoFiles.Remove(item);
    }

    [RelayCommand]
    public void ClearVideoFiles()
    {
        SelectedVideoFile = null;
        VideoFiles.Clear();
        VideoStatusText = "文件列表已清空";
    }

    [RelayCommand]
    public void MoveVideoFileUp(ToolFileItem item)
    {
        if (item == null) return;
        int idx = VideoFiles.IndexOf(item);
        if (idx > 0) VideoFiles.Move(idx, idx - 1);
    }

    [RelayCommand]
    public void MoveVideoFileDown(ToolFileItem item)
    {
        if (item == null) return;
        int idx = VideoFiles.IndexOf(item);
        if (idx >= 0 && idx < VideoFiles.Count - 1) VideoFiles.Move(idx, idx + 1);
    }

    // ==========================================
    // 视频拼接列表
    // ==========================================
    public void AddMergeVideoFiles(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (var p in paths)
        {
            if (!File.Exists(p)) continue;
            if (MergeVideoFiles.Any(f => string.Equals(f.FilePath, p, StringComparison.OrdinalIgnoreCase)))
            {
                VideoStatusText = $"列表中已有该视频: {Path.GetFileName(p)}";
                continue;
            }
            var item = new ToolFileItem(p);
            MergeVideoFiles.Add(item);
            _ = LoadMergeThumbnailAsync(item);
            added++;
        }

        if (added > 0)
        {
            SelectedMergeVideoFile ??= MergeVideoFiles[0];
            RefreshAutoMergeFileName();
            VideoStatusText = $"列表已加入 {added} 段视频，共 {MergeVideoFiles.Count} 段";
        }
    }

    // 常见时间戳片段：日期 + 时间，分隔符可有可无，尾部可带毫秒（如 20251202_143000、2025-12-02_14-30-00、20251202143000）
    private static readonly Regex TimestampTokenRegex = new(
        @"\d{4}[-_.]?\d{2}[-_.]?\d{2}(?:[-_ T]?\d{2}[-_.:]?\d{2}[-_.:]?\d{2}(?:[-_.]\d{1,3})?)?",
        RegexOptions.Compiled);

    private static readonly Regex RepeatedSeparatorRegex = new(@"[_\-.\s]{2,}", RegexOptions.Compiled);

    /// <summary>
    /// 默认输出名：首段视频名（按开关决定是否先移除已有时间戳）+ 新时间戳 + merged。用户手动改过名字后不再覆盖。
    /// </summary>
    private void RefreshAutoMergeFileName()
    {
        if (MergeVideoFiles.Count == 0) return;

        if (!string.IsNullOrWhiteSpace(VideoMergeFileName)
            && !string.Equals(VideoMergeFileName, _autoMergeFileName, StringComparison.Ordinal))
        {
            return;
        }

        string sourceName = Path.GetFileNameWithoutExtension(MergeVideoFiles[0].FilePath);
        if (string.IsNullOrWhiteSpace(sourceName)) sourceName = "video";

        string baseName = sourceName;
        if (RemoveSourceTimestamp)
        {
            string stripped = StripTimestampFromName(sourceName);
            // 文件名本身只有时间戳时不移除，直接保留原名并追加新时间戳
            if (!string.IsNullOrWhiteSpace(stripped)) baseName = stripped;
        }

        _autoMergeFileName = $"{baseName}_{DateTime.Now:yyyyMMdd_HHmmss}_merged";
        VideoMergeFileName = _autoMergeFileName;
    }

    partial void OnRemoveSourceTimestampChanged(bool value)
    {
        RefreshAutoMergeFileName();
    }

    /// <summary>移除文件名中的时间戳片段，并清理残留的分隔符。</summary>
    private static string StripTimestampFromName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        string cleaned = TimestampTokenRegex.Replace(name, string.Empty);
        cleaned = RepeatedSeparatorRegex.Replace(cleaned, "_");
        return cleaned.Trim(' ', '_', '-', '.');
    }

    /// <summary>后台抽取首帧缩略图；失败时保留占位图。</summary>
    private async Task LoadMergeThumbnailAsync(ToolFileItem item)
    {
        await _thumbnailSemaphore.WaitAsync();
        try
        {
            var data = await Task.Run(
                () => VideoCutService.TryExtractFirstFramePixels(item.FilePath, 240));
            if (data == null) return;

            // 位图对象统一在 UI 线程创建，避免平台渲染接口的线程亲和问题
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!MergeVideoFiles.Contains(item)) return;

                try
                {
                    item.Thumbnail = CreateThumbnailBitmap(data);
                }
                catch
                {
                    // 缩略图只影响观感，失败保留占位图
                }
            });
        }
        catch
        {
            // 缩略图只影响观感，失败不打断拼接
        }
        finally
        {
            _thumbnailSemaphore.Release();
        }
    }

    private static WriteableBitmap CreateThumbnailBitmap(VideoThumbnailData data)
    {
        var bitmap = new WriteableBitmap(
            new PixelSize(data.Width, data.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var framebuffer = bitmap.Lock())
        {
            int rowBytes = data.Width * 4;
            var row = new byte[Math.Min(rowBytes, framebuffer.RowBytes)];
            if (row.Length <= 0)
            {
                bitmap.Dispose();
                throw new InvalidOperationException("缩略图行宽非法");
            }

            for (int y = 0; y < data.Height; y++)
            {
                Buffer.BlockCopy(data.Pixels, y * rowBytes, row, 0, row.Length);
                Marshal.Copy(
                    row,
                    0,
                    IntPtr.Add(framebuffer.Address, y * framebuffer.RowBytes),
                    row.Length);
            }
        }

        return bitmap;
    }

    [RelayCommand]
    public void RemoveMergeVideoFile(ToolFileItem? item)
    {
        if (item == null) return;

        int index = MergeVideoFiles.IndexOf(item);
        if (index < 0) return;

        bool wasSelected = ReferenceEquals(SelectedMergeVideoFile, item);
        MergeVideoFiles.RemoveAt(index);
        item.Thumbnail?.Dispose();
        item.Thumbnail = null;
        if (wasSelected)
        {
            SelectedMergeVideoFile = MergeVideoFiles.Count == 0
                ? null
                : MergeVideoFiles[Math.Min(index, MergeVideoFiles.Count - 1)];
        }
    }

    [RelayCommand]
    public void MoveMergeVideoFileUp(ToolFileItem? item)
    {
        if (item == null) return;
        int index = MergeVideoFiles.IndexOf(item);
        if (index > 0) MoveMergeVideoFile(index, index - 1);
    }

    [RelayCommand]
    public void MoveMergeVideoFileDown(ToolFileItem? item)
    {
        if (item == null) return;
        int index = MergeVideoFiles.IndexOf(item);
        if (index >= 0 && index < MergeVideoFiles.Count - 1) MoveMergeVideoFile(index, index + 1);
    }

    [RelayCommand]
    public void ClearMergeVideoFiles()
    {
        SelectedMergeVideoFile = null;
        var removed = MergeVideoFiles.ToList();
        MergeVideoFiles.Clear();
        foreach (var item in removed)
        {
            item.Thumbnail?.Dispose();
            item.Thumbnail = null;
        }
        _autoMergeFileName = null;
        VideoMergeFileName = string.Empty;
        VideoStatusText = "拼接列表已清空";
    }

    /// <summary>把拼接列表中的片段从 fromIndex 移动到 toIndex（上移/下移排序）。</summary>
    public void MoveMergeVideoFile(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= MergeVideoFiles.Count) return;
        if (toIndex < 0) toIndex = 0;
        if (toIndex >= MergeVideoFiles.Count) toIndex = MergeVideoFiles.Count - 1;
        if (fromIndex != toIndex)
        {
            MergeVideoFiles.Move(fromIndex, toIndex);
            VideoStatusText = $"已调整拼接顺序（第 {fromIndex + 1} 段 → 第 {toIndex + 1} 段）";
        }
    }

    [RelayCommand]
    public async Task StartVideoCutAsync()
    {
        var targetItem = SelectedVideoFile ?? VideoFiles.FirstOrDefault();
        if (targetItem == null || !File.Exists(targetItem.FilePath) || IsVideoCutting || IsVideoMerging)
        {
            VideoStatusText = "请先选择需要切分的视频文件";
            return;
        }

        // 标记模式：标记作为切分点，0 秒与结尾自动作为首尾边界
        IReadOnlyList<(double StartSec, double EndSec)>? markerSegments = null;
        if (IsMarkerMode)
        {
            markerSegments = VideoCutService.BuildMarkerSegments(VideoMarkers, PlayerDuration);
            if (markerSegments.Count == 0)
            {
                VideoStatusText = "标记模式：请先添加至少一个标记，并等待视频时长解析完成";
                return;
            }
        }

        IsVideoCutting = true;
        VideoProgress = 0.0;
        VideoStatusText = markerSegments != null
            ? $"正在按 {VideoMarkers.Count} 个标记切分 {markerSegments.Count} 段视频: {targetItem.FileName}..."
            : $"正在截取当前视频: {targetItem.FileName}...";
        targetItem.StatusText = "正在截取...";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        try
        {
            if (markerSegments != null)
            {
                int total = markerSegments.Count;
                int successCount = 0;
                string? firstError = null;

                for (int i = 0; i < total; i++)
                {
                    _cts.Token.ThrowIfCancellationRequested();

                    var (segStart, segEnd) = markerSegments[i];
                    VideoProgress = (double)i / total * 100.0;
                    VideoStatusText = $"正在切分第 {i + 1}/{total} 段（{NativeVideoPlayer.FormatSeconds(segStart)} → {NativeVideoPlayer.FormatSeconds(segEnd)}）...";

                    var segOptions = new VideoCutOptions
                    {
                        StartTimeText = NativeVideoPlayer.FormatSeconds(segStart),
                        EndTimeText = NativeVideoPlayer.FormatSeconds(segEnd),
                        Fps = VideoFps,
                        OutputConfig = new ToolOutputConfig
                        {
                            OutputToSourceDirectory = VideoOutputToSourceDir,
                            CustomOutputDir = VideoCustomOutputDir,
                            Suffix = $"{VideoSuffix}_{i + 1}",
                            OverwriteExisting = VideoOverwrite,
                            MaxCores = CpuSchedulingHelper.ClampCores(VideoCpuCores)
                        }
                    };

                    var segResult = await VideoCutService.CutSingleVideoAsync(targetItem.FilePath, segOptions, _cts.Token);
                    if (segResult.Success)
                    {
                        successCount++;
                    }
                    else
                    {
                        firstError ??= segResult.ErrorMessage;
                    }
                }

                VideoProgress = 100.0;
                targetItem.IsSuccess = successCount == total;
                if (successCount == total)
                {
                    targetItem.StatusText = $"成功（{total} 段）";
                    VideoStatusText = $"已按 {VideoMarkers.Count} 个标记导出 {total} 段视频（无损秒切）";
                }
                else
                {
                    targetItem.StatusText = $"部分失败（{successCount}/{total}）";
                    VideoStatusText = $"标记切分完成 {successCount}/{total} 段，失败原因: {firstError}";
                }
            }
            else
            {
                var options = new VideoCutOptions
                {
                    StartTimeText = VideoStartTime,
                    EndTimeText = VideoEndTime,
                    Fps = VideoFps,
                    OutputConfig = new ToolOutputConfig
                    {
                        OutputToSourceDirectory = VideoOutputToSourceDir,
                        CustomOutputDir = VideoCustomOutputDir,
                        Suffix = VideoSuffix,
                        OverwriteExisting = VideoOverwrite,
                        MaxCores = CpuSchedulingHelper.ClampCores(VideoCpuCores)
                    }
                };

                VideoProgress = 30.0;
                var result = await VideoCutService.CutSingleVideoAsync(targetItem.FilePath, options, _cts.Token);
                VideoProgress = 100.0;

                targetItem.IsSuccess = result.Success;
                if (result.Success)
                {
                    targetItem.StatusText = $"成功 ({result.ActualDurationUs / 1000.0 / 1000.0:F2}s)";
                    VideoStatusText = $"截取成功！已极速无损导出至: {Path.GetFileName(result.DestinationPath)}";
                }
                else
                {
                    targetItem.StatusText = $"失败: {result.ErrorMessage}";
                    VideoStatusText = $"截取失败: {result.ErrorMessage}";
                }
            }

            // 切分成功后按开关把该视频移出待切分队列（失败/取消时保留，便于重试）
            if (AutoRemoveCompletedVideoFiles && targetItem.IsSuccess && VideoFiles.Contains(targetItem))
            {
                if (ReferenceEquals(SelectedVideoFile, targetItem))
                {
                    SelectedVideoFile = null;
                }
                VideoFiles.Remove(targetItem);
                VideoStatusText += "（已自动从队列移除）";
            }
        }
        catch (OperationCanceledException)
        {
            targetItem.StatusText = "已取消";
            VideoStatusText = "切片操作已取消";
        }
        catch (Exception ex)
        {
            _logger?.Error("视频切片执行异常", ex);
            targetItem.IsSuccess = false;
            targetItem.StatusText = "异常失败";
            VideoStatusText = $"执行失败: {ex.Message}";
        }
        finally
        {
            IsVideoCutting = false;
        }
    }

    [RelayCommand]
    public void CancelVideoCut() => _cts?.Cancel();

    /// <summary>
    /// 按列表顺序无损拼接全部视频（零重编码，要求编码参数一致）。
    /// </summary>
    [RelayCommand]
    public async Task StartVideoMergeAsync()
    {
        if (IsVideoCutting || IsVideoMerging) return;

        var sources = MergeVideoFiles.Where(f => File.Exists(f.FilePath)).ToList();
        if (sources.Count < 2)
        {
            VideoStatusText = "无损拼接至少需要 2 段视频，请先把视频加入拼接列表";
            return;
        }

        // 默认文件名跟随当前第一段视频 + 时间戳；用户自定义过则保持不变
        RefreshAutoMergeFileName();

        IsVideoMerging = true;
        VideoProgress = 0.0;
        VideoStatusText = $"正在无损拼接 {sources.Count} 个视频（零重编码）...";

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        try
        {
            string? outputDir = VideoOutputToSourceDir ? null : VideoCustomOutputDir;

            var result = await VideoCutService.MergeVideosAsync(
                sources.Select(f => f.FilePath).ToList(),
                outputDir,
                VideoMergeFileName,
                VideoOverwrite,
                VideoFps,
                _cts.Token);

            VideoProgress = 100.0;

            if (result.Success)
            {
                foreach (var item in sources)
                {
                    item.IsSuccess = true;
                    item.StatusText = "已合并";
                }

                VideoStatusText =
                    $"拼接成功！{sources.Count} 段视频，时长 {result.ActualDurationUs / 1_000_000.0:F2}s → {Path.GetFileName(result.DestinationPath)}";

                if (AutoRemoveCompletedVideoFiles)
                {
                    if (SelectedMergeVideoFile != null && sources.Contains(SelectedMergeVideoFile))
                    {
                        SelectedMergeVideoFile = null;
                    }

                    foreach (var item in sources)
                    {
                        MergeVideoFiles.Remove(item);
                        item.Thumbnail?.Dispose();
                        item.Thumbnail = null;
                    }
                    VideoStatusText += "（已自动从列表移除）";
                }
            }
            else
            {
                foreach (var item in sources)
                {
                    item.IsSuccess = false;
                    item.StatusText = "拼接失败";
                }
                VideoStatusText = $"拼接失败: {result.ErrorMessage}";
            }
        }
        catch (OperationCanceledException)
        {
            VideoStatusText = "拼接操作已取消";
        }
        catch (Exception ex)
        {
            _logger?.Error("视频拼接执行异常", ex);
            VideoStatusText = $"拼接失败: {ex.Message}";
        }
        finally
        {
            IsVideoMerging = false;
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F2} MB",
        >= 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B"
    };
}
