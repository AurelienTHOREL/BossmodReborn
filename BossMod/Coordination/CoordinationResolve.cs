namespace BossMod.Coordination;

// resolves a directive's reference frame to a world position from live state, every frame;
// pure function of (world state, value) - this is what keeps all 8 clients consistent.
// null = anchor unavailable (waymark unplaced, boss despawned) -> directive is inert this frame.
public static class CoordinationResolve
{
    public static WPos? ResolvePosition(CoordinationValue v, BossModule module) => v.Ref switch
    {
        PositionRef.Absolute => new WPos(v.Offset1, v.Offset2),
        PositionRef.ArenaCenter => module.Center + new WDir(v.Offset1, v.Offset2),
        PositionRef.Waymark => ResolveWaymark(v, module),
        PositionRef.Boss => ResolveBossRelative(v, module),
        _ => null
    };

    private static WPos? ResolveWaymark(CoordinationValue v, BossModule module)
    {
        if (v.RefParam is < 0 or >= (int)Waymark.Count)
            return null;
        return module.WorldState.Waymarks[(Waymark)v.RefParam] is { } wp
            ? new WPos(wp.X, wp.Z) + new WDir(v.Offset1, v.Offset2)
            : null;
    }

    private static WPos? ResolveBossRelative(CoordinationValue v, BossModule module)
    {
        var boss = module.PrimaryActor;
        if (boss.IsDeadOrDestroyed)
            return null;
        var forward = boss.Rotation.ToDirection();
        return boss.Position + forward.OrthoR() * v.Offset1 + forward * v.Offset2;
    }
}
