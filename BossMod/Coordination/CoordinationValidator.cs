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
            foreach (var e in plan.Movement[i])
            {
                if (e.Disabled || e.Value is not CoordinationValue v || v.Option == CoordinationDirective.Disabled)
                    continue;

                if (v.Ref == PositionRef.Waymark)
                {
                    if (v.RefParam is < 0 or >= (int)Waymark.Count)
                        res.Add($"{role}: entry references invalid waymark index {v.RefParam}");
                    else if (ws != null && ws.Waymarks[(Waymark)v.RefParam] == null)
                        res.Add($"{role}: waymark {(Waymark)v.RefParam} is not placed");
                }

                if (v.Hard && v.Radius <= 0)
                    res.Add($"{role}: hard entry with non-positive acceptance radius");
            }
        }
        return res;
    }
}
