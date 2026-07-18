using BossMod.Assignments;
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
    private readonly List<PlanExecution.EntryData> _utility;
    private readonly List<PlanExecution.EntryData> _boss;
    private readonly List<PlanExecution.EntryData> _remap;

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
        _utility = plan != null ? _timeline.BuildEntries(plan.Utility) : [];
        _boss = plan != null ? _timeline.BuildEntries(plan.BossLane) : [];
        _remap = plan != null ? _timeline.BuildEntries(plan.RoleRemap) : [];
    }

    // active movement directive for a role, plus seconds until its window ends (= arrival deadline);
    // see Select for how overlapping/conditioned entries resolve
    public (CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role)
        => role < PartyRolesConfig.Assignment.Unassigned ? ActiveIn(_movement[(int)role], static d => d.IsMovement(), role) : null;

    // active constraint directive for a role (KeepIn/KeepOut), plus seconds until its window ends
    public (CoordinationValue Value, float ExpireIn)? ActiveConstraint(PartyRolesConfig.Assignment role)
        => role < PartyRolesConfig.Assignment.Unassigned ? ActiveIn(_constraint[(int)role], static d => d.IsConstraint(), role) : null;

    // active utility directive (DiveEnd) from the shared party-wide lane, plus seconds until its
    // window ends; conditions evaluate against the querying client's own role, so a status-gated
    // entry can still apply to only part of the party
    public (CoordinationValue Value, float ExpireIn)? ActiveUtility(PartyRolesConfig.Assignment role)
        => role < PartyRolesConfig.Assignment.Unassigned ? ActiveIn(_utility, static d => d.IsUtility(), role) : null;

    // active boss directive (HoldAt), plus seconds until its window ends; "self" for conditions = the assigned MT
    public (CoordinationValue Value, float ExpireIn)? ActiveBoss() => ActiveIn(_boss, static d => d.IsBoss(), PartyRolesConfig.Assignment.MT);

    // active role remap this instant. Windows are HALF-OPEN [start, end) - unlike
    // EntryData.IsActive's end-inclusive check - so adjacent windows never both apply at the
    // boundary instant. At most one remap should be active (validator enforces); if invalid
    // data slips through, the earliest window start wins deterministically on every client.
    public RolePermutation ActiveRemap()
    {
        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        PlanExecution.EntryData? best = null;
        foreach (var e in _remap)
        {
            if (t >= e.WindowStart && t < e.WindowEnd && e.IntersectBranchRange(s.BranchID, s.NumBranches) && e.Value is RoleRemapValue)
            {
                if (best == null || e.WindowStart < best.WindowStart)
                    best = e;
            }
        }
        return best?.Value is RoleRemapValue rv ? rv.Map : RolePermutation.Identity;
    }

    private (CoordinationValue Value, float ExpireIn)? ActiveIn(List<PlanExecution.EntryData> lane, Func<CoordinationDirective, bool> laneFilter, PartyRolesConfig.Assignment role)
    {
        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        var entry = Select(lane, e => e.IsActive(t, s), laneFilter, role);
        return entry?.Value is CoordinationValue v ? (v, entry.WindowEnd - t) : null;
    }

    // preview accessors: evaluate the plan at an arbitrary virtual time, ignoring branch filtering
    // (the editor preview has no live branch context). Conditions are evaluated best-effort against
    // the module's CURRENT world state - exact in replays, approximate while authoring out of combat.
    // These ignore the remap lane - role labels shown while scrubbing reflect the live-time
    // effective role (ActiveRemap()), not what the remap lane would produce at the scrubbed time.
    public CoordinationValue? PreviewMovementAt(PartyRolesConfig.Assignment role, float t)
        => role < PartyRolesConfig.Assignment.Unassigned ? PreviewIn(_movement[(int)role], t, static d => d.IsMovement(), role) : null;
    public CoordinationValue? PreviewConstraintAt(PartyRolesConfig.Assignment role, float t)
        => role < PartyRolesConfig.Assignment.Unassigned ? PreviewIn(_constraint[(int)role], t, static d => d.IsConstraint(), role) : null;
    public CoordinationValue? PreviewBossAt(float t) => PreviewIn(_boss, t, static d => d.IsBoss(), PartyRolesConfig.Assignment.MT);

    private CoordinationValue? PreviewIn(List<PlanExecution.EntryData> lane, float t, Func<CoordinationDirective, bool> laneFilter, PartyRolesConfig.Assignment role)
        => Select(lane, e => t >= e.WindowStart && t <= e.WindowEnd, laneFilter, role)?.Value as CoordinationValue;

    // entry selection among active candidates: entries whose condition evaluates false are inert;
    // conditioned entries are considered before unconditioned ones, so an unconditioned entry
    // overlapping a conditioned one acts as the "else" branch; latest window start wins within a group
    private PlanExecution.EntryData? Select(List<PlanExecution.EntryData> lane, Func<PlanExecution.EntryData, bool> isActive, Func<CoordinationDirective, bool> laneFilter, PartyRolesConfig.Assignment role)
    {
        PlanExecution.EntryData? best = null;
        var bestConditioned = false;
        foreach (var e in lane)
        {
            if (!isActive(e) || e.Value is not CoordinationValue v || !laneFilter(v.Option))
                continue;
            var conditioned = v.Condition != CoordinationCondition.None;
            if (conditioned && !CoordinationResolve.EvaluateCondition(v, Module, role))
                continue;
            if (best == null || conditioned && !bestConditioned || conditioned == bestConditioned && e.WindowStart > best.WindowStart)
            {
                best = e;
                bestConditioned = conditioned;
            }
        }
        return best;
    }
}
