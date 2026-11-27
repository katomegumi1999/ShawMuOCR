using System;
using System.IO;
using MuRecorder.Interop;

namespace ShawMuOCR.Services.Tools;

/// <summary>
/// 基于 Windows 原生 Media Foundation 的硬件硬解播放器（Native AOT 安全）
/// </summary>
public sealed class NativeVideoPlayer : IDisposable
{
    private IntPtr _handle = IntPtr.Zero;

    public bool IsInitialized => _handle != IntPtr.Zero;

    /// <summary>
    /// 初始化播放器并绑定至 Win32 宿主窗口 HWND
    /// </summary>
    public bool Initialize(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        // 先释放旧的宿主绑定，保证同一实例可以切换到新的 HWND 重新初始化
        DestroyHandle();

        int ret = RecorderNative.video_player_create((ulong)hwnd.ToInt64(), out _handle);
        return ret == 0 && _handle != IntPtr.Zero;
    }

    /// <summary>
    /// 更新视频显示窗口大小并触发重绘
    /// </summary>
    public bool UpdateWindow()
    {
        if (!IsInitialized) return false;
        return RecorderNative.video_player_update_window(_handle) == 0;
    }

    /// <summary>
    /// 加载视频文件
    /// </summary>
    public bool Open(string filePath)
    {
        if (!IsInitialized || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        string fullPath = Path.GetFullPath(filePath);
        int ret = RecorderNative.video_player_open(_handle, fullPath);
        return ret == 0;
    }

    /// <summary>
    /// 开始播放
    /// </summary>
    public bool Play()
    {
        if (!IsInitialized) return false;
        return RecorderNative.video_player_play(_handle) == 0;
    }

    /// <summary>
    /// 暂停播放
    /// </summary>
    public bool Pause()
    {
        if (!IsInitialized) return false;
        return RecorderNative.video_player_pause(_handle) == 0;
    }

    /// <summary>
    /// 切换播放/暂停
    /// </summary>
    public bool TogglePlay()
    {
        if (!IsInitialized) return false;
        if (IsPaused())
        {
            return Play();
        }
        else
        {
            return Pause();
        }
    }

    /// <summary>
    /// 跳转到指定秒数（支持小数精确到纳秒）
    /// </summary>
    public bool Seek(double timeSec)
    {
        if (!IsInitialized) return false;
        if (double.IsNaN(timeSec) || double.IsInfinity(timeSec) || timeSec < 0) timeSec = 0;
        return RecorderNative.video_player_seek(_handle, timeSec) == 0;
    }

    /// <summary>
    /// 获取当前播放时间（秒数）
    /// </summary>
    public double GetCurrentTime()
    {
        if (!IsInitialized) return 0.0;
        if (RecorderNative.video_player_get_current_time(_handle, out double t) == 0)
        {
            return double.IsNaN(t) || double.IsInfinity(t) || t < 0 ? 0.0 : t;
        }
        return 0.0;
    }

    /// <summary>
    /// 获取视频总时长（秒数）
    /// </summary>
    public double GetDuration()
    {
        if (!IsInitialized) return 0.0;
        if (RecorderNative.video_player_get_duration(_handle, out double d) == 0)
        {
            return double.IsNaN(d) || double.IsInfinity(d) || d < 0 ? 0.0 : d;
        }
        return 0.0;
    }

    /// <summary>
    /// 是否处于暂停状态
    /// </summary>
    public bool IsPaused()
    {
        if (!IsInitialized) return true;
        return RecorderNative.video_player_is_paused(_handle) == 1;
    }

    /// <summary>
    /// 是否已播放到末尾
    /// </summary>
    public bool IsEnded()
    {
        if (!IsInitialized) return false;
        return RecorderNative.video_player_is_ended(_handle) == 1;
    }

    /// <summary>
    /// 将秒数格式化为 hh:mm:ss.fff 字符串
    /// </summary>
    public static string FormatSeconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}";
    }

    public void Dispose() => DestroyHandle();

    /// <summary>
    /// 真正销毁原生播放器句柄。Dispose 与 Initialize 都走这里，
    /// 避免“初始化过一次后 Dispose 永远失效”，导致旧 HWND 上的播放器泄漏并占用文件。
    /// </summary>
    private void DestroyHandle()
    {
        if (_handle == IntPtr.Zero) return;

        try
        {
            RecorderNative.video_player_destroy(_handle);
        }
        catch
        {
            // 容错释放
        }
        _handle = IntPtr.Zero;
    }
}
