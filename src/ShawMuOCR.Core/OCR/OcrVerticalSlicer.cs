using SkiaSharp;

namespace ShawMuOCR.Core.OCR;

/// <summary>
/// 超长图片的纵向切片规划与结果合并。
/// <para>
/// 检测器会按 <c>LimitSideLength</c> 把整图长边等比压缩。10000px 高的截图放进默认 1280 的检测器后，
/// 正文往往只剩 1~2px，DB 检测直接出不了框。这里把超长图沿 Y 轴切成接近方形的块，
/// 逐块识别后再把检测框偏移回原图坐标，保证每块里的文字都保持原始清晰度。
/// </para>
/// </summary>
public static class OcrVerticalSlicer
{
    public const int MinSliceHeight = 1024;
    public const int MaxSliceHeight = 2048;
    public const int MinOverlap = 96;
    public const int MaxOverlap = 256;
    public const double OverlapRatio = 0.12;
    public const double TriggerScale = 1.75;

    /// <summary>单片像素预算，低于 Sdcb 检测器默认的 40,000,000 上限，留出安全余量。</summary>
    private const long MaxSlicePixels = 32_000_000L;

    public readonly record struct Slice(int Top, int Height, int Overlap);

    public readonly record struct SliceResult(Slice Slice, IReadOnlyList<OcrTextBlock> Blocks);

    /// <summary>二维切片块。横向超长图也会被切成接近方形的块，而不是整图压到检测器长边。</summary>
    public readonly record struct Tile(int Left, int Top, int Width, int Height, int OverlapX, int OverlapY);

    public readonly record struct TileResult(Tile Tile, IReadOnlyList<OcrTextBlock> Blocks);

    private readonly record struct AxisSpan(int Start, int Length, int Overlap);

    /// <summary>
    /// 计算纵向切片。普通屏幕截图返回一个覆盖整图的切片，不产生额外开销。
    /// </summary>
    public static IReadOnlyList<Slice> Plan(int width, int height, int maxSideLen)
    {
        if (width <= 0 || height <= 0)
        {
            return [new Slice(0, Math.Max(1, height), 0)];
        }

        int limit = maxSideLen > 0 ? maxSideLen : 1280;
        int sliceHeight = Math.Clamp(width, MinSliceHeight, MaxSliceHeight);

        // 超宽图保持在检测器的像素上限内，避免切片路径再次触发 MaxImagePixels 异常。
        int maxHeightForPixels = (int)Math.Max(256, MaxSlicePixels / width);
        sliceHeight = Math.Min(sliceHeight, maxHeightForPixels);

        int trigger = (int)Math.Ceiling(limit * TriggerScale);
        if (height <= trigger || height <= sliceHeight)
        {
            return [new Slice(0, height, 0)];
        }

        int overlap = Math.Clamp((int)Math.Round(sliceHeight * OverlapRatio), MinOverlap, MaxOverlap);
        int step = sliceHeight - overlap;
        var slices = new List<Slice>((height / step) + 1);

        for (int top = 0; top < height; top += step)
        {
            int sliceH = Math.Min(sliceHeight, height - top);
            slices.Add(new Slice(top, sliceH, overlap));
            if (top + sliceH >= height)
            {
                break;
            }
        }

        // 最后一片如果只比上一片多出几像素，直接并入上一片，省掉一次无意义的推理。
        if (slices.Count > 1)
        {
            var last = slices[^1];
            var prev = slices[^2];
            int newPixels = last.Top + last.Height - (prev.Top + prev.Height);
            if (newPixels <= overlap / 4)
            {
                slices.RemoveAt(slices.Count - 1);
                // 保留原重叠值：上一片变成末片后，Merge 仍用 Overlap/2 计算它的上边界，
                // 否则所有权分界线会向下偏移，在重叠区产生重复行。
                slices[^1] = new Slice(prev.Top, height - prev.Top, prev.Overlap);
            }
        }

        return slices;
    }

