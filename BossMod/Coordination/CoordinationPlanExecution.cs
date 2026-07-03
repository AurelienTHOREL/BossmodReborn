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

    public CoordinationPlanExecution(BossModule module, CoordinationPlan? plan)
    {
        Module = module;
        Plan = plan;
        _timeline = new(module, null, plan?.PhaseDurations);
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
            _movement[i] = plan != null ? _timeline.BuildEntries(plan.Movement[i]) : [];
    }

    // active movement directive for a role, plus seconds until its window ends (= arrival deadline);
    // overlapping entries resolve latest-start-wins, same as cooldown plan tracks
    public (CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role)
    {
        if (role >= PartyRolesConfig.Assignment.Unassigned)
            return null;

        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        var entry = _timeline.GetEntryAt(_movement[(int)role], t, s);
        return entry?.Value is CoordinationValue v && v.Option != CoordinationDirective.Disabled
            ? (v, entry.WindowEnd - t)
            : null;
    }
}
