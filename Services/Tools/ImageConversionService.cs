using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ShawMuOCR.Core.Editor;
using ShawMuOCR.Core.Scheduling;
using ShawMuOCR.Core.Tools;
using SkiaSharp;

namespace ShawMuOCR.Services.Tools;

/// <summary>
/// 图片转换与压缩参数配置
/// </summary>
public sealed class ImageConvertOptions
{
    /// <summary>
    /// 目标图像格式 (png, jpg, webp, bmp, ico)
    /// </summary>
    public string TargetFormat { get; set; } = "jpg";

    /// <summary>
    /// 压缩质量 (1 - 100，默认 85)
    /// </summary>
    public int Quality { get; set; } = 85;

    /// <summary>
    /// 分辨率缩放比例 (10% - 200%，默认 100% 原始尺寸)
    /// </summary>
    public int ScalePercent { get; set; } = 100;

    /// <summary>
    /// 最大宽度限制（可选，<= 0 表示不限制）
    /// </summary>
    public int MaxWidth { get; set; } = 0;

    /// <summary>
    /// 最大高度限制（可选，<= 0 表示不限制）
    /// </summary>
    public int MaxHeight { get; set; } = 0;

    /// <summary>
    /// 通用输出路径规则
    /// </summary>
    public ToolOutputConfig OutputConfig { get; set; } = new();
}

