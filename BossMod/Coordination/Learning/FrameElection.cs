namespace BossMod.Coordination.Learning;

public enum LearnedFrame { None, Boss, Arena }

// decides which relative reference frame the mechanic's impact position is locked to;
// no stable frame means the mechanic is target-anchored or random -> never patched (spec par.2.2/2.3)
public static class FrameElection
{
    public const float StableStdDev = 2f;
    private const float SelfCenteredRadius = 1f; // single pull: impact within 1m of caster reads as self-centered

    // allowBoss: the record's caster-relative frame is only resolvable at runtime when the caster
    // IS the primary boss (PositionRef.Boss targets module.PrimaryActor); for add/helper casts the
    // boss frame must never win, however stable - only the arena frame or nothing
    public static LearnedFrame Elect(MechanicRecord rec, bool allowBoss)
    {
        if (rec.Pulls.Count == 0)
            return LearnedFrame.None;
        if (rec.Pulls.Count == 1)
        {
            if (!allowBoss)
                return LearnedFrame.Arena;
            var p = rec.Pulls[0];
            return p.BossFrameX * p.BossFrameX + p.BossFrameZ * p.BossFrameZ <= SelfCenteredRadius * SelfCenteredRadius
                ? LearnedFrame.Boss
                : LearnedFrame.Arena;
        }

        var bossDev = StdDev(rec.Pulls, p => (p.BossFrameX, p.BossFrameZ));
        var arenaDev = StdDev(rec.Pulls, p => (p.ArenaX, p.ArenaZ));
        var bossStable = allowBoss && bossDev <= StableStdDev;
        var arenaStable = arenaDev <= StableStdDev;
        if (!bossStable && !arenaStable)
            return LearnedFrame.None;
        return bossStable && (!arenaStable || bossDev <= arenaDev) ? LearnedFrame.Boss : LearnedFrame.Arena;
    }

    private static float StdDev(List<PullSample> pulls, Func<PullSample, (float x, float z)> sel)
    {
        var mx = pulls.Average(p => sel(p).x);
        var mz = pulls.Average(p => sel(p).z);
        var var2 = pulls.Average(p => { var (x, z) = sel(p); return (x - mx) * (x - mx) + (z - mz) * (z - mz); });
        return MathF.Sqrt(var2);
    }
}
