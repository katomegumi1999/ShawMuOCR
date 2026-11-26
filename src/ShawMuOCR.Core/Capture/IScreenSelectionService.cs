using ShawMuOCR.Core.OCR;

namespace ShawMuOCR.Core.Capture;

public sealed class ScreenSelectionResult
{
    public required OcrImage Image { get; init; }
    public required ScreenRect ScreenBounds { get; init; }
    public ScreenPoint? StartPoint { get; init; }
}

public interface IScreenSelectionService
{
    /// <summary>
    /// 在屏幕上呈现全屏截图遮罩并供用户交互框选，返回用户所选物理区域裁剪后的图像；若用户取消（按 ESC 或右键）则返回 null。
    /// </summary>
    Task<OcrImage?> SelectRegionAsync(OcrImage fullScreenshot, ScreenRect virtualBounds);

    /// <summary>
    /// 包含选区物理屏幕坐标的全功能框选；若取消返回 null。
    /// </summary>
    async Task<ScreenSelectionResult?> SelectRegionExAsync(OcrImage fullScreenshot, ScreenRect virtualBounds)
    {
        var img = await SelectRegionAsync(fullScreenshot, virtualBounds);
        return img != null ? new ScreenSelectionResult { Image = img, ScreenBounds = new ScreenRect(0, 0, img.Width, img.Height) } : null;
    }

    /// <summary>
    /// 框选完成后是否保留遮罩窗口，等调用方显示下一层界面后再由
    /// <see cref="ReleaseSelectionOverlay"/> 释放。
    /// <para>
    /// 用于「全屏原位标注」：原生遮罩与随后的标注窗口是同一视觉画面的两层实现，
    /// 若框选一结束就销毁遮罩，会露出一瞬未遮罩的桌面再重新盖上，形成闪烁。
    /// 默认实现忽略该参数（保持原有立即关闭行为）。
    /// </para>
    /// </summary>
    Task<ScreenSelectionResult?> SelectRegionExAsync(OcrImage fullScreenshot, ScreenRect virtualBounds, bool holdOverlayUntilReleased)
        => SelectRegionExAsync(fullScreenshot, virtualBounds);

    /// <summary>
    /// 释放由 <c>holdOverlayUntilReleased</c> 保留的遮罩窗口；未保留时为空操作。
    /// </summary>
    void ReleaseSelectionOverlay()
    {
    }
}
