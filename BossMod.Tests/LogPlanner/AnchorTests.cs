using System;
using System.Collections.Generic;
using System.Linq;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class AnchorTests
{
    private static StateMachine BuildSM()
    {
        StateMachine.State s2 = new() { ID = 0x00000002u, Duration = 10, Name = "S2" };
        StateMachine.State s1 = new()
        {
            ID = 0x00000001u,
            Duration = 10,
            Name = "S1",
            NextStates = [s2],
        };
        StateMachine.State s3 = new() { ID = 0x01000001u, Duration = 30, Name = "S3" };
        return new([new(s1, "P1", 20), new(s3, "P2", 30)]);
    }

    private static List<RaalmPhase> LogPhases(params (long Ts, string Name)[] ps) =>
        [.. ps.Select(p => new RaalmPhase { TimestampMS = p.Ts, Name = p.Name })];

    [Fact]
    public void AnchorPhaseAlignedBasic()
    {
        // log phases: P1 at 0, P2 at 25s (log P1 ran 25s vs module's expected 20)
        var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
        Assert.True(a.PhaseAligned, "aligned");
        var r = a.Anchor(5_000); // 5s into P1 → inside S1 (0..10)
        Assert.Equal(0x00000001u, r.StateID);
        Assert.True(!r.WholeFightFallback && !r.Clamped, "clean anchor");
        var r2 = a.Anchor(15_000); // 15s into P1 → S2 (10..20)
        Assert.Equal(0x00000002u, r2.StateID);
        Assert.Equal(5f, MathF.Round(r2.Delay));
    }

    [Fact]
    public void AnchorPhaseRebase()
    {
        var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
        var r = a.Anchor(30_000); // 5s after log P2 start → 5s into module P2 → S3
        Assert.Equal(0x01000001u, r.StateID);
        Assert.Equal(5f, MathF.Round(r.Delay));
    }

    [Fact]
    public void AnchorOverrunClamps()
    {
        var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
        var r = a.Anchor(24_000); // 24s into log P1, module P1 max 20s → clamp into last P1 state
        Assert.Equal(0x00000002u, r.StateID);
        Assert.True(r.Clamped, "flagged clamped");
    }

    [Fact]
    public void AnchorMismatchFallback()
    {
        var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "OnlyPhase")), 60_000);
        Assert.False(a.PhaseAligned, "not aligned");
        var r = a.Anchor(15_000);
        Assert.True(r.WholeFightFallback, "fallback flagged");
        Assert.Equal(0x00000002u, r.StateID);
    }

    [Fact]
    public void AnchorPlanPhaseDurations()
    {
        var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
        Assert.Equal(2, a.PlanPhaseDurations.Count);
        Assert.Equal(20f, a.PlanPhaseDurations[0]);
        Assert.Equal(30f, MathF.Round(a.PlanPhaseDurations[1]));
    }
}
