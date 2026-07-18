using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class FrameElectionTests
{
    private static MechanicRecord Rec(params (float bx, float bz, float ax, float az)[] pulls)
    {
        var rec = new MechanicRecord();
        foreach (var (bx, bz, ax, az) in pulls)
            rec.AddPull(new(5f, 8f, bx, bz, ax, az, []));
        rec.PullsObserved = pulls.Length;
        return rec;
    }

    [Fact]
    public void CasterLockedElectsBoss()
    {
        // impact stable in boss frame (0,0 = self-centered), moving in arena frame
        var rec = Rec((0, 0, 3, 4), (0.1f, 0, -5, 2), (0, 0.1f, 8, -1));
        Assert.Equal(LearnedFrame.Boss, FrameElection.Elect(rec, allowBoss: true));
    }

    [Fact]
    public void ArenaLockedElectsArena()
    {
        var rec = Rec((3, 4, 10, 0), (-5, 2, 10.2f, 0.1f), (8, -1, 9.9f, -0.2f));
        Assert.Equal(LearnedFrame.Arena, FrameElection.Elect(rec, allowBoss: true));
    }

    [Fact]
    public void UnstableInBothFramesElectsNone()
    {
        // target-baited: high variance everywhere (spec par.2.2 "never learn garbage")
        var rec = Rec((0, 0, 3, 4), (12, -7, -5, 2), (-9, 15, 8, -1));
        Assert.Equal(LearnedFrame.None, FrameElection.Elect(rec, allowBoss: true));
    }

    [Fact]
    public void SinglePullSelfCenteredTendsBoss()
    {
        Assert.Equal(LearnedFrame.Boss, FrameElection.Elect(Rec((0.2f, 0.1f, 7, -3)), allowBoss: true));
        Assert.Equal(LearnedFrame.Arena, FrameElection.Elect(Rec((6f, -8f, 7, -3)), allowBoss: true));
    }

    [Fact]
    public void BossFrameForbiddenFallsBackToArenaOrNone()
    {
        // caster-locked but the caster is not the primary boss: boss frame would resolve against
        // the wrong actor at runtime, so a stable arena frame wins and an unstable one bails
        var casterLocked = Rec((0, 0, 3, 4), (0.1f, 0, -5, 2), (0, 0.1f, 8, -1));
        Assert.Equal(LearnedFrame.None, FrameElection.Elect(casterLocked, allowBoss: false));

        var arenaLocked = Rec((3, 4, 10, 0), (-5, 2, 10.2f, 0.1f), (8, -1, 9.9f, -0.2f));
        Assert.Equal(LearnedFrame.Arena, FrameElection.Elect(arenaLocked, allowBoss: false));
    }

    [Fact]
    public void SinglePullNeverElectsBossWhenForbidden()
    {
        Assert.Equal(LearnedFrame.Arena, FrameElection.Elect(Rec((0.2f, 0.1f, 7, -3)), allowBoss: false));
    }
}
