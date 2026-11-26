using System.Runtime.InteropServices;

namespace MuRecorder.Interop;

/// <summary>
/// murecorder_core.dll 的 C ABI 绑定（[LibraryImport] 源生成，Native AOT 安全）。
/// 函数签名与 Rust 侧 src/lib.rs 导出逐一对应；改任一侧必须同步。
/// </summary>
internal static partial class RecorderNative
{
    private const string Lib = "murecorder_core";

    /// <summary>只分配、不启动。cfg 为值传递指针；handle 成功时非空。</summary>
    [LibraryImport(Lib, EntryPoint = "recorder_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static unsafe partial int recorder_create(in RecorderConfig cfg, out RecorderSafeHandle handle);

    [LibraryImport(Lib, EntryPoint = "recorder_start")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_start(RecorderSafeHandle handle);

    /// <summary>暂停：时间轴冻结，编码器与文件保持打开。幂等。</summary>
    [LibraryImport(Lib, EntryPoint = "recorder_pause")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_pause(RecorderSafeHandle handle);

    /// <summary>继续：从冻结点续录，暂停时长不计入 PTS。幂等。</summary>
    [LibraryImport(Lib, EntryPoint = "recorder_resume")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_resume(RecorderSafeHandle handle);

    /// <summary>幂等；阻塞到线程退出（可能几十到几百毫秒）。</summary>
    [LibraryImport(Lib, EntryPoint = "recorder_stop")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_stop(RecorderSafeHandle handle);

    /// <summary>无锁快照，可在 UI 线程直接调。</summary>
    [LibraryImport(Lib, EntryPoint = "recorder_get_stats")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static unsafe partial int recorder_get_stats(RecorderSafeHandle handle, out RecorderStats stats);

    [LibraryImport(Lib, EntryPoint = "recorder_get_last_error")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static unsafe partial int recorder_get_last_error(RecorderSafeHandle handle, byte* buf, uint len);

    /// <summary>由 <see cref="RecorderSafeHandle.ReleaseHandle"/> 调用；内部先 stop 再释放。</summary>
    [LibraryImport(Lib, EntryPoint = "recorder_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial void recorder_destroy(IntPtr handle);

    [LibraryImport(Lib, EntryPoint = "recorder_version")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static unsafe partial byte* recorder_version();

    [LibraryImport(Lib, EntryPoint = "recorder_has_hardware_encoder")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_has_hardware_encoder(uint encoder);

    /// <summary>
    /// 预热硬件编码器探测，结果由原生侧缓存。
    /// 单次枚举 100–430 ms，只能在后台线程调用。
    /// </summary>
    [LibraryImport(Lib, EntryPoint = "recorder_warm_hardware_probe")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_warm_hardware_probe();

    [LibraryImport(Lib, EntryPoint = "recorder_set_preview_hwnd")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_set_preview_hwnd(RecorderSafeHandle handle, ulong hwnd);

    [LibraryImport(Lib, EntryPoint = "recorder_extract_range", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int recorder_extract_range(
        string srcPath,
        string dstPath,
        ulong startUs,
        ulong endUs,
        uint fps,
        out ulong outDurationUs);

    [LibraryImport(Lib, EntryPoint = "video_player_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_create(ulong hwnd, out IntPtr handle);

    [LibraryImport(Lib, EntryPoint = "video_player_open", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_open(IntPtr handle, string path);

    [LibraryImport(Lib, EntryPoint = "video_player_update_window")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_update_window(IntPtr handle);

    [LibraryImport(Lib, EntryPoint = "video_player_play")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_play(IntPtr handle);

    [LibraryImport(Lib, EntryPoint = "video_player_pause")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_pause(IntPtr handle);

    [LibraryImport(Lib, EntryPoint = "video_player_seek")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_seek(IntPtr handle, double timeSec);

    [LibraryImport(Lib, EntryPoint = "video_player_get_current_time")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_get_current_time(IntPtr handle, out double outTime);

    [LibraryImport(Lib, EntryPoint = "video_player_get_duration")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_get_duration(IntPtr handle, out double outDuration);

    [LibraryImport(Lib, EntryPoint = "video_player_is_paused")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_is_paused(IntPtr handle);

    [LibraryImport(Lib, EntryPoint = "video_player_is_ended")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial int video_player_is_ended(IntPtr handle);

    [LibraryImport(Lib, EntryPoint = "video_player_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    internal static partial void video_player_destroy(IntPtr handle);
}
