using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class StateAnchorTests
{
    [Fact]
    public void MapsTimestampsToStateRelativeTimes()
    {
        var (_, enc, _) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 10f)
            .AddState(0x20, 10f, 25f)
            .Build();

        var a = StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(4));
        Assert.Equal((0x10u, 4f), (a!.Value.StateID, a.Value.TimeSinceActivation));

        var b = StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(12));
        Assert.Equal((0x20u, 2f), (b!.Value.StateID, b.Value.TimeSinceActivation));

        Assert.Null(StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(-1)));
        Assert.Null(StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(30)));
    }
}
