using System;
using ShawMuOCR.Core.Scheduling;
using Xunit;

namespace ShawMuOCR.Tests;

public class CpuSchedulingHelperTests
{
    [Fact]
    public void SystemCoreCount_ShouldBePositiveAndMatchEnvironment()
    {
        Assert.True(CpuSchedulingHelper.SystemCoreCount >= 1);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount), CpuSchedulingHelper.SystemCoreCount);
    }

    [Fact]
    public void DefaultConcurrency_ShouldBeHalfOfSystemCoresOrAtLeastOne()
    {
        int expected = Math.Max(1, CpuSchedulingHelper.SystemCoreCount / 2);
        Assert.Equal(expected, CpuSchedulingHelper.DefaultConcurrency);
    }

    [Theory]
    [InlineData(-10, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    public void ClampCores_LowerBound_ShouldReturnAtLeastOne(int requested, int expectedMin)
    {
        int result = CpuSchedulingHelper.ClampCores(requested);
        Assert.True(result >= expectedMin);
    }

    [Fact]
    public void ClampCores_UpperBound_ShouldNotExceedSystemCoreCount()
    {
        int overRequested = CpuSchedulingHelper.SystemCoreCount + 100;
        int clamped = CpuSchedulingHelper.ClampCores(overRequested);
        Assert.Equal(CpuSchedulingHelper.SystemCoreCount, clamped);
    }

    [Fact]
    public void GetSchedulerSummaryText_ShouldContainCoreInformation()
    {
        string text = CpuSchedulingHelper.GetSchedulerSummaryText();
        Assert.Contains(CpuSchedulingHelper.SystemCoreCount.ToString(), text);
        Assert.Contains(CpuSchedulingHelper.DefaultConcurrency.ToString(), text);
    }

    [Fact]
    public void CreateSemaphore_WithNullOrZero_ShouldUseDefaultConcurrency()
    {
        using var semDefault = CpuSchedulingHelper.CreateSemaphore();
        Assert.Equal(CpuSchedulingHelper.DefaultConcurrency, semDefault.CurrentCount);

        using var semZero = CpuSchedulingHelper.CreateSemaphore(0);
        Assert.Equal(CpuSchedulingHelper.DefaultConcurrency, semZero.CurrentCount);
    }

    [Fact]
    public void CreateSemaphore_WithExplicitCores_ShouldClampCorrectly()
    {
        using var semOne = CpuSchedulingHelper.CreateSemaphore(1);
        Assert.Equal(1, semOne.CurrentCount);

        int maxCores = CpuSchedulingHelper.SystemCoreCount;
        using var semMax = CpuSchedulingHelper.CreateSemaphore(maxCores + 999);
        Assert.Equal(maxCores, semMax.CurrentCount);
    }
}
