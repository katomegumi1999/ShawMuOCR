using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ShawMuOCR.Core.Scheduling;
using ShawMuOCR.Core.Tools;
using ShawMuOCR.Services.Pdf;
using SkiaSharp;
using UglyToad.PdfPig;

namespace ShawMuOCR.Services.Tools;

/// <summary>
/// PDF 转换与压缩选项
/// </summary>
public sealed class PdfConvertOptions
{
    /// <summary>
    /// PDF 转图片时的目标图像格式 (png, jpg, webp)
    /// </summary>
    public string TargetImageFormat { get; set; } = "png";

    /// <summary>
    /// 图片编码质量 (1 - 100)
    /// </summary>
    public int Quality { get; set; } = 90;

    /// <summary>
    /// 是否将多张图片合并为一份完整的 PDF（true: 合并为单个 PDF; false: 每张图转一个 PDF）
    /// </summary>
    public bool MergeImagesToSinglePdf { get; set; } = true;

    /// <summary>
    /// 合并后的 PDF 文件名（当 MergeImagesToSinglePdf 为 true 时使用，默认为 "Merged_Document.pdf"）
    /// </summary>
    public string MergedPdfFileName { get; set; } = "Merged_Document.pdf";

    /// <summary>
    /// PDF 分页拆分间隔（默认 1: 每页输出一个; 2: 每 2 页输出一个; N: 每 N 页输出一个; 0: 不拆分保持整份）
    /// </summary>
    public int SplitInterval { get; set; } = 1;

    /// <summary>
    /// 通用输出路径规则
    /// </summary>
    public ToolOutputConfig OutputConfig { get; set; } = new();
}

/// <summary>
/// PDF 转换与压缩服务（复用 PdfPig 栅格化管线与 SkiaSharp 原生 PDF 编码管线）
/// </summary>
public static class PdfConversionService
{
    /// <summary>
    /// 将指定的 PDF 文件逐页渲染导出为图片
    /// </summary>
    public static async Task ConvertPdfToImagesAsync(
        string pdfFilePath,
        PdfConvertOptions options,
        IProgress<ToolTaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfFilePath);
        ArgumentNullException.ThrowIfNull(options);

        await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            int pageCount;
            using (var initDoc = PdfDocument.Open(pdfFilePath))
            {
                pageCount = initDoc.NumberOfPages;
            }
            if (pageCount == 0) return;

            string ext = options.TargetImageFormat.Trim().ToLowerInvariant();
            if (!ext.StartsWith('.')) ext = "." + ext;

            SKEncodedImageFormat skFormat = ext switch
            {
                ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg,
                ".webp" => SKEncodedImageFormat.Webp,
                _ => SKEncodedImageFormat.Png
            };

            using var semaphore = CpuSchedulingHelper.CreateSemaphore(options.OutputConfig.MaxCores);

            int completed = 0;
            var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
            var pageTasks = new List<Task>();

