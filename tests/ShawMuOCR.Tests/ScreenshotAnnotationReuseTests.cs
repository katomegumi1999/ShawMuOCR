using System.IO;
using ShawMuOCR.Core.Editor;
using ShawMuOCR.Core.OCR;
using SkiaSharp;
using Xunit;

namespace ShawMuOCR.Tests;

public class ScreenshotAnnotationReuseTests
{
    [Fact]
    public void StandaloneScreenshotEditorWindow_XAML_ExplicitlyDisallowsFileDrop()
    {
        // 验证用户明确要求的红线：独立的截图标注窗口不要支持直接拖拽文件进来编辑
        string xamlPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Views", "ScreenshotEditorWindow.axaml");
        if (File.Exists(xamlPath))
        {
            string xaml = File.ReadAllText(xamlPath);
            Assert.Contains("DragDrop.AllowDrop=\"False\"", xaml);
        }
    }

    [Fact]
    public void ImageDocument_AddsAndRendersAnnotations()
    {
        using var srcBmp = new SKBitmap(200, 200);
        using var doc = new ImageDocument(new OcrImage(srcBmp));

        Assert.Empty(doc.Elements);

        doc.AddElement(new RectangleElement
        {
            Left = 10,
            Top = 10,
            Right = 80,
            Bottom = 80,
            Color = SKColors.Red,
            StrokeWidth = 4f
        });

        Assert.Single(doc.Elements);

        using var rendered = doc.RenderToBitmap();
        Assert.NotNull(rendered?.Bitmap);
        Assert.Equal(200, rendered.Bitmap.Width);
        Assert.Equal(200, rendered.Bitmap.Height);

        // 撤销测试
        Assert.True(doc.UndoRedo.CanUndo);
        doc.UndoRedo.Undo();
        Assert.Empty(doc.Elements);
    }

    [Fact]
    public void CapturePageView_XAML_UsesEmbeddedScreenshotEditorControl_AndRemovesRightToolbar()
    {
        string xamlPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Views", "Pages", "CapturePageView.axaml");
        if (File.Exists(xamlPath))
        {
            string xaml = File.ReadAllText(xamlPath);
            Assert.Contains("ScreenshotEditorControl", xaml);
            Assert.Contains("IsEmbedded=\"True\"", xaml);
            Assert.DoesNotContain("Width=\"136\"", xaml);
            Assert.DoesNotContain("图像操作", xaml);
        }

        string ctrlXamlPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Views", "Components", "ScreenshotEditorControl.axaml");
        if (File.Exists(ctrlXamlPath))
        {
            string ctrlXaml = File.ReadAllText(ctrlXamlPath);
            Assert.Contains("Name=\"OpenImageBtn\"", ctrlXaml);
            Assert.Contains("Name=\"RestoreFullSnapshotBtn\"", ctrlXaml);
            Assert.Contains("Name=\"PopoutEditorBtn\"", ctrlXaml);
            Assert.Contains("Name=\"ClearImageBtn\"", ctrlXaml);
        }

        string mainXamlPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Views", "MainWindow.axaml");
        if (File.Exists(mainXamlPath))
        {
            string mainXaml = File.ReadAllText(mainXamlPath);
            Assert.Contains("IsVisible=\"{Binding IsCapturePage}\"", mainXaml);
            Assert.Contains("StartCaptureCommand", mainXaml);
            Assert.Contains("StartCaptureImageCommand", mainXaml);
            Assert.Contains("StartAnnotateCommand", mainXaml);
        }
    }

    [Fact]
    public void OcrSession_StoresAndPreservesScreenBounds()
    {
        using var bmp = new SKBitmap(100, 100);
        using var img = new OcrImage(bmp);
        var bounds = new ShawMuOCR.Core.Capture.ScreenRect(120, 240, 400, 300);

        using var session = new OcrSession(img, OcrResult.Empty(), bounds);
        Assert.NotNull(session.ScreenBounds);
        Assert.Equal(120, session.ScreenBounds.Value.X);
        Assert.Equal(240, session.ScreenBounds.Value.Y);
        Assert.Equal(400, session.ScreenBounds.Value.Width);
        Assert.Equal(300, session.ScreenBounds.Value.Height);
    }

