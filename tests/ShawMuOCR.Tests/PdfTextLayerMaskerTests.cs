using System.Collections.Generic;
using ShawMuOCR.Services.Batch;
using SkiaSharp;
using Xunit;

namespace ShawMuOCR.Tests;

/// <summary>
/// PDF 文字层优先遮罩的几何与像素行为。
/// 背景：带 OCR 文字层的扫描件同时有 page.Text 与整页内嵌图片，
/// 旧逻辑会把两者都输出，导致同一段文字出现两次。
/// </summary>
public class PdfTextLayerMaskerTests
{
    [Fact]
    public void CountBoxesInside_CountsOnlyTextBoxesCenteredInImage()
    {
        var imageBox = PdfTextLayerMasker.FromRectangle(0, 0, 100, 100);

        var textBoxes = new List<PdfTextLayerMasker.Box>
        {
            PdfTextLayerMasker.FromRectangle(10, 10, 30, 30),   // 中心在图片内
            PdfTextLayerMasker.FromRectangle(40, 40, 60, 60),   // 中心在图片内
            PdfTextLayerMasker.FromRectangle(200, 200, 220, 220) // 图片外
        };

        Assert.Equal(2, PdfTextLayerMasker.CountBoxesInside(imageBox, textBoxes));
    }

    [Fact]
    public void IsAspectCompatible_RejectsRotatedPlacement()
    {
        using var normal = new SKBitmap(200, 100);
        using var rotated = new SKBitmap(100, 200);
        var imageBox = PdfTextLayerMasker.FromRectangle(0, 0, 200, 100);

        Assert.True(PdfTextLayerMasker.IsAspectCompatible(imageBox, normal));
        Assert.False(PdfTextLayerMasker.IsAspectCompatible(imageBox, rotated));
    }

    [Fact]
    public void MaskCoveredRegions_PaintsTextLayerAreaAndKeepsOtherPixels()
    {
        using var bitmap = new SKBitmap(100, 100);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0, 128, 0));
        }

        var imageBox = PdfTextLayerMasker.FromRectangle(0, 0, 100, 100);
        var textBoxes = new List<PdfTextLayerMasker.Box>
        {
            // PDF 坐标 y 轴向上：(10,10)-(30,30) 对应位图左下角附近
            PdfTextLayerMasker.FromRectangle(10, 10, 30, 30)
        };

        double ratio = PdfTextLayerMasker.MaskCoveredRegions(bitmap, imageBox, textBoxes);

        // 被文字层覆盖的区域应被涂白（含 2px 描边余量）
        Assert.Equal(SKColors.White, bitmap.GetPixel(20, 80));

        // 未覆盖区域保持原色
        Assert.Equal(new SKColor(0, 128, 0), bitmap.GetPixel(60, 50));

        // 覆盖面积 20x20 / 100x100
        Assert.InRange(ratio, 0.03, 0.05);
    }

    [Fact]
    public void FromRectangle_NormalizesSwappedPoints()
    {
        var box = PdfTextLayerMasker.FromRectangle(30, 20, 10, 5);

        Assert.Equal(10, box.Left);
        Assert.Equal(5, box.Bottom);
        Assert.Equal(30, box.Right);
        Assert.Equal(20, box.Top);
    }
}
