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
        return res;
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

            if (v.Option.IsMovement() && v.Hard && v.Radius <= 0)
                res.Add($"{role} {laneName}: hard entry with non-positive acceptance radius");

            if (v.Option.IsConstraint())
            {
                if (v.RangeMax > 0 && v.RangeMax <= v.RangeMin)
                    res.Add($"{role} {laneName}: empty zone (range max {v.RangeMax:f1} <= range min {v.RangeMin:f1})");
                if (v.SectorWidth is < 0 or > 360)
                    res.Add($"{role} {laneName}: sector width {v.SectorWidth:f0} outside [0, 360]");
                if (v.Option == CoordinationDirective.KeepOut && v.RangeMax <= 0)
                    res.Add($"{role} {laneName}: keep-out without range max forbids a huge area (set range max)");
            }

            for (var j = i + 1; j < lane.Count; ++j)
                if (!lane[j].Disabled && Overlaps(e, lane[j]))
                {
                    res.Add($"{role} {laneName}: overlapping enabled entries (latest-start-wins applies)");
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
            }

            if (v.Radius < 1f)
                res.Add("Boss lane: position tolerance below 1 makes the tank jitter between drag and hold (runtime clamps to 1)");

            for (var j = i + 1; j < lane.Count; ++j)
                if (!lane[j].Disabled && Overlaps(e, lane[j]))
                {
                    res.Add("Boss lane: overlapping enabled entries (latest-start-wins applies)");
                    break;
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
