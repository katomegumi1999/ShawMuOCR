using System;
using System.Threading;

namespace ShawMuOCR.Core.Scheduling;

/// <summary>
/// 批量处理与工具管线的公共 CPU 调度辅助工具
/// 统一管理系统 CPU 核心感知、50% 核心数默认分配、范围约束以及并发限流信号量构造
/// </summary>
public static class CpuSchedulingHelper
{
    /// <summary>
    /// 获取当前宿主机器的逻辑 CPU 核心总数（至少为 1）
    /// </summary>
    public static int SystemCoreCount => Math.Max(1, Environment.ProcessorCount);

    /// <summary>
    /// 默认并发核心数（按系统逻辑核心数的 50% 计算，至少为 1）
    /// </summary>
    public static int DefaultConcurrency => Math.Max(1, SystemCoreCount / 2);

    /// <summary>
    /// 将请求的核心数严格约束在 [1, SystemCoreCount] 范围内
    /// </summary>
    /// <param name="requestedCores">请求的核心数</param>
    /// <returns>合法的核心数</returns>
    public static int ClampCores(int requestedCores) => Math.Clamp(requestedCores, 1, SystemCoreCount);

    /// <summary>
    /// 获取友好的系统调度摘要文本（例如："本机共 16 逻辑核 (默认 8 核 / 上限 16 核)"）
    /// </summary>
    public static string GetSchedulerSummaryText() =>
        $"本机共 {SystemCoreCount} 逻辑核 (默认 {DefaultConcurrency} 核 / 上限 {SystemCoreCount} 核)";

    /// <summary>
    /// 根据请求的核心数创建并发控制信号量 SemaphoreSlim
    /// </summary>
    /// <param name="requestedCores">请求的核心数（若为 null 或小于等于 0 则使用默认核心数）</param>
    /// <returns>已按系统核心数约束的 SemaphoreSlim 实例</returns>
    public static SemaphoreSlim CreateSemaphore(int? requestedCores = null)
    {
        int cores = requestedCores.HasValue && requestedCores.Value > 0
            ? ClampCores(requestedCores.Value)
            : DefaultConcurrency;
        return new SemaphoreSlim(cores, cores);
    }
}
