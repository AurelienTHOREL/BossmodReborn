using BossMod.Assignments;

namespace BossMod.Coordination;

// resolves a directive's reference frame to live world geometry, every frame;
// pure function of (world state, value, resolving player's position) - keeps all 8 clients consistent.
// null = anchor unavailable (waymark unplaced, actor dead/absent) -> directive is inert this frame.
public static class CoordinationResolve
{
    public const float DefaultZoneOuter = 100f; // annulus outer bound when RangeMax is unset; larger than any arena

    // constraint zone parameters resolved to world space; consumed by the shape builder and the arena overlay.
    // CenterDir doubles as the rect rotation; RMin/RMax and rect dims are exclusive per Shape
    public readonly record struct ZoneGeometry(WPos Anchor, ZoneShape Shape, float RMin, float RMax, Angle CenterDir, Angle HalfWidth, float RectLenFront, float RectLenBack, float RectHalfWidth);

    public const float MeleeBuffer = 2f; // tank stands this far outside the boss hitbox at the hold point

    // everything needed to execute/draw a HoldAt directive; null = boss dead or anchor unresolvable.
    // The boss faces its aggro target, so the tank standing at TankSpot (on the Facing bearing from
    // BossDest) IS the facing control - no actor manipulation (spec par.5.1).
    public readonly record struct HoldAtGeometry(WPos BossDest, Angle Facing, WPos TankSpot, float Tolerance, bool InPosition);

    public static HoldAtGeometry? ResolveHoldAt(CoordinationValue v, BossModule module, WPos tankPos)
    {
        var boss = module.PrimaryActor;
        if (boss.IsDeadOrDestroyed)
            return null;
        if (ResolvePosition(v, module, boss.Position) is not { } dest)
            return null;

        Angle facing;
        if (!float.IsNaN(v.FacingDeg))
        {
            facing = v.FacingDeg.Degrees();
        }
        else
        {
            // no authored facing: keep the tank's current bearing from the boss (or the boss's own rotation while stacked)
            var fromBoss = tankPos - boss.Position;
            facing = fromBoss.LengthSq() > 0.01f ? Angle.FromDirection(fromBoss) : boss.Rotation;
        }

        var tol = Math.Max(1f, v.Radius); // <1 would make the tank jitter between drag and hold
        var tankSpot = dest + facing.ToDirection() * (boss.HitboxRadius + MeleeBuffer);
        var inPosition = (boss.Position - dest).LengthSq() <= tol * tol;
        return new(dest, facing, tankSpot, tol, inPosition);
    }

    // per-frame condition gate; selfRole = the lane's own role (boss lane passes MT). Subject
    // missing/dead counts as "no status", so an inverted condition still fires and a plain one
    // falls through to the unconditioned "else" entry
    public static bool EvaluateCondition(CoordinationValue v, BossModule module, PartyRolesConfig.Assignment selfRole)
    {
        if (v.Condition == CoordinationCondition.None)
            return true;

        var subjectRole = v.Condition == CoordinationCondition.SelfHasStatus
            ? selfRole
            : (PartyRolesConfig.Assignment)Math.Clamp(v.CondRole, 0, (int)PartyRolesConfig.Assignment.Unassigned - 1);
        var subject = FindRoleActor(module, subjectRole);
        var has = subject != null && !subject.IsDeadOrDestroyed && subject.FindStatus(v.CondStatus) != null;
        return has != v.CondInvert;
    }

    public static WPos? ResolvePosition(CoordinationValue v, BossModule module, WPos near) => v.Ref switch
    {
        PositionRef.Absolute => new WPos(v.Offset1, v.Offset2),
        PositionRef.ArenaCenter => module.Center + new WDir(v.Offset1, v.Offset2),
        PositionRef.Waymark => ResolveWaymark(v, module),
        PositionRef.Boss => ResolveBossRelative(v, module),
        PositionRef.BossFixed => ResolveBossFixed(v, module),
        PositionRef.PartyRole => ResolvePartyRole(v, module),
        PositionRef.EnemyByOID => ResolveEnemyByOID(v, module, near),
        _ => null
    };

