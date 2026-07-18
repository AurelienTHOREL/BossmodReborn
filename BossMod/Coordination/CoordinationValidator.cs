using BossMod.Autorotation;

namespace BossMod.Coordination;

// authoring/pre-pull sanity checks (spec par.9 basics); pass ws == null to skip live-state checks
public static class CoordinationValidator
{
    public static List<string> Validate(CoordinationPlan plan, WorldState? ws)
    {
        List<string> res = [];
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            ValidateLane(res, role, "movement", plan.Movement[i], ws);
            ValidateLane(res, role, "constraint", plan.Constraint[i], ws);
        }
        ValidateBossLane(res, plan.BossLane, ws);
        ValidateUtilityLane(res, plan.Utility);
        ValidateRemapLane(res, plan.RoleRemap);
        ValidateCrossLaneConflicts(res, plan);
        return res;
    }

    // an enabled MT/OT movement entry overlapping an enabled boss HoldAt window means both tank
    // clients can end up acting tank while the pathfinder gets contradictory hard goals
    private static void ValidateCrossLaneConflicts(List<string> res, CoordinationPlan plan)
    {
        foreach (var role in new[] { PartyRolesConfig.Assignment.MT, PartyRolesConfig.Assignment.OT })
        {
            var movement = plan.Movement[(int)role];
            for (var i = 0; i < movement.Count; ++i)
            {
                var m = movement[i];
                if (m.Disabled || m.Value is not CoordinationValue mv || mv.Option == CoordinationDirective.Disabled)
                    continue;

                for (var j = 0; j < plan.BossLane.Count; ++j)
                {
                    var b = plan.BossLane[j];
                    if (b.Disabled || b.Value is not CoordinationValue bv || bv.Option == CoordinationDirective.Disabled)
                        continue;

                    if (Overlaps(m, b))
                    {
                        res.Add($"{role} movement overlaps a boss HoldAt window - the acting tank cannot satisfy both");
                        break;
                    }
                }
            }
        }
    }

    private static void ValidateLane(List<string> res, PartyRolesConfig.Assignment role, string laneName, List<Plan.Entry> lane, WorldState? ws)
    {
        for (var i = 0; i < lane.Count; ++i)
        {
            var e = lane[i];
            if (e.Disabled || e.Value is not CoordinationValue v || v.Option == CoordinationDirective.Disabled)
                continue;

            switch (v.Ref)
            {
                case PositionRef.Waymark:
                    if (v.RefParam is < 0 or >= (int)Waymark.Count)
                        res.Add($"{role} {laneName}: entry references invalid waymark index {v.RefParam}");
                    else if (ws != null && ws.Waymarks[(Waymark)v.RefParam] == null)
                        res.Add($"{role} {laneName}: waymark {(Waymark)v.RefParam} is not placed");
                    break;
                case PositionRef.PartyRole:
                    if (v.RefParam is < 0 or >= (int)PartyRolesConfig.Assignment.Unassigned)
                        res.Add($"{role} {laneName}: entry references invalid anchor role {v.RefParam}");
                    else if ((PartyRolesConfig.Assignment)v.RefParam == role)
                        res.Add($"{role} {laneName}: entry anchors on its own role");
                    break;
                case PositionRef.EnemyByOID:
                    if (v.RefParam <= 0)
                        res.Add($"{role} {laneName}: entry has no enemy OID set");
                    break;
            }

            if (v.Option.IsMovement() && v.Hard && v.Radius < Assignments.AssignmentHintBridge.MinHardRadiusFallback)
                res.Add($"{role} {laneName}: hard entry radius {v.Radius:f2} is below the pathfinder grid ({Assignments.AssignmentHintBridge.MinHardRadiusFallback:f1}) and will be floored");

            if (v.Option.IsConstraint())
            {
                // outer <= inner is NOT an empty zone: resolve falls back to the unbounded outer (DefaultZoneOuter)
                if (v.Shape is ZoneShape.Donut or ZoneShape.DonutSector && v.RangeMax <= v.RangeMin)
                    res.Add($"{role} {laneName}: outer {v.RangeMax:f1} <= inner {v.RangeMin:f1} - outer falls back to unbounded ({CoordinationResolve.DefaultZoneOuter:f0})");
                else if (v.Option == CoordinationDirective.KeepOut && v.Shape is ZoneShape.Circle or ZoneShape.Cone or ZoneShape.DonutSector && v.RangeMax <= 0)
                    res.Add($"{role} {laneName}: unbounded keep-out forbids a huge area (set the radius)");
                if (v.Shape is ZoneShape.Cone or ZoneShape.DonutSector && v.SectorWidth is <= 0 or > 360)
                    res.Add($"{role} {laneName}: sector width {v.SectorWidth:f0} outside (0, 360]");
                if (v.Shape == ZoneShape.Rect && (v.RectLenFront + v.RectLenBack <= 0 || v.RectHalfWidth <= 0))
                    res.Add($"{role} {laneName}: empty rect zone (lengths {v.RectLenFront:f1}+{v.RectLenBack:f1}, half-width {v.RectHalfWidth:f1})");
            }

            if (v.Condition != CoordinationCondition.None && v.CondStatus == 0)
                res.Add($"{role} {laneName}: conditioned entry has no status id set");

            // overlap is the intended way to author if/else branches, so only warn when both
            // overlapping entries are unconditioned - there the ambiguity is likely accidental
            for (var j = i + 1; j < lane.Count; ++j)
                if (!lane[j].Disabled && Overlaps(e, lane[j])
                    && v.Condition == CoordinationCondition.None
                    && lane[j].Value is CoordinationValue v2 && v2.Condition == CoordinationCondition.None)
                {
                    res.Add($"{role} {laneName}: overlapping unconditioned entries (latest-start-wins applies)");
                    break;
                }
        }
    }

    private static void ValidateBossLane(List<string> res, List<Plan.Entry> lane, WorldState? ws)
    {
        for (var i = 0; i < lane.Count; ++i)
        {
            var e = lane[i];
            if (e.Disabled || e.Value is not CoordinationValue v || v.Option == CoordinationDirective.Disabled)
                continue;

            switch (v.Ref)
            {
                case PositionRef.Boss:
                case PositionRef.BossFixed:
                    res.Add("Boss lane: destination anchored on the boss itself - the drag target moves with the boss and never converges");
                    break;
                case PositionRef.PartyRole:
                    res.Add("Boss lane: destination anchored on a moving player - prefer a fixed reference");
                    break;
                case PositionRef.Waymark:
                    if (v.RefParam is < 0 or >= (int)Waymark.Count)
                        res.Add($"Boss lane: entry references invalid waymark index {v.RefParam}");
                    else if (ws != null && ws.Waymarks[(Waymark)v.RefParam] == null)
                        res.Add($"Boss lane: waymark {(Waymark)v.RefParam} is not placed");
                    break;
                case PositionRef.EnemyByOID:
                    if (v.RefParam <= 0)
                        res.Add("Boss lane: entry has no enemy OID set");
                    break;
            }

            if (v.Radius < 1f)
                res.Add("Boss lane: position tolerance below 1 makes the tank jitter between drag and hold (runtime clamps to 1)");

            if (v.Condition != CoordinationCondition.None && v.CondStatus == 0)
                res.Add("Boss lane: conditioned entry has no status id set");

            for (var j = i + 1; j < lane.Count; ++j)
                if (!lane[j].Disabled && Overlaps(e, lane[j])
                    && v.Condition == CoordinationCondition.None
                    && lane[j].Value is CoordinationValue v2 && v2.Condition == CoordinationCondition.None)
                {
                    res.Add("Boss lane: overlapping unconditioned entries (latest-start-wins applies)");
                    break;
                }
        }
    }

    // shared party-wide DiveEnd lane: no position/zone to validate, only the condition gate,
    // overlap ambiguity and the runtime config switch
    private static void ValidateUtilityLane(List<string> res, List<Plan.Entry> lane)
    {
        var anyEnabled = false;
        for (var i = 0; i < lane.Count; ++i)
        {
            var e = lane[i];
            if (e.Disabled || e.Value is not CoordinationValue v || v.Option == CoordinationDirective.Disabled)
                continue;
            anyEnabled = true;

            if (v.Condition != CoordinationCondition.None && v.CondStatus == 0)
                res.Add("Invuln lane: conditioned entry has no status id set");

            for (var j = i + 1; j < lane.Count; ++j)
                if (!lane[j].Disabled && Overlaps(e, lane[j])
                    && v.Condition == CoordinationCondition.None
                    && lane[j].Value is CoordinationValue v2 && v2.Condition == CoordinationCondition.None)
                {
                    res.Add("Invuln lane: overlapping unconditioned entries (latest-start-wins applies)");
                    break;
                }
        }

        if (anyEnabled && !Service.Config.Get<CoordinationConfig>().EnableDiveEnd)
            res.Add("Plan has DiveEnd entries, but the DiveEnd invuln lane is disabled in the coordination config");
    }

    // remap windows are half-open and at most one may be active: overlap is an ERROR (resolution
    // falls back to earliest-start deterministically, but the author must fix the plan)
    private static void ValidateRemapLane(List<string> res, List<Plan.Entry> lane)
    {
        var count = lane.Count;
        for (var i = 0; i < count; ++i)
        {
            var a = lane[i];
            if (a.Disabled || a.Value is not RoleRemapValue va)
                continue;
            if (va.Map.IsIdentity)
                res.Add("Role remap entry is an identity map - it does nothing");
            if (a.WindowLength <= 0)
                res.Add("Role remap entry has a non-positive window - it can never fire");
            for (var j = i + 1; j < count; ++j)
            {
                var b = lane[j];
                if (b.Disabled || b.Value is not RoleRemapValue)
                    continue;
                if (Overlaps(a, b))
                    res.Add("ERROR: overlapping role remap windows - at most one remap may be active at a time");
            }
        }
    }

    // conservative same-state overlap check; entries on different states are not compared
    // (their absolute windows depend on phase timings the validator does not model)
    private static bool Overlaps(in Plan.Entry a, in Plan.Entry b)
        => a.StateID == b.StateID
        && a.TimeSinceActivation < b.TimeSinceActivation + b.WindowLength
        && b.TimeSinceActivation < a.TimeSinceActivation + a.WindowLength;
}
