using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ShawMuOCR.Core.Capture;
using ShawMuOCR.Core.OCR;
using ShawMuOCR.Windows.ScreenCapture;
using SkiaSharp;
using Xunit;

namespace ShawMuOCR.Tests;

public class LongScreenshotAutoScrollTests
{
    private sealed class DummyScreenCaptureService : IScreenCaptureService
    {
        public OcrImage CaptureRegion(ScreenRect rect)
        {
            var bmp = new SKBitmap(100, 100);
            return new OcrImage(bmp);
        }

        public OcrImage CaptureVirtualScreen()
        {
            var bmp = new SKBitmap(100, 100);
            return new OcrImage(bmp);
        }

        public ScreenRect GetVirtualScreenBounds() => new(0, 0, 1920, 1080);
    }

    private static LongScreenshotCapturer NewCapturer(
        Action<int>? onWheel = null,
        LongScreenshotAutoScrollOptions? options = null)
    {
        return new LongScreenshotCapturer(
            new DummyScreenCaptureService(),
            LongScreenshotTimings.Default,
            LongScreenshotStitcher.DefaultMaxHeight,
            options,
            onWheel ?? (_ => { }),
            _ => { });
    }

    [Fact]
    public void StartAndStopAutoScroll_TogglesIsAutoScrollingCorrectly()
    {
        var capturer = NewCapturer();
        var region = new ScreenRect(100, 100, 400, 600);

        Assert.False(capturer.IsAutoScrolling);

        capturer.StartAutoScroll(region);
        Assert.True(capturer.IsAutoScrolling);

        capturer.StopAutoScroll();
        Assert.False(capturer.IsAutoScrolling);
    }

    [Fact]
    public void RequestStop_StopsAutoScroll()
    {
        var capturer = NewCapturer();
        var region = new ScreenRect(100, 100, 400, 600);

        capturer.StartAutoScroll(region);
        Assert.True(capturer.IsAutoScrolling);

        capturer.RequestStop();
        Assert.False(capturer.IsAutoScrolling);
    }

    /// <summary>
    /// 默认参数必须把旧版一整格（-120 / 260ms）拆成小步，但平均速度保持基本一致，
    /// 否则「更平滑」会偷偷变成「更快」或「更慢」。
    /// </summary>
    [Fact]
    public void DefaultOptions_UseSubNotchStepsAtLegacyAverageSpeed()
    {
        var options = LongScreenshotAutoScrollOptions.Default;

        Assert.Equal(-30, options.WheelDeltaPerTick);
        Assert.Equal(65.0, options.TickInterval.TotalMilliseconds, 3);
        Assert.Equal(800.0, options.FullStepFallbackDelay.TotalMilliseconds, 3);

        double legacyUnitsPerSecond = 120.0 / 260.0;
        double smoothUnitsPerSecond = Math.Abs(options.WheelDeltaPerTick) / options.TickInterval.TotalMilliseconds;
        Assert.InRange(smoothUnitsPerSecond, legacyUnitsPerSecond - 1, legacyUnitsPerSecond + 1);
    }

    [Fact]
    public async Task StartAutoScroll_InjectsConfiguredSmallStepsRepeatedly()
    {
        var ticks = new List<int>();
        var options = new LongScreenshotAutoScrollOptions(
            WheelDeltaPerTick: -25,
            TickInterval: TimeSpan.FromMilliseconds(20),
            FullStepFallbackDelay: TimeSpan.FromSeconds(5));
        var capturer = NewCapturer(delta =>
        {
            lock (ticks)
            {
                ticks.Add(delta);
            }
        }, options);

        capturer.StartAutoScroll(new ScreenRect(100, 100, 400, 600));
        await Task.Delay(300);
        capturer.StopAutoScroll();

        lock (ticks)
        {
            Assert.True(ticks.Count >= 3, $"300ms 内只注入了 {ticks.Count} 次滚轮事件");
            Assert.All(ticks, delta => Assert.Equal(-25, delta));
        }
    }

    /// <summary>
    /// 只认整数格滚轮的程序会把 -30 当无操作。若启动后迟迟没有位移，
    /// 必须退回整格注入，否则用户看到的是「自动滚动完全不动」。
    /// </summary>
    [Fact]
    public async Task StartAutoScroll_NoMovement_FallsBackToFullNotchSteps()
    {
        var ticks = new List<int>();
        var options = new LongScreenshotAutoScrollOptions(
            WheelDeltaPerTick: -30,
            TickInterval: TimeSpan.FromMilliseconds(20),
            FullStepFallbackDelay: TimeSpan.FromMilliseconds(40));
        var capturer = NewCapturer(delta =>
        {
            lock (ticks)
            {
                ticks.Add(delta);
            }
        }, options);

        capturer.StartAutoScroll(new ScreenRect(100, 100, 400, 600));
        await Task.Delay(500);
        capturer.StopAutoScroll();

        lock (ticks)
        {
            Assert.Contains(-30, ticks);
            Assert.Contains(-120, ticks);
        }
    }
}