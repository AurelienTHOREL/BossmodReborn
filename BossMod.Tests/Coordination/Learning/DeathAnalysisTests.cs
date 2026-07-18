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
    public void ReviveResetsAttributionToCurrentLife()
    {
        // big hit (70% HP) -> death -> revive -> fresh hit -> second death: the second death must
        // attribute ONLY the fresh hit, never damage taken during the previous life
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 40f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 1f, 2f, 100f, 100f, (0, true, 0.7f))
            .KillPlayer(0, 2.1f)
            .RevivePlayer(0, 5f)
            .AddCast(0x4501, 222, 19f, 20f, 100f, 100f, (0, true))
            .KillPlayer(0, 20.1f)
            .Build();

        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        Assert.Equal(2, deaths.Count);
        var second = deaths[1];
        Assert.Equal(ReplayTestBuilder.T0.AddSeconds(20.1f), second.Time);
        var hit = Assert.Single(second.Hits);
        Assert.Equal(222u, hit.Action.ID.ID);
    }

    [Fact]
    public void LargeHitInDifferentStateIsNotAttributed()
    {
        // 50% hit lands in state A, death happens in state B more than 6s later: the large-hit
        // branch is scoped to the death's state window, so only the killing blow is attributed
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 15f)
            .AddState(0x20, 15f, 40f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 4f, 5f, 100f, 100f, (0, true))
            .AddCast(0x4501, 222, 29f, 30f, 100f, 100f, (0, true))
            .KillPlayer(0, 30.1f)
            .Build();

        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        var d = Assert.Single(deaths);
        var hit = Assert.Single(d.Hits);
        Assert.Equal(222u, hit.Action.ID.ID);
    }

    [Fact]
    public void LargeHitInSameStateOutsideWindowIsAttributed()
    {
        // same 50% hit and same 25s gap as above, but hit and death share one state: the
        // large-hit branch fires independently of the 6s window
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 40f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 4f, 5f, 100f, 100f, (0, true))
            .AddCast(0x4501, 222, 29f, 30f, 100f, 100f, (0, true))
            .KillPlayer(0, 30.1f)
            .Build();

        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        var d = Assert.Single(deaths);
        Assert.Equal(2, d.Hits.Count);
        Assert.Contains(d.Hits, h => h.Action.ID.ID == 111);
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