    /// <summary>
    /// 计算二维切片。纵向超长、横向超长或两者都超长时都会切成接近方形的块；
    /// 普通屏幕截图仍然只返回一个覆盖全图的块，不产生额外开销。
    /// </summary>
    public static IReadOnlyList<Tile> PlanTiles(int width, int height, int maxSideLen)
    {
        if (width <= 0 || height <= 0)
        {
            return [new Tile(0, 0, Math.Max(1, width), Math.Max(1, height), 0, 0)];
        }

        int limit = maxSideLen > 0 ? maxSideLen : 1280;
        int trigger = (int)Math.Ceiling(limit * TriggerScale);

        bool splitX = width > trigger;
        bool splitY = height > trigger;

        // 长边未到触发线但整图像素已超检测器预算（自定义大 maxSideLen 时可能出现），仍要切。
        if (!splitX && !splitY && (long)width * height > MaxSlicePixels)
        {
            if (width >= height)
            {
                splitX = true;
            }
            else
            {
                splitY = true;
            }
        }

        int tileWidth = width;
        if (splitX)
        {
            // 横切时以高度为基准，让每块尽量接近正方形，文字保持原始清晰度。
            tileWidth = Math.Clamp(height, MinSliceHeight, MaxSliceHeight);
            tileWidth = Math.Min(tileWidth, (int)Math.Max(256, MaxSlicePixels / Math.Max(1, height)));
            tileWidth = Math.Clamp(tileWidth, 1, width);
        }

        int tileHeight = height;
        if (splitY)
        {
            int reference = splitX ? tileWidth : width;
            tileHeight = Math.Clamp(reference, MinSliceHeight, MaxSliceHeight);
            tileHeight = Math.Min(tileHeight, (int)Math.Max(256, MaxSlicePixels / Math.Max(1, tileWidth)));
            tileHeight = Math.Clamp(tileHeight, 1, height);
        }

        var xs = PlanAxis(width, tileWidth, splitX);
        var ys = PlanAxis(height, tileHeight, splitY);

        var tiles = new List<Tile>(xs.Count * ys.Count);
        foreach (var y in ys)
        {
            foreach (var x in xs)
            {
                tiles.Add(new Tile(x.Start, y.Start, x.Length, y.Length, x.Overlap, y.Overlap));
            }
        }

        return tiles;
    }

    private static List<AxisSpan> PlanAxis(int total, int tileSize, bool split)
    {
        if (!split || total <= tileSize)
        {
            return [new AxisSpan(0, total, 0)];
        }

        tileSize = Math.Clamp(tileSize, 1, total);
        int overlap = Math.Clamp((int)Math.Round(tileSize * OverlapRatio), MinOverlap, MaxOverlap);
        overlap = Math.Min(overlap, tileSize - 1);
        int step = Math.Max(1, tileSize - overlap);
        var spans = new List<AxisSpan>((total / step) + 1);

        for (int start = 0; start < total; start += step)
        {
            int length = Math.Min(tileSize, total - start);
            spans.Add(new AxisSpan(start, length, overlap));
            if (start + length >= total)
            {
                break;
            }
        }

        // 末片只多出几像素时并入上一片，省掉一次无意义推理；保留重叠值供 Merge 划分归属。
        if (spans.Count > 1)
        {
            var last = spans[^1];
            var prev = spans[^2];
            int newPixels = last.Start + last.Length - (prev.Start + prev.Length);
            if (newPixels <= overlap / 4)
            {
                spans.RemoveAt(spans.Count - 1);
                spans[^1] = new AxisSpan(prev.Start, total - prev.Start, prev.Overlap);
            }
        }

        return spans;
    }

    /// <summary>
    /// 把各二维切片的识别结果偏移回原图坐标，并按重叠中线剔除重复块。
    /// </summary>
    public static List<OcrTextBlock> MergeTiles(IReadOnlyList<TileResult> results, int width, int height)
    {
        var merged = new List<OcrTextBlock>();

        foreach (var result in results)
        {
            var tile = result.Tile;
            int ownLeft = tile.Left + (tile.Left > 0 ? tile.OverlapX / 2 : 0);
            int ownRight = tile.Left + tile.Width - (tile.Left + tile.Width < width ? tile.OverlapX / 2 : 0);
            int ownTop = tile.Top + (tile.Top > 0 ? tile.OverlapY / 2 : 0);
            int ownBottom = tile.Top + tile.Height - (tile.Top + tile.Height < height ? tile.OverlapY / 2 : 0);

            foreach (var block in result.Blocks)
            {
                if (string.IsNullOrWhiteSpace(block.Text))
                {
                    continue;
                }

                var box = block.BoundingBox;
                var globalBox = new SKRectI(
                    box.Left + tile.Left,
                    box.Top + tile.Top,
                    box.Right + tile.Left,
                    box.Bottom + tile.Top);

                float centerX = (globalBox.Left + globalBox.Right) / 2f;
                float centerY = (globalBox.Top + globalBox.Bottom) / 2f;
                if (centerX < ownLeft || centerX > ownRight || centerY < ownTop || centerY > ownBottom)
                {
                    continue;
                }

                var points = new SKPointI[block.BoxPoints.Count];
                for (int p = 0; p < points.Length; p++)
                {
                    points[p] = new SKPointI(
                        block.BoxPoints[p].X + tile.Left,
                        block.BoxPoints[p].Y + tile.Top);
                }

                merged.Add(new OcrTextBlock
                {
                    Text = block.Text,
                    Confidence = block.Confidence,
                    BoundingBox = new SKRectI(
                        Math.Clamp(globalBox.Left, 0, width),
                        Math.Clamp(globalBox.Top, 0, height),
                        Math.Clamp(globalBox.Right, 0, width),
                        Math.Clamp(globalBox.Bottom, 0, height)),
                    BoxPoints = points
                });
            }
        }

        return RemoveDuplicateLines(merged);
    }