    private sealed class FakeSettingsService : ShawMuOCR.Core.Settings.ISettingsService
    {
        public FakeSettingsService(ShawMuOCR.Core.Settings.AppSettings settings) => Current = settings;
        public ShawMuOCR.Core.Settings.AppSettings Current { get; set; }
        public string SettingsFilePath => "test_settings.json";
        public event Action<ShawMuOCR.Core.Settings.AppSettings>? SettingsChanged;
        public ShawMuOCR.Core.Settings.AppSettings Load() => Current;
        public void Save(ShawMuOCR.Core.Settings.AppSettings settings)
        {
            Current = settings;
            SettingsChanged?.Invoke(settings);
        }
    }

    [Fact]
    public void QuickSaveHelper_ReadsSharedDirectoryAndFormatSettings()
    {
        var settings = new ShawMuOCR.Core.Settings.AppSettings
        {
            DefaultSaveFormat = "WEBP",
            DefaultSaveQuality = 75,
            DefaultSaveScale = 50,
            LastSaveDirectory = @"C:\TestQuickSave"
        };
        var settingsService = new FakeSettingsService(settings);

        var (options, ext) = ShawMuOCR.Services.QuickSaveHelper.GetExportOptions(settingsService, 200, 100);
        Assert.Equal(ImageSaveFormat.Webp, options.Format);
        Assert.Equal(".webp", ext);
        Assert.Equal(75, options.Quality);
        Assert.Equal(100, options.TargetWidth);
        Assert.Equal(50, options.TargetHeight);
        Assert.Equal(@"C:\TestQuickSave", settingsService.Current.LastSaveDirectory);

        // 模拟截图标注更改配置后，截图工具快存立即感知共享状态
        var updated = settingsService.Current.Clone();
        updated.DefaultSaveFormat = "JPEG";
        updated.DefaultSaveQuality = 95;
        updated.LastSaveDirectory = @"D:\NewSharedFolder";
        settingsService.Save(updated);

        var (newOptions, newExt) = ShawMuOCR.Services.QuickSaveHelper.GetExportOptions(settingsService, 200, 100);
        Assert.Equal(ImageSaveFormat.Jpeg, newOptions.Format);
        Assert.Equal(".jpg", newExt);
        Assert.Equal(95, newOptions.Quality);
        Assert.Equal(@"D:\NewSharedFolder", settingsService.Current.LastSaveDirectory);
    }

    [Fact]
    public void ScreenshotEditorControl_DoesNotUseFake100x100BitmapPlaceholder()
    {
        string csPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Views", "Components", "ScreenshotEditorControl.axaml.cs");
        if (File.Exists(csPath))
        {
            string cs = File.ReadAllText(csPath);
            // 确保不再通过 new SKBitmap(100, 100) 伪造空白位图占位
            Assert.DoesNotContain("new SKBitmap(100, 100)", cs);
        }
    }

    [Fact]
    public void TextElement_TransformAndUndo_MaintainsExactCoordinatesWithoutShift()
    {
        var text = new TextElement
        {
            X = 100f,
            Y = 200f,
            Text = "测试标注文字",
            FontSize = 24f,
            StrokeWidth = 4f
        };

        var beforeState = text.Clone();

        // 模拟拖动移动
        text.MoveBy(50f, 80f);
        Assert.Equal(150f, text.X);
        Assert.Equal(280f, text.Y);

        var afterState = text.Clone();

        // 模拟鼠标松开时触发 TransformElementCommand
        var cmd = new TransformElementCommand(text, beforeState, afterState);
        cmd.Execute();

        // 验证移动完成后坐标绝不往左上方回缩跳变
        Assert.Equal(150f, text.X);
        Assert.Equal(280f, text.Y);

        // 验证 Undo 精准回到初始坐标
        cmd.Undo();
        Assert.Equal(100f, text.X);
        Assert.Equal(200f, text.Y);

        // 验证 Redo 精准到达目标坐标
        cmd.Execute();
        Assert.Equal(150f, text.X);
        Assert.Equal(280f, text.Y);
    }