            for (int pageNum = 1; pageNum <= pageCount; pageNum++)
            {
                int currentPage = pageNum;
                pageTasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // 构造当前页输出路径（逐页渲染导出）
                        var pageConfig = new ToolOutputConfig
                        {
                            OutputToSourceDirectory = options.OutputConfig.OutputToSourceDirectory,
                            CustomOutputDir = options.OutputConfig.CustomOutputDir,
                            Suffix = $"_page_{currentPage}" + (options.OutputConfig.Suffix ?? string.Empty),
                            OverwriteExisting = options.OutputConfig.OverwriteExisting
                        };
                        string outPath = ToolOutputNamingHelper.ResolveOutputPath(pdfFilePath, ext, pageConfig);

                        // 核心：PdfPig 的 PdfDocument 是非线程安全的，每个并行 Task 独立打开实例，兼具多核极速并发与绝对线程安全
                        using var document = PdfDocument.Open(pdfFilePath);
                        var rendered = PdfPageRenderer.TryRenderPage(document, currentPage, out string? renderError);
                        if (rendered == null || rendered.IsNull)
                        {
                            throw new InvalidOperationException(renderError ?? $"第 {currentPage} 页渲染失败");
                        }

                        using (rendered)
                        {
                            using var img = SKImage.FromBitmap(rendered);
                            using var data = img.Encode(skFormat, Math.Clamp(options.Quality, 1, 100));
                            using var fs = File.Create(outPath);
                            data.SaveTo(fs);
                        }

                        int cur = Interlocked.Increment(ref completed);
                        progress?.Report(new ToolTaskProgress
                        {
                            CurrentIndex = cur,
                            TotalCount = pageCount,
                            CurrentFileName = $"{Path.GetFileName(pdfFilePath)} (第 {currentPage} 页)",
                            StatusText = $"已导出: 第 {currentPage} / {pageCount} 页",
                            IsSuccess = true
                        });
                    }
                    catch (Exception ex)
                    {
                        int cur = Interlocked.Increment(ref completed);
                        string err = $"第 {currentPage} 页导出失败: {ex.Message}";
                        errors.Add(err);
                        progress?.Report(new ToolTaskProgress
                        {
                            CurrentIndex = cur,
                            TotalCount = pageCount,
                            CurrentFileName = $"{Path.GetFileName(pdfFilePath)} (第 {currentPage} 页)",
                            StatusText = err,
                            IsSuccess = false,
                            ErrorMessage = ex.Message
                        });
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(pageTasks);

            if (!errors.IsEmpty)
            {
                throw new AggregateException($"PDF 转图片部分页面失败 (共 {errors.Count} 页错误)", errors.Select(e => new Exception(e)));
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 将多个图片按序合成为单个 PDF（或分别转换为单页 PDF）
    /// </summary>
    public static async Task ConvertImagesToPdfAsync(
        IReadOnlyList<string> imageFiles,
        PdfConvertOptions options,
        IProgress<ToolTaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imageFiles);
        ArgumentNullException.ThrowIfNull(options);
        if (imageFiles.Count == 0) return;

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (options.MergeImagesToSinglePdf)
            {
                // 合并为单个 PDF
                string firstFile = imageFiles[0];
                string outputDir = options.OutputConfig.OutputToSourceDirectory || string.IsNullOrWhiteSpace(options.OutputConfig.CustomOutputDir)
                    ? (Path.GetDirectoryName(firstFile) ?? AppContext.BaseDirectory)
                    : options.OutputConfig.CustomOutputDir;

                if (!Directory.Exists(outputDir)) Directory.CreateDirectory(outputDir);

                string virtualSourcePath = Path.Combine(outputDir, options.MergedPdfFileName);
                string finalPdfPath = ToolOutputNamingHelper.ResolveOutputPath(virtualSourcePath, ".pdf", options.OutputConfig);

                using var outputStream = File.Create(finalPdfPath);
                using var pdfDoc = SKDocument.CreatePdf(outputStream);

                int total = imageFiles.Count;
                for (int i = 0; i < total; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string imgPath = imageFiles[i];

                    using var fs = File.OpenRead(imgPath);
                    using var codec = SKCodec.Create(fs);
                    if (codec != null)
                    {
                        using var bmp = SKBitmap.Decode(codec);
                        if (bmp != null && !bmp.IsNull)
                        {
                            using var canvas = pdfDoc.BeginPage(bmp.Width, bmp.Height);
                            canvas.DrawBitmap(bmp, 0, 0, SKSamplingOptions.Default);
                            pdfDoc.EndPage();
                        }
                    }

                    progress?.Report(new ToolTaskProgress
                    {
                        CurrentIndex = i + 1,
                        TotalCount = total,
                        CurrentFileName = Path.GetFileName(imgPath),
                        StatusText = $"已添加第 {i + 1} / {total} 页至 PDF",
                        IsSuccess = true
                    });
                }

                pdfDoc.Close();
            }
            else
            {
                // 每张图片转独立 PDF
                int total = imageFiles.Count;
                int completed = 0;

                int concurrency = CpuSchedulingHelper.ClampCores(options.OutputConfig.MaxCores);
                Parallel.ForEach(imageFiles, new ParallelOptions
                {
                    MaxDegreeOfParallelism = concurrency,
                    CancellationToken = cancellationToken
                }, imgPath =>
                {
                    string outPdf = ToolOutputNamingHelper.ResolveOutputPath(imgPath, ".pdf", options.OutputConfig);

                    using var fs = File.OpenRead(imgPath);
                    using var codec = SKCodec.Create(fs);
                    if (codec != null)
                    {
                        using var bmp = SKBitmap.Decode(codec);
                        if (bmp != null && !bmp.IsNull)
                        {
                            using var outStream = File.Create(outPdf);
                            using var doc = SKDocument.CreatePdf(outStream);
                            using var canvas = doc.BeginPage(bmp.Width, bmp.Height);
                            canvas.DrawBitmap(bmp, 0, 0, SKSamplingOptions.Default);
                            doc.EndPage();
                            doc.Close();
                        }
                    }

                    int cur = Interlocked.Increment(ref completed);
                    progress?.Report(new ToolTaskProgress
                    {
                        CurrentIndex = cur,
                        TotalCount = total,
                        CurrentFileName = Path.GetFileName(imgPath),
                        StatusText = $"已转换: {Path.GetFileName(imgPath)} -> PDF",
                        IsSuccess = true
                    });
                });
            }
        }, cancellationToken);
    }

    /// <summary>
    /// PDF 压缩：栅格化重采样并以优化质量重建 PDF
    /// </summary>
    public static async Task CompressPdfAsync(
        string sourcePdfPath,
        PdfConvertOptions options,
        IProgress<ToolTaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePdfPath);
        ArgumentNullException.ThrowIfNull(options);

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var compressConfig = new ToolOutputConfig
            {
                OutputToSourceDirectory = options.OutputConfig.OutputToSourceDirectory,
                CustomOutputDir = options.OutputConfig.CustomOutputDir,
                Suffix = string.IsNullOrEmpty(options.OutputConfig.Suffix) ? "_compressed" : options.OutputConfig.Suffix,
                OverwriteExisting = options.OutputConfig.OverwriteExisting
            };

            string outPdfPath = ToolOutputNamingHelper.ResolveOutputPath(sourcePdfPath, ".pdf", compressConfig);

            using var document = PdfDocument.Open(sourcePdfPath);
            int pageCount = document.NumberOfPages;
            if (pageCount == 0) return;

            using var outStream = File.Create(outPdfPath);
            using var pdfDoc = SKDocument.CreatePdf(outStream);

            for (int pageNum = 1; pageNum <= pageCount; pageNum++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var rendered = PdfPageRenderer.TryRenderPage(document, pageNum, out string? _);
                if (rendered != null && !rendered.IsNull)
                {
                    using (rendered)
                    {
                        using var canvas = pdfDoc.BeginPage(rendered.Width, rendered.Height);
                        canvas.DrawBitmap(rendered, 0, 0, SKSamplingOptions.Default);
                        pdfDoc.EndPage();
                    }
                }

                progress?.Report(new ToolTaskProgress
                {
                    CurrentIndex = pageNum,
                    TotalCount = pageCount,
                    CurrentFileName = Path.GetFileName(sourcePdfPath),
                    StatusText = $"正在压缩第 {pageNum} / {pageCount} 页...",
                    IsSuccess = true
                });
            }

            pdfDoc.Close();
        }, cancellationToken);
    }

    /// <summary>
    /// 将指定的 PDF 文件按页数间隔切片拆分为多个独立的 PDF 分卷文件（零图像重编码，保持原始矢量排版）
    /// </summary>
    public static async Task<IReadOnlyList<string>> SplitPdfAsync(
        string pdfFilePath,
        PdfConvertOptions options,
        IProgress<ToolTaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfFilePath);
        ArgumentNullException.ThrowIfNull(options);

        return await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            int totalPages;
            using (var testDoc = PdfDocument.Open(pdfFilePath))
            {
                totalPages = testDoc.NumberOfPages;
            }
            if (totalPages == 0) return Array.Empty<string>();

            // 0 表示不拆分（单份整本输出）；>=1 表示每 N 页一个分卷
            int interval = options.SplitInterval <= 0 ? totalPages : options.SplitInterval;
            int totalParts = (int)Math.Ceiling((double)totalPages / interval);

            var outputFiles = new string[totalParts];
            using var semaphore = CpuSchedulingHelper.CreateSemaphore(options.OutputConfig.MaxCores);
            int completed = 0;
            var partTasks = new List<Task>();

            for (int partIdx = 1; partIdx <= totalParts; partIdx++)
            {
                int currentPart = partIdx;
                int startPage = (currentPart - 1) * interval + 1;
                int endPage = Math.Min(currentPart * interval, totalPages);

                partTasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        string suffix;
                        if (interval == 1)
                        {
                            suffix = $"_part{currentPart}_p{startPage}";
                        }
                        else if (totalParts == 1 && options.SplitInterval <= 0)
                        {
                            suffix = "_copy";
                        }
                        else
                        {
                            suffix = $"_part{currentPart}_p{startPage}-{endPage}";
                        }

                        var partConfig = new ToolOutputConfig
                        {
                            OutputToSourceDirectory = options.OutputConfig.OutputToSourceDirectory,
                            CustomOutputDir = options.OutputConfig.CustomOutputDir,
                            Suffix = suffix + (options.OutputConfig.Suffix ?? string.Empty),
                            OverwriteExisting = options.OutputConfig.OverwriteExisting
                        };

                        string outPdfPath = ToolOutputNamingHelper.ResolveOutputPath(pdfFilePath, ".pdf", partConfig);

                        var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
                        // 确保每个并发 Task 打开独立的 PdfDocument 读取实例，避免多线程流指针冲突
                        using (var srcDoc = PdfDocument.Open(pdfFilePath))
                        {
                            for (int p = startPage; p <= endPage; p++)
                            {
                                builder.AddPage(srcDoc, p);
                            }
                        }

                        byte[] bytes = builder.Build();
                        File.WriteAllBytes(outPdfPath, bytes);
                        outputFiles[currentPart - 1] = outPdfPath;

                        int cur = Interlocked.Increment(ref completed);
                        progress?.Report(new ToolTaskProgress
                        {
                            CurrentIndex = cur,
                            TotalCount = totalParts,
                            CurrentFileName = Path.GetFileName(outPdfPath),
                            StatusText = $"已拆分 [{cur}/{totalParts}]: 第 {startPage}-{endPage} 页",
                            IsSuccess = true
                        });
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(partTasks);
            return (IReadOnlyList<string>)outputFiles;
        }, cancellationToken);
    }
}
