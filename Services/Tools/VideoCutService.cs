using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
}
