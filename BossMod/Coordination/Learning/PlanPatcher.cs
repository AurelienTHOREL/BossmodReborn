using BossMod.Autorotation;

namespace BossMod.Coordination.Learning;

// applies WipeAnalyzer's PlanAdjustments to a plan without ever mutating hand-authored state
// (spec 2026-07-17-coordination-learning-design.md par.2.4). The result is always a deep clone;
// nothing in the returned plan shares a CoordinationValue instance with the input.
public static class PlanPatcher
{
    // returns a patched deep clone, or null when nothing applied; never mutates 'plan'.
    // rejected collects human-readable reasons for dropped adjustments.
    public static CoordinationPlan? Apply(CoordinationPlan plan, IReadOnlyList<PlanAdjustment> adjustments,
        WorldState? ws, List<string> rejected)
    {
        var patched = DeepClone(plan);
        var applied = 0;
        foreach (var adj in adjustments)
        {
            var ok = adj.Kind switch
            {
                AdjustmentKind.AddConstraint or AdjustmentKind.AddMovement => TryInsert(patched, adj, rejected),
                AdjustmentKind.RefineValue => TryReplace(patched, adj, disable: false, rejected),
                AdjustmentKind.DisableEntry => TryReplace(patched, adj, disable: true, rejected),
                _ => false,
            };
            if (ok)
                ++applied;
        }
        if (applied == 0)
            return null;

        var baseWarnings = CoordinationValidator.Validate(plan, ws);
        // set diff: .Except collapses duplicate warning texts, so a patch adding a SECOND instance
        // of an already-present warning passes the gate (multiset diff deferred until needed)
        var newWarnings = CoordinationValidator.Validate(patched, ws).Except(baseWarnings).ToList();
        if (newWarnings.Count > 0)
        {
            rejected.AddRange(newWarnings.Select(w => $"validation: {w}"));
            return null;
        }
        return patched;
    }

    // clone with fresh CoordinationValue instances everywhere: Plan.Entry is a record struct whose
    // Value is a shared class reference, so MakeClone() alone is NOT enough (spec par.2.4)
    private static CoordinationPlan DeepClone(CoordinationPlan plan)
    {
        var res = plan.MakeClone();
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            CloneLane(res.Movement[i]);
            CloneLane(res.Constraint[i]);
        }
        CloneLane(res.Utility);
        CloneLane(res.BossLane);
        return res;
    }

    private static void CloneLane(List<Plan.Entry> lane)
    {
        for (var i = 0; i < lane.Count; ++i)
            lane[i] = lane[i] with { Value = (CoordinationValue)lane[i].Value with { } };
    }

    // gap-fill: refuse when a NON-learned (hand-authored) entry overlaps the adjustment's window in
    // the same StateID+lane+role; a learned entry sharing the adjustment's LearnedId is replaced
    // in place instead of duplicated (repeated analysis passes reusing the same id).
    private static bool TryInsert(CoordinationPlan patched, PlanAdjustment adj, List<string> rejected)
    {
        var lane = adj.Kind == AdjustmentKind.AddMovement ? patched.Movement[adj.Role] : patched.Constraint[adj.Role];
        for (var i = 0; i < lane.Count; ++i)
        {
            var e = lane[i];
            if (e.StateID != adj.StateID || e.Value is not CoordinationValue v)
                continue;

            if (!v.IsLearned)
            {
                if (Overlaps(e, adj))
                {
                    rejected.Add($"role {adj.Role} {LaneName(adj.Kind)} lane: gap-fill for {adj.Fingerprint} " +
                        $"at state {adj.StateID:X8} overlaps a hand-authored entry - skipped");
                    return false;
                }
            }
            else if (v.LearnedId.Length > 0 && v.LearnedId == adj.Value.LearnedId)
            {
                lane[i] = e with { Value = adj.Value, TimeSinceActivation = adj.TimeSinceActivation, WindowLength = adj.WindowLength };
                return true;
            }
        }

        lane.Add(new(adj.Value) { StateID = adj.StateID, TimeSinceActivation = adj.TimeSinceActivation, WindowLength = adj.WindowLength });
        return true;
    }

    // RefineValue/DisableEntry target EVERY entry whose Value.LearnedId matches, across both
    // Movement and Constraint lanes for all roles: Task 11 mints one LearnedId per mechanic shared
    // by N per-role entries and emits a single DisableEntry per id, relying on the patcher to
    // retire every copy. Unknown LearnedId (zero matches plan-wide) -> dropped with reason.
    private static bool TryReplace(CoordinationPlan patched, PlanAdjustment adj, bool disable, List<string> rejected)
    {
        var replaced = 0;
        for (var role = 0; role < CoordinationPlan.NumRoles; ++role)
        {
            replaced += ReplaceInLane(patched.Movement[role], adj, disable);
            replaced += ReplaceInLane(patched.Constraint[role], adj, disable);
        }
        if (replaced == 0)
            rejected.Add($"{(disable ? "disable" : "refine")} for {adj.Fingerprint}: no entry found with learned id '{adj.Value.LearnedId}'");
        return replaced > 0;
    }

    private static int ReplaceInLane(List<Plan.Entry> lane, PlanAdjustment adj, bool disable)
    {
        var replaced = 0;
        for (var i = 0; i < lane.Count; ++i)
        {
            if (lane[i].Value is CoordinationValue v && v.LearnedId.Length > 0 && v.LearnedId == adj.Value.LearnedId)
            {
                // a refine (disable: false) must not silently re-enable an entry the user manually
                // disabled; a disable adjustment still disables regardless of prior state
                lane[i] = lane[i] with { Value = adj.Value, Disabled = disable || lane[i].Disabled };
                ++replaced;
            }
        }
        return replaced;
    }

    private static string LaneName(AdjustmentKind kind) => kind == AdjustmentKind.AddMovement ? "movement" : "constraint";

    // same-StateID interval overlap check against [TimeSinceActivation, +WindowLength]; caller
    // already filtered by StateID equality, mirroring CoordinationValidator.Overlaps
    private static bool Overlaps(in Plan.Entry e, PlanAdjustment adj)
        => e.TimeSinceActivation < adj.TimeSinceActivation + adj.WindowLength
        && adj.TimeSinceActivation < e.TimeSinceActivation + e.WindowLength;
}