    [Fact]
    public void TextElement_MultiLine_CrLfIsNotMeasuredAsGlyph()
    {
        // Windows 下 TextBox 换行插入的是 \r\n。若按行拆分时只认 \n，
        // 行尾会残留 \r：测量宽度被撑大，渲染时还会画成缺字符方框（tofu）。
        var crlf = TextElement.MeasureTextBlock("第一行\r\n第二行", 40f, 4f, isBold: true);
        var lf = TextElement.MeasureTextBlock("第一行\n第二行", 40f, 4f, isBold: true);

        Assert.Equal(lf.Width, crlf.Width, 3);
        Assert.Equal(lf.Height, crlf.Height, 3);
        // 两行、每行行高 1.25 * FontSize
        Assert.Equal(40f * 1.25f * 2f, crlf.Height, 3);
    }

    [Fact]
    public void Settings_SupportsScreenshotAnnotationMode_AndClonesProperly()
    {
        var settings = new ShawMuOCR.Core.Settings.AppSettings
        {
            ScreenshotAnnotationMode = 1,
            AnnotationToolbarTheme = 1
        };
        Assert.Equal(1, settings.ScreenshotAnnotationMode);
        Assert.Equal(1, settings.General.ScreenshotAnnotationMode);
        Assert.Equal(1, settings.AnnotationToolbarTheme);
        Assert.Equal(1, settings.General.AnnotationToolbarTheme);

        var cloned = settings.Clone();
        Assert.Equal(1, cloned.ScreenshotAnnotationMode);
        Assert.Equal(1, cloned.General.ScreenshotAnnotationMode);
        Assert.Equal(1, cloned.AnnotationToolbarTheme);
        Assert.Equal(1, cloned.General.AnnotationToolbarTheme);
    }

    [Fact]
    public void ScreenshotEditorControl_XAML_UsesVectorIconsForAnnotationTools()
    {
        string ctrlXamlPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Views", "Components", "ScreenshotEditorControl.axaml");
        if (File.Exists(ctrlXamlPath))
        {
            string xaml = File.ReadAllText(ctrlXamlPath);
            // 验证关键按钮使用矢量规范 Viewbox 保持规整
            Assert.DoesNotContain("Content=\"↶\"", xaml);
            Assert.DoesNotContain("Content=\"↺\"", xaml);
            Assert.DoesNotContain("Content=\"╱\"", xaml);
            Assert.DoesNotContain("Content=\"→\"", xaml);
            Assert.DoesNotContain("Content=\"□\"", xaml);
            Assert.DoesNotContain("Content=\"○\"", xaml);

            // 验证原始精美图标完整保留
            Assert.Contains("Name=\"ToolPenBtn\"", xaml);
            Assert.Contains("Content=\"✏\"", xaml);
            Assert.Contains("Name=\"ToolMosaicBtn\"", xaml);
            Assert.Contains("Name=\"ToolEraserBtn\"", xaml);
            Assert.Contains("Name=\"ToolCropBtn\"", xaml);
            Assert.Contains("Content=\"✂\"", xaml);
            Assert.Contains("Name=\"WatermarkBtn\"", xaml);
            Assert.Contains("Content=\"💧\"", xaml);

            // 验证全屏原位模式容器、8个自由拉伸把手、全屏快照大图与遮罩
            Assert.Contains("Name=\"InPlaceCanvas\"", xaml);
            Assert.Contains("Name=\"InPlaceFullScreenshotImage\"", xaml);
            Assert.Contains("Name=\"InPlaceMaskPath\"", xaml);
            Assert.Contains("Name=\"InPlaceSelectionBorder\"", xaml);
            Assert.Contains("Name=\"InPlaceHandlesCanvas\"", xaml);
            Assert.Contains("Classes=\"InPlaceHandle\"", xaml);

            // 验证白底黑字主题样式支持。
            // 必须用 :is(UserControl) 而不是 UserControl：自定义 UserControl 子类的 StyleKey 是子类自身，
            // 裸类型选择器只匹配 StyleKey 完全相等的控件，整个亮色样式会失效。
            Assert.Contains(":is(UserControl).LightMode", xaml);
            Assert.Contains(":is(UserControl).LightMode Button.ToolBtn", xaml);
            Assert.Contains(":is(UserControl).LightMode Button.ActionBtn", xaml);
        }
    }

