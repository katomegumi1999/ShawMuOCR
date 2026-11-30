using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ShawMuOCR.Core.Batch;
using ShawMuOCR.Core.Export;
using ShawMuOCR.Core.Logging;
using ShawMuOCR.Core.OCR;
using ShawMuOCR.Core.Scheduling;
using ShawMuOCR.Core.Settings;
using ShawMuOCR.Core.Sorting;
using ShawMuOCR.Core.TextClean;
using ShawMuOCR.ViewModels;
using ShawMuOCR.Services.Pdf;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace ShawMuOCR.Services.Batch;

/// <summary>
/// 批量 OCR 转换调度执行器，支持纯 .NET 多核并行调度、CPU 利用率占空比限流与原生格式导出
/// </summary>
public sealed class BatchOcrProcessor
{
    private readonly IOcrEngineFactory _engineFactory;
    private readonly ISettingsService _settingsService;
    private readonly ILoggerService? _logger;
    private readonly IOcrTextSorter _textSorter;
    private CpuThrottleScheduler? _activeScheduler;

    public event Action<string>? LogProduced;

    public BatchOcrProcessor(
        IOcrEngineFactory engineFactory,
        ISettingsService settingsService,
        ILoggerService? logger = null)
    {
        _engineFactory = engineFactory ?? throw new ArgumentNullException(nameof(engineFactory));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger;

        // 复用同一个排版实现（IOcrTextSorter / OcrLayoutParser），但读批量自己的配置：
        // 扫描件整页与单张截图的排版诉求不同，因此允许两者配置不同。
        // 引擎内部的 sorter 仍绑定截图配置，所以下面所有路径都显式用本类的 _textSorter 重排。
        _textSorter = new DefaultOcrTextSorter(
            () => OcrTextLayoutModes.Parse(settingsService.Current.Batch.TextLayoutMode));
    }

    /// <summary>
    /// 批量处理运行中实时动态更新 CPU 调度配置
    /// </summary>
    public void UpdateCpuSettings(int maxCores, int cpuLimitPercent)
    {
        _activeScheduler?.UpdateSettings(maxCores, cpuLimitPercent);
    }

