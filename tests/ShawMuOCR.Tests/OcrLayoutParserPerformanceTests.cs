using System.Diagnostics;
using ShawMuOCR.Core.OCR;
using ShawMuOCR.Core.Sorting;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace ShawMuOCR.Tests;

/// <summary>
/// 排版解析的规模测试。
///
/// 只关心一件事：长截图（16000px 高、800 行、每行 2~3 个检测框）这种极端规模下，
/// 聚行的双重循环会不会把耗时推到肉眼可感。单张截图（50~200 个框）远达不到这个量级。
/// </summary>
[Trait("Category", "Slow")]
public class OcrLayoutParserPerformanceTests
{
    private readonly ITestOutputHelper _output;

    public OcrLayoutParserPerformanceTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void SmartParagraph_LongScreenshotScale_StaysUnderBudget()
    {
        var blocks = BuildDensePage(lines: 800, blocksPerLine: 3);

        // 预热：JIT 与首次分配不计入统计
        OcrLayoutParser.Format(blocks, OcrTextLayoutMode.SmartParagraph);

        const int rounds = 5;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < rounds; i++)
        {
            OcrLayoutParser.Format(blocks, OcrTextLayoutMode.SmartParagraph);
        }

        sw.Stop();
        double average = sw.Elapsed.TotalMilliseconds / rounds;
        _output.WriteLine($"{blocks.Length} 个检测框 / 800 行：平均 {average:F2} ms");

        // 一次 OCR 推理在 100~300 ms，排版解析超过 30 ms 就值得优化
        Assert.True(average < 30, $"平均 {average:F2} ms，超出预算");
    }

    [Fact]
    public void SmartParagraph_TypicalScreenshotScale_IsNegligible()
    {
        // 真实单张截图的上界：1080p 一屏密集文字约 100 行、每行 2 个框 = 200 个框。
        // 长截图功能只出图不送 OCR（见 OcrCoordinator.StartLongScreenshotAsync），
        // 所以日常链路碰不到更大的规模。
        var blocks = BuildDensePage(lines: 100, blocksPerLine: 2);

        OcrLayoutParser.Format(blocks, OcrTextLayoutMode.SmartParagraph);

        const int rounds = 200;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < rounds; i++)
        {
            OcrLayoutParser.Format(blocks, OcrTextLayoutMode.SmartParagraph);
        }

        sw.Stop();
        double average = sw.Elapsed.TotalMilliseconds / rounds;
        _output.WriteLine($"典型截图 {blocks.Length} 个检测框：平均 {average:F3} ms");

        Assert.True(average < 2.0, $"平均 {average:F3} ms，超出预算");
    }

    [Fact]
    public void PreserveLines_LongScreenshotScale_StaysUnderBudget()
    {
        var blocks = BuildDensePage(lines: 800, blocksPerLine: 3);

        OcrLayoutParser.Format(blocks, OcrTextLayoutMode.PreserveLines);

        const int rounds = 5;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < rounds; i++)
        {
            OcrLayoutParser.Format(blocks, OcrTextLayoutMode.PreserveLines);
        }

        sw.Stop();
        double average = sw.Elapsed.TotalMilliseconds / rounds;
        _output.WriteLine($"逐行模式 {blocks.Length} 个检测框：平均 {average:F2} ms");

        Assert.True(average < 30, $"平均 {average:F2} ms，超出预算");
    }

    /// <summary>
    /// 构造密集页面：每行 <paramref name="blocksPerLine"/> 个框，行高 20、行距 4。
    /// 文本长度控制在 12 个汉字左右，接近真实正文被切成多段的情形。
    /// </summary>
    private static OcrTextBlock[] BuildDensePage(int lines, int blocksPerLine)
    {
        var blocks = new List<OcrTextBlock>(lines * blocksPerLine);
        string[] samples =
        [
            "这是一段正文内容",
            "被检测框切成多段",
            "需要还原阅读顺序"
        ];

        for (int row = 0; row < lines; row++)
        {
            int top = row * 24;
            int bottom = top + 20;

            for (int col = 0; col < blocksPerLine; col++)
            {
                int left = 10 + col * 140;
                int right = left + 120;

                blocks.Add(new OcrTextBlock
                {
                    Text = samples[col % samples.Length],
                    Confidence = 0.99f,
                    BoundingBox = new SKRectI(left, top, right, bottom),
                    BoxPoints = new[]
                    {
                        new SKPointI(left, top),
                        new SKPointI(right, top),
                        new SKPointI(right, bottom),
                        new SKPointI(left, bottom)
                    }
                });
            }
        }

        return blocks.ToArray();
    }
}
