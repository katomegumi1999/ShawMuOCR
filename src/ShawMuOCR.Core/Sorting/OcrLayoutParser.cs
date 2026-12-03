using System.Text;
using ShawMuOCR.Core.OCR;
using SkiaSharp;

namespace ShawMuOCR.Core.Sorting;

/// <summary>
/// OCR 文字结果排版解析的公共实现。截图识别、批量转换、HTTP 接口三条链路共用同一个入口，
/// 保证「同一张图，无论从哪个入口进来，粘出来的文本一致」。
///
/// 处理链（仅智能模式，逐行模式走原来的老路径）：
/// <list type="number">
/// <item>旋转矫正：取所有检测框角度的中位数，超过 3° 整体旋转到水平，
///       否则倾斜截图的一行会被 Y 轴聚类拆成三四段。</item>
/// <item>聚行：按左边界排序后向右做贪心链式合并，判据为垂直偏差与行高差。</item>
/// <item>段内切分：左右边缘对齐 + 行距正常即视为同段（首对行还没有行距基线，改用绝对上限），
///       再用句末标点兜底否决，最后把只有一行的碎段并回上段或下段。</item>
/// </list>
///
/// 刻意不做的事：不自动判定多栏、不猜表格、不调 AI。多栏会把阅读顺序整体搞乱，
/// 属于独立一期工程；表格已有 <see cref="OcrTableLayoutBuilder"/> 单独处理。
/// </summary>
public static class OcrLayoutParser
{
    /// <summary>旋转矫正的最小角度阈值（度）。低于此角度视为水平，跳过旋转以免引入浮点抖动。</summary>
    private const float RotationThresholdDegrees = 3f;

    /// <summary>
    /// 判定同一行时允许的垂直偏差（行高倍数）。取 0.5 是因为 OCR 检测框普遍比字高大 20%~30%，
    /// 同一行的两个框上下沿本就对不齐。
    /// </summary>
    private const float LineVerticalTolerance = 0.5f;

    /// <summary>判定同一行时允许的行高差异比例。超过说明是正文与标题混排。</summary>
    private const float LineHeightTolerance = 0.5f;

    /// <summary>行内两个框的间隙超过「平均行高 × 该系数」时强制补一个空格（视觉上是分栏或对齐空隙）。</summary>
    private const float WideGapRatio = 1.5f;

    /// <summary>
    /// 段落判定的边缘容差（行高倍数）。沿用 Umi-OCR 的经验值 1.2：
    /// 中文首行缩进约两字符 ≈ 一行高，1.2 倍既能切开缩进段，又不会把轻微抖动的正文切碎。
    /// </summary>
    private const float ParagraphEdgeRatio = 1.2f;

    /// <summary>行距相对段内均值的允许增量（行高倍数）。超过即认为段间距变大，切段。</summary>
    private const float ParagraphGapRatio = 0.5f;

    /// <summary>
    /// 首对行没有「已学到的行距」可参考时使用的绝对行距上限（行高倍数）。
    /// 正文折行的行距接近 0（检测框比字高大，上下行的框常轻微重叠），
    /// 而表格行、表单行因为单元格内边距与横线，行距通常超过一行高。
    /// 没有这一条，只有两行的表格会仅凭「左右边缘对齐」被粘成一句 ——
    /// 段内行距基线只在第一次合并成功后才被记录，两行时永远等不到基线来否决。
    /// </summary>
    private const float ParagraphFirstGapRatio = 1f;

    /// <summary>
    /// 「短独立条目」的宽度上限（行高倍数）。UI 表单标签、按钮文字、列表项通常不超过
    /// 12 个汉字的宽度；正文折行即便最后一行短，前面几行也会远超这个倍数。
    /// 用行高当尺子而不是绝对像素，与其余判据保持同一量纲。
    /// </summary>
    private const float ShortEntryMaxHeightRatio = 12f;