    public static ZoneGeometry? ResolveZoneGeometry(CoordinationValue v, BossModule module, WPos near)
    {
        if (ResolvePosition(v, module, near) is not { } anchor)
            return null;

        // the shape strictly selects which stored params are read; stale values in unused fields are ignored
        var rMin = v.Shape is ZoneShape.Donut or ZoneShape.DonutSector ? Math.Max(0, v.RangeMin) : 0;
        var rMax = v.RangeMax > rMin ? v.RangeMax : DefaultZoneOuter;
        // sector bisector / rect rotation: boss-facing-relative for the rotating Boss frame, world-absolute otherwise
        var centerDir = v.SectorDir.Degrees() + (v.Ref == PositionRef.Boss ? module.PrimaryActor.Rotation : default);
        var halfWidth = v.Shape is ZoneShape.Cone or ZoneShape.DonutSector ? (Math.Clamp(v.SectorWidth, 0f, 360f) * 0.5f).Degrees() : 180f.Degrees();
        return new(anchor, v.Shape, rMin, rMax, centerDir, halfWidth, v.RectLenFront, v.RectLenBack, v.RectHalfWidth);
    }

    // KeepIn: forbid everywhere OUTSIDE the region (inverted shape); KeepOut: forbid the region itself.
    public static ShapeDistance? ResolveZone(CoordinationValue v, BossModule module, WPos near)
    {
        if (ResolveZoneGeometry(v, module, near) is not { } g)
            return null;

        var keepIn = v.Option == CoordinationDirective.KeepIn;
        switch (g.Shape)
        {
            case ZoneShape.Circle:
                return keepIn ? new SDInvertedCircle(g.Anchor, g.RMax) : new SDCircle(g.Anchor, g.RMax);
            case ZoneShape.Donut:
                return keepIn ? new SDInvertedDonut(g.Anchor, g.RMin, g.RMax) : new SDDonut(g.Anchor, g.RMin, g.RMax);
            case ZoneShape.Rect:
                return keepIn
                    ? new SDInvertedRect(g.Anchor, g.CenterDir, g.RectLenFront, g.RectLenBack, g.RectHalfWidth)
                    : new SDRect(g.Anchor, g.CenterDir, g.RectLenFront, g.RectLenBack, g.RectHalfWidth);
            default: // Cone (RMin forced 0 by ResolveZoneGeometry), DonutSector
                return keepIn
                    ? new SDInvertedDonutSector(g.Anchor, g.RMin, g.RMax, g.CenterDir, g.HalfWidth)
                    : new SDDonutSector(g.Anchor, g.RMin, g.RMax, g.CenterDir, g.HalfWidth);
        }
    }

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

    private static WPos? ResolveBossFixed(CoordinationValue v, BossModule module)
    {
        var boss = module.PrimaryActor;
        return boss.IsDeadOrDestroyed ? null : boss.Position + new WDir(v.Offset1, v.Offset2);
    }

    private static WPos? ResolvePartyRole(CoordinationValue v, BossModule module)
    {
        if (v.RefParam is < 0 or >= (int)PartyRolesConfig.Assignment.Unassigned)
            return null;
        var actor = FindRoleActor(module, (PartyRolesConfig.Assignment)v.RefParam);
        return actor == null || actor.IsDeadOrDestroyed ? null : actor.Position + new WDir(v.Offset1, v.Offset2);
    }

    // party member currently holding a role; null if unassigned, absent (partial party) or invalid
    private static Actor? FindRoleActor(BossModule module, PartyRolesConfig.Assignment role)
    {
        if (role >= PartyRolesConfig.Assignment.Unassigned)
            return null;
        var spa = EffectiveAssignments.SlotsPerAssignmentPartial(module.Raid, module);
        if (spa.Length == 0)
            return null;
        var slot = spa[(int)role];
        return slot >= 0 ? module.Raid[slot] : null;
    }

    private static WPos? ResolveEnemyByOID(CoordinationValue v, BossModule module, WPos near)
    {
        Actor? best = null;
        var bestDistSq = float.MaxValue;
        var enemies = module.Enemies((uint)v.RefParam);
        for (var i = 0; i < enemies.Count; ++i)
        {
            var e = enemies[i];
            if (e.IsDeadOrDestroyed)
                continue;
            var distSq = (e.Position - near).LengthSq();
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = e;
            }
        }
        return best == null ? null : best.Position + new WDir(v.Offset1, v.Offset2);
    }
}