    /// <summary>
    /// 把各切片的识别结果偏移回原图坐标，并按重叠中线剔除重复行。
    /// </summary>
    public static List<OcrTextBlock> Merge(IReadOnlyList<SliceResult> results, int width, int height)
    {
        var merged = new List<OcrTextBlock>();

        for (int i = 0; i < results.Count; i++)
        {
            var slice = results[i].Slice;
            int ownTop = i > 0 ? slice.Top + slice.Overlap / 2 : slice.Top;
            int ownBottom = i < results.Count - 1
                ? slice.Top + slice.Height - slice.Overlap / 2
                : slice.Top + slice.Height;

            foreach (var block in results[i].Blocks)
            {
                if (string.IsNullOrWhiteSpace(block.Text))
                {
                    continue;
                }

                var box = block.BoundingBox;
                var globalBox = new SKRectI(
                    box.Left,
                    box.Top + slice.Top,
                    box.Right,
                    box.Bottom + slice.Top);

                // 重叠区按中线划分归属，同一条文字只由其中一片负责。
                float centerY = (globalBox.Top + globalBox.Bottom) / 2f;
                if (centerY < ownTop || centerY > ownBottom)
                {
                    continue;
                }

                var points = new SKPointI[block.BoxPoints.Count];
                for (int p = 0; p < points.Length; p++)
                {
                    points[p] = new SKPointI(block.BoxPoints[p].X, block.BoxPoints[p].Y + slice.Top);
                }

                merged.Add(new OcrTextBlock
                {
                    Text = block.Text,
                    Confidence = block.Confidence,
                    BoundingBox = new SKRectI(
                        Math.Clamp(globalBox.Left, 0, width),
                        Math.Clamp(globalBox.Top, 0, height),
                        Math.Clamp(globalBox.Right, 0, width),
                        Math.Clamp(globalBox.Bottom, 0, height)),
                    BoxPoints = points
                });
            }
        }

        return RemoveDuplicateLines(merged);
    }

    private static List<OcrTextBlock> RemoveDuplicateLines(List<OcrTextBlock> blocks)
    {
        if (blocks.Count < 2)
        {
            return blocks;
        }

        // 按上边界排序，内层循环一旦发现下一个框已经落到当前框下方即可提前结束。
        var order = new int[blocks.Count];
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }
        Array.Sort(order, (a, b) => blocks[a].BoundingBox.Top.CompareTo(blocks[b].BoundingBox.Top));

        var keep = new bool[blocks.Count];
        Array.Fill(keep, true);

        for (int oi = 0; oi < order.Length; oi++)
        {
            int i = order[oi];
            if (!keep[i])
            {
                continue;
            }

            var a = blocks[i].BoundingBox;
            for (int oj = oi + 1; oj < order.Length; oj++)
            {
                int j = order[oj];
                var b = blocks[j].BoundingBox;
                if (b.Top >= a.Bottom)
                {
                    break;
                }
                if (!keep[j])
                {
                    continue;
                }

                int yOverlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
                int xOverlap = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                int minHeight = Math.Min(a.Height, b.Height);
                int minWidth = Math.Min(a.Width, b.Width);
                if (minHeight <= 0 || minWidth <= 0)
                {
                    continue;
                }

                if (yOverlap * 2 < minHeight || xOverlap * 2 < minWidth)
                {
                    continue;
                }

                // 同一行文字被相邻切片重复识别：保留置信度更高的；置信度相同时保留框更大的。
                bool keepI = blocks[i].Confidence > blocks[j].Confidence
                    || (Math.Abs(blocks[i].Confidence - blocks[j].Confidence) < 0.0001f
                        && a.Width * a.Height >= b.Width * b.Height);
                if (keepI)
                {
                    keep[j] = false;
                }
                else
                {
                    keep[i] = false;
                    break;
                }
            }
        }

        var result = new List<OcrTextBlock>(blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            if (keep[i])
            {
                result.Add(blocks[i]);
            }
        }
        return result;
    }
}
