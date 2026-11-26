using ShawMuOCR.Core.OCR;
using ShawMuOCR.Core.Sorting;
using SkiaSharp;
using Xunit;

namespace ShawMuOCR.Tests;

/// <summary>
/// 排版解析公共类的行为测试。
///
/// 覆盖重点是「几何判据能否稳定复现人类阅读直觉」，因此每个用例都用行高 20px 的
/// 规整坐标构造：行距 4px 表示同段折行，行距 ≥ 24px 或左边界偏移 ≥ 40px 表示新段。
/// 这些阈值不是随便取的，它们正好是 1.2 倍行高容差的边界。
/// </summary>
public class OcrLayoutParserTests
{
    /// <summary>构造一个轴对齐的文字块（四点框与包围盒一致，与 PaddleOCR 输出形态相同）。</summary>
    private static OcrTextBlock Block(string text, int left, int top, int right, int bottom) => new()
    {
        Text = text,
        Confidence = 0.99f,
        BoundingBox = new SKRectI(left, top, right, bottom),
        BoxPoints = new[]
        {
            new SKPointI(left, top),
            new SKPointI(right, top),
            new SKPointI(right, bottom),
            new SKPointI(left, bottom)
        }
    };

    private static string Format(OcrTextLayoutMode mode, params OcrTextBlock[] blocks)
        => OcrLayoutParser.Format(blocks, mode);

    // ==================================================================
    // 逐行模式：必须与改造前逐字节一致
    // ==================================================================

    [Fact]
    public void PreserveLines_MatchesLegacySorterOutput()
    {
        var blocks = new[]
        {
            Block("第一行左边", 10, 0, 130, 20),
            Block("第一行右边", 140, 0, 260, 20),
            Block("第二行", 10, 24, 90, 44),
            Block("Third line", 10, 48, 120, 68)
        };

        var legacy = new DefaultOcrTextSorter().SortAndFormat(blocks);
        var parsed = OcrLayoutParser.Format(blocks, OcrTextLayoutMode.PreserveLines);

        Assert.Equal(legacy, parsed);
    }

