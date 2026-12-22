using ShawMuOCR.Core.OCR;
using SkiaSharp;
using Xunit;

namespace ShawMuOCR.Tests;

public class OcrVerticalSlicerTests
{
    [Fact]
    public void Plan_NormalScreen_ReturnsSingleFullSlice()
    {
        var slices = OcrVerticalSlicer.Plan(1920, 1080, 1280);

        var slice = Assert.Single(slices);
        Assert.Equal(0, slice.Top);
        Assert.Equal(1080, slice.Height);
    }

    [Fact]
    public void Plan_FourKHeight_DoesNotSlice()
    {
        var slices = OcrVerticalSlicer.Plan(3840, 2160, 1280);

        Assert.Single(slices);
        Assert.Equal(2160, slices[0].Height);
    }

    [Fact]
    public void Plan_VeryTallImage_CoversWholeHeightWithOverlap()
    {
        const int height = 10_000;
        var slices = OcrVerticalSlicer.Plan(1920, height, 1280);

        Assert.True(slices.Count > 1);
        Assert.Equal(0, slices[0].Top);
        Assert.Equal(height, slices[^1].Top + slices[^1].Height);

        for (int i = 0; i < slices.Count; i++)
        {
            Assert.InRange(slices[i].Height, 1, OcrVerticalSlicer.MaxSliceHeight);

            if (i > 0)
            {
                int previousBottom = slices[i - 1].Top + slices[i - 1].Height;
                Assert.True(slices[i].Top < previousBottom, "相邻切片之间必须有重叠，避免文字被切断");
                Assert.True(slices[i].Top <= previousBottom, "切片之间不能出现空隙");
            }
        }
    }

    [Fact]
    public void Plan_NarrowTallImage_UsesSquareLikeSlices()
    {
        var slices = OcrVerticalSlicer.Plan(800, 6000, 1280);

        Assert.True(slices.Count > 1);
        Assert.All(slices, s => Assert.InRange(s.Height, 1, 1024));
    }

    [Fact]
    public void Plan_WideImage_KeepsEverySliceUnderDetectorPixelBudget()
    {
        const int width = 16_384;
        var slices = OcrVerticalSlicer.Plan(width, 10_000, 1280);

        Assert.True(slices.Count > 1);
        Assert.All(slices, s => Assert.True((long)width * s.Height <= 32_000_000));
    }

    [Fact]
    public void Plan_MergedTailSlice_KeepsOverlapForMergeOwnership()
    {
        var slices = OcrVerticalSlicer.Plan(800, 2827, 1280);

        Assert.Equal(3, slices.Count);
        Assert.Equal(1802, slices[^1].Top);
        Assert.True(slices[^1].Overlap > 0, "并掉末片后仍要保留重叠值，否则 Merge 会错判上一片的上边界");
    }

    [Fact]
    public void Merge_OffsetsSliceCoordinatesAndKeepsDistinctLines()
    {
        var first = new OcrVerticalSlicer.Slice(0, 1024, 128);
        var second = new OcrVerticalSlicer.Slice(896, 1024, 128);

        var merged = OcrVerticalSlicer.Merge(
        [
            new OcrVerticalSlicer.SliceResult(first, [Block("A", 10, 100, 200, 130)]),
            new OcrVerticalSlicer.SliceResult(second, [Block("B", 10, 150, 200, 180)])
        ], 500, 1920);

        Assert.Equal(2, merged.Count);

        var a = Assert.Single(merged, b => b.Text == "A");
        Assert.Equal(100, a.BoundingBox.Top);
        Assert.Equal(100, a.BoxPoints[0].Y);

        var b = Assert.Single(merged, b => b.Text == "B");
        Assert.Equal(1046, b.BoundingBox.Top);
        Assert.Equal(1046, b.BoxPoints[0].Y);
    }

    [Fact]
    public void Merge_OverlapLineBelongsToOnlyOneSlice()
    {
        var first = new OcrVerticalSlicer.Slice(0, 1024, 128);
        var second = new OcrVerticalSlicer.Slice(896, 1024, 128);

        var merged = OcrVerticalSlicer.Merge(
        [
            new OcrVerticalSlicer.SliceResult(first, [Block("DUP", 10, 930, 200, 960)]),
            new OcrVerticalSlicer.SliceResult(second, [Block("DUP", 10, 34, 200, 64)])
        ], 500, 1920);

        var block = Assert.Single(merged);
        Assert.Equal("DUP", block.Text);
        Assert.Equal(930, block.BoundingBox.Top);
    }

