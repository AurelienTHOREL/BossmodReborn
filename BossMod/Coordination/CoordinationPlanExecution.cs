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
    private readonly List<PlanExecution.EntryData> _boss;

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
        _boss = plan != null ? _timeline.BuildEntries(plan.BossLane) : [];
    }

    // active movement directive for a role, plus seconds until its window ends (= arrival deadline);
    // overlapping entries resolve latest-start-wins, same as cooldown plan tracks
    public (CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role)
        => role < PartyRolesConfig.Assignment.Unassigned ? ActiveIn(_movement[(int)role], static d => d.IsMovement()) : null;

    // active constraint directive for a role (KeepIn/KeepOut), plus seconds until its window ends
    public (CoordinationValue Value, float ExpireIn)? ActiveConstraint(PartyRolesConfig.Assignment role)
        => role < PartyRolesConfig.Assignment.Unassigned ? ActiveIn(_constraint[(int)role], static d => d.IsConstraint()) : null;

    // active boss directive (HoldAt), plus seconds until its window ends
    public (CoordinationValue Value, float ExpireIn)? ActiveBoss() => ActiveIn(_boss, static d => d.IsBoss());

    private (CoordinationValue Value, float ExpireIn)? ActiveIn(List<PlanExecution.EntryData> lane, Func<CoordinationDirective, bool> laneFilter)
    {
        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        var entry = _timeline.GetEntryAt(lane, t, s);
        return entry?.Value is CoordinationValue v && laneFilter(v.Option)
            ? (v, entry.WindowEnd - t)
            : null;
    }

    // preview accessors: evaluate the plan at an arbitrary virtual time, ignoring branch filtering
    // (the editor preview has no live branch context; latest-start-wins is preserved)
    public CoordinationValue? PreviewMovementAt(PartyRolesConfig.Assignment role, float t)
        => role < PartyRolesConfig.Assignment.Unassigned ? PreviewIn(_movement[(int)role], t, static d => d.IsMovement()) : null;
    public CoordinationValue? PreviewConstraintAt(PartyRolesConfig.Assignment role, float t)
        => role < PartyRolesConfig.Assignment.Unassigned ? PreviewIn(_constraint[(int)role], t, static d => d.IsConstraint()) : null;
    public CoordinationValue? PreviewBossAt(float t) => PreviewIn(_boss, t, static d => d.IsBoss());

    private static CoordinationValue? PreviewIn(List<PlanExecution.EntryData> lane, float t, Func<CoordinationDirective, bool> laneFilter)
    {
        PlanExecution.EntryData? best = null;
        foreach (var e in lane)
            if (t >= e.WindowStart && t <= e.WindowEnd && (best == null || e.WindowStart > best.WindowStart))
                best = e;
        return best?.Value is CoordinationValue v && laneFilter(v.Option) ? v : null;
    }
}
