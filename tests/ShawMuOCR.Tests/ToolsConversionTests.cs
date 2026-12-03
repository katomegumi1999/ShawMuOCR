using System;
using System.IO;
using System.Threading.Tasks;
using ShawMuOCR.Core.Tools;
using ShawMuOCR.Services.Tools;
using ShawMuOCR.ViewModels;
using SkiaSharp;
using Xunit;

namespace ShawMuOCR.Tests;

public class ToolsConversionTests
{
    [Fact]
    public async Task ImageConversionService_ConvertsFormatsAndCompresses()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_ImgTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string srcPng = Path.Combine(tempDir, "test.png");
            using (var bmp = new SKBitmap(100, 100))
            {
                using var canvas = new SKCanvas(bmp);
                canvas.Clear(SKColors.Blue);
                using var img = SKImage.FromBitmap(bmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                using var fs = File.Create(srcPng);
                data.SaveTo(fs);
            }

            var options = new ImageConvertOptions
            {
                TargetFormat = "jpg",
                Quality = 80,
                ScalePercent = 50,
                OutputConfig = new ToolOutputConfig
                {
                    OutputToSourceDirectory = true,
                    Suffix = "_test"
                }
            };

            await ImageConversionService.ConvertSingleImageAsync(srcPng, options);

            string expectedJpg = Path.Combine(tempDir, "test_test.jpg");
            Assert.True(File.Exists(expectedJpg));

            using var resBmp = SKBitmap.Decode(expectedJpg);
            Assert.NotNull(resBmp);
            Assert.Equal(50, resBmp.Width);
            Assert.Equal(50, resBmp.Height);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PdfConversionService_ConvertsImagesToPdf()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_PdfTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string img1 = Path.Combine(tempDir, "p1.png");
            string img2 = Path.Combine(tempDir, "p2.png");

            using (var bmp = new SKBitmap(80, 80))
            {
                using var img = SKImage.FromBitmap(bmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                using var fs1 = File.Create(img1);
                data.SaveTo(fs1);
            }
            File.Copy(img1, img2);

            var options = new PdfConvertOptions
            {
                MergeImagesToSinglePdf = true,
                MergedPdfFileName = "out.pdf",
                OutputConfig = new ToolOutputConfig
                {
                    OutputToSourceDirectory = true,
                    CustomOutputDir = tempDir
                }
            };

            await PdfConversionService.ConvertImagesToPdfAsync(new[] { img1, img2 }, options);

            string expectedPdf = Path.Combine(tempDir, "out.pdf");
            Assert.True(File.Exists(expectedPdf));
            Assert.True(new FileInfo(expectedPdf).Length > 0);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void HandleDroppedFiles_SmartRouting_DirectsToCorrectSubPage()
    {
        var vm = new ShawMuOCR.ViewModels.ToolsViewModel();
        string tempDir = Path.Combine(Path.GetTempPath(), $"tool_drag_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string videoPath = Path.Combine(tempDir, "clip.mp4");
            string pdfPath = Path.Combine(tempDir, "doc.pdf");
            string imgPath = Path.Combine(tempDir, "photo.png");

            File.WriteAllBytes(videoPath, new byte[10]);
            File.WriteAllBytes(pdfPath, new byte[10]);
            File.WriteAllBytes(imgPath, new byte[10]);

            // 1. 首页拖入视频 -> 应智能切至 VideoCut
            vm.BackToHome();
            vm.HandleDroppedFiles(new[] { videoPath });
            Assert.Equal(ShawMuOCR.ViewModels.ToolSubPage.VideoCut, vm.CurrentSubPage);
            Assert.Single(vm.VideoFiles);

            // 2. 首页拖入 PDF -> 应智能切至 PdfConvert
            vm.BackToHome();
            vm.HandleDroppedFiles(new[] { pdfPath });
            Assert.Equal(ShawMuOCR.ViewModels.ToolSubPage.PdfConvert, vm.CurrentSubPage);
            Assert.Single(vm.PdfFiles);

            // 3. 首页拖入图片 -> 应智能切至 ImageConvert
            vm.BackToHome();
            vm.HandleDroppedFiles(new[] { imgPath });
            Assert.Equal(ShawMuOCR.ViewModels.ToolSubPage.ImageConvert, vm.CurrentSubPage);
            Assert.Single(vm.ImageFiles);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void PopOut_And_PopIn_ShouldTriggerEventsAndToggleState()
    {
        var vm = new ShawMuOCR.ViewModels.ToolsViewModel();
        bool popOutRequested = false;
        bool popInRequested = false;

        vm.RequestPopOutWindow += () => popOutRequested = true;
        vm.RequestPopInWindow += () => popInRequested = true;

        // 未加载视频时呼出无效
        vm.HasLoadedVideo = false;
        vm.PopOutVideoWindow();
        Assert.False(popOutRequested);

        // 加载视频后呼出应成功触发
        vm.HasLoadedVideo = true;
        vm.PopOutVideoWindow();
        Assert.True(popOutRequested);

        // 收回
        vm.PopInVideoWindow();
        Assert.True(popInRequested);

        // 状态切换测试
        vm.IsWindowPoppedOut = true;
        vm.ReturnToMainHwnd();
        Assert.False(vm.IsWindowPoppedOut);
    }

    [Fact]
    public void VideoMergeTimeline_AddDeduplicateReorderAndRemove()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_MergeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string a = Path.Combine(dir, "a.mp4");
            string b = Path.Combine(dir, "b.mp4");
            string c = Path.Combine(dir, "c.mp4");
            foreach (string p in new[] { a, b, c })
            {
                File.WriteAllBytes(p, new byte[4]);
            }

            var vm = new ToolsViewModel();

            // 首页拖入视频仍默认进切分页，拼接页使用独立时间轴
            vm.HandleDroppedFiles(new[] { a });
            Assert.Equal(ToolSubPage.VideoCut, vm.CurrentSubPage);
            Assert.Single(vm.VideoFiles);
            Assert.Empty(vm.MergeVideoFiles);

            vm.OpenVideoMerge();
            Assert.Equal(ToolSubPage.VideoMerge, vm.CurrentSubPage);

            vm.AddMergeVideoFiles(new[] { a, b, c, a });
            Assert.Equal(3, vm.MergeVideoFiles.Count);
            Assert.Equal(a, vm.MergeVideoFiles[0].FilePath);
            Assert.Equal(b, vm.MergeVideoFiles[1].FilePath);
            Assert.Equal(c, vm.MergeVideoFiles[2].FilePath);
            Assert.Same(vm.MergeVideoFiles[0], vm.SelectedMergeVideoFile);
            Assert.StartsWith("a_", vm.VideoMergeFileName);
            Assert.EndsWith("_merged", vm.VideoMergeFileName);

            vm.MoveMergeVideoFile(0, 2);
            Assert.Equal(b, vm.MergeVideoFiles[0].FilePath);
            Assert.Equal(c, vm.MergeVideoFiles[1].FilePath);
            Assert.Equal(a, vm.MergeVideoFiles[2].FilePath);

            vm.RemoveMergeVideoFile(vm.MergeVideoFiles[1]);
            Assert.Equal(2, vm.MergeVideoFiles.Count);
            Assert.Equal(b, vm.MergeVideoFiles[0].FilePath);
            Assert.Equal(a, vm.MergeVideoFiles[1].FilePath);

            vm.RemoveMergeVideoFile(vm.SelectedMergeVideoFile!);
            Assert.Single(vm.MergeVideoFiles);
            Assert.Same(vm.MergeVideoFiles[0], vm.SelectedMergeVideoFile);

            vm.ClearMergeVideoFiles();
            Assert.Empty(vm.MergeVideoFiles);
            Assert.Null(vm.SelectedMergeVideoFile);
            Assert.Equal(string.Empty, vm.VideoMergeFileName);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void VideoMergeAutoName_KeepsTimestampOnlySourceName()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_MergeTsOnly_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string first = Path.Combine(dir, "20251202_143000.mp4");
            File.WriteAllBytes(first, new byte[4]);

            var vm = new ToolsViewModel();
            vm.OpenVideoMerge();
            vm.AddMergeVideoFiles(new[] { first });

            // 文件名本身只有时间戳：不移除，直接追加新时间戳
            Assert.Matches(@"^20251202_143000_\d{8}_\d{6}_merged$", vm.VideoMergeFileName);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void VideoMergeAutoName_KeepsSourceTimestampWhenSwitchOff()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_MergeTsSwitch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string first = Path.Combine(dir, "录制_20251202_143000.mp4");
            File.WriteAllBytes(first, new byte[4]);

            var vm = new ToolsViewModel();
            vm.OpenVideoMerge();
            vm.AddMergeVideoFiles(new[] { first });
            Assert.Matches(@"^录制_\d{8}_\d{6}_merged$", vm.VideoMergeFileName);

            // 关闭开关后立即按原文件名重新生成
            vm.RemoveSourceTimestamp = false;
            Assert.Matches(@"^录制_20251202_143000_\d{8}_\d{6}_merged$", vm.VideoMergeFileName);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("录制_20251202_143000")]
    [InlineData("录制_2025-12-02_14-30-00")]
    [InlineData("录制_20251202143000")]
    [InlineData("录制_20251202")]
    public void VideoMergeAutoName_StripsTimestampFromSourceName(string stem)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ShawMuOCR_MergeTs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string first = Path.Combine(dir, stem + ".mp4");
            string second = Path.Combine(dir, stem + "_b.mp4");
            File.WriteAllBytes(first, new byte[4]);
            File.WriteAllBytes(second, new byte[4]);

            var vm = new ToolsViewModel();
            vm.OpenVideoMerge();
            vm.AddMergeVideoFiles(new[] { first, second });

            // 原文件名里的时间戳应先被移除，最终只保留一个新时间戳
            Assert.Matches(@"^录制_\d{8}_\d{6}_merged$", vm.VideoMergeFileName);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ConvertPdfToImagesAsync_RealMultiPagePdf_AllPagesSucceed()
    {
        string realPath = @"C:\2026Pj\1116\2026年第8次出让地块空间单元\1.共青河片区太和小区TH-09地块\茂名新城共青河片区太和小区TH-09地块规划条件.pdf";
        if (!File.Exists(realPath)) return;

        string tempOut = Path.Combine(Path.GetTempPath(), $"pdf_export_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempOut);
        try
        {
            var options = new PdfConvertOptions
            {
                TargetImageFormat = "png",
                Quality = 90,
                OutputConfig = new ToolOutputConfig
                {
                    OutputToSourceDirectory = false,
                    CustomOutputDir = tempOut,
                    MaxCores = 8
                }
            };

            await PdfConversionService.ConvertPdfToImagesAsync(realPath, options);

            var generatedPngs = Directory.GetFiles(tempOut, "*.png");
            Assert.Equal(12, generatedPngs.Length);
            foreach (var png in generatedPngs)
            {
                Assert.True(new FileInfo(png).Length > 1024);
            }
        }
        finally
        {
            if (Directory.Exists(tempOut)) Directory.Delete(tempOut, true);
        }
    }

    [Fact]
    public async Task SplitPdfAsync_Interval2_Produces6PartFilesWithCorrectPageCounts()
    {
        string realPath = @"C:\2026Pj\1116\2026年第8次出让地块空间单元\1.共青河片区太和小区TH-09地块\茂名新城共青河片区太和小区TH-09地块规划条件.pdf";
        if (!File.Exists(realPath)) return;

        string tempOut = Path.Combine(Path.GetTempPath(), $"split_test_batch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempOut);
        try
        {
            var options = new PdfConvertOptions
            {
                SplitInterval = 2,
                OutputConfig = new ToolOutputConfig
                {
                    OutputToSourceDirectory = false,
                    CustomOutputDir = tempOut,
                    MaxCores = 4
                }
            };

            var parts = await PdfConversionService.SplitPdfAsync(realPath, options);

            // 12 页 PDF，每 2 页一份，应生成 6 份
            Assert.Equal(6, parts.Count);
            foreach (var part in parts)
            {
                Assert.True(File.Exists(part));
                using var verifyDoc = UglyToad.PdfPig.PdfDocument.Open(part);
                Assert.Equal(2, verifyDoc.NumberOfPages);
            }
        }
        finally
        {
            if (Directory.Exists(tempOut)) Directory.Delete(tempOut, true);
        }
    }

    [Fact]
    public async Task ConvertPdfToImagesAsync_StandardPageOutputs()
    {
        string realPath = @"C:\2026Pj\1116\2026年第8次出让地块空间单元\1.共青河片区太和小区TH-09地块\茂名新城共青河片区太和小区TH-09地块规划条件.pdf";
        if (!File.Exists(realPath)) return;

        string tempOut = Path.Combine(Path.GetTempPath(), $"img_std_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempOut);
        try
        {
            var options = new PdfConvertOptions
            {
                TargetImageFormat = "png",
                Quality = 80,
                OutputConfig = new ToolOutputConfig
                {
                    OutputToSourceDirectory = false,
                    CustomOutputDir = tempOut,
                    MaxCores = 4
                }
            };

            await PdfConversionService.ConvertPdfToImagesAsync(realPath, options);

            var generatedPngs = Directory.GetFiles(tempOut, "*.png");
            Assert.Equal(12, generatedPngs.Length);
            foreach (var png in generatedPngs)
            {
                string fn = Path.GetFileName(png);
                Assert.Contains("_page_", fn);
            }
        }
        finally
        {
            if (Directory.Exists(tempOut)) Directory.Delete(tempOut, true);
        }
    }

    [Fact]
    public void ToolsViewModel_PdfModeAndSplitIntervalProperties_WorkCorrectly()
    {
        var vm = new ShawMuOCR.ViewModels.ToolsViewModel();

        // 默认模式与拆分间隔 (默认值为 1: 每 1 页一份)
        Assert.Equal(0, vm.PdfMode);
        Assert.True(vm.IsPdfToImageMode);
        Assert.False(vm.IsPdfSplitMode);
        Assert.False(vm.CanShowSplitInterval);
        Assert.Equal(1, vm.PdfSplitInterval);
        Assert.Equal("单页拆分 (每 1 页一份)", vm.PdfSplitIntervalSummary);

        // 切换为 0 (不拆分)
        vm.PdfSplitInterval = 0;
        Assert.Equal("不拆分 (保持整份)", vm.PdfSplitIntervalSummary);

        // 切换为每 2 页
        vm.PdfSplitInterval = 2;
        Assert.Equal("每 2 页一份", vm.PdfSplitIntervalSummary);

        // 切换到 ✂️ PDF 分页拆分模式 (此时才展示拆分间隔)
        vm.PdfMode = 3;
        Assert.True(vm.IsPdfSplitMode);
        Assert.False(vm.IsPdfToImageMode);
        Assert.True(vm.CanShowSplitInterval);

        // 切换到图片转 PDF 模式（此时不显示拆分间隔）
        vm.PdfMode = 1;
        Assert.True(vm.IsImageToPdfMode);
        Assert.False(vm.CanShowSplitInterval);
    }

    [Fact]
    public void AddVideoMarker_SortsDeduplicatesAndTogglesMarkerMode()
    {
        var vm = new ShawMuOCR.ViewModels.ToolsViewModel
        {
            HasLoadedVideo = true,
            PlayerDuration = 30
        };

        vm.PlayerCurrentTime = 12;
        vm.AddVideoMarker();
        Assert.True(vm.IsMarkerMode);
        Assert.Single(vm.VideoMarkers);
        Assert.Equal(12, vm.VideoMarkers[0]);

        vm.PlayerCurrentTime = 5;
        vm.AddVideoMarker();
        Assert.Equal(new[] { 5.0, 12.0 }, vm.VideoMarkers);

        // 同一时刻重复添加被忽略
        vm.PlayerCurrentTime = 12.0;
        vm.AddVideoMarker();
        Assert.Equal(2, vm.VideoMarkers.Count);

        vm.RemoveLastVideoMarker();
        Assert.Single(vm.VideoMarkers);

        vm.ClearVideoMarkers();
        Assert.Empty(vm.VideoMarkers);
        Assert.False(vm.IsMarkerMode);
    }
}
