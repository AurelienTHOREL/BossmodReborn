using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class MechanicFingerprintTests
{
    [Fact]
    public void RoundTripsThroughString()
    {
        var fp = new MechanicFingerprint(0x00010002u, 0x4501u, 12345u, 3);
        Assert.True(MechanicFingerprint.TryParse(fp.ToString(), out var parsed));
        Assert.Equal(fp, parsed);
    }

    [Fact]
    public void ParseRejectsGarbage()
    {
        Assert.False(MechanicFingerprint.TryParse("", out _));
        Assert.False(MechanicFingerprint.TryParse("a/b", out _));
        Assert.False(MechanicFingerprint.TryParse("00010002/4501/12345/x", out _));
    }

    [Fact]
    public void OccurrenceIsCountOfEarlierCasts()
    {
        Assert.Equal(0, MechanicFingerprints.OccurrenceIndex([]));
        Assert.Equal(2, MechanicFingerprints.OccurrenceIndex([1.5f, 4.0f]));
    }
}