    private static void RunOnUI(Action action)
    {
        if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    /// <summary>
    /// 执行整个批次的处理
    /// </summary>
    public async Task ProcessBatchAsync(
        IReadOnlyList<BatchOcrItemViewModel> items,
        BatchOcrOptions options,
        Action<int, int>? progressCallback,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(options);

        int maxCores = Math.Clamp(options.MaxCores, 1, Math.Max(8, Environment.ProcessorCount));
        int cpuLimit = Math.Clamp(options.CpuLimitPercent, 10, 100);

        _logger?.Info($"开始批量 OCR 转换任务: 待处理文件数={items.Count}, 核心并发上限={maxCores}, CPU利用率上限={cpuLimit}%");

        using var enginePool = new OcrEnginePool(_engineFactory, _settingsService.Current, maxCores);
        using var scheduler = new CpuThrottleScheduler(maxCores, cpuLimit);
        _activeScheduler = scheduler;

        int completedCount = 0;
        int totalCount = items.Count;

        var tasks = items.Select(async item =>
        {
            CpuScheduleLease lease;
            try
            {
                lease = await scheduler.AcquireLeaseAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                RunOnUI(() => item.MarkCancelled());
                throw;
            }

            using (lease)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await ProcessSingleItemAsync(item, options, enginePool, lease, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    RunOnUI(() => item.MarkCancelled());
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.Error($"批量处理单项未知异常: {item.FilePath}", ex);
                    RunOnUI(() => item.MarkFailed(ex.Message, TimeSpan.Zero));
                    LogProduced?.Invoke($"✕ 异常: {item.FileName} - {ex.Message}");
                }
                finally
                {
                    Interlocked.Increment(ref completedCount);
                    progressCallback?.Invoke(completedCount, totalCount);
                }
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            foreach (var item in items)
            {
                if (item.Status is BatchItemStatus.Pending or BatchItemStatus.Processing)
                {
                    RunOnUI(() => item.MarkCancelled());
                }
            }
            throw;
        }
        finally
        {
            _activeScheduler = null;
        }

        _logger?.Info($"批量 OCR 转换任务结束: 总计 {totalCount} 项，完成 {completedCount} 项");
    }

    /// <summary>
    /// 一份文件的识别结果：<see cref="Text"/> 供 TXT/Word 使用（应用文字排版方案），
    /// <see cref="XlsxText"/> 仅在 Excel 分列模式下生成（逐行 + 制表符），为空时回退到 Text。
    /// </summary>
    private readonly record struct BatchTextResult(string Text, string? XlsxText);

    private async Task ProcessSingleItemAsync(
        BatchOcrItemViewModel item,
        BatchOcrOptions options,
        OcrEnginePool enginePool,
        CpuScheduleLease lease,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(item.FilePath))
        {
            RunOnUI(() => item.MarkFailed("文件不存在或已被移除", TimeSpan.Zero));
            LogProduced?.Invoke($"✕ 失败: {item.FileName} (文件不存在或已被移除)");
            return;
        }

        var sw = Stopwatch.StartNew();
        RunOnUI(() => item.MarkProcessing("正在读取文件..."));
        LogProduced?.Invoke($"▶ 开始处理: {item.FileName}");

        try
        {
            string ext = Path.GetExtension(item.FilePath).ToLowerInvariant();
            BatchTextResult recognized;

            if (ext == ".pdf")
            {
                recognized = await ProcessPdfFileAsync(item, options, enginePool, lease, cancellationToken);
            }
            else
            {
                recognized = await ProcessImageFileAsync(item, options, enginePool, lease, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 执行多格式文件导出
            RunOnUI(() => item.MarkProcessing("正在导出转换文件..."));
            await ExportResultFilesAsync(item, recognized, options, cancellationToken);

            sw.Stop();
            RunOnUI(() => item.MarkCompleted(recognized.Text, sw.Elapsed));
            LogProduced?.Invoke($"✓ 完成: {item.FileName} ({recognized.Text.Length} 字, {sw.Elapsed.TotalSeconds:F1}s)");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger?.Error($"文件 OCR 转换失败: {item.FilePath}", ex);
            RunOnUI(() => item.MarkFailed(ex.Message, sw.Elapsed));
            LogProduced?.Invoke($"✕ 失败: {item.FileName} - {ex.Message}");
        }
    }

    private async Task<BatchTextResult> ProcessImageFileAsync(
        BatchOcrItemViewModel item,
        BatchOcrOptions options,
        OcrEnginePool enginePool,
        CpuScheduleLease lease,
        CancellationToken cancellationToken)
    {
        var engine = enginePool.Rent();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunOnUI(() => item.MarkProcessing("正在解码图片..."));

            using var stream = File.OpenRead(item.FilePath);
            using var normalizedBitmap = ImageOrientationHelper.DecodeAndOrient(stream, options.ImageRotation);
            if (normalizedBitmap == null)
            {
                throw new InvalidDataException("图片解码失败，请确认文件格式有效");
            }

            using var ocrImage = new OcrImage(normalizedBitmap);
            RunOnUI(() => item.MarkProcessing("正在执行 OCR 识别..."));

            var ocrSw = Stopwatch.StartNew();
            var result = await engine.RecognizeAsync(ocrImage, cancellationToken);
            ocrSw.Stop();

            if (_settingsService.Current.Ocr.TextClean.Enabled)
            {
                result = OcrTextCleaner.CleanResult(result, _settingsService.Current.Ocr.TextClean);
            }

            // CPU 利用率占空比节流调节；远程 AI 引擎不占本机 CPU，跳过补偿休眠
            await lease.ThrottleAsync(engine.UsesLocalCpu ? ocrSw.ElapsedMilliseconds : 0, cancellationToken);

            if (!result.IsSuccess)
            {
                throw new InvalidOperationException(result.ErrorMessage ?? "OCR 识别未获得有效结果");
            }

            RunOnUI(() =>
            {
                item.ProcessedPages = 1;
                item.Progress = 100;
            });

            // 即使不分列也用批量自己的 sorter 重排，避免退回引擎内绑定截图配置的 Text。
            string text;
            string? xlsxText = null;
            if (result.Blocks.Count > 0)
            {
                text = _textSorter.SortAndFormat(result.Blocks, separateColumns: false);

                // Excel 分列单独格式化：制表符只进入 XLSX，不污染 TXT/Word
                if (options.SplitColumnsByBlocks && options.ExportXlsx)
                {
                    xlsxText = _textSorter.SortAndFormat(result.Blocks, separateColumns: true);
                }
            }
            else
            {
                text = result.Text ?? string.Empty;
            }

            return new BatchTextResult(text, xlsxText);
        }
        finally
        {
            enginePool.Return(engine);
        }
    }

    private async Task<BatchTextResult> ProcessPdfFileAsync(
        BatchOcrItemViewModel item,
        BatchOcrOptions options,
        OcrEnginePool enginePool,
        CpuScheduleLease lease,
        CancellationToken cancellationToken)
    {
        var engine = enginePool.Rent();
        try
        {
            var sb = new StringBuilder();
            // Excel 分列使用独立文本，避免制表符进入 TXT/Word
            bool needXlsxText = options.SplitColumnsByBlocks && options.ExportXlsx;
            StringBuilder? xlsxSb = needXlsxText ? new StringBuilder() : null;
            int maskedImageCount = 0;
            int skippedImageCount = 0;
            int undecodedImageCount = 0;

            await Task.Run(async () =>
            {
                using var document = PdfDocument.Open(item.FilePath);
                int totalPages = document.NumberOfPages;

                RunOnUI(() =>
                {
                    item.TotalPages = totalPages;
                    item.ProcessedPages = 0;
                });

                for (int pageNum = 1; pageNum <= totalPages; pageNum++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int current = pageNum;
                    RunOnUI(() =>
                    {
                        item.ProcessedPages = current;
                        item.Progress = (double)current / totalPages * 100.0;
                        item.MarkProcessing($"正在处理 (第 {current}/{totalPages} 页)...");
                    });

                    var page = document.GetPage(pageNum);
                    int pageRotation = (int)page.Rotation.Value;
                    int targetRotation = ImageOrientationHelper.ResolvePdfRotation(pageRotation, options.ImageRotation);

                    var pageText = page.Text?.Trim();
                    bool hasTextLayer = !string.IsNullOrEmpty(pageText);
                    var images = page.GetImages().ToList();

                    // 文字层优先：收集文字层在页面上的实际占位区域，
                    // 下面会把图片上这些区域抹掉，只 OCR 剩余没有文字层的部分。
                    var textLayerBoxes = hasTextLayer && options.PdfPreferTextLayer
                        ? CollectTextLayerBoxes(page)
                        : Array.Empty<PdfTextLayerMasker.Box>();

                    sb.AppendLine($"--- 第 {pageNum} 页 ---");
                    xlsxSb?.AppendLine($"--- 第 {pageNum} 页 ---");

                    if (hasTextLayer)
                    {
                        sb.AppendLine(pageText);
                        xlsxSb?.AppendLine(pageText);
                    }

                    bool anyImageDecoded = false;

                    if (images.Count > 0)
                    {
                        foreach (var img in images)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                using var rawBmp = PdfImageDecoder.Decode(img);
                                if (rawBmp == null)
                                {
                                    undecodedImageCount++;
                                    continue;
                                }
                                anyImageDecoded = true;

                                if (textLayerBoxes.Length > 0)
                                {
                                    var imageBox = GetImageBox(img);
                                    int coveredTextCount = PdfTextLayerMasker.CountBoxesInside(imageBox, textLayerBoxes);
                                    if (coveredTextCount > 0)
                                    {
                                        // 放置矩阵带旋转/镜像时无法把文字层安全映射到位图像素，整张跳过，
                                        // 宁可少识别也不让同一段文字重复输出。
                                        if (!PdfTextLayerMasker.IsAspectCompatible(imageBox, rawBmp))
                                        {
                                            skippedImageCount++;
                                            continue;
                                        }

                                        double coveredRatio = PdfTextLayerMasker.MaskCoveredRegions(rawBmp, imageBox, textLayerBoxes);
                                        maskedImageCount++;

                                        if (coveredRatio >= 0.9)
                                        {
                                            // 几乎整张图都被文字层覆盖，剩余区域没有需要识别的内容
                                            skippedImageCount++;
                                            continue;
                                        }
                                    }
                                }

                                using var orientedBmp = ImageOrientationHelper.Rotate(rawBmp, targetRotation);
                                using var ocrImg = new OcrImage(orientedBmp.Copy());
                                var ocrSw = Stopwatch.StartNew();
                                var ocrRes = await engine.RecognizeAsync(ocrImg, cancellationToken);
                                ocrSw.Stop();

                                if (_settingsService.Current.Ocr.TextClean.Enabled)
                                {
                                    ocrRes = OcrTextCleaner.CleanResult(ocrRes, _settingsService.Current.Ocr.TextClean);
                                }

                                await lease.ThrottleAsync(engine.UsesLocalCpu ? ocrSw.ElapsedMilliseconds : 0, cancellationToken);

                                if (ocrRes.IsSuccess)
                                {
                                    string pageTextFormatted = ocrRes.Blocks.Count > 0
                                        ? _textSorter.SortAndFormat(ocrRes.Blocks, separateColumns: false)
                                        : (ocrRes.Text ?? string.Empty);

                                    if (!string.IsNullOrWhiteSpace(pageTextFormatted))
                                    {
                                        sb.AppendLine(pageTextFormatted);

                                        if (xlsxSb != null)
                                        {
                                            string xlsxFormatted = ocrRes.Blocks.Count > 0
                                                ? _textSorter.SortAndFormat(ocrRes.Blocks, separateColumns: true)
                                                : (ocrRes.Text ?? string.Empty);
                                            if (!string.IsNullOrWhiteSpace(xlsxFormatted))
                                            {
                                                xlsxSb.AppendLine(xlsxFormatted);
                                            }
                                        }
                                    }
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch
                            {
                                // 单个内嵌图片解码容错，继续提取后续内容
                            }
                        }
                    }

                    // 无文字层且没有任何一张内嵌位图能解码（或压根没有内嵌图）时，整页渲染兜底
                    if (!hasTextLayer && !anyImageDecoded)
                    {
                        // 既无文字层也无内嵌位图（GIS / CAD / 排版软件导出的矢量型、文字转路径型 PDF）：
                        // 整页渲染成位图后再 OCR，否则整页都会是空白。
                        var renderedPage = PdfPageRenderer.TryRenderPage(document, pageNum, out string? renderError);
                        if (renderedPage != null)
                        {
                            using (renderedPage)
                            {
                                using var ocrImg = new OcrImage(renderedPage.Copy());
                                var ocrSw = Stopwatch.StartNew();
                                var ocrRes = await engine.RecognizeAsync(ocrImg, cancellationToken);
                                ocrSw.Stop();

                                if (_settingsService.Current.Ocr.TextClean.Enabled)
                                {
                                    ocrRes = OcrTextCleaner.CleanResult(ocrRes, _settingsService.Current.Ocr.TextClean);
                                }

                                await lease.ThrottleAsync(engine.UsesLocalCpu ? ocrSw.ElapsedMilliseconds : 0, cancellationToken);

                                if (ocrRes.IsSuccess)
                                {
                                    string renderedText = ocrRes.Blocks.Count > 0
                                        ? _textSorter.SortAndFormat(ocrRes.Blocks, separateColumns: false)
                                        : (ocrRes.Text ?? string.Empty);

                                    if (!string.IsNullOrWhiteSpace(renderedText))
                                    {
                                        sb.AppendLine(renderedText);

                                        if (xlsxSb != null)
                                        {
                                            string xlsxFormatted = ocrRes.Blocks.Count > 0
                                                ? _textSorter.SortAndFormat(ocrRes.Blocks, separateColumns: true)
                                                : (ocrRes.Text ?? string.Empty);
                                            if (!string.IsNullOrWhiteSpace(xlsxFormatted))
                                            {
                                                xlsxSb.AppendLine(xlsxFormatted);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            sb.AppendLine($"[该页无法渲染为图像：{renderError}]");
                            xlsxSb?.AppendLine($"[该页无法渲染为图像：{renderError}]");
                        }
                    }

                    sb.AppendLine();
                    xlsxSb?.AppendLine();
                }
            }, cancellationToken);

            if (undecodedImageCount > 0)
            {
                _logger?.Warn($"{item.FileName} - {undecodedImageCount} 张内嵌图片无法解码，已尝试整页渲染兜底");
                LogProduced?.Invoke($"  ↳ {undecodedImageCount} 张内嵌图片无法解码，已尝试整页渲染兜底");
            }

            if (maskedImageCount > 0 || skippedImageCount > 0)
            {
                string summary = $"文字层优先: {maskedImageCount} 张图片的已有文字区域直接沿用原文";
                if (skippedImageCount > 0)
                {
                    summary += $"，{skippedImageCount} 张整图跳过 OCR";
                }
                _logger?.Info($"{item.FileName} - {summary}");
                LogProduced?.Invoke($"  ↳ {summary}");
            }

            return new BatchTextResult(sb.ToString().Trim(), xlsxSb?.ToString().Trim());
        }
        finally
        {
            enginePool.Return(engine);
        }
    }

    /// <summary>收集文字层字符在页面上的占位矩形，用于把对应区域从内嵌图片中抹掉。</summary>
    private static PdfTextLayerMasker.Box[] CollectTextLayerBoxes(Page page)
    {
        try
        {
            var letters = page.Letters;
            if (letters == null || letters.Count == 0)
            {
                return Array.Empty<PdfTextLayerMasker.Box>();
            }

            var boxes = new List<PdfTextLayerMasker.Box>(letters.Count);
            foreach (var letter in letters)
            {
                var rect = letter.BoundingBox;
                var box = PdfTextLayerMasker.FromRectangle(rect.Left, rect.Bottom, rect.Right, rect.Top);
                if (box.Width > 0.01 && box.Height > 0.01)
                {
                    boxes.Add(box);
                }
            }
            return boxes.ToArray();
        }
        catch
        {
            // 文字层解析异常时退化为「无法遮罩」，不影响后续 OCR
            return Array.Empty<PdfTextLayerMasker.Box>();
        }
    }

    /// <summary>获取内嵌图片在页面上的放置矩形。</summary>
    private static PdfTextLayerMasker.Box GetImageBox(IPdfImage image)
    {
        var rect = image.BoundingBox;
        return PdfTextLayerMasker.FromRectangle(rect.Left, rect.Bottom, rect.Right, rect.Top);
    }

    private async Task ExportResultFilesAsync(
        BatchOcrItemViewModel item,
        BatchTextResult recognized,
        BatchOcrOptions options,
        CancellationToken cancellationToken)
    {
        string outDir;
        if (options.UseOriginalFolder)
        {
            outDir = Path.GetDirectoryName(item.FilePath)!;
        }
        else
        {
            outDir = string.IsNullOrWhiteSpace(options.CustomOutputDir)
                ? Path.GetDirectoryName(item.FilePath)!
                : options.CustomOutputDir;
        }

        Directory.CreateDirectory(outDir);

        string suffix = options.IsSuffixEnabled && !string.IsNullOrWhiteSpace(options.SuffixText)
            ? options.SuffixText.Trim()
            : string.Empty;

        string baseName = Path.GetFileNameWithoutExtension(item.FilePath);

        if (options.ExportTxt)
        {
            string txtPath = Path.Combine(outDir, $"{baseName}{suffix}.txt");
            await BatchExportHelper.ExportTxtAsync(recognized.Text, txtPath, cancellationToken);
            RunOnUI(() => item.AddGeneratedFile(txtPath));
        }

        if (options.ExportXlsx)
        {
            string xlsxPath = Path.Combine(outDir, $"{baseName}{suffix}.xlsx");
            await BatchExportHelper.ExportXlsxAsync(recognized.XlsxText ?? recognized.Text, xlsxPath, cancellationToken);
            RunOnUI(() => item.AddGeneratedFile(xlsxPath));
        }

        if (options.ExportDocx)
        {
            string docxPath = Path.Combine(outDir, $"{baseName}{suffix}.docx");
            await BatchExportHelper.ExportDocxAsync(recognized.Text, docxPath, cancellationToken);
            RunOnUI(() => item.AddGeneratedFile(docxPath));
        }
    }
}