    [Fact]
    public void Merge_BoundaryDuplicate_KeepsHigherConfidenceBlock()
    {
        var first = new OcrVerticalSlicer.Slice(0, 1024, 128);
        var second = new OcrVerticalSlicer.Slice(896, 1024, 128);

        var merged = OcrVerticalSlicer.Merge(
        [
            new OcrVerticalSlicer.SliceResult(first, [Block("LINE", 10, 930, 200, 988, 0.95f)]),
            new OcrVerticalSlicer.SliceResult(second, [Block("LINE", 10, 60, 200, 72, 0.60f)])
        ], 500, 1920);

        var block = Assert.Single(merged);
        Assert.Equal("LINE", block.Text);
        Assert.Equal(0.95f, block.Confidence);
    }

    [Fact]
    public void PlanTiles_NormalScreen_ReturnsSingleFullTile()
    {
        var tile = Assert.Single(OcrVerticalSlicer.PlanTiles(1920, 1080, 1280));

        Assert.Equal(0, tile.Left);
        Assert.Equal(0, tile.Top);
        Assert.Equal(1920, tile.Width);
        Assert.Equal(1080, tile.Height);
    }

    [Fact]
    public void PlanTiles_VeryWideImage_SlicesHorizontally()
    {
        const int width = 20_000;
        const int height = 1080;
        var tiles = OcrVerticalSlicer.PlanTiles(width, height, 1280);

        Assert.True(tiles.Count > 1, "横向超长图必须横切，不能整图压到 1280 长边");
        Assert.All(tiles, t =>
        {
            Assert.Equal(0, t.Top);
            Assert.Equal(height, t.Height);
            Assert.InRange(t.Width, 1, OcrVerticalSlicer.MaxSliceHeight);
        });

        Assert.Equal(0, tiles[0].Left);
        Assert.Equal(width, tiles[^1].Left + tiles[^1].Width);
        for (int i = 1; i < tiles.Count; i++)
        {
            int previousRight = tiles[i - 1].Left + tiles[i - 1].Width;
            Assert.True(tiles[i].Left < previousRight, "横向相邻切片之间必须有重叠");
        }
    }

    [Fact]
    public void PlanTiles_HugeBothDirections_CoversWholeImage()
    {
        const int width = 12_000;
        const int height = 9_000;
        var tiles = OcrVerticalSlicer.PlanTiles(width, height, 1280);

        Assert.True(tiles.Count > 1);
        Assert.Contains(tiles, t => t.Left > 0);
        Assert.Contains(tiles, t => t.Top > 0);
        Assert.Equal(0, tiles.Min(t => t.Left));
        Assert.Equal(0, tiles.Min(t => t.Top));
        Assert.Equal(width, tiles.Max(t => t.Left + t.Width));
        Assert.Equal(height, tiles.Max(t => t.Top + t.Height));
        Assert.All(tiles, t => Assert.True((long)t.Width * t.Height <= 32_000_000));
    }

    [Fact]
    public void MergeTiles_OffsetsCoordinatesAndDedupesOverlapColumn()
    {
        var left = new OcrVerticalSlicer.Tile(0, 0, 1024, 1024, 128, 0);
        var right = new OcrVerticalSlicer.Tile(896, 0, 1024, 1024, 128, 0);

        var merged = OcrVerticalSlicer.MergeTiles(
        [
            new OcrVerticalSlicer.TileResult(left,
            [
                Block("A", 10, 100, 200, 130),
                Block("DUP", 900, 300, 1020, 340, 0.95f)
            ]),
            new OcrVerticalSlicer.TileResult(right,
            [
                Block("B", 10, 150, 200, 180),
                Block("DUP", 4, 300, 124, 340, 0.60f)
            ])
        ], 1920, 1080);

        Assert.Equal(3, merged.Count);

        var a = Assert.Single(merged, b => b.Text == "A");
        Assert.Equal(10, a.BoundingBox.Left);
        Assert.Equal(100, a.BoundingBox.Top);

        var b = Assert.Single(merged, b => b.Text == "B");
        Assert.Equal(906, b.BoundingBox.Left);
        Assert.Equal(150, b.BoundingBox.Top);

        var dup = Assert.Single(merged, x => x.Text == "DUP");
        Assert.Equal(0.95f, dup.Confidence, 3);
    }

    private static OcrTextBlock Block(string text, int left, int top, int right, int bottom, float confidence = 0.9f)
    {
        return new OcrTextBlock
        {
            Text = text,
            Confidence = confidence,
            BoundingBox = new SKRectI(left, top, right, bottom),
            BoxPoints =
            [
                new SKPointI(left, top),
                new SKPointI(right, top),
                new SKPointI(right, bottom),
                new SKPointI(left, bottom)
            ]
        };
    }
}
