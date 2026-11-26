using System;
using System.IO;

namespace ShawMuOCR.Core.Tools;

/// <summary>
/// 实用工具输出路径与同名避让命名解析器
/// </summary>
public static class ToolOutputNamingHelper
{
    /// <summary>
    /// 根据输出规则计算最终的安全输出文件路径
    /// </summary>
    /// <param name="sourceFilePath">原输入文件路径</param>
    /// <param name="targetExtension">目标文件扩展名（例如 ".png", ".jpg", ".pdf"）</param>
    /// <param name="config">输出规则配置</param>
    /// <returns>已处理同名文件避让的安全目标绝对路径</returns>
    public static string ResolveOutputPath(string sourceFilePath, string targetExtension, ToolOutputConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetExtension);
        config ??= new ToolOutputConfig();

        // 1. 规范化扩展名
        string ext = targetExtension.StartsWith('.') ? targetExtension : "." + targetExtension;

        // 2. 确定输出目录
        string targetDir;
        if (config.OutputToSourceDirectory || string.IsNullOrWhiteSpace(config.CustomOutputDir))
        {
            targetDir = Path.GetDirectoryName(sourceFilePath) ?? AppContext.BaseDirectory;
        }
        else
        {
            targetDir = config.CustomOutputDir;
        }

        if (!Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        // 3. 构建基础文件名（含可选自定义后缀）
        string originalBaseName = Path.GetFileNameWithoutExtension(sourceFilePath);
        string suffix = config.Suffix ?? string.Empty;
        string baseName = originalBaseName + suffix;

        string candidate = Path.Combine(targetDir, baseName + ext);

        // 如果允许覆盖，直接返回 candidate
        if (config.OverwriteExisting)
        {
            return candidate;
        }

        // 4. 如同路径已有同名文件，自动追加 _1, _2 ...
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        int index = 1;
        while (true)
        {
            string indexedCandidate = Path.Combine(targetDir, $"{baseName}_{index}{ext}");
            if (!File.Exists(indexedCandidate))
            {
                return indexedCandidate;
            }
            index++;
        }
    }
}
