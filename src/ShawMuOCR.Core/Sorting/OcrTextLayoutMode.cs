namespace ShawMuOCR.Core.Sorting;

/// <summary>
/// OCR 结果的排版解析方案。
///
/// 刻意做成「手动选择」而不是自动判定：多栏、代码、表单这几类版面靠几何启发式
/// 自动区分的误判代价远高于收益（判错会把整段阅读顺序搞乱，比多一个换行严重得多）。
/// 用户按当前截图内容选一次，行为可预期、可回退。
/// </summary>
public enum OcrTextLayoutMode
{
    /// <summary>
    /// 逐行：一个视觉行输出一行。与改造前的行为逐字节一致，是「核对数据」时的逃生舱。
    /// 表格分列（TSV）在此模式下才成立，因此该模式同时被表格路径强制使用。
    /// </summary>
    PreserveLines = 0,

    /// <summary>
    /// 智能分段：把排版折行接回，只在真正的段落边界换行。
    /// 判据为「左右边缘对齐 + 行距正常」，外加句末标点兜底否决。
    /// 若整块版面呈代码特征（阶梯缩进 + 右边界散乱 + 符号密集），自动改为保留逐行并还原缩进。
    /// </summary>
    SmartParagraph = 1,

    /// <summary>
    /// 单行：所有视觉行合并成一行，适合粘贴到搜索框、单行输入框。
    /// </summary>
    SingleLine = 2,

    /// <summary>
    /// 代码段：保留每个视觉行，按行高量化还原行首缩进与行内空格。
    /// </summary>
    CodeBlock = 3,

    /// <summary>
    /// 无：完全不介入排版。按引擎返回顺序逐块输出一行，<b>文本不做 Trim</b>。
    ///
    /// 这是排查基准：输出和「无」一致说明问题在引擎，不一致才说明是排版层改的。
    /// 注意它<b>不会</b>还原代码缩进——PaddleOCR 的检测框贴着字形切，缩进空白不在框内，
    /// 引擎文本里没有前导空格。要保留代码缩进请用 CodeBlock，或让智能分段自动识别。
    /// </summary>
    None = 4
}

/// <summary>
/// 排版方案的稳定键名、显示名与说明。键名用于 settings.json 持久化，
/// <b>一旦发布不得改名</b>（改名等于让所有用户配置静默回退到默认值）。
/// </summary>
public static class OcrTextLayoutModes
{
    /// <summary>新增用户若无历史配置，默认使用智能分段。</summary>
    public const string DefaultKey = "SmartParagraph";

    public static string ToKey(OcrTextLayoutMode mode) => mode switch
    {
        OcrTextLayoutMode.PreserveLines => "PreserveLines",
        OcrTextLayoutMode.SingleLine => "SingleLine",
        OcrTextLayoutMode.CodeBlock => "CodeBlock",
        OcrTextLayoutMode.None => "None",
        _ => DefaultKey
    };

    /// <summary>
    /// 解析持久化字符串。无法识别时回退默认值 —— 不做抛异常，
    /// 避免一个手工改坏的 settings.json 让整个识别流程失败。
    /// </summary>
    public static OcrTextLayoutMode Parse(string? key) => key?.Trim() switch
    {
        "PreserveLines" => OcrTextLayoutMode.PreserveLines,
        "SingleLine" => OcrTextLayoutMode.SingleLine,
        "CodeBlock" => OcrTextLayoutMode.CodeBlock,
        "None" => OcrTextLayoutMode.None,
        "SmartParagraph" => OcrTextLayoutMode.SmartParagraph,
        _ => OcrTextLayoutMode.SmartParagraph
    };

    public static string GetDisplayName(OcrTextLayoutMode mode) => mode switch
    {
        OcrTextLayoutMode.PreserveLines => "逐行保留（原样）",
        OcrTextLayoutMode.SingleLine => "合并为单行",
        OcrTextLayoutMode.CodeBlock => "代码段（保留缩进）",
        OcrTextLayoutMode.None => "无（不处理）",
        _ => "智能分段"
    };

    public static string GetDescription(OcrTextLayoutMode mode) => mode switch
    {
        OcrTextLayoutMode.PreserveLines => "一个视觉行输出一行。核对数据、地址、表单时使用",
        OcrTextLayoutMode.SingleLine => "所有行接成一行。粘贴到搜索框、标题栏时使用",
        OcrTextLayoutMode.CodeBlock => "保留行首缩进与行内空格。识别代码、配置片段时使用",
        OcrTextLayoutMode.None => "不排序、不合并，按识别引擎的原始顺序逐块输出，用于排查引擎原始结果",
        _ => "把排版折行接回，只在段落之间换行；检测到代码时自动保留缩进"
    };
}

/// <summary>
/// 设置页下拉项。<see cref="Key"/> 用于持久化，其余字段只服务界面展示。
/// 刻意不用反射/枚举名绑定，保证 Native AOT 裁剪后仍然可用。
/// </summary>
public sealed class OcrTextLayoutOption
{
    public OcrTextLayoutOption(OcrTextLayoutMode mode)
    {
        Mode = mode;
        Key = OcrTextLayoutModes.ToKey(mode);
        DisplayName = OcrTextLayoutModes.GetDisplayName(mode);
        Description = OcrTextLayoutModes.GetDescription(mode);
    }

    public OcrTextLayoutMode Mode { get; }

    public string Key { get; }

    public string DisplayName { get; }

    public string Description { get; }

    public override string ToString() => DisplayName;
}
