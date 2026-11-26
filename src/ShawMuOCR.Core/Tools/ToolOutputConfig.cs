using System;

namespace ShawMuOCR.Core.Tools;

/// <summary>
/// 通用工具输出规则配置
/// </summary>
public sealed class ToolOutputConfig
{
    /// <summary>
    /// 是否跟随原文件路径输出（默认 true）
    /// </summary>
    public bool OutputToSourceDirectory { get; set; } = true;

    /// <summary>
    /// 用户自定义的指定输出路径（当 OutputToSourceDirectory 为 false 时生效）
    /// </summary>
    public string? CustomOutputDir { get; set; }

    /// <summary>
    /// 输出文件追加的自定义后缀（例如 "_converted" 或 "_compressed"，可选，可为空）
    /// </summary>
    public string? Suffix { get; set; }

    /// <summary>
    /// 是否直接覆盖已存在的同名文件（默认为 false：如同路径已有同名文件则自动追加 _1, _2 等）
    /// </summary>
    public bool OverwriteExisting { get; set; } = false;

    /// <summary>
    /// 并发处理的最大 CPU 核心数调度（默认 50% 核心数，与批量 OCR 调度一致）
    /// </summary>
    public int MaxCores { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
}
