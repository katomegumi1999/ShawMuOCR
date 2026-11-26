using ShawMuOCR.Core.OCR;

namespace ShawMuOCR.Core.Sorting;

/// <summary>
/// 文字块排序与格式化的适配层。真正的算法在 <see cref="OcrLayoutParser"/>，
/// 这里只负责把「当前生效的排版方案」喂进去。
///
/// 无参构造保持 <see cref="OcrTextLayoutMode.PreserveLines"/>，原因有二：
/// 一是改造前行为必须逐字节可复现，老测试与老调用方不需要改；
/// 二是宿主（App / 批量 / HTTP）需要显式注入设置读取器才会启用智能排版，
/// 避免某个忘记注入的路径悄悄改变了输出结果。
/// </summary>
public sealed class DefaultOcrTextSorter : IOcrTextSorter
{
    private readonly Func<OcrTextLayoutMode> _modeProvider;

    public DefaultOcrTextSorter()
        : this(static () => OcrTextLayoutMode.PreserveLines)
    {
    }

    /// <param name="modeProvider">
    /// 每次格式化时读取一次当前排版方案。用委托而不是缓存枚举值，
    /// 是为了让设置页改完立刻生效，同时不必让 sorter 依赖设置服务（并发识别时也无需加锁）。
    /// </param>
    public DefaultOcrTextSorter(Func<OcrTextLayoutMode> modeProvider)
    {
        _modeProvider = modeProvider ?? (static () => OcrTextLayoutMode.PreserveLines);
    }

    public string SortAndFormat(IReadOnlyList<OcrTextBlock> blocks) => SortAndFormat(blocks, false);

    public string SortAndFormat(IReadOnlyList<OcrTextBlock> blocks, bool separateColumns)
    {
        // separateColumns 是表格分列（TSV）路径：必须一个视觉行一行，
        // 段落合并会打乱列对齐，所以这里强制逐行，忽略用户选的排版方案。
        var mode = separateColumns ? OcrTextLayoutMode.PreserveLines : _modeProvider();
        return OcrLayoutParser.Format(blocks, mode, separateColumns);
    }
}
