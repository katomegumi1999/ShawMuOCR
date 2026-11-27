using System;
using System.Collections.Generic;
using SkiaSharp;

namespace ShawMuOCR.Services.Batch;

/// <summary>
/// PDF「文字层优先」几何遮罩工具。
///
/// 背景：带 OCR 文字层的扫描件由「整页图片 + 不可见文字层」组成。
/// 旧逻辑把 page.Text 输出一遍、再把页面内嵌图片整张 OCR 一遍，
/// 同一段文字就会在结果里出现两次。这里把文字层已经覆盖的区域从图片位图上抹掉，
/// 让 OCR 只处理真正没有文字层的区域（表格线、印章、插图等），已有文字层的内容直接沿用原文。
///
/// 坐标约定：PDF 用户空间（原点在左下、y 轴向上），与 PdfPig 的
/// <c>Letter.BoundingBox</c> / <c>IPdfImage.BoundingBox</c> 一致。
/// </summary>
public static class PdfTextLayerMasker
{
    /// <summary>页面坐标下的轴对齐矩形。</summary>
    public readonly record struct Box(double Left, double Bottom, double Right, double Top)
    {
        public double Width => Right - Left;
        public double Height => Top - Bottom;
    }

    /// <summary>把任意两个对角点归一化成「左下 → 右上」矩形。</summary>
    public static Box FromRectangle(double x1, double y1, double x2, double y2) => new(
        Math.Min(x1, x2),
        Math.Min(y1, y2),
        Math.Max(x1, x2),
        Math.Max(y1, y2));

    /// <summary>点是否落在矩形内（含边界）。</summary>
    public static bool ContainsPoint(Box box, double x, double y)
        => x >= box.Left && x <= box.Right && y >= box.Bottom && y <= box.Top;

    /// <summary>统计文字框中心点落在图片放置框内的数量，用于判断图片区域是否已有文字层。</summary>
    public static int CountBoxesInside(Box imageBox, IReadOnlyList<Box> textBoxes)
    {
        if (imageBox.Width <= 0 || imageBox.Height <= 0) return 0;

        int count = 0;
        for (int i = 0; i < textBoxes.Count; i++)
        {
            var box = textBoxes[i];
            double cx = (box.Left + box.Right) / 2.0;
            double cy = (box.Bottom + box.Top) / 2.0;
            if (ContainsPoint(imageBox, cx, cy)) count++;
        }
        return count;
    }

    /// <summary>
    /// 图片放置框与位图像素能否按等比线性映射。
    /// 放置矩阵带旋转/镜像时宽高比会对不上，此时不做遮罩，避免涂错位置。
    /// </summary>
    public static bool IsAspectCompatible(Box imageBox, SKBitmap bitmap, double tolerance = 0.08)
    {
        if (imageBox.Width <= 0 || imageBox.Height <= 0 || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return false;
        }

        double boxAspect = imageBox.Width / imageBox.Height;
        double pixelAspect = (double)bitmap.Width / bitmap.Height;
        double max = Math.Max(boxAspect, pixelAspect);
        return max > 0 && Math.Abs(boxAspect - pixelAspect) <= tolerance * max;
    }

    /// <summary>
    /// 把位图上已被文字层覆盖的区域涂白，返回被覆盖面积占图片面积的比例（0~1）。
    /// 调用前应先用 <see cref="IsAspectCompatible"/> 确认坐标可映射。
    /// </summary>
    public static double MaskCoveredRegions(
        SKBitmap bitmap,
        Box imageBox,
        IReadOnlyList<Box> textBoxes,
        int paddingPx = 2)
    {
        if (bitmap.Width <= 0 || bitmap.Height <= 0 || imageBox.Width <= 0 || imageBox.Height <= 0)
        {
            return 0;
        }

        double scaleX = bitmap.Width / imageBox.Width;
        double scaleY = bitmap.Height / imageBox.Height;

        // 被覆盖面积按页面坐标累计（与位图分辨率无关），重叠部分最后钳制到 1。
        double coveredArea = 0;

        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint
        {
            Color = SKColors.White,
            BlendMode = SKBlendMode.Src,
            IsAntialias = false
        };

        for (int i = 0; i < textBoxes.Count; i++)
        {
            var textBox = textBoxes[i];
            if (textBox.Width <= 0 || textBox.Height <= 0) continue;

            double interLeft = Math.Max(textBox.Left, imageBox.Left);
            double interRight = Math.Min(textBox.Right, imageBox.Right);
            double interBottom = Math.Max(textBox.Bottom, imageBox.Bottom);
            double interTop = Math.Min(textBox.Top, imageBox.Top);
            if (interRight <= interLeft || interTop <= interBottom) continue;

            coveredArea += (interRight - interLeft) * (interTop - interBottom);

            // PDF 的 y 轴向上，位图 y 轴向下，因此纵向坐标要相对图片顶部翻转。
            float left = (float)((interLeft - imageBox.Left) * scaleX) - paddingPx;
            float right = (float)((interRight - imageBox.Left) * scaleX) + paddingPx;
            float top = (float)((imageBox.Top - interTop) * scaleY) - paddingPx;
            float bottom = (float)((imageBox.Top - interBottom) * scaleY) + paddingPx;

            left = Math.Max(0, left);
            top = Math.Max(0, top);
            right = Math.Min(bitmap.Width, right);
            bottom = Math.Min(bitmap.Height, bottom);
            if (right <= left || bottom <= top) continue;

            canvas.DrawRect(new SKRect(left, top, right, bottom), paint);
        }

        canvas.Flush();
        return Math.Clamp(coveredArea / (imageBox.Width * imageBox.Height), 0, 1);
    }
}
