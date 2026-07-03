using BossMod.Autorotation;

namespace BossMod.Coordination;

// maps a coordination plan's state-anchored entries onto the live encounter timeline;
// reuses PlanExecution's state-machine window mapping (instantiated with a null rotation plan,
// timings driven by the coordination plan's own phase durations)
public sealed class CoordinationPlanExecution
{
    public readonly BossModule Module;
    public readonly CoordinationPlan? Plan;
    private readonly PlanExecution _timeline;
    private readonly List<PlanExecution.EntryData>[] _movement = new List<PlanExecution.EntryData>[CoordinationPlan.NumRoles];
    private readonly List<PlanExecution.EntryData>[] _constraint = new List<PlanExecution.EntryData>[CoordinationPlan.NumRoles];

    public CoordinationPlanExecution(BossModule module, CoordinationPlan? plan)
    {
        Module = module;
        Plan = plan;
        _timeline = new(module, null, plan?.PhaseDurations);
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            _movement[i] = plan != null ? _timeline.BuildEntries(plan.Movement[i]) : [];
            _constraint[i] = plan != null ? _timeline.BuildEntries(plan.Constraint[i]) : [];
        }
    }

    // active movement directive for a role, plus seconds until its window ends (= arrival deadline);
    // overlapping entries resolve latest-start-wins, same as cooldown plan tracks
    public (CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role) => ActiveIn(_movement, role, static d => d.IsMovement());

    // active constraint directive for a role (KeepIn/KeepOut), plus seconds until its window ends
    public (CoordinationValue Value, float ExpireIn)? ActiveConstraint(PartyRolesConfig.Assignment role) => ActiveIn(_constraint, role, static d => d.IsConstraint());

    private (CoordinationValue Value, float ExpireIn)? ActiveIn(List<PlanExecution.EntryData>[] lanes, PartyRolesConfig.Assignment role, Func<CoordinationDirective, bool> laneFilter)
    {
        if (role >= PartyRolesConfig.Assignment.Unassigned)
            return null;

        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        var entry = _timeline.GetEntryAt(lanes[(int)role], t, s);
        return entry?.Value is CoordinationValue v && laneFilter(v.Option)
            ? (v, entry.WindowEnd - t)
            : null;
    }

    // preview accessors: evaluate the plan at an arbitrary virtual time, ignoring branch filtering
    // (the editor preview has no live branch context; latest-start-wins is preserved)
    public CoordinationValue? PreviewMovementAt(PartyRolesConfig.Assignment role, float t) => PreviewIn(_movement, role, t, static d => d.IsMovement());
    public CoordinationValue? PreviewConstraintAt(PartyRolesConfig.Assignment role, float t) => PreviewIn(_constraint, role, t, static d => d.IsConstraint());

    private static CoordinationValue? PreviewIn(List<PlanExecution.EntryData>[] lanes, PartyRolesConfig.Assignment role, float t, Func<CoordinationDirective, bool> laneFilter)
    {
        if (role >= PartyRolesConfig.Assignment.Unassigned)
            return null;

        PlanExecution.EntryData? best = null;
        foreach (var e in lanes[(int)role])
            if (t >= e.WindowStart && t <= e.WindowEnd && (best == null || e.WindowStart > best.WindowStart))
                best = e;
        return best?.Value is CoordinationValue v && laneFilter(v.Option) ? v : null;
    }
}
