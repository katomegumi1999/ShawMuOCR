using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace ShawMuOCR.Services;

/// <summary>
/// 让窗口初始尺寸自动适配当前显示器的 Windows 缩放比例（DPI）与工作区。
///
/// Avalonia 的 <see cref="Window.Width"/>/<see cref="Window.Height"/> 单位是 DIP（逻辑像素），
/// 系统缩放 125% / 150% 时 1160×680 DIP 实际会占 1450×850 / 1740×1020 物理像素；
/// 在 1366×768@125%（逻辑约 1093×614）或 1920×1080@150%（逻辑 1280×720，再扣任务栏）
/// 这类屏幕上，固定设计尺寸会超出工作区，导致窗口底部/右侧被裁掉或标题栏跑出屏幕。
///
/// 本类把 <see cref="Screen.WorkingArea"/>（物理像素）按 <see cref="Screen.Scaling"/> 换算为 DIP，
/// 对设计尺寸做等比收敛：屏幕够大时保持原始设计尺寸，不够大时等比缩小并收紧最小尺寸下限，
/// 最后在当前显示器工作区内居中。不修改最大化/还原行为，也不干预用户手动调整后的窗口大小。
/// </summary>
public static class WindowScreenFit
{
    /// <summary>工作区四周预留的 DIP 边距（给窗口标题栏、阴影和任务栏留余量）</summary>
    private const double DefaultMarginDip = 24.0;

    /// <returns>已按屏幕工作区应用尺寸时返回 true；平台/屏幕信息尚未就绪返回 false（调用方可稍后重试）。</returns>
    public static bool FitInitialSize(
        Window window,
        double designWidth,
        double designHeight,
        double minWidth,
        double minHeight,
        bool centerInWorkingArea = true,
        double marginDip = DefaultMarginDip)
    {
        if (window is null || designWidth <= 0 || designHeight <= 0)
        {
            return false;
        }

        Screen? screen = null;
        try
        {
            screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        }
        catch
        {
            // 极早期平台尚未就绪时保持 XAML 中的默认尺寸与 CenterScreen 行为
        }

        if (screen is null)
        {
            return false;
        }

        double scaling = screen.Scaling > 0.01 ? screen.Scaling : 1.0;
        PixelRect work = screen.WorkingArea;
        if (work.Width <= 0 || work.Height <= 0)
        {
            return false;
        }

        double workWidthDip = work.Width / scaling;
        double workHeightDip = work.Height / scaling;
        var fitted = ComputeFittedSize(workWidthDip, workHeightDip, designWidth, designHeight, minWidth, minHeight, marginDip);

        window.MinWidth = fitted.MinWidth;
        window.MinHeight = fitted.MinHeight;
        window.Width = fitted.Width;
        window.Height = fitted.Height;
        double width = fitted.Width;
        double height = fitted.Height;

        // 在主窗口场景下主动在所在显示器工作区内居中（Position 为物理像素坐标）；
        // 对话框（CenterOwner）不接管位置，交给 Avalonia 围绕父窗口居中。
        if (!centerInWorkingArea)
        {
            return true;
        }

        int physicalWidth = (int)Math.Round(width * scaling);
        int physicalHeight = (int)Math.Round(height * scaling);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new PixelPoint(
            work.X + Math.Max(0, (work.Width - physicalWidth) / 2),
            work.Y + Math.Max(0, (work.Height - physicalHeight) / 2));
        return true;
    }

    /// <summary>
    /// 纯计算部分：输入工作区与设计尺寸（均为 DIP），输出等比收敛后的窗口尺寸与最小尺寸下限。
    /// 屏幕足够大时原样返回设计尺寸；不足时按宽高比等比缩小，并保证最小尺寸不超过可用工作区。
    /// </summary>
    public static (double Width, double Height, double MinWidth, double MinHeight) ComputeFittedSize(
        double workWidthDip,
        double workHeightDip,
        double designWidth,
        double designHeight,
        double minWidth,
        double minHeight,
        double marginDip = DefaultMarginDip)
    {
        double availableWidth = Math.Max(320.0, workWidthDip - marginDip * 2);
        double availableHeight = Math.Max(240.0, workHeightDip - marginDip * 2);

        // 最小尺寸不能大于可用工作区，否则高缩放的窄小屏幕上窗口仍会被强行撑出屏幕
        double effectiveMinWidth = Math.Min(minWidth, availableWidth);
        double effectiveMinHeight = Math.Min(minHeight, availableHeight);

        // 等比收敛，避免只压扁一个方向导致布局比例失调
        double fitScale = Math.Min(1.0, Math.Min(availableWidth / designWidth, availableHeight / designHeight));
        double width = Math.Max(effectiveMinWidth, Math.Round(designWidth * fitScale));
        double height = Math.Max(effectiveMinHeight, Math.Round(designHeight * fitScale));

        return (width, height, effectiveMinWidth, effectiveMinHeight);
    }
}
