using System;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.TestInfra;

public class ReplayTestBuilderTests
{
    [Fact]
    public void BuildsMinimalWipeReplay()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 999, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();

        Assert.Equal(8, enc.PartyMembers.Count);
        Assert.Single(enc.States);
        Assert.Equal(8, roles.Count);
        var mt = enc.PartyMembers[0].p;
        Assert.True(mt.DeadAt(ReplayTestBuilder.T0.AddSeconds(9)));
        Assert.False(mt.DeadAt(ReplayTestBuilder.T0.AddSeconds(7)));
        Assert.Single(replay.Actions);
        Assert.Single(replay.Actions[0].Targets);
        Assert.Single(replay.EncounterActions(enc));
    }

    [Fact]
    public void BuildThrowsWhenNoStateWasAdded()
    {
        var builder = new ReplayTestBuilder()
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 999, 5f, 8f, 100f, 100f, (0, true));

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("AddState", ex.Message);
    }

    [Fact]
    public void BuildThrowsWhenEventFallsOutsideEncounterWindow()
    {
        var builder = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 999, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 25f); // after last state exit at 20s

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("25", ex.Message);
        Assert.Contains("20", ex.Message);
    }

    [Fact]
    public void AddStateThrowsWhenOutOfChronologicalOrder()
    {
        var builder = new ReplayTestBuilder().AddState(0x10, 0f, 20f);

        Assert.Throws<InvalidOperationException>(() => builder.AddState(0x11, 5f, 10f));
    }
}