    /// <summary>
    /// 对 OCR 文字块做排版解析并输出最终文本。
    /// </summary>
    /// <param name="blocks">OCR 引擎返回的文字块（含包围盒与四点多边形）。</param>
    /// <param name="mode">排版方案。手动选择，不做自动判定。</param>
    /// <param name="separateColumns">
    /// 是否按检测框分列输出 TSV（供 Excel / WPS 分列粘贴）。
    /// 为 true 时强制走逐行模式且<b>跳过旋转矫正</b> —— 列边界依赖原始 x 坐标，旋转会让整张表错列。
    /// </param>
    public static string Format(
        IReadOnlyList<OcrTextBlock>? blocks,
        OcrTextLayoutMode mode,
        bool separateColumns = false)
    {
        if (blocks is null || blocks.Count == 0)
        {
            return string.Empty;
        }

        // 表格分列（TSV）优先：必须一个视觉行一行，任何排版方案都不适用
        if (separateColumns)
        {
            return FormatByVisualLines(blocks, true);
        }

        // 无：完全不介入，按引擎返回顺序逐块输出
        if (mode == OcrTextLayoutMode.None)
        {
            return FormatRaw(blocks);
        }

        // 逐行：与改造前逐字节一致
        if (mode == OcrTextLayoutMode.PreserveLines)
        {
            return FormatByVisualLines(blocks, false);
        }

        var units = Prepare(blocks);
        if (units.Count == 0)
        {
            return string.Empty;
        }

        var lines = BuildLines(units);
        if (lines.Count == 0)
        {
            return string.Empty;
        }

        switch (mode)
        {
            case OcrTextLayoutMode.SingleLine:
                ApplySingleLine(lines);
                break;
            case OcrTextLayoutMode.CodeBlock:
                ApplyCodeBlock(lines);
                break;
            default:
                // 智能分段遇到代码版面时自动改走代码段处理。
                // 代价是不对称的：代码一旦被合并成一段就彻底不可读；而正文被误判成代码，
                // 最坏结果只是「退化为逐行保留 + 行首按几何还原缩进」，正文左边界本来就对齐，
                // 还原出的层级是 0，等于没有副作用。所以这里允许偏松。
                if (LooksLikeCode(lines))
                {
                    ApplyCodeBlock(lines);
                }
                else
                {
                    ApplyParagraphs(lines);
                }
                break;
        }

        return Compose(lines);
    }

    // ==================================================================
    // 无处理：按引擎原始顺序原样输出
    // ==================================================================

