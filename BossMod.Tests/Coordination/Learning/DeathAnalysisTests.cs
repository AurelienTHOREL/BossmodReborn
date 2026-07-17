using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class DeathAnalysisTests
{
    [Fact]
    public void AttributesAvoidableHitBeforeKillingBlow()
    {
        // player 0 eats an avoidable AOE at t=8 (50% HP), then dies to a raidwide at t=10:
        // BOTH hits must be attributed, not just the killing blow (spec par.2.2)
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))                    // avoidable AOE
            .AddCast(0x4501, 222, 9f, 10f, 100f, 100f, (0, true), (1, true), (2, true)) // raidwide
            .KillPlayer(0, 10.1f)
            .Build();

        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        var d = Assert.Single(deaths);
        Assert.Equal(0, d.Role);
        Assert.Equal(2, d.Hits.Count);
        Assert.Contains(d.Hits, h => h.Action.ID.ID == 111);
    }

    [Fact]
    public void IgnoresHitsOutsideAttributionWindow()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 40f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 2f, 4f, 100f, 100f, (0, true, 0.1f))   // 26s before death, small hit
            .AddCast(0x4501, 222, 29f, 30f, 100f, 100f, (0, true))
            .KillPlayer(0, 30.1f)
            .Build();
        // builder default hit = 50% max HP which exceeds HpFractionThreshold, so pass a small
        // magnitude for the early hit via the builder's damage overload (add one: (slot, damage, hpFraction))
        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        var d = Assert.Single(deaths);
        Assert.Single(d.Hits);
        Assert.Equal(222u, d.Hits[0].Action.ID.ID);
    }

    [Fact]
    public void NoDeathsNoEvents()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))
            .Build();
        Assert.Empty(DeathAnalysis.FindDeaths(replay, enc, roles));
    }
}
