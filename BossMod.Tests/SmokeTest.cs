using BossMod;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests;

public class SmokeTest
{
    [Fact]
    public void CoordinationValueRoundTripsDefaults()
    {
        var v = new CoordinationValue() { Option = CoordinationDirective.KeepOut };
        Assert.False(v.IsDefault());
        Assert.Equal(0.01f, v.Radius);
    }
}