    [Fact]
    public void PreserveLines_EmptyInput_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, OcrLayoutParser.Format(Array.Empty<OcrTextBlock>(), OcrTextLayoutMode.PreserveLines));
        Assert.Equal(string.Empty, OcrLayoutParser.Format(null, OcrTextLayoutMode.SmartParagraph));
    }

    // ==================================================================
    // 智能分段
    // ==================================================================

    [Fact]
    public void SmartParagraph_MergesWrappedLinesAndShortLastLine()
    {
        // 三行左右边缘对齐（末行排不满），应视为一段
        var blocks = new[]
        {
            Block("这是一段被排版切成三行的", 10, 0, 400, 20),
            Block("正文，它的左右边缘都是对齐", 10, 24, 400, 44),
            Block("的。", 10, 48, 200, 68)
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.Equal("这是一段被排版切成三行的正文，它的左右边缘都是对齐的。", result);
    }

    [Fact]
    public void SmartParagraph_BreaksOnNewIndent()
    {
        var blocks = new[]
        {
            Block("第一段的内容在这里", 10, 0, 400, 20),
            Block("继续写完这一行。", 10, 24, 400, 44),
            // 缩进 40px = 两字符，超过 1.2 倍行高（24px）的容差 → 必须切段
            Block("第二段有缩进开头", 50, 48, 400, 68),
            Block("后面恢复正常对齐。", 10, 72, 400, 92)
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.Equal(
            "第一段的内容在这里继续写完这一行。\n第二段有缩进开头后面恢复正常对齐。",
            result);
    }

    [Fact]
    public void SmartParagraph_BreaksOnSentenceEndEvenWhenEdgesAlign()
    {
        // 左右边缘完全对齐、行距也正常，纯几何会判成同段；
        // 靠「上一行以句末标点收尾」的兜底否决切成两段。
        var blocks = new[]
        {
            Block("这是独立的一句话。", 10, 0, 400, 20),
            Block("这是另一句话。", 10, 24, 400, 44)
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.Equal("这是独立的一句话。\n这是另一句话。", result);
    }

    [Fact]
    public void SmartParagraph_DoesNotBreakWhenNextLineStartsLowercase()
    {
        // 上一行以英文句点结尾，但下一行是小写开头 —— 是折行不是新段
        var blocks = new[]
        {
            Block("the quick brown fox jumps over", 10, 0, 400, 20),
            Block("a lazy dog and keeps running.", 10, 24, 400, 44)
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.DoesNotContain('\n', result);
    }

    [Fact]
    public void SmartParagraph_KeepsCjkLinesWithoutSpaces()
    {
        var blocks = new[]
        {
            Block("中文折行时不需要", 10, 0, 400, 20),
            Block("补空格。", 10, 24, 400, 44)
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.Equal("中文折行时不需要补空格。", result);
    }

    [Fact]
    public void SmartParagraph_AddsSpaceBetweenEnglishWords()
    {
        var blocks = new[]
        {
            Block("the recognition result", 10, 0, 400, 20),
            Block("should join with a space.", 10, 24, 400, 44)
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.Equal("the recognition result should join with a space.", result);
    }

    [Fact]
    public void SmartParagraph_RemovesHyphenAtWrappedWord()
    {
        var blocks = new[]
        {
            Block("this is an inter-", 10, 0, 400, 20),
            Block("national standard.", 10, 24, 400, 44)
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.Equal("this is an international standard.", result);
    }

    // ==================================================================
    // 单行 / 代码 / 表格
    // ==================================================================

    [Fact]
    public void SingleLine_JoinsEveryLine()
    {
        var blocks = new[]
        {
            Block("第一行", 10, 0, 400, 20),
            Block("第二行", 10, 24, 400, 44),
            Block("第三行", 10, 48, 400, 68)
        };

        string result = Format(OcrTextLayoutMode.SingleLine, blocks);

        Assert.Equal("第一行第二行第三行", result);
    }

    [Fact]
    public void CodeBlock_KeepsEveryVisualLine()
    {
        var blocks = new[]
        {
            Block("这是独立的一句话。", 10, 0, 400, 20),
            Block("这是另一句话。", 10, 24, 400, 44)
        };

        string result = Format(OcrTextLayoutMode.CodeBlock, blocks);

        Assert.Equal("这是独立的一句话。\n这是另一句话。", result);
    }

    [Fact]
    public void CodeBlock_RestoresIndentByLineHeight()
    {
        var blocks = new[]
        {
            Block("if (x) {", 10, 0, 300, 20),
            // 缩进 20px = 一个行高 → 还原成两个空格
            Block("return 1;", 30, 24, 300, 44),
            Block("}", 10, 48, 300, 68)
        };

        string result = Format(OcrTextLayoutMode.CodeBlock, blocks);

        Assert.Equal("if (x) {\n  return 1;\n}", result);
    }

    [Fact]
    public void SeparateColumns_NeverMergesRows_AndKeepsTabs()
    {
        var blocks = new[]
        {
            Block("A", 10, 0, 100, 20),
            Block("B", 110, 0, 200, 20)
        };

        // 即便排版方案是智能分段，表格分列也必须保持一视觉行一行 + 制表符
        string result = OcrLayoutParser.Format(blocks, OcrTextLayoutMode.SmartParagraph, separateColumns: true);

        Assert.Equal("A\tB", result);
    }

    // ==================================================================
    // 旋转矫正
    // ==================================================================

    [Fact]
    public void RotationCorrection_MergesTiltedSegmentsIntoOneLine()
    {
        // 一行文字被切成左右两段，整体倾斜约 15°。
        // 不做矫正时，右段的 bbox 底部会超出左段底部 48px 以上，被判成两行；
        // 矫正后两段的中线几乎重合，必须合成一行。
        var left = new OcrTextBlock
        {
            Text = "左半段",
            Confidence = 0.99f,
            BoundingBox = new SKRectI(95, 100, 390, 197),
            BoxPoints = new[]
            {
                new SKPointI(100, 100),
                new SKPointI(390, 178),
                new SKPointI(385, 197),
                new SKPointI(95, 119)
            }
        };

        var right = new OcrTextBlock
        {
            Text = "右半段",
            Confidence = 0.99f,
            BoundingBox = new SKRectI(395, 180, 593, 251),
            BoxPoints = new[]
            {
                new SKPointI(400, 180),
                new SKPointI(593, 232),
                new SKPointI(588, 251),
                new SKPointI(395, 199)
            }
        };

        string result = OcrLayoutParser.Format(new[] { left, right }, OcrTextLayoutMode.SmartParagraph);

        Assert.DoesNotContain('\n', result);
        Assert.Contains("左半段", result);
        Assert.Contains("右半段", result);
        Assert.True(
            result.IndexOf("左半段", StringComparison.Ordinal) < result.IndexOf("右半段", StringComparison.Ordinal),
            "左段必须排在右段之前");
    }

    [Fact]
    public void RotationCorrection_IsSkippedWhenBoxPointsMissing()
    {
        // 缺四点框时整体放弃旋转（混坐标系比不旋转更错），此时仍应能正常输出
        var blocks = new[]
        {
            new OcrTextBlock { Text = "没有四点", BoundingBox = new SKRectI(10, 0, 200, 20) },
            new OcrTextBlock { Text = "也能排序", BoundingBox = new SKRectI(10, 24, 200, 44) }
        };

        string result = Format(OcrTextLayoutMode.SmartParagraph, blocks);

        Assert.Contains("没有四点", result);
        Assert.Contains("也能排序", result);
    }
}
