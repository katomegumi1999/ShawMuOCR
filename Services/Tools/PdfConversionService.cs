using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ShawMuOCR.Core.OCR;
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
/// PDF 压缩结果
/// </summary>
public readonly record struct PdfCompressResult(
    string OutputPath,
    long SourceBytes,
    long OutputBytes,
    bool KeptOriginal);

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
                        var page = document.GetPage(currentPage);

                        // 整页扫描图优先直接解码内嵌原图，避开特殊滤镜下栅格化输出空白的问题
                        SKBitmap pageBitmap;
                        var decodedPageImage = PdfImageDecoder.TryDecodeLargestPageImage(page);
                        if (decodedPageImage != null)
                        {
                            try
                            {
                                int rotation = ImageOrientationHelper.ResolvePdfRotation((int)page.Rotation.Value, ImageRotationMode.Auto);
                                pageBitmap = ImageOrientationHelper.Rotate(decodedPageImage, rotation);
                            }
                            finally
                            {
                                decodedPageImage.Dispose();
                            }
                        }
                        else
                        {
                            var rendered = PdfPageRenderer.TryRenderPage(document, currentPage, out string? renderError);
                            if (rendered == null || rendered.IsNull)
                            {
                                throw new InvalidOperationException(renderError ?? $"第 {currentPage} 页渲染失败");
                            }
                            pageBitmap = rendered;
                        }

                        using (pageBitmap)
                        {
                            using var img = SKImage.FromBitmap(pageBitmap);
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
    /// PDF 压缩：扫描件按质量重采样重建；文字/矢量型 PDF 不做栅格化（栅格化会丢失文字层，
    /// 而且整页变位图后往往比原文件更大），改为保留原始页面结构。
    /// 最后统一做体积兜底：输出不小于原文件时直接回退为原文件，保证“压缩结果永远不会更大”。
    /// </summary>
    public static async Task<PdfCompressResult> CompressPdfAsync(
        string sourcePdfPath,
        PdfConvertOptions options,
        IProgress<ToolTaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePdfPath);
        ArgumentNullException.ThrowIfNull(options);

        return await Task.Run(() =>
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

            bool imageBased;
            int pageCount;
            using (var document = PdfDocument.Open(sourcePdfPath))
            {
                pageCount = document.NumberOfPages;
                if (pageCount == 0)
                {
                    return new PdfCompressResult(outPdfPath, 0, 0, true);
                }
                imageBased = IsScannedImagePdf(document);
            }

            if (imageBased)
            {
                CompressScannedPdf(sourcePdfPath, outPdfPath, pageCount, options, progress, cancellationToken);
            }
            else
            {
                RebuildWithoutRasterizing(sourcePdfPath, outPdfPath, pageCount, progress, cancellationToken);
            }

            // 体积兜底：压缩结果不小于原文件时，直接输出原文件内容。
            // 这样“PDF 瘦身压缩”永远不会产出比原文件更大的文件。
            long sourceLength = new FileInfo(sourcePdfPath).Length;
            long outputLength = File.Exists(outPdfPath) ? new FileInfo(outPdfPath).Length : 0;
            bool keptOriginal = false;

            if (!PathsEqual(sourcePdfPath, outPdfPath) && outputLength >= sourceLength)
            {
                if (File.Exists(outPdfPath))
                {
                    File.Delete(outPdfPath);
                }
                File.Copy(sourcePdfPath, outPdfPath, overwrite: true);
                keptOriginal = true;

                progress?.Report(new ToolTaskProgress
                {
                    CurrentIndex = pageCount,
                    TotalCount = pageCount,
                    CurrentFileName = Path.GetFileName(sourcePdfPath),
                    StatusText = $"该 PDF 已接近最优体积（{FormatSize(sourceLength)}），已保留原文件",
                    IsSuccess = true
                });
            }

            return new PdfCompressResult(outPdfPath, sourceLength, new FileInfo(outPdfPath).Length, keptOriginal);
        }, cancellationToken);
    }

    /// <summary>
    /// 是否为「扫描件型」PDF：每一页都存在覆盖页面大半面积的整页位图。
    /// 只有这类 PDF 才适合栅格化重采样压缩；纯文字/矢量 PDF 栅格化后通常会变大且丢失文字。
    /// </summary>
    private static bool IsScannedImagePdf(PdfDocument document)
    {
        try
        {
            int pageCount = document.NumberOfPages;
            if (pageCount == 0) return false;

            for (int pageNum = 1; pageNum <= pageCount; pageNum++)
            {
                var page = document.GetPage(pageNum);
                double pageArea = Math.Abs(page.Width * page.Height);
                if (pageArea <= 0) return false;

                bool hasFullPageImage = false;
                foreach (var image in page.GetImages())
                {
                    var bounds = image.BoundingBox;
                    double width = Math.Abs(bounds.Right - bounds.Left);
                    double height = Math.Abs(bounds.Top - bounds.Bottom);
                    if (width * height >= pageArea * 0.5)
                    {
                        hasFullPageImage = true;
                        break;
                    }
                }

                if (!hasFullPageImage) return false;
            }

            return true;
        }
        catch
        {
            // 解析异常时按非扫描件处理，走保结构路径更安全
            return false;
        }
    }

    /// <summary>扫描件压缩：逐页栅格化后以 JPEG 编码内嵌，显著减小位图页体积。</summary>
    private static void CompressScannedPdf(
        string sourcePdfPath,
        string outPdfPath,
        int pageCount,
        PdfConvertOptions options,
        IProgress<ToolTaskProgress>? progress,
        CancellationToken cancellationToken)
    {
        int quality = Math.Clamp(options.Quality, 1, 100);

        using var document = PdfDocument.Open(sourcePdfPath);
        using var outStream = File.Create(outPdfPath);
        using var pdfDoc = SKDocument.CreatePdf(outStream);

        for (int pageNum = 1; pageNum <= pageCount; pageNum++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = document.GetPage(pageNum);

            // 扫描件优先复用内嵌原图，避免特殊滤镜下栅格化渲染出空白页
            SKBitmap? pageBitmap = null;
            var decodedPageImage = PdfImageDecoder.TryDecodeLargestPageImage(page);
            if (decodedPageImage != null)
            {
                try
                {
                    int rotation = ImageOrientationHelper.ResolvePdfRotation((int)page.Rotation.Value, ImageRotationMode.Auto);
                    pageBitmap = ImageOrientationHelper.Rotate(decodedPageImage, rotation);
                }
                finally
                {
                    decodedPageImage.Dispose();
                }
            }

            pageBitmap ??= PdfPageRenderer.TryRenderPage(document, pageNum, out string? _);

            if (pageBitmap != null && !pageBitmap.IsNull)
            {
                using (pageBitmap)
                {
                    using var bitmapImage = SKImage.FromBitmap(pageBitmap);
                    using var jpegData = bitmapImage.Encode(SKEncodedImageFormat.Jpeg, quality);

                    using var canvas = pdfDoc.BeginPage(pageBitmap.Width, pageBitmap.Height);
                    if (jpegData != null && jpegData.Size > 0)
                    {
                        // 用 JPEG 编码后的图像绘制，Skia 的 PDF 后端可以直接以 DCTDecode 内嵌，
                        // 避免位图被无损编码重新膨胀；质量滑块在这里才真正生效。
                        using var jpegImage = SKImage.FromEncodedData(jpegData);
                        if (jpegImage != null)
                        {
                            canvas.DrawImage(jpegImage, 0, 0, SKSamplingOptions.Default);
                        }
                        else
                        {
                            canvas.DrawImage(bitmapImage, 0, 0, SKSamplingOptions.Default);
                        }
                    }
                    else
                    {
                        canvas.DrawImage(bitmapImage, 0, 0, SKSamplingOptions.Default);
                    }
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
    }

    /// <summary>
    /// 文字/矢量 PDF 的“压缩”：不做栅格化，仅按页重建文档结构（零图像重编码），
    /// 有机会丢弃无用对象；若最终未变小，外层会回退为原文件。
    /// </summary>
    private static void RebuildWithoutRasterizing(
        string sourcePdfPath,
        string outPdfPath,
        int pageCount,
        IProgress<ToolTaskProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
            using (var sourceDocument = PdfDocument.Open(sourcePdfPath))
            {
                for (int pageNum = 1; pageNum <= pageCount; pageNum++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    builder.AddPage(sourceDocument, pageNum);

                    progress?.Report(new ToolTaskProgress
                    {
                        CurrentIndex = pageNum,
                        TotalCount = pageCount,
                        CurrentFileName = Path.GetFileName(sourcePdfPath),
                        StatusText = $"正在优化第 {pageNum} / {pageCount} 页（保留文字与矢量）...",
                        IsSuccess = true
                    });
                }
            }

            File.WriteAllBytes(outPdfPath, builder.Build());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 结构重建失败（加密、特殊字体等）时退回原文件，保证任务仍然成功且体积不变
            File.Copy(sourcePdfPath, outPdfPath, overwrite: true);
        }
    }

    private static bool PathsEqual(string first, string second)
        => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F2} MB",
        >= 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B"
    };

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
