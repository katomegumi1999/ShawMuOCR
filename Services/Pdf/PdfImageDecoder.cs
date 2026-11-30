using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SkiaSharp;
using UglyToad.PdfPig.Content;

namespace ShawMuOCR.Services.Pdf;

/// <summary>
/// PDF 内嵌图片统一解码器。
/// 部分生成器会写出 Filter=[/FlateDecode, /DCTDecode] 的图片：
/// RawBytes 是 zlib 压缩后的 JPEG，PdfPig 的 TryGetPng 与 SkiaSharp 直接解码都会失败，
/// 页面渲染管线也可能输出全白页。这里统一提供「直接解码 → 嗅探 zlib 头 → 解压后重试」链路，
/// 供批量 OCR、PDF 转图片、PDF 压缩共用，避免各自实现出现解码差异。
/// </summary>
public static class PdfImageDecoder
{
    /// <summary>
    /// 解码单张 PDF 内嵌图片，失败返回 null。
    /// </summary>
    public static SKBitmap? Decode(IPdfImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        try
        {
            if (image.TryGetPng(out var png) && png is { Length: > 0 })
            {
                var pngBitmap = SKBitmap.Decode(png);
                if (pngBitmap != null) return pngBitmap;
            }

            var raw = image.RawBytes.ToArray();
            if (raw.Length == 0) return null;

            try
            {
                var direct = SKBitmap.Decode(raw);
                if (direct != null) return direct;
            }
            catch
            {
                // 非 Skia 可直接识别的编码，继续尝试解压
            }

            // zlib 头 0x78：先 FlateDecode 再交给 Skia 解码（通常是 DCTDecode 的 JPEG）
            if (raw.Length > 2 && raw[0] == 0x78)
            {
                using var input = new MemoryStream(raw);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                var inflated = output.ToArray();
                if (inflated.Length > 0)
                {
                    return SKBitmap.Decode(inflated);
                }
            }
        }
        catch
        {
            // 解码失败由调用方按「无法解码」处理
        }

        return null;
    }

    /// <summary>
    /// 尝试解码页面中覆盖面积最大的内嵌位图（面积占比需达到阈值）。
    /// 扫描件优先直接使用原始位图，可避开栅格化渲染在特殊滤镜下输出空白的问题。
    /// </summary>
    public static SKBitmap? TryDecodeLargestPageImage(Page page, double minPageAreaRatio = 0.9)
    {
        ArgumentNullException.ThrowIfNull(page);

        try
        {
            double pageArea = Math.Abs(page.Width * page.Height);
            if (pageArea <= 0) return null;

            var candidates = page.GetImages()
                .Select(image =>
                {
                    var bounds = image.BoundingBox;
                    double width = Math.Abs(bounds.Right - bounds.Left);
                    double height = Math.Abs(bounds.Top - bounds.Bottom);
                    return (Image: image, Area: width * height);
                })
                .Where(x => x.Area >= pageArea * minPageAreaRatio && x.Area > 0)
                .OrderByDescending(x => x.Area);

            foreach (var candidate in candidates)
            {
                var bitmap = Decode(candidate.Image);
                if (bitmap != null) return bitmap;
            }
        }
        catch
        {
            // 页面结构异常时交由调用方回退到渲染路径
        }

        return null;
    }
}
