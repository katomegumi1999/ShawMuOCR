using ShawMuOCR.Core.Sorting;

namespace ShawMuOCR.Core.Settings;

/// <summary>
/// 批量 OCR 转换分块配置
/// </summary>
public sealed class BatchSettings
{
    public bool ExportTxt { get; set; } = true;
    public bool ExportXlsx { get; set; } = true;
    public bool ExportDocx { get; set; } = false;
    public bool SplitColumnsByBlocks { get; set; } = true;
    public int ImageRotationIndex { get; set; } = 0;
    public bool IsSuffixEnabled { get; set; } = true;
    public string SuffixText { get; set; } = "_ocr";
    public bool UseOriginalFolder { get; set; } = true;
    public string CustomOutputDir { get; set; } = string.Empty;
    public int MaxCores { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
    public int GpuStreams { get; set; } = 1;
    public int CpuLimitPercent { get; set; } = 50;

    /// <summary>
    /// PDF 文字层优先：页面已有文字层的区域直接沿用原文，不再重复 OCR。
    /// </summary>
    public bool PdfPreferTextLayer { get; set; } = true;

    /// <summary>
    /// 推理设备调度模式 ("Auto", "GPU", "CPU")
    /// </summary>
    public string SchedulerMode { get; set; } = "Auto";

    /// <summary>
    /// 批量转换自己的文字排版方案，与截图 OCR 的 <c>Ocr.TextLayoutMode</c> 完全独立。
    /// 算法实现仍是同一个 <see cref="OcrLayoutParser"/> / <see cref="IOcrTextSorter"/>，
    /// 只是配置分开：批量常处理整本扫描件，需要的排版策略可能与单张截图不同。
    /// 注意：开启「按检测框自动分列」时该配置会被绕过（TSV 必须逐行保列）。
    /// </summary>
    public string TextLayoutMode { get; set; } = OcrTextLayoutModes.DefaultKey;

    public BatchSettings Clone() => new()
    {
        ExportTxt = ExportTxt,
        ExportXlsx = ExportXlsx,
        ExportDocx = ExportDocx,
        SplitColumnsByBlocks = SplitColumnsByBlocks,
        ImageRotationIndex = ImageRotationIndex,
        IsSuffixEnabled = IsSuffixEnabled,
        SuffixText = SuffixText,
        UseOriginalFolder = UseOriginalFolder,
        CustomOutputDir = CustomOutputDir,
        MaxCores = MaxCores,
        GpuStreams = GpuStreams,
        CpuLimitPercent = CpuLimitPercent,
        PdfPreferTextLayer = PdfPreferTextLayer,
        SchedulerMode = SchedulerMode,
        TextLayoutMode = TextLayoutMode
    };
}