    [Fact]
    public void ScreenshotEditorWindow_PrewarmShowsInvisiblyAndNeverStaysResident()
    {
        // 预热守卫（两条红线，都被用户实测否决过，谁改回去这里必须变红）：
        // 1) 只 new 不 Show 的预热拿不到 HWND 与渲染表面，等于没预热；
        // 2) 隐形窗口仍然带任务栏与前台实体，所以实例只能活在单次截图流程内，关闭即真关闭，绝不跨截图常驻。
        string csPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Views", "ScreenshotEditorWindow.axaml.cs");
        if (!File.Exists(csPath)) return;

        string src = File.ReadAllText(csPath);
        int prewarmStart = src.IndexOf("public static bool Prewarm(", StringComparison.Ordinal);
        Assert.True(prewarmStart > 0, "ScreenshotEditorWindow 需要提供 Prewarm 入口");

        string prewarmBody = src.Substring(prewarmStart, Math.Min(2600, src.Length - prewarmStart));
        Assert.Contains("window.ShowActivated = false;", prewarmBody);
        Assert.Contains("window.Show();", prewarmBody);

        // 停放态：不可见、不抢焦点、不进任务栏
        string park = src.Substring(src.IndexOf("private void ApplyParkGeometry()", StringComparison.Ordinal), 520);
        Assert.Contains("ShowInTaskbar = false;", park);
        Assert.Contains("Opacity = 0;", park);
        Assert.Contains("Topmost = false;", park);
        Assert.Contains("Position = new PixelPoint(ParkOffset, ParkOffset);", park);

        // 没有任何回收/常驻逻辑：关闭事件一律真关闭
        Assert.DoesNotContain("CloseOrRecycle", src);
        Assert.DoesNotContain("s_warmInstance = this;", src);
        Assert.Contains("EditorControl.RequestClose += (_, _) => Close();", src);

        // 取消框选必须清掉待命的预热窗口，否则会留下一个看不见却占着任务栏的实例
        string cancel = src.Substring(src.IndexOf("private static void DisposeWarm()", StringComparison.Ordinal), 420);
        Assert.Contains("s_warmInstance = null;", cancel);
        Assert.Contains("window.Close();", cancel);

        string coordinatorPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Services", "OcrCoordinator.cs");
        if (File.Exists(coordinatorPath))
        {
            string coordinator = File.ReadAllText(coordinatorPath);
            Assert.Contains("ScreenshotEditorWindow.CancelPrewarm();", coordinator);
            Assert.Contains("PrewarmAnnotationEditor(\"遮罩期预热\"", coordinator);
            // 一个进程只焐一次：第二次起 Skia 字形缓存与 IL 都热了，重复预热只是白占遮罩期的 UI 线程
            Assert.Contains("if (_annotationEditorWarmed)", coordinator);
        }

        // 红线：启动阶段一律不预热标注窗口（那时没有遮罩挡着，隐形窗口就是看得见的前台焦点）
        string appPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "App.axaml.cs");
        if (File.Exists(appPath))
        {
            Assert.DoesNotContain("PrewarmAnnotationEditor", File.ReadAllText(appPath));
        }
    }
}
