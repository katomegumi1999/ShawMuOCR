using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MuRecorder.Interop;
using ShawMuOCR.Core.Scheduling;
using ShawMuOCR.Core.Tools;

namespace ShawMuOCR.Services.Tools;

/// <summary>
/// 视频截取参数配置
/// </summary>
public sealed class VideoCutOptions
{
    /// <summary>
    /// 开始时间表达式（如 00:00:00.000 或 00:00 或 10.5 秒）
    /// </summary>
    public string StartTimeText { get; set; } = "00:00:00";

    /// <summary>
    /// 结束时间表达式（如 00:01:00.000 或 01:00 或 60 秒）
    /// </summary>
    public string EndTimeText { get; set; } = "00:01:00";

    /// <summary>
    /// 兜底标称帧率（默认 30）
    /// </summary>
    public uint Fps { get; set; } = 30;

    /// <summary>
    /// 通用输出路径规则
    /// </summary>
    public ToolOutputConfig OutputConfig { get; set; } = new() { Suffix = "_cut" };
}

/// <summary>
/// 单个视频切片执行结果
/// </summary>
public sealed class VideoCutResult
{
    public bool Success { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public ulong StartUs { get; set; }
    public ulong EndUs { get; set; }
    public ulong ActualDurationUs { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// 视频首帧缩略图的原始像素（紧凑 BGRA，自上而下）。
/// </summary>
public sealed class VideoThumbnailData
{
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Pixels { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// 多个视频无损拼接的执行结果
/// </summary>
public sealed class VideoMergeResult
{
    public bool Success { get; set; }
    public string DestinationPath { get; set; } = string.Empty;
    public ulong ActualDurationUs { get; set; }
    public ulong ActualBytes { get; set; }
    public int MergedCount { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// 高性能视频零重编码切片服务（复用自研 Rust MuRecorder 核心管线）
/// </summary>
public static class VideoCutService
{
    /// <summary>
    /// 将常见时间格式（hh:mm:ss.fff、mm:ss.fff、纯秒数等）解析为微秒 (µs)
    /// </summary>
    public static bool TryParseTimeToMicroseconds(string? input, out ulong microseconds)
    {
        microseconds = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string text = input.Trim();

        // 1. 尝试直接作为浮点秒数解析（例如 "12.5"）
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double directSecs))
        {
            if (directSecs < 0) return false;
            microseconds = (ulong)Math.Round(directSecs * 1_000_000.0);
            return true;
        }

        // 2. 尝试按照时分秒格式（带有冒号）解析
        string[] parts = text.Split(':');
        if (parts.Length == 2)
        {
            // mm:ss 或 mm:ss.fff
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double min) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            {
                if (min < 0 || sec < 0) return false;
                double totalSec = min * 60.0 + sec;
                microseconds = (ulong)Math.Round(totalSec * 1_000_000.0);
                return true;
            }
        }
        else if (parts.Length == 3)
        {
            // hh:mm:ss 或 hh:mm:ss.fff
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double hour) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double min) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            {
                if (hour < 0 || min < 0 || sec < 0) return false;
                double totalSec = hour * 3600.0 + min * 60.0 + sec;
                microseconds = (ulong)Math.Round(totalSec * 1_000_000.0);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按标记点把视频划分为多个切分段：标记作为切分点，0 秒与视频结尾自动作为首尾边界。
    /// 非法/越界/重复（间隔 ≤ 0.05 秒）的标记会被忽略。
    /// </summary>
    public static IReadOnlyList<(double StartSec, double EndSec)> BuildMarkerSegments(
        IEnumerable<double>? markers,
        double durationSec)
    {
        if (durationSec <= 0.05 || double.IsNaN(durationSec) || double.IsInfinity(durationSec))
        {
            return Array.Empty<(double, double)>();
        }

        var points = new List<double> { 0, durationSec };
        if (markers != null)
        {
            foreach (double marker in markers)
            {
                if (double.IsNaN(marker) || double.IsInfinity(marker)) continue;
                if (marker <= 0.05 || marker >= durationSec - 0.05) continue;
                points.Add(marker);
            }
        }

        points.Sort();

        var boundaries = new List<double>(points.Count);
        foreach (double point in points)
        {
            if (boundaries.Count == 0 || point - boundaries[^1] > 0.05)
            {
                boundaries.Add(point);
            }
        }

        var segments = new List<(double StartSec, double EndSec)>(Math.Max(0, boundaries.Count - 1));
        for (int i = 0; i < boundaries.Count - 1; i++)
        {
            segments.Add((boundaries[i], boundaries[i + 1]));
        }
        return segments;
    }

    /// <summary>
    /// 截取单个视频文件（零重编码极速流式复制）
    /// </summary>
    public static async Task<VideoCutResult> CutSingleVideoAsync(
        string srcPath,
        VideoCutOptions options,
        CancellationToken ct = default)
    {
        var result = new VideoCutResult
        {
            SourcePath = srcPath
        };

        if (!File.Exists(srcPath))
        {
            result.Success = false;
            result.ErrorMessage = $"源视频文件不存在: {srcPath}";
            return result;
        }

        if (!TryParseTimeToMicroseconds(options.StartTimeText, out ulong startUs))
        {
            result.Success = false;
            result.ErrorMessage = $"开始时间格式无效: \"{options.StartTimeText}\"（示例: 00:00:10 或 10.5）";
            return result;
        }

        if (!TryParseTimeToMicroseconds(options.EndTimeText, out ulong endUs))
        {
            result.Success = false;
            result.ErrorMessage = $"结束时间格式无效: \"{options.EndTimeText}\"（示例: 00:01:30 或 90）";
            return result;
        }

        if (endUs <= startUs)
        {
            result.Success = false;
            result.ErrorMessage = $"结束时间 ({endUs / 1000.0:F1}ms) 必须大于开始时间 ({startUs / 1000.0:F1}ms)";
            return result;
        }

        result.StartUs = startUs;
        result.EndUs = endUs;

        // 计算目标输出路径（按通用命名避让规则）
        string dstPath = ToolOutputNamingHelper.ResolveOutputPath(srcPath, ".mp4", options.OutputConfig);
        result.DestinationPath = dstPath;

        string? dir = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        uint fps = options.Fps > 0 ? options.Fps : 30;

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            int ret = RecorderNative.recorder_extract_range(
                srcPath,
                dstPath,
                startUs,
                endUs,
                fps,
                out ulong outDurationUs);

            if (ret != 0)
            {
                result.Success = false;
                result.ErrorMessage = $"底层切片失败，返回错误码 {ret}";
                return result;
            }

            result.Success = true;
            result.ActualDurationUs = outDurationUs;
            return result;
        }, ct);
    }

    /// <summary>
    /// 批量裁剪视频（按配置的最大核心数调度）
    /// </summary>
    public static async Task<IReadOnlyList<VideoCutResult>> CutBatchAsync(
        IReadOnlyList<string> srcFiles,
        VideoCutOptions options,
        IProgress<ToolTaskProgress>? progress = null,
        CancellationToken ct = default)
    {
        var results = new List<VideoCutResult>();
        int total = srcFiles.Count;
        int completed = 0;

        using var semaphore = CpuSchedulingHelper.CreateSemaphore(options.OutputConfig.MaxCores);

        var tasks = new List<Task<VideoCutResult>>();

        foreach (var file in srcFiles)
        {
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    return await CutSingleVideoAsync(file, options, ct);
                }
                finally
                {
                    semaphore.Release();
                    int cur = Interlocked.Increment(ref completed);
                    progress?.Report(new ToolTaskProgress
                    {
                        CurrentIndex = cur,
                        TotalCount = total,
                        CurrentFileName = Path.GetFileName(file),
                        StatusText = $"已完成 {cur}/{total}"
                    });
                }
            }, ct));
        }

