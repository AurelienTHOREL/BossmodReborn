using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class HoldTests
{
    [Fact]
    public void HoldsOnCdUsageEmpty()
    {
        long[] ts = [5_000, 126_000, 247_000]; // 120s CD used within threshold
        Assert.Empty(LogHoldDetector.DetectHolds(ts, 120f));
    }

    [Fact]
    public void HoldsDetectsDelayedUse()
    {
        long[] ts = [5_000, 180_000]; // 2nd use 175s after 1st, 120+10 exceeded
        var holds = LogHoldDetector.DetectHolds(ts, 120f);
        Assert.Single(holds);
        Assert.Equal(1, holds[0]);
    }

    [Fact]
    public void HoldsLateFirstUse()
    {
        long[] ts = [45_000]; // first use past 10+20s opener slack
        var holds = LogHoldDetector.DetectHolds(ts, 120f);
        Assert.Single(holds);
        Assert.Equal(0, holds[0]);
    }

    [Fact]
    public void HoldsZeroCooldownSkipped()
    {
        long[] ts = [5_000, 500_000];
        Assert.Empty(LogHoldDetector.DetectHolds(ts, 0f));
    }

    [Fact]
    public void HoldsEmptyInput()
    {
        Assert.Empty(LogHoldDetector.DetectHolds([], 120f));
    }
}