/// <summary>
/// 转换进度与状态通知
/// </summary>
public sealed class ToolTaskProgress
{
    public int CurrentIndex { get; set; }
    public int TotalCount { get; set; }
    public string CurrentFileName { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public bool IsSuccess { get; set; } = true;
    public string? ErrorMessage { get; set; }
    public double ProgressPercentage => TotalCount > 0 ? (double)CurrentIndex / TotalCount * 100.0 : 0.0;
}

/// <summary>
/// 纯托管高并发图片转换与压缩引擎 (基于 SkiaSharp 硬件级矢量/光栅流水线)
/// </summary>
public static class ImageConversionService
{
    public static async Task ConvertSingleImageAsync(
        string sourceFilePath,
        ImageConvertOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        ArgumentNullException.ThrowIfNull(options);

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var inputStream = File.OpenRead(sourceFilePath);
            using var codec = SKCodec.Create(inputStream);
            if (codec == null)
            {
                throw new InvalidOperationException($"无法解码图片文件: {Path.GetFileName(sourceFilePath)}");
            }

            using var originalBitmap = SKBitmap.Decode(codec);
            if (originalBitmap == null || originalBitmap.IsNull)
            {
                throw new InvalidOperationException($"图片位图解析失败: {Path.GetFileName(sourceFilePath)}");
            }

            int targetW = originalBitmap.Width;
            int targetH = originalBitmap.Height;

            // 1. 等比百分比缩放
            if (options.ScalePercent > 0 && options.ScalePercent != 100)
            {
                targetW = Math.Max(1, (int)Math.Round(targetW * (options.ScalePercent / 100.0)));
                targetH = Math.Max(1, (int)Math.Round(targetH * (options.ScalePercent / 100.0)));
            }

            // 2. 最大宽高边界缩放
            if (options.MaxWidth > 0 && targetW > options.MaxWidth)
            {
                double ratio = (double)options.MaxWidth / targetW;
                targetW = options.MaxWidth;
                targetH = Math.Max(1, (int)Math.Round(targetH * ratio));
            }
            if (options.MaxHeight > 0 && targetH > options.MaxHeight)
            {
                double ratio = (double)options.MaxHeight / targetH;
                targetH = options.MaxHeight;
                targetW = Math.Max(1, (int)Math.Round(targetW * ratio));
            }

            SKBitmap finalBitmap = originalBitmap;
            bool needsDisposeFinal = false;

            if (targetW != originalBitmap.Width || targetH != originalBitmap.Height)
            {
                var scaled = new SKBitmap(targetW, targetH, originalBitmap.ColorType, originalBitmap.AlphaType);
                if (originalBitmap.ScalePixels(scaled, SKSamplingOptions.Default))
                {
                    finalBitmap = scaled;
                    needsDisposeFinal = true;
                }
                else
                {
                    scaled.Dispose();
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                string ext = options.TargetFormat.Trim().ToLowerInvariant();
                if (!ext.StartsWith('.')) ext = "." + ext;

                string outputPath = ToolOutputNamingHelper.ResolveOutputPath(sourceFilePath, ext, options.OutputConfig);

                if (ext == ".ico")
                {
                    SaveAsIco(finalBitmap, outputPath);
                }
                else
                {
                    SKEncodedImageFormat skFormat = ext switch
                    {
                        ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg,
                        ".webp" => SKEncodedImageFormat.Webp,
                        ".bmp" => SKEncodedImageFormat.Bmp,
                        _ => SKEncodedImageFormat.Png
                    };

                    int quality = Math.Clamp(options.Quality, 1, 100);
                    using var img = SKImage.FromBitmap(finalBitmap);
                    using var data = img.Encode(skFormat, quality);
                    using var outputStream = File.Create(outputPath);
                    data.SaveTo(outputStream);
                }
            }
            finally
            {
                if (needsDisposeFinal)
                {
                    finalBitmap.Dispose();
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 批量图片转换与压缩调度（支持多核心 CPU 动态并发调度）
    /// </summary>
    public static async Task ConvertBatchAsync(
        IReadOnlyList<string> sourceFiles,
        ImageConvertOptions options,
        IProgress<ToolTaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceFiles);
        ArgumentNullException.ThrowIfNull(options);
        if (sourceFiles.Count == 0) return;

        using var semaphore = CpuSchedulingHelper.CreateSemaphore(options.OutputConfig.MaxCores);

        int completed = 0;
        int total = sourceFiles.Count;

        var tasks = new List<Task>();

        foreach (var file in sourceFiles)
        {
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await ConvertSingleImageAsync(file, options, cancellationToken);

                    int cur = Interlocked.Increment(ref completed);
                    progress?.Report(new ToolTaskProgress
                    {
                        CurrentIndex = cur,
                        TotalCount = total,
                        CurrentFileName = Path.GetFileName(file),
                        StatusText = $"已转换: {Path.GetFileName(file)} ({cur}/{total})",
                        IsSuccess = true
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    int cur = Interlocked.Increment(ref completed);
                    progress?.Report(new ToolTaskProgress
                    {
                        CurrentIndex = cur,
                        TotalCount = total,
                        CurrentFileName = Path.GetFileName(file),
                        StatusText = $"转换失败: {Path.GetFileName(file)}",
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

        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// 标准 Windows ICO 文件结构生成器 (内嵌 PNG 数据流，现代高兼容方案)
    /// </summary>
    private static void SaveAsIco(SKBitmap bitmap, string outputPath)
    {
        // 限制图标最大尺寸为 256x256
        int icoSize = Math.Min(256, Math.Max(bitmap.Width, bitmap.Height));
        using var icoBmp = new SKBitmap(icoSize, icoSize, bitmap.ColorType, bitmap.AlphaType);
        if (!bitmap.ScalePixels(icoBmp, SKSamplingOptions.Default))
        {
            throw new InvalidOperationException("ICO 尺寸缩放失败");
        }

        using var img = SKImage.FromBitmap(icoBmp);
        using var pngData = img.Encode(SKEncodedImageFormat.Png, 100);
        byte[] pngBytes = pngData.ToArray();

        using var fs = File.Create(outputPath);
        using var bw = new BinaryWriter(fs);

        // ICO Header
        bw.Write((ushort)0); // 保留 0
        bw.Write((ushort)1); // 图标类型 1
        bw.Write((ushort)1); // 图片数量 1

        // ICONDIRENTRY (16 字节)
        byte wByte = (byte)(icoSize >= 256 ? 0 : icoSize);
        byte hByte = (byte)(icoSize >= 256 ? 0 : icoSize);
        bw.Write(wByte);              // 宽度
        bw.Write(hByte);              // 高度
        bw.Write((byte)0);            // 调色板
        bw.Write((byte)0);            // 保留
        bw.Write((ushort)1);          // 颜色平面
        bw.Write((ushort)32);         // 位深
        bw.Write((uint)pngBytes.Length); // 数据长度
        bw.Write((uint)22);           // 图像数据偏移量 (6 + 16 = 22)

        // 写入 PNG 数据
        bw.Write(pngBytes);
    }
}
