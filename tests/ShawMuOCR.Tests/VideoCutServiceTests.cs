using System;
using System.IO;
using System.Threading.Tasks;
using ShawMuOCR.Core.Tools;
using ShawMuOCR.Services.Tools;
using Xunit;

namespace ShawMuOCR.Tests;

public class VideoCutServiceTests
{
    [Theory]
    [InlineData("00:00:00", 0UL)]
    [InlineData("00:01:00", 60_000_000UL)]
    [InlineData("01:00:00", 3_600_000_000UL)]
    [InlineData("00:00:10.5", 10_500_000UL)]
    [InlineData("01:30", 90_000_000UL)]
    [InlineData("12.5", 12_500_000UL)]
    [InlineData("0", 0UL)]
    [InlineData("  00:02:15.250  ", 135_250_000UL)]
    public void TryParseTimeToMicroseconds_ValidFormats_ParsesCorrectly(string input, ulong expectedUs)
    {
        bool success = VideoCutService.TryParseTimeToMicroseconds(input, out ulong actualUs);
        Assert.True(success);
        Assert.Equal(expectedUs, actualUs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invalid")]
    [InlineData("-5")]
    [InlineData("00:-10")]
    [InlineData("aa:bb:cc")]
    public void TryParseTimeToMicroseconds_InvalidFormats_ReturnsFalse(string input)
    {
        bool success = VideoCutService.TryParseTimeToMicroseconds(input, out _);
        Assert.False(success);
    }

    [Fact]
    public async Task CutSingleVideoAsync_NonExistentFile_ReturnsError()
    {
        var options = new VideoCutOptions
        {
            StartTimeText = "00:00:00",
            EndTimeText = "00:00:10"
        };

        var result = await VideoCutService.CutSingleVideoAsync(@"C:\NonExistent_Fake_Video.mp4", options);
        Assert.False(result.Success);
        Assert.Contains("不存在", result.ErrorMessage);
    }

    [Fact]
    public async Task CutSingleVideoAsync_EndTimeLessThanStartTime_ReturnsError()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"test_video_{Guid.NewGuid():N}.mp4");
        await File.WriteAllBytesAsync(tempFile, new byte[100]);

        try
        {
            var options = new VideoCutOptions
            {
                StartTimeText = "00:01:00",
                EndTimeText = "00:00:30"
            };

            var result = await VideoCutService.CutSingleVideoAsync(tempFile, options);
            Assert.False(result.Success);
            Assert.Contains("大于开始时间", result.ErrorMessage);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task MergeVideosAsync_LessThanTwoFiles_ReturnsError()
    {
        var result = await VideoCutService.MergeVideosAsync(
            new[] { @"C:\only_one.mp4" }, null, "merged", false, 30);

        Assert.False(result.Success);
        Assert.Contains("至少需要 2 个", result.ErrorMessage);
    }

    [Fact]
    public async Task MergeVideosAsync_NonExistentSource_ReturnsError()
    {
        var result = await VideoCutService.MergeVideosAsync(
            new[] { @"C:\NonExistent_A.mp4", @"C:\NonExistent_B.mp4" }, null, "merged", false, 30);

        Assert.False(result.Success);
        Assert.Contains("不存在", result.ErrorMessage);
    }

    [Fact]
    public void BuildMarkerSegments_SortsMarkersAndAddsImplicitBoundaries()
    {
        double[] markers = { 20, 5, 10 };

        var segments = VideoCutService.BuildMarkerSegments(markers, 30);

        Assert.Equal(4, segments.Count);
        Assert.Equal((0.0, 5.0), segments[0]);
        Assert.Equal((5.0, 10.0), segments[1]);
        Assert.Equal((10.0, 20.0), segments[2]);
        Assert.Equal((20.0, 30.0), segments[3]);
    }

    [Fact]
    public void BuildMarkerSegments_IgnoresInvalidAndDuplicateMarkers()
    {
        double[] markers = { -3, 0, 0.02, 10, 10.01, 25, 30, 40, double.NaN };

        var segments = VideoCutService.BuildMarkerSegments(markers, 30);

        Assert.Equal(3, segments.Count);
        Assert.Equal((0.0, 10.0), segments[0]);
        Assert.Equal((10.0, 25.0), segments[1]);
        Assert.Equal((25.0, 30.0), segments[2]);
    }

    [Fact]
    public void BuildMarkerSegments_NoMarkers_ReturnsWholeVideo()
    {
        var segments = VideoCutService.BuildMarkerSegments(Array.Empty<double>(), 12.5);

        Assert.Single(segments);
        Assert.Equal((0.0, 12.5), segments[0]);
    }

    [Fact]
    public void BuildMarkerSegments_UnknownDuration_ReturnsEmpty()
    {
        Assert.Empty(VideoCutService.BuildMarkerSegments(new[] { 5.0 }, 0));
        Assert.Empty(VideoCutService.BuildMarkerSegments(new[] { 5.0 }, double.NaN));
    }

    [Theory]
    [InlineData(0.0, "00:00:00.000")]
    [InlineData(65.5, "00:01:05.500")]
    [InlineData(3661.123, "01:01:01.123")]
    [InlineData(-10.0, "00:00:00.000")]
    public void FormatSeconds_OutputsFormattedTimeCode(double sec, string expected)
    {
        string actual = NativeVideoPlayer.FormatSeconds(sec);
        Assert.Equal(expected, actual);
    }
}