    /// <summary>
    /// 原样输出：按引擎返回顺序，每个文字块一行，不排序、不合并、<b>不 Trim</b>。
    ///
    /// 注意：本模式<b>不会</b>还原代码缩进。PaddleOCR 的 det 框贴着字形切，缩进空白不在
    /// 任何文字框内，引擎 Text 里没有前导空格——不 Trim 也只是吐出原样，留不住本来就没有的东西。
    /// 代码缩进是几何重建的：只有 CodeBlock 模式、或智能分段命中代码时，
    /// 才由 <see cref="ApplyCodeBlock"/> 按左边界差值量化层级并补空格。
    /// 本模式的价值是「引擎原始顺序 + 原始文本」，用作排查基准。
    /// </summary>
    private static string FormatRaw(IReadOnlyList<OcrTextBlock> blocks)
    {
        var sb = new StringBuilder(blocks.Count * 16);

        foreach (var block in blocks)
        {
            if (block is null || block.Text is null || block.Text.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(block.Text);
        }

        return sb.ToString();
    }

    // ==================================================================
    // 逐行模式：改造前 DefaultOcrTextSorter 的原实现，逐字保留
    // ==================================================================

    private static string FormatByVisualLines(IReadOnlyList<OcrTextBlock> blocks, bool separateColumns)
    {
        if (blocks.Count == 0)
        {
            return string.Empty;
        }

        if (blocks.Count == 1)
        {
            return blocks[0].Text.Trim();
        }

        // 按 Y 轴中心排序
        var sorted = blocks
            .OrderBy(b => b.BoundingBox.Top + b.BoundingBox.Height / 2.0)
            .ToList();

        // 聚类为多行
        var lines = new List<List<OcrTextBlock>>();
        List<OcrTextBlock>? currentLine = null;
        double currentLineCenterY = 0;
        double currentLineAvgHeight = 0;

        foreach (var block in sorted)
        {
            double centerY = block.BoundingBox.Top + block.BoundingBox.Height / 2.0;
            double height = Math.Max(block.BoundingBox.Height, 1);

            if (currentLine == null)
            {
                currentLine = new List<OcrTextBlock> { block };
                currentLineCenterY = centerY;
                currentLineAvgHeight = height;
                lines.Add(currentLine);
            }
            else
            {
                // 如果当前块的中心 Y 与该行平均中心 Y 偏差在半个行高以内，则视为同一行
                double threshold = Math.Max(12.0, Math.Min(height, currentLineAvgHeight) * 0.55);
                if (Math.Abs(centerY - currentLineCenterY) <= threshold)
                {
                    currentLine.Add(block);
                    // 动态更新行平均中心和平均高度
                    currentLineCenterY = currentLine.Average(b => b.BoundingBox.Top + b.BoundingBox.Height / 2.0);
                    currentLineAvgHeight = currentLine.Average(b => b.BoundingBox.Height);
                }
                else
                {
                    currentLine = new List<OcrTextBlock> { block };
                    currentLineCenterY = centerY;
                    currentLineAvgHeight = height;
                    lines.Add(currentLine);
                }
            }
        }

        // 每行内按 X 坐标从左到右排序
        var sb = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            var lineBlocks = lines[i].OrderBy(b => b.BoundingBox.Left).ToList();
            var lineSb = new StringBuilder();

            for (int j = 0; j < lineBlocks.Count; j++)
            {
                var text = lineBlocks[j].Text.Trim();
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                if (lineSb.Length > 0)
                {
                    if (separateColumns)
                    {
                        // 开启按检测框分列：同一行内不同的文字框以制表符 '\t' 分隔，写入 Excel 时自动拆入相邻单元格（A1, B1, C1...）
                        lineSb.Append('\t');
                    }
                    else
                    {
                        // 如果两端都是中日韩字符，不加空格；若是西文字符，则增加空格分隔
                        if (!(OcrCjkTextHelper.IsCjk(lineSb[^1]) && OcrCjkTextHelper.IsCjk(text[0])))
                        {
                            lineSb.Append(' ');
                        }
                    }
                }

                lineSb.Append(text);
            }

            if (lineSb.Length > 0)
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }
                sb.Append(lineSb);
            }
        }

        return sb.ToString();
    }

    // ==================================================================
    // 第一步：预处理与旋转矫正
    // ==================================================================

    /// <summary>参与排版计算的块：原始块 + 矫正后的轴对齐包围盒。</summary>
    private sealed class Unit
    {
        public OcrTextBlock Source { get; init; } = null!;
        public string Text { get; init; } = string.Empty;
        public SKPoint[] Points { get; init; } = Array.Empty<SKPoint>();
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
        public float Height => Bottom - Top;
    }

    /// <summary>一个视觉行：若干块 + 拼好的文本 + 行尾分隔符。</summary>
    private sealed class Line
    {
        public List<Unit> Units { get; init; } = new();
        public float AverageHeight;
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
        public string Text = string.Empty;
        public string Tail = string.Empty;
        public float Height => Bottom - Top;
    }

    private static List<Unit> Prepare(IReadOnlyList<OcrTextBlock> blocks)
    {
        var units = new List<Unit>(blocks.Count);

        foreach (var block in blocks)
        {
            if (block is null)
            {
                continue;
            }

            string text = block.Text?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                continue;
            }

            var box = block.BoundingBox;
            var points = Array.Empty<SKPoint>();
            if (block.BoxPoints is { Count: 4 })
            {
                points = new SKPoint[4];
                for (int i = 0; i < 4; i++)
                {
                    points[i] = new SKPoint(block.BoxPoints[i].X, block.BoxPoints[i].Y);
                }
            }

            units.Add(new Unit
            {
                Source = block,
                Text = text,
                Points = points,
                Left = box.Left,
                Top = box.Top,
                Right = box.Right,
                Bottom = box.Bottom
            });
        }

        CorrectRotation(units);
        return units;
    }

    /// <summary>
    /// 整体旋转矫正。用所有框角度的<b>中位数</b>而不是平均值：
    /// 一张图里只要有一两个竖排或斜排的块，平均值就会被拉偏，中位数不会。
    /// </summary>
    private static void CorrectRotation(List<Unit> units)
    {
        if (units.Count < 2)
        {
            return;
        }

        // 坐标系必须统一：只要有一个块缺四点多边形，就整体放弃旋转，
        // 否则旋转过的块和没旋转的块混在一起，比不旋转更错。
        foreach (var unit in units)
        {
            if (unit.Points.Length != 4)
            {
                return;
            }
        }

        var angles = new List<float>(units.Count);
        foreach (var unit in units)
        {
            if (TryGetAngle(unit.Points, out float angle))
            {
                angles.Add(angle);
            }
        }

        if (angles.Count == 0)
        {
            return;
        }

        angles.Sort();
        float median = angles[angles.Count / 2];

        float threshold = RotationThresholdDegrees * MathF.PI / 180f;
        if (MathF.Abs(median) <= threshold)
        {
            return;
        }

        float cos = MathF.Cos(-median);
        float sin = MathF.Sin(-median);
        float minX = float.MaxValue;
        float minY = float.MaxValue;

        foreach (var unit in units)
        {
            float left = float.MaxValue;
            float top = float.MaxValue;
            float right = float.MinValue;
            float bottom = float.MinValue;

            for (int i = 0; i < 4; i++)
            {
                float x = unit.Points[i].X;
                float y = unit.Points[i].Y;
                float rx = x * cos - y * sin;
                float ry = x * sin + y * cos;

                if (rx < left) left = rx;
                if (rx > right) right = rx;
                if (ry < top) top = ry;
                if (ry > bottom) bottom = ry;
            }

            unit.Left = left;
            unit.Top = top;
            unit.Right = right;
            unit.Bottom = bottom;

            if (left < minX) minX = left;
            if (top < minY) minY = top;
        }

        // 旋转后可能出现负坐标，整体平移回非负区间，便于与后续阈值比较
        if (minX < 0f || minY < 0f)
        {
            foreach (var unit in units)
            {
                unit.Left -= minX;
                unit.Right -= minX;
                unit.Top -= minY;
                unit.Bottom -= minY;
            }
        }
    }

    /// <summary>
    /// 取四点框的长边方向作为文字基线角度。竖排框（高 &gt; 宽）取右边方向，
    /// 否则取上边方向 —— 长边才是文字行方向。
    /// </summary>
    private static bool TryGetAngle(SKPoint[] points, out float radians)
    {
        radians = 0f;

        float width = Distance(points[0], points[1]);
        float height = Distance(points[1], points[2]);
        if (width < 1e-3f || height < 1e-3f)
        {
            return false;
        }

        radians = width < height
            ? MathF.Atan2(points[2].Y - points[1].Y, points[2].X - points[1].X)
            : MathF.Atan2(points[1].Y - points[0].Y, points[1].X - points[0].X);

        float epsilon = RotationThresholdDegrees * MathF.PI / 180f;
        if (radians < -MathF.PI / 2 + epsilon)
        {
            radians += MathF.PI;
        }
        else if (radians >= MathF.PI / 2 + epsilon)
        {
            radians -= MathF.PI;
        }

        return true;
    }

    private static float Distance(SKPoint a, SKPoint b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    // ==================================================================
    // 第二步：聚行
    // ==================================================================

    /// <summary>
    /// 按左边界排序后向右做贪心链式合并。相比「按 Y 中心全局聚类」，
    /// 链式合并不会因为某个离群块把整行的平均中心拉偏，也不会跨栏串行。
    ///
    /// 排序键必须是 Left 而不是 Top：内层用「候选左侧落进已合并范围就跳过」来防重复检测，
    /// 这个判据的前提是行首一定是本行最左的块。曾按 Top 排序试图让内层提前 break，
    /// 结果倾斜矫正后左右两段 Top 差 0.5px，右段先当行首、左段被误判成重复框，
    /// 一行被拆成两行 —— 12 ms 的收益换不来这个风险，遂放弃。
    /// </summary>
    private static List<Line> BuildLines(List<Unit> units)
    {
        var pool = units
            .OrderBy(u => u.Left)
            .ThenBy(u => u.Top)
            .ToList();

        var used = new bool[pool.Count];
        var lines = new List<Line>();

        for (int i = 0; i < pool.Count; i++)
        {
            if (used[i])
            {
                continue;
            }

            used[i] = true;
            var head = pool[i];
            var members = new List<Unit> { head };

            float right = head.Right;
            float height = MathF.Max(head.Height, 1f);

            for (int j = i + 1; j < pool.Count; j++)
            {
                if (used[j])
                {
                    continue;
                }

                var candidate = pool[j];
                float candidateHeight = MathF.Max(candidate.Height, 1f);

                // 候选块左侧明显落在当前行内部（甚至左边）→ 是上下相邻的另一行，不是本行右侧的续块
                if (candidate.Left < right - height)
                {
                    continue;
                }

                // 垂直方向超出半个行高 → 不是同一行
                if (candidate.Top < head.Top - height * LineVerticalTolerance ||
                    candidate.Bottom > head.Bottom + height * LineVerticalTolerance)
                {
                    continue;
                }

                // 行高差过大 → 正文与标题混排，强行合并会把标题吞进正文
                if (MathF.Abs(height - candidateHeight) > MathF.Min(height, candidateHeight) * LineHeightTolerance)
                {
                    continue;
                }

                members.Add(candidate);
                used[j] = true;
                right = candidate.Right;
            }

            lines.Add(CreateLine(members));
        }

        return lines
            .OrderBy(l => l.Top)
            .ThenBy(l => l.Left)
            .ToList();
    }

    private static Line CreateLine(List<Unit> members)
    {
        members.Sort((a, b) => a.Left.CompareTo(b.Left));

        float sumHeight = 0f;
        foreach (var member in members)
        {
            sumHeight += MathF.Max(member.Height, 1f);
        }

        float averageHeight = sumHeight / members.Count;
        var sb = new StringBuilder();

        for (int i = 0; i < members.Count; i++)
        {
            if (i > 0)
            {
                float gap = members[i].Left - members[i - 1].Right;
                sb.Append(gap > averageHeight * WideGapRatio
                    ? " "
                    : OcrCjkTextHelper.Separator(sb[^1], members[i].Text[0]));
            }

            sb.Append(members[i].Text);
        }

        var line = new Line
        {
            Units = members,
            AverageHeight = averageHeight,
            Text = sb.ToString(),
            Left = members.Min(m => m.Left),
            Top = members.Min(m => m.Top),
            Right = members.Max(m => m.Right),
            Bottom = members.Max(m => m.Bottom)
        };

        return line;
    }

    // ==================================================================
    // 第三步：段内切分
    // ==================================================================

    private static void ApplyParagraphs(List<Line> lines)
    {
        if (lines.Count == 1)
        {
            lines[0].Tail = string.Empty;
            return;
        }

        var paragraphs = new List<List<Line>>();
        var spacings = new List<float?>();
        var current = new List<Line> { lines[0] };

        float paraLeft = lines[0].Left;
        float paraRight = lines[0].Right;
        float paraHeight = MathF.Max(lines[0].Height, 1f);
        float? paraSpacing = null;
        float previousBottom = lines[0].Bottom;

        for (int i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            float height = MathF.Max(line.Height, 1f);
            float spacing = line.Top - previousBottom;

            // 行距判据：段内已有基线时看相对增量；首对行没有基线（paraSpacing 为 null），
            // 改用绝对上限，否则表格两行之间「横线 + 单元格内边距」拉开的行距会被无条件放行。
            bool spacingNormal = paraSpacing is null
                ? spacing <= paraHeight * ParagraphFirstGapRatio
                : spacing < paraSpacing.Value + paraHeight * ParagraphGapRatio;

            bool sameParagraph =
                MathF.Abs(paraLeft - line.Left) <= paraHeight * ParagraphEdgeRatio &&
                MathF.Abs(paraRight - line.Right) <= paraHeight * ParagraphEdgeRatio &&
                spacingNormal;

            // 标点兜底：几何说「同段」，但上一行以句末标点收尾、本行又不是续行
            // （行首非标点、非小写字母）→ 仍然切段。
            // 这一段是 Umi-OCR 没有的：网页/公众号正文两端对齐且无首行缩进，
            // 只靠几何会把整页并成一段。中文标点识别相对可靠，拿来当否决项性价比最高。
            if (sameParagraph && LooksLikeParagraphEnd(current[^1].Text) && !LooksLikeContinuation(line.Text))
            {
                sameParagraph = false;
            }

            // UI 表单/界面文案：连续两行都是短条目时各自独立。
            // 「用户名/手机号 / 登录密码 / 请输入验证码」这类行的左边缘、右边缘、行距
            // 和正文折行几乎一样，只靠几何必然粘成一句。用「宽度 ≤ 12 倍行高 + 无句末标点」
            // 识别短条目；只有相邻两行都命中才切，避免把正常段落的短末行单独切出去。
            // 代价是窄栏正文（每行都很短）会退化成逐行——比表单字段被粘成一坨要好得多。
            if (sameParagraph && IsShortEntry(current[^1]) && IsShortEntry(line))
            {
                sameParagraph = false;
            }

            if (sameParagraph)
            {
                paraLeft = (paraLeft + line.Left) * 0.5f;
                paraRight = (paraRight + line.Right) * 0.5f;
                paraHeight = (paraHeight + height) * 0.5f;
                paraSpacing = paraSpacing is null ? spacing : (paraSpacing.Value + spacing) * 0.5f;
                current.Add(line);
            }
            else
            {
                paragraphs.Add(current);
                spacings.Add(paraSpacing);
                current = new List<Line> { line };
                paraLeft = line.Left;
                paraRight = line.Right;
                paraHeight = height;
                paraSpacing = null;
            }

            previousBottom = line.Bottom;
        }

        paragraphs.Add(current);
        spacings.Add(paraSpacing);

        MergeOrphanParagraphs(paragraphs, spacings);

        foreach (var paragraph in paragraphs)
        {
            for (int i = 0; i < paragraph.Count - 1; i++)
            {
                // 英文折行断词：上一行以连字符结尾且下一行以小写字母开头，
                // 说明这个词是被排版切开的，连字符要吃掉，而不是保留成 inter-national。
                if (paragraph[i].Text.EndsWith('-') && char.IsLower(paragraph[i + 1].Text[0]))
                {
                    paragraph[i].Text = paragraph[i].Text[..^1];
                    paragraph[i].Tail = string.Empty;
                    continue;
                }

                paragraph[i].Tail = OcrCjkTextHelper.Separator(
                    paragraph[i].Text[^1],
                    paragraph[i + 1].Text[0]);
            }

            paragraph[^1].Tail = "\n";
        }
    }

    /// <summary>
    /// 把只有一行的碎段并回上段或下段。
    ///
    /// 这是解决「段落最后一行很短、右边界不满」被误判成独立段的关键一步：
    /// 几何切段时右边缘差超过容差就会断开，而段末行本来就排不满。
    /// 归并时对「下段首行」放宽左边界（允许缩进 1.2 行高、前移 2.2 行高），
    /// 正好覆盖中文首行缩进两字符的情况。
    /// </summary>
    private static void MergeOrphanParagraphs(List<List<Line>> paragraphs, List<float?> spacings)
    {
        for (int i = paragraphs.Count - 1; i >= 0; i--)
        {
            var paragraph = paragraphs[i];
            if (paragraph.Count != 1)
            {
                continue;
            }

            var line = paragraph[0];
            bool mergeUp = false;
            bool mergeDown = false;

            if (i > 0)
            {
                var previousLast = paragraphs[i - 1][^1];
                float height = MathF.Max(previousLast.Height, 1f);

                mergeUp = MathF.Abs(previousLast.Left - line.Left) <= height * ParagraphEdgeRatio &&
                          line.Right <= previousLast.Right + height * ParagraphEdgeRatio;

                float gapUp = line.Top - previousLast.Bottom;
                if (spacings[i - 1] is { } spacing)
                {
                    if (gapUp > spacing + height * ParagraphGapRatio)
                    {
                        mergeUp = false;
                    }
                }
                else if (gapUp > height * ParagraphFirstGapRatio)
                {
                    // 上一段只有一行（没有段内行距基线）时用绝对上限：否则 ApplyParagraphs
                    // 刚按「首对行行距过大」切开的表格行，会在这里被孤行归并重新粘回去。
                    mergeUp = false;
                }

                // 上一段本身只有一行、且以句末标点收尾 → 它是一句独立的话，不是本段的末行。
                // 没有这一条，「第一句。」「第二句。」这种连续短句会被孤行归并吃掉，
                // 表现为对话、条目、要点列表全被粘成一段。
                if (mergeUp && paragraphs[i - 1].Count == 1 && LooksLikeParagraphEnd(previousLast.Text))
                {
                    mergeUp = false;
                }

                // 连续短条目（表单标签/列表项）不能因孤行归并重新粘回去，
                // 否则 ApplyParagraphs 里刚切开的 UI 文案会在这里被吃掉。
                if (mergeUp && IsShortEntry(previousLast) && IsShortEntry(line))
                {
                    mergeUp = false;
                }
            }

            if (i < paragraphs.Count - 1)
            {
                var nextFirst = paragraphs[i + 1][0];
                float height = MathF.Max(nextFirst.Height, 1f);

                // 左边界允许「缩进 1.2 行高」到「前移 2.2 行高」之间
                if (line.Left >= nextFirst.Left - height * ParagraphEdgeRatio &&
                    line.Left <= nextFirst.Left + height * (1f + ParagraphEdgeRatio))
                {
                    mergeDown = paragraphs[i + 1].Count > 1
                        ? MathF.Abs(nextFirst.Right - line.Right) <= height * ParagraphEdgeRatio
                        : nextFirst.Right - height * ParagraphEdgeRatio < line.Right;
                }

                float gapDown = nextFirst.Top - line.Bottom;
                if (spacings[i + 1] is { } spacing)
                {
                    if (gapDown > spacing + height * ParagraphGapRatio)
                    {
                        mergeDown = false;
                    }
                }
                else if (gapDown > height * ParagraphFirstGapRatio)
                {
                    mergeDown = false;
                }

                // 本行以句末标点收尾，说明它是一句完整的话，不可能是下一段的首行。
                // 没有这一条，「第一句。」「第二句。」会被当成「段末短行 + 下段首行」粘起来：
                // 向上方向由上面的 Count==1 检查挡住，向下方向就靠这里。
                if (mergeDown && LooksLikeParagraphEnd(line.Text))
                {
                    mergeDown = false;
                }

                if (mergeDown && IsShortEntry(line) && IsShortEntry(nextFirst))
                {
                    mergeDown = false;
                }
            }

            if (mergeUp && mergeDown)
            {
                // 两段都符合：并入垂直距离更近的那一段
                if (line.Top - paragraphs[i - 1][^1].Bottom < paragraphs[i + 1][0].Top - line.Bottom)
                {
                    mergeDown = false;
                }
                else
                {
                    mergeUp = false;
                }
            }

            if (mergeUp)
            {
                paragraphs[i - 1].Add(line);
                paragraphs.RemoveAt(i);
                spacings.RemoveAt(i);
            }
            else if (mergeDown)
            {
                paragraphs[i + 1].Insert(0, line);
                paragraphs.RemoveAt(i);
                spacings.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// 是否是一个独立的短条目（表单标签、按钮、列表项）。
    /// 宽度按行高归一化，且不以句末标点收尾——有句末标点的短句由现有标点兜底处理。
    /// </summary>
    private static bool IsShortEntry(Line line)
    {
        if (string.IsNullOrEmpty(line.Text) || LooksLikeParagraphEnd(line.Text))
        {
            return false;
        }

        float height = MathF.Max(line.Height, 1f);
        return line.Right - line.Left <= height * ShortEntryMaxHeightRatio;
    }

    /// <summary>
    /// 行尾是否是句末标点。只认中文标点（。！？…），刻意不认英文句号：
    /// 「Mr.」「e.g.」「3.14」都会被误判，而英文文档本来就有缩进或段间距，不依赖这一条。
    /// 判断前先跳过末尾的闭合引号/括号，否则「他说：“好。”」的句号会被漏掉。
    /// </summary>
    private static bool LooksLikeParagraphEnd(string text)
    {
        int index = text.Length - 1;
        while (index >= 0 && IsClosingPunctuation(text[index]))
        {
            index--;
        }

        if (index < 0)
        {
            return false;
        }

        char last = text[index];
        return last == '。' || last == '！' || last == '？' || last == '…';
    }

    private static bool IsClosingPunctuation(char c) =>
        c is '"' or '\'' or '」' or '』' or '”' or '’' or '）' or ')' or '】' or '》' or '〕';

    /// <summary>本行是否是上一行的续行（行首标点、小写字母开头都说明上一句没说完）。</summary>
    private static bool LooksLikeContinuation(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        char first = text[0];
        if (first is '，' or '、' or '；' or '：' or '。' or '！' or '？' or '）' or '」' or '』' or '》')
        {
            return true;
        }

        if (first is ',' or ';' or ':' or ')' or ']' or '}' or '.')
        {
            return true;
        }

        // 只对 ASCII 判断大小写：中文字符没有大小写概念，IsLower 对汉字一律返回 false，
        // 这里显式限定范围是为了让意图可读，避免后来者误以为汉字也参与判断。
        return first < 128 && char.IsLower(first);
    }

    // ==================================================================
    // 其余模式
    // ==================================================================

    private static void ApplySingleLine(List<Line> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            lines[i].Tail = i == lines.Count - 1
                ? string.Empty
                : OcrCjkTextHelper.Separator(lines[i].Text[^1], lines[i + 1].Text[0]);
        }
    }

    /// <summary>
    /// 代码段：按行高把左边界量化成缩进层级（每级两个空格），行内按间隙补空格。
    /// 用行高当度量单位而不是字体测量，是因为等宽字体下行高与字宽比例稳定，
    /// 且不需要任何字体依赖 —— 与 Umi-OCR 的做法一致。
    /// </summary>
    private static void ApplyCodeBlock(List<Line> lines)
    {
        float sumHeight = 0f;
        float minLeft = float.MaxValue;

        foreach (var line in lines)
        {
            sumHeight += MathF.Max(line.Height, 1f);
            if (line.Left < minLeft) minLeft = line.Left;
        }

        float lineHeight = MathF.Max(sumHeight / lines.Count, 1f);

        foreach (var line in lines)
        {
            line.Text = RebuildCodeText(line);
            int level = (int)MathF.Round((line.Left - minLeft) / lineHeight);
            if (level > 0)
            {
                line.Text = new string(' ', level * 2) + line.Text;
            }

            line.Tail = "\n";
        }
    }

    private static string RebuildCodeText(Line line)
    {
        var sb = new StringBuilder();

        for (int i = 0; i < line.Units.Count; i++)
        {
            if (i > 0)
            {
                float gap = line.Units[i].Left - line.Units[i - 1].Right;
                // 行高 ≈ 两个字符宽，所以「每 1 行高的间隙补 2 个空格」正好还原一个字宽
                int spaces = (int)MathF.Round(gap / MathF.Max(line.AverageHeight, 1f)) * 2;
                if (spaces > 0)
                {
                    sb.Append(' ', spaces);
                }
                else
                {
                    sb.Append(OcrCjkTextHelper.Separator(sb[^1], line.Units[i].Text[0]));
                }
            }

            sb.Append(line.Units[i].Text);
        }

        return sb.ToString();
    }

    // ==================================================================
    // 代码版面识别（智能分段内部的子判断）
    // ==================================================================

    /// <summary>代码判断至少需要的行数。两行以内无法可靠区分代码与正文。</summary>
    private const int MinCodeLines = 3;

    /// <summary>左边界至少需要的缩进层级数。中文正文最多两级：无缩进、首行缩进两字符。</summary>
    private const int MinCodeIndentLevels = 3;

    /// <summary>边界聚类的容差（行高倍数）。半行高以内视为同一层级。</summary>
    private const float ClusterToleranceRatio = 0.5f;

    /// <summary>半角编程符号的密度下限。</summary>
    private const float CodeSymbolDensity = 0.08f;

    /// <summary>行首命中代码关键字的行数下限。</summary>
    private const int MinCodeKeywordLines = 2;

    private static readonly string[] CodeLinePrefixes =
    [
        "if ", "if(", "for ", "for(", "while ", "while(", "return", "def ", "class ",
        "import ", "from ", "package ", "public ", "private ", "protected ", "static ",
        "void ", "var ", "let ", "const ", "function ", "func ", "#include", "#define",
        "using ", "namespace ", "else", "elif ", "try", "catch", "switch ", "case ",
        "SELECT ", "select ", "INSERT ", "UPDATE ", "DELETE ", "FROM ", "WHERE ",
        "</", "<div", "<span", "<p>", "});", "};"
    ];

    /// <summary>
    /// 判断这组视觉行更像代码而不是正文。
    ///
    /// 三个条件必须同时成立：
    /// ① 左边界出现三个以上层级 —— 代码是阶梯缩进，中文正文最多两级（无缩进 / 首行缩进两字符）；
    /// ② 右边界同样散乱 —— 代码不会两端对齐；这一条同时挡掉表格，因为表格每列右边界固定；
    /// ③ 半角符号密度够高，或行首命中常见关键字 —— 挡掉「左边界多层级但内容是文字」的三列表格。
    ///
    /// 判松了不会闯祸：正文被判成代码时，左边界本来就在同一层级，还原出的缩进是 0，
    /// 结果只是退化成逐行保留。判紧了才会出问题 —— 代码被合并成一段就彻底不可读。
    /// </summary>
    private static bool LooksLikeCode(List<Line> lines)
    {
        if (lines.Count < MinCodeLines)
        {
            return false;
        }

        float sumHeight = 0f;
        foreach (var line in lines)
        {
            sumHeight += MathF.Max(line.Height, 1f);
        }

        float tolerance = sumHeight / lines.Count * ClusterToleranceRatio;

        var lefts = new float[lines.Count];
        var rights = new float[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            lefts[i] = lines[i].Left;
            rights[i] = lines[i].Right;
        }

        if (CountClusters(lefts, tolerance) < MinCodeIndentLevels)
        {
            return false;
        }

        if (CountClusters(rights, tolerance) < MinCodeIndentLevels)
        {
            return false;
        }

        return HasCodeSymbols(lines) || HasCodeLinePrefix(lines);
    }

    /// <summary>
    /// 把一组坐标按容差聚成若干簇，返回簇数。比较基准是「当前簇的锚点」而不是「上一个值」，
    /// 否则 10 / 21 / 32 这种等距链式漂移会被误算成同一簇。
    /// </summary>
    private static int CountClusters(float[] values, float tolerance)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        var sorted = values.ToArray();
        Array.Sort(sorted);

        int clusters = 1;
        float anchor = sorted[0];

        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] - anchor > tolerance)
            {
                clusters++;
                anchor = sorted[i];
            }
        }

        return clusters;
    }

    private static bool HasCodeSymbols(List<Line> lines)
    {
        int symbols = 0;
        int total = 0;

        foreach (var line in lines)
        {
            foreach (char c in line.Text)
            {
                if (char.IsWhiteSpace(c))
                {
                    continue;
                }

                total++;
                if (IsCodeSymbol(c))
                {
                    symbols++;
                }
            }
        }

        return total > 0 && symbols >= total * CodeSymbolDensity;
    }

    /// <summary>
    /// 只收编程符号，刻意排除句点、逗号、连字符、引号 ——
    /// 它们在英文正文与中文标点里同样常见，算进来会让密度判据失去区分度。
    /// </summary>
    private static bool IsCodeSymbol(char c) =>
        c is '{' or '}' or '(' or ')' or '[' or ']' or ';' or '=' or '<' or '>' or '&' or '|'
            or '!' or '+' or '*' or '/' or '\\' or '_' or '#' or '@' or '$' or '~' or '^' or '%' or ':';

    private static bool HasCodeLinePrefix(List<Line> lines)
    {
        int hits = 0;

        foreach (var line in lines)
        {
            string text = line.Text.TrimStart();
            foreach (string prefix in CodeLinePrefixes)
            {
                if (text.StartsWith(prefix, StringComparison.Ordinal))
                {
                    hits++;
                    break;
                }
            }

            if (hits >= MinCodeKeywordLines)
            {
                return true;
            }
        }

        return false;
    }

    // ==================================================================
    // 输出
    // ==================================================================

    private static string Compose(List<Line> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            sb.Append(line.Text);
            sb.Append(line.Tail);
        }

        return sb.ToString().TrimEnd('\n');
    }
}
