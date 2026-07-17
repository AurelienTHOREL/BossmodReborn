using System.Runtime.InteropServices;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class TransportTests
{
    [Fact]
    public void TransportAltReportFitsBudget()
    {
        var slot = Marshal.SizeOf<MultiboxAltReportSlot>();
        Assert.True(slot * 8 <= 1024, $"8 slots ({slot}B each) fit TotalSize 1024");

        var s = new MultiboxAltReportSlot
        {
            CdPlanBatchId = 42,
            CdPlanStatus = MultiboxAltReportSlot.CdPlanApplied,
        };
        Assert.Equal(42L, s.CdPlanBatchId);
    }

    [Fact]
    public void TransportTypeByte()
    {
        Assert.Equal((byte)0x03, MultiboxMessageType.CdPlanBatch);
    }
}
