using BossMod;
using Xunit;

namespace BossMod.Tests;

public class MultiboxSyncStateTests
{
    [Fact]
    public void StateFitsInsidePaddedFrame()
    {
        // the wire format pads to TotalSize (512); legacy-collision guard depends on never exceeding it
        Assert.True(System.Runtime.InteropServices.Marshal.SizeOf<MultiboxSyncState>() <= MultiboxSyncState.TotalSize);
    }

    [Fact]
    public void EffectiveRoleRoundTrips()
    {
        var s = default(MultiboxSyncState);
        s.SetEffectiveRole(3, PartyRolesConfig.Assignment.H2);
        Assert.Equal(PartyRolesConfig.Assignment.H2, s.GetEffectiveRole(3));
        Assert.Equal(PartyRolesConfig.Assignment.MT, s.GetEffectiveRole(0)); // zero-initialized = MT, which is why EffectiveRolesValid gates reads
    }
}
