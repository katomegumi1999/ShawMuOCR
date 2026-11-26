using SkiaSharp;

namespace ShawMuOCR.Core.Editor;

public sealed class TextElement : IImageElement
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public float X { get; set; }
    public float Y { get; set; }
    public string Text { get; set; } = string.Empty;
    public SKColor Color { get; set; } = new SKColor(229, 57, 53);
    public float FontSize { get; set; } = 40f;
    public float StrokeWidth { get; set; } = 4f;
    public bool IsBold { get; set; } = true;
    public float Rotation { get; set; } = 0f;

    /// <summary>
    /// 按换行拆分文本，并把 \r\n / \r 统一成 \n。
    /// Windows 下 TextBox 换行插入的是 \r\n，若只按 \n 拆分，行尾会残留 \r，
    /// Skia 会把它当成字符画成缺字符方框（tofu）。
    /// </summary>
    private static string[] SplitLines(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    public SKRect BoundingBox
    {
        get
        {
            if (string.IsNullOrEmpty(Text))
            {
                return new SKRect(X - 4f, Y - 4f, X + 20f, Y + 24f);
            }

            var weight = StrokeWidth <= 2.5f ? SKFontStyleWeight.Normal :
                         (StrokeWidth <= 5f ? SKFontStyleWeight.SemiBold :
                         (StrokeWidth <= 10f ? SKFontStyleWeight.Bold : SKFontStyleWeight.ExtraBold));
            if (!IsBold) weight = SKFontStyleWeight.Normal;

            using var typeface = SKTypeface.FromFamilyName(
                "Microsoft YaHei",
                weight,
                SKFontStyleWidth.Normal,
                SKFontStyleSlant.Upright) ?? SKTypeface.Default;
            using var font = new SKFont(typeface, FontSize);

            var lines = SplitLines(Text);
            float maxW = 0f;
            float lineH = FontSize * 1.25f;

            foreach (var line in lines)
            {
                float w = font.MeasureText(line);
                if (w > maxW) maxW = w;
            }

            float strokeExtra = StrokeWidth > 2f ? (StrokeWidth - 2f) * 0.3f : 0f;
            float totalH = lines.Length * lineH;
            return new SKRect(X - 4f - strokeExtra, Y - 2f - strokeExtra, X + maxW + 8f + strokeExtra, Y + totalH + 4f + strokeExtra);
        }
    }

    /// <summary>
    /// 按与 <see cref="Render"/> 完全相同的字体与行高，返回文字块（多行）的宽与总高。
    /// 用于把整块文字围绕某个锚点居中，保证输入框显示与落定后渲染位置一致。
    /// </summary>
    public static (float Width, float Height) MeasureTextBlock(string text, float fontSize, float strokeWidth, bool isBold)
    {
        if (string.IsNullOrEmpty(text)) return (0f, 0f);

        var weight = strokeWidth <= 2.5f ? SKFontStyleWeight.Normal :
                     (strokeWidth <= 5f ? SKFontStyleWeight.SemiBold :
                     (strokeWidth <= 10f ? SKFontStyleWeight.Bold : SKFontStyleWeight.ExtraBold));
        if (!isBold) weight = SKFontStyleWeight.Normal;

        using var typeface = SKTypeface.FromFamilyName(
            "Microsoft YaHei",
            weight,
            SKFontStyleWidth.Normal,
            SKFontStyleSlant.Upright) ?? SKTypeface.Default;
        using var font = new SKFont(typeface, fontSize);

        var lines = SplitLines(text);
        float maxW = 0f;
        foreach (var line in lines)
        {
            float w = font.MeasureText(line);
            if (w > maxW) maxW = w;
        }

        return (maxW, lines.Length * fontSize * 1.25f);
    }

    public void Render(SKCanvas canvas)
    {
        if (string.IsNullOrEmpty(Text)) return;

        canvas.Save();
        var box = BoundingBox;
        if (Math.Abs(Rotation) > 0.01f)
        {
            canvas.RotateDegrees(Rotation, box.MidX, box.MidY);
        }

        var weight = StrokeWidth <= 2.5f ? SKFontStyleWeight.Normal :
                     (StrokeWidth <= 5f ? SKFontStyleWeight.SemiBold :
                     (StrokeWidth <= 10f ? SKFontStyleWeight.Bold : SKFontStyleWeight.ExtraBold));
        if (!IsBold) weight = SKFontStyleWeight.Normal;

        using var typeface = SKTypeface.FromFamilyName(
            "Microsoft YaHei",
            weight,
            SKFontStyleWidth.Normal,
            SKFontStyleSlant.Upright) ?? SKTypeface.Default;
        using var font = new SKFont(typeface, FontSize);

        var lines = SplitLines(Text);
        float lineH = FontSize * 1.25f;
        float curY = Y;

        float strokeExtra = StrokeWidth > 2f ? (StrokeWidth - 2f) * 0.3f : 0f;

        using var fillPaint = new SKPaint
        {
            Color = Color,
            Style = strokeExtra > 0 ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill,
            StrokeWidth = strokeExtra,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };

        foreach (var line in lines)
        {
            // Y 轴基线对齐：向下一个字符高度偏移行距
            float baselineY = curY + FontSize;
            canvas.DrawText(line, X, baselineY, SKTextAlign.Left, font, fillPaint);
            curY += lineH;
        }

        canvas.Restore();
    }

    public bool HitTest(SKPoint point)
    {
        var box = BoundingBox;
        if (Math.Abs(Rotation) > 0.01f)
        {
            point = GeometryHelper.RotatePoint(point, new SKPoint(box.MidX, box.MidY), -Rotation);
        }
        return box.Contains(point);
    }

    public void MoveBy(float dx, float dy)
    {
        X += dx;
        Y += dy;
    }

    public void Resize(SKRect newBounds)
    {
        var old = BoundingBox;
        if (old.Width <= 0.001f || old.Height <= 0.001f) return;
        float scale = Math.Max(newBounds.Width / old.Width, newBounds.Height / old.Height);
        FontSize = Math.Max(5f, FontSize * scale);
        float strokeExtra = StrokeWidth > 2f ? (StrokeWidth - 2f) * 0.3f : 0f;
        X = newBounds.Left + 4f + strokeExtra;
        Y = newBounds.Top + 2f + strokeExtra;
    }

    public void RestoreState(IImageElement state)
    {
        if (state is TextElement t)
        {
            X = t.X;
            Y = t.Y;
            Text = t.Text;
            Color = t.Color;
            FontSize = t.FontSize;
            StrokeWidth = t.StrokeWidth;
            IsBold = t.IsBold;
            Rotation = t.Rotation;
        }
    }

    public IImageElement Clone()
    {
        return new TextElement
        {
            Id = Guid.NewGuid(),
            X = X,
            Y = Y,
            Text = Text,
            Color = Color,
            FontSize = FontSize,
            StrokeWidth = StrokeWidth,
            IsBold = IsBold,
            Rotation = Rotation
        };
    }
}
