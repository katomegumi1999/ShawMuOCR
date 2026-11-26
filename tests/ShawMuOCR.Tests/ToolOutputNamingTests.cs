using System;
using System.IO;
using ShawMuOCR.Core.Tools;
using Xunit;

namespace ShawMuOCR.Tests;

public class ToolOutputNamingTests
{
    [Fact]
    public void ResolveOutputPath_FollowsSourceDirectory()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_ToolTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "sample.png");
            File.WriteAllText(sourceFile, "dummy");

            var config = new ToolOutputConfig
            {
                OutputToSourceDirectory = true,
                Suffix = "_compressed"
            };

            string outPath = ToolOutputNamingHelper.ResolveOutputPath(sourceFile, ".jpg", config);
            Assert.Equal(Path.Combine(tempDir, "sample_compressed.jpg"), outPath);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ResolveOutputPath_AvoidsCollision_AppendsIndex()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_ToolTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "doc.pdf");
            File.WriteAllText(sourceFile, "dummy");

            // 预先建立同名文件
            File.WriteAllText(Path.Combine(tempDir, "doc.png"), "existing0");
            File.WriteAllText(Path.Combine(tempDir, "doc_1.png"), "existing1");

            var config = new ToolOutputConfig
            {
                OutputToSourceDirectory = true,
                Suffix = ""
            };

            string outPath = ToolOutputNamingHelper.ResolveOutputPath(sourceFile, ".png", config);
            Assert.Equal(Path.Combine(tempDir, "doc_2.png"), outPath);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ToolOutputConfig_DefaultsToHalfCpuCores()
    {
        var config = new ToolOutputConfig();
        int expected = Math.Max(1, Environment.ProcessorCount / 2);
        Assert.Equal(expected, config.MaxCores);
    }
}
