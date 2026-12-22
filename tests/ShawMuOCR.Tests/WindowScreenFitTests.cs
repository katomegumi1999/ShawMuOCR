using ShawMuOCR.Services;
using Xunit;

namespace ShawMuOCR.Tests;

/// <summary>
/// 窗口初始尺寸按 Windows 显示缩放比例与工作区自适应（DIP 换算）的纯计算测试。
/// </summary>
public class WindowScreenFitTests
{
    [Fact]
    public void ComputeFittedSize_1920x1080At150Percent_ShrinksMainWindowToFit()
    {
        // 1920×1080@150%：工作区约 1920×1032 物理像素 → 1280×688 DIP
        var fitted = WindowScreenFit.ComputeFittedSize(1280, 688, 1160, 680, 900, 540);

        Assert.True(fitted.Width <= 1280 - 48 + 0.01, $"width={fitted.Width}");
        Assert.True(fitted.Height <= 688 - 48 + 0.01, $"height={fitted.Height}");
        Assert.True(fitted.Height >= fitted.MinHeight);
        Assert.True(fitted.Width >= fitted.MinWidth);
        // 等比收敛，保持设计宽高比
        Assert.InRange(fitted.Width / fitted.Height, 1160.0 / 680 - 0.03, 1160.0 / 680 + 0.03);
    }

    [Fact]
    public void ComputeFittedSize_1366x768At125Percent_ShrinksAndClampsMinSize()
    {
        // 1366×768@125%：工作区约 1366×728 物理像素 → 1092.8×582.4 DIP
        var fitted = WindowScreenFit.ComputeFittedSize(1092.8, 582.4, 1160, 680, 900, 540);

        Assert.True(fitted.Width <= 1092.8 - 48 + 0.01, $"width={fitted.Width}");
        Assert.True(fitted.Height <= 582.4 - 48 + 0.01, $"height={fitted.Height}");
        Assert.True(fitted.MinWidth <= fitted.Width);
        Assert.True(fitted.MinHeight <= fitted.Height);
        Assert.True(fitted.MinHeight < 540); // 最小高度也被压到可用工作区以内
    }

    [Fact]
    public void ComputeFittedSize_4KAt100Percent_KeepsDesignSize()
    {
        var fitted = WindowScreenFit.ComputeFittedSize(3840, 2120, 1160, 680, 900, 540);

        Assert.Equal(1160, fitted.Width);
        Assert.Equal(680, fitted.Height);
        Assert.Equal(900, fitted.MinWidth);
        Assert.Equal(540, fitted.MinHeight);
    }
}
