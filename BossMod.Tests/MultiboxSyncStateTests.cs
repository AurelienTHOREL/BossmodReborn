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

    // the alt report's size budget is guarded by LogPlanner/TransportTests.TransportAltReportFitsBudget

    [Fact]
    public void CoordPlanNameRoundTrips()
    {
        var slot = default(MultiboxAltReportSlot);
        slot.SetCoordPlanName("P2 uptime");
        Assert.Equal("P2 uptime", slot.GetCoordPlanName());

        slot.SetCoordPlanName(null);
        Assert.Equal("", slot.GetCoordPlanName());
    }

    [Fact]
    public void CoordPlanNameTruncatesToFieldWidth()
    {
        var slot = default(MultiboxAltReportSlot);
        var name = new string('x', MultiboxAltReportSlot.NameMaxBytes + 10);
        slot.SetCoordPlanName(name);
        Assert.Equal(new string('x', MultiboxAltReportSlot.NameMaxBytes - 1), slot.GetCoordPlanName());
    }

    [Fact]
    public void CoordPlanNameTruncatesOnACodePointBoundary()
    {
        var slot = default(MultiboxAltReportSlot);
        // 3 bytes each, so 31 available bytes hold 10 of them with one byte to spare
        slot.SetCoordPlanName(new string('気', 20));
        Assert.Equal(new string('気', 10), slot.GetCoordPlanName());
    }

    [Fact]
    public void CoordPlanNameIsIndependentOfTheOtherFixedStrings()
    {
        var slot = default(MultiboxAltReportSlot);
        slot.SetPresetName("preset");
        slot.SetPlanName("cdplan");
        slot.SetCoordPlanName("coord");
        slot.SetBuildNumber("1.2.3");

        Assert.Equal("preset", slot.GetPresetName());
        Assert.Equal("cdplan", slot.GetPlanName());
        Assert.Equal("coord", slot.GetCoordPlanName());
        Assert.Equal("1.2.3", slot.GetBuildNumber());
    }
}