        var finished = await Task.WhenAll(tasks);
        results.AddRange(finished);
        return results;
    }

    /// <summary>
    /// 抽取视频首帧并缩放到指定宽度（保持比例）。失败返回 null，
    /// 调用方展示占位图即可，不影响拼接主流程。
    /// 返回的是紧凑排布的 BGRA 字节，位图对象请由 UI 线程创建。
    /// </summary>
    public static VideoThumbnailData? TryExtractFirstFramePixels(string srcPath, uint targetWidth = 240)
    {
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
        {
            return null;
        }

        try
        {
            int ret = RecorderNative.recorder_extract_thumbnail(
                srcPath,
                Math.Clamp(targetWidth, 32u, 1024u),
                out uint width,
                out uint height,
                out IntPtr pixels,
                out uint length);

            if (ret != 0 || pixels == IntPtr.Zero || width == 0 || height == 0 || length == 0)
            {
                return null;
            }

            try
            {
                int bytes = (int)length;
                var buffer = new byte[bytes];
                Marshal.Copy(pixels, buffer, 0, bytes);
                return new VideoThumbnailData
                {
                    Width = (int)width,
                    Height = (int)height,
                    Pixels = buffer
                };
            }
            finally
            {
                RecorderNative.recorder_free_buffer(pixels, length);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 按给定顺序无损拼接多个 MP4（零重编码）。
    ///
    /// 只有编码参数完全一致的文件才能直接拼：分辨率、视频参数集、旋转矩阵、
    /// 音频轨有无与参数都必须一致；不一致时原生侧返回失败，并提示先转码。
    /// </summary>
    /// <param name="srcPaths">按播放顺序排列的源视频路径（至少 2 个）</param>
    /// <param name="outputDir">输出目录；为空时跟随首个源文件所在目录</param>
    /// <param name="outputFileName">输出文件名（可不带扩展名，默认 .mp4）</param>
    /// <param name="overwrite">同名文件是否覆盖；否则自动追加 _1、_2 避让</param>
    /// <param name="fps">兜底标称帧率（样本缺少时长时使用）</param>
    public static async Task<VideoMergeResult> MergeVideosAsync(
        IReadOnlyList<string> srcPaths,
        string? outputDir,
        string outputFileName,
        bool overwrite,
        uint fps,
        CancellationToken ct = default)
    {
        var result = new VideoMergeResult();

        if (srcPaths == null || srcPaths.Count < 2)
        {
            result.ErrorMessage = "无损拼接至少需要 2 个视频文件";
            return result;
        }

        foreach (string path in srcPaths)
        {
            if (!File.Exists(path))
            {
                result.ErrorMessage = $"源视频文件不存在: {path}";
                return result;
            }
        }

        try
        {
            result.DestinationPath = ResolveMergeOutputPath(srcPaths, outputDir, outputFileName, overwrite);

            string destinationFull = Path.GetFullPath(result.DestinationPath);
            foreach (string source in srcPaths)
            {
                if (string.Equals(
                        Path.GetFullPath(source),
                        destinationFull,
                        StringComparison.OrdinalIgnoreCase))
                {
                    result.ErrorMessage = $"输出文件不能覆盖输入的源视频: {result.DestinationPath}";
                    return result;
                }
            }
        }
        catch (Exception ex)
        {
            result.ErrorMessage = $"输出路径无效: {ex.Message}";
            return result;
        }

        result.MergedCount = srcPaths.Count;

        var pointers = new IntPtr[srcPaths.Count];
        try
        {
            for (int i = 0; i < srcPaths.Count; i++)
            {
                pointers[i] = Marshal.StringToCoTaskMemUTF8(srcPaths[i]);
            }

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();

                int ret = RecorderNative.recorder_concat(
                    pointers,
                    (uint)pointers.Length,
                    result.DestinationPath,
                    fps > 0 ? fps : 30,
                    out ulong outDurationUs,
                    out ulong outBytes);

                if (ret != 0)
                {
                    result.Success = false;
                    result.ErrorMessage =
                        $"底层拼接失败（错误码 {ret}）。请确认各视频的分辨率、编码参数与音频轨一致；不一致时请先转码。";
                    return result;
                }

                result.Success = true;
                result.ActualDurationUs = outDurationUs;
                result.ActualBytes = outBytes;
                return result;
            }, ct);
        }
        finally
        {
            foreach (IntPtr pointer in pointers)
            {
                if (pointer != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pointer);
                }
            }
        }
    }

    /// <summary>解析拼接输出路径，并按需做同名文件避让。</summary>
    private static string ResolveMergeOutputPath(
        IReadOnlyList<string> srcPaths,
        string? outputDir,
        string outputFileName,
        bool overwrite)
    {
        string firstDir = Path.GetDirectoryName(srcPaths[0]) ?? AppContext.BaseDirectory;
        string dir = string.IsNullOrWhiteSpace(outputDir) ? firstDir : outputDir;
        Directory.CreateDirectory(dir);

        string name = string.IsNullOrWhiteSpace(outputFileName) ? "merged" : Path.GetFileName(outputFileName.Trim());
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "merged";
        }

        string ext = Path.GetExtension(name);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".mp4";
        }

        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "merged";
        }

        string candidate = Path.Combine(dir, baseName + ext);
        if (overwrite)
        {
            return candidate;
        }

        int index = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{baseName}_{index}{ext}");
            index++;
        }

        return candidate;
    }
}
