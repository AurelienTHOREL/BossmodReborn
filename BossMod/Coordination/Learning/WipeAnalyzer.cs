using BossMod.Autorotation;

namespace BossMod.Coordination.Learning;

public enum AdjustmentKind { AddConstraint, AddMovement, RefineValue, DisableEntry }

public sealed record class PlanAdjustment(AdjustmentKind Kind, MechanicFingerprint Fingerprint,
    int Role, uint StateID, float TimeSinceActivation, float WindowLength, CoordinationValue Value);

public sealed record class AnalysisInput(Replay Replay, Replay.Encounter Encounter, CoordinationPlan? Plan,
    IReadOnlyDictionary<ulong, int> RoleByInstance, IReadOnlyDictionary<MechanicFingerprint, bool> ModuleCovered,
    IActionShapeProvider Shapes, WPos ArenaCenter, float ArenaRadius);

public sealed record class AnalysisResult(List<PlanAdjustment> Adjustments, List<string> Warnings, int MechanicsObserving);

// orchestrates the post-wipe learning pass: records every observed mechanic into the store, then
// derives plan adjustments from the refined store state (spec par.2.2/2.3). Mutates ONLY the store
// (observations + refinement bookkeeping); everything else is input.
public static class WipeAnalyzer
{
    public const float ReactionMarginSec = 1.5f; // spec par.2.3 initial constant
    public const int IneffectiveLimit = 2;       // spec par.2.3 effectiveness check

    public static AnalysisResult Analyze(AnalysisInput input, LearningStore store)
    {
        var deaths = DeathAnalysis.FindDeaths(input.Replay, input.Encounter, input.RoleByInstance);
        var observations = CastExtraction.Extract(input.Replay, input.Encounter, input.RoleByInstance, deaths, input.ArenaCenter);

        // 1) observations first: the gate and refinement below consult cross-pull store state
        foreach (var obs in observations)
        {
            var rec = store.GetOrAdd(obs.Fingerprint);
            rec.AddPull(obs.Sample);
            rec.PullsObserved++;
            if (obs.AnyDeath && rec.LearnedEntryId.Length > 0)
                rec.DeathsSinceEntry++;
        }

        // 2) adjustments from refined store state
        var adjustments = new List<PlanAdjustment>();
        var warnings = new List<string>();
        var observing = 0;
        foreach (var obs in observations.Where(o => o.AnyDeath).DistinctBy(o => o.Fingerprint))
            EmitForMechanic(input, store, obs, adjustments, warnings, ref observing);
        return new(adjustments, warnings, observing);
    }

    private static void EmitForMechanic(AnalysisInput input, LearningStore store, CastObservation obs,
        List<PlanAdjustment> adjustments, List<string> warnings, ref int observing)
    {
        var rec = store.GetOrAdd(obs.Fingerprint);
        if (rec.Suppressed)
            return;

        var deadRoles = DeadRolesWithoutHandAuthoredCover(input, obs, warnings);
        if (deadRoles.Count == 0)
            return;

        if (rec.LearnedEntryId.Length > 0)
        {
            EmitRefinement(input, rec, obs, deadRoles, adjustments, warnings, ref observing);
            return;
        }

        if (input.ModuleCovered.TryGetValue(obs.Fingerprint, out var covered) && covered)
        {
            warnings.Add($"module-covered mechanic {obs.Fingerprint} still killed roles [{string.Join(", ", deadRoles)}] - likely pathfinding or latency, not patching");
            return;
        }

        var frame = FrameElection.Elect(rec, AllowBossFrame(input, obs));
        var sheet = input.Shapes.GetShape(obs.Cast.ID);
        var zone = frame != LearnedFrame.None && sheet?.Targeted != true
            ? ShapeInference.Infer(sheet, obs.Sample, input.ArenaRadius)
            : null;
        if (zone == null || !HitRolesInsideZone(obs.Sample, zone))
        {
            ++observing; // ambiguous - keep gathering pulls, never patch on a failed gate
            return;
        }

        EmitInitialAdjustments(rec, obs, frame, zone, deadRoles, adjustments);
    }

    // R1: a dead role whose Movement/Constraint lane holds an active hand-authored entry covering
    // the death anchor gets a warning instead of a machine patch - never modify authored intent
    private static List<int> DeadRolesWithoutHandAuthoredCover(AnalysisInput input, CastObservation obs, List<string> warnings)
    {
        var uncovered = new List<int>();
        foreach (var r in obs.Sample.Roles)
        {
            if (!r.Died)
                continue;
            if (HasHandAuthoredDirective(input.Plan, r.Role, obs))
                warnings.Add($"role {r.Role} died to action {obs.Fingerprint.ActionID} in state {obs.Fingerprint.StateID:X8} despite a hand-authored directive - review the plan manually");
            else if (!uncovered.Contains(r.Role))
                uncovered.Add(r.Role);
        }
        return uncovered;
    }

    private static bool HasHandAuthoredDirective(CoordinationPlan? plan, int role, CastObservation obs)
    {
        if (plan == null || role < 0 || role >= CoordinationPlan.NumRoles)
            return false;
        var t = obs.Sample.ResolveStateTime;
        return LaneCovers(plan.Movement[role], obs.Fingerprint.StateID, t) || LaneCovers(plan.Constraint[role], obs.Fingerprint.StateID, t);
    }

    private static bool LaneCovers(List<Plan.Entry> lane, uint stateId, float t)
    {
        foreach (var e in lane)
        {
            if (e.Disabled || e.StateID != stateId)
                continue;
            if (e.Value is not CoordinationValue cv || cv.IsLearned || cv.Option == CoordinationDirective.Disabled)
                continue;
            if (t >= e.TimeSinceActivation && t <= e.TimeSinceActivation + e.WindowLength)
                return true;
        }
        return false;
    }

    private static void EmitInitialAdjustments(MechanicRecord rec, CastObservation obs, LearnedFrame frame,
        InferredZone zone, List<int> deadRoles, List<PlanAdjustment> adjustments)
    {
        // one learned id per mechanic record: every per-role entry emitted for this mechanic shares
        // it, so refinement/disable can address them all through the single record field
        var learnedId = Guid.NewGuid().ToString("N");
        rec.LearnedEntryId = learnedId;
        rec.DeathsSinceEntry = 0;
        var keepOut = MakeKeepOut(frame, rec, zone, learnedId);
        var (start, length) = Window(rec);
        foreach (var role in deadRoles)
        {
            adjustments.Add(new(AdjustmentKind.AddConstraint, obs.Fingerprint, role, obs.Fingerprint.StateID, start, length, keepOut));
            if (SurvivorMedian(rec, frame, role) is var (sx, sz) && !float.IsNaN(sx))
            {
                // one GoTo id per mechanic record, mirroring LearnedEntryId, so disable can retire it
                if (rec.LearnedGoToId.Length == 0)
                    rec.LearnedGoToId = Guid.NewGuid().ToString("N");
                adjustments.Add(new(AdjustmentKind.AddMovement, obs.Fingerprint, role, obs.Fingerprint.StateID, start, length, MakeGoTo(frame, sx, sz, rec.LearnedGoToId)));
            }
        }
    }

    private static void EmitRefinement(AnalysisInput input, MechanicRecord rec, CastObservation obs,
        List<int> deadRoles, List<PlanAdjustment> adjustments, List<string> warnings, ref int observing)
    {
        rec.IneffectiveRefinements++;
        var (start, length) = Window(rec);
        var existing = FindLearnedValue(input.Plan, rec.LearnedEntryId);

        if (rec.IneffectiveRefinements >= IneffectiveLimit)
        {
            rec.Suppressed = true;
            warnings.Add($"learned entry for mechanic {obs.Fingerprint} stayed ineffective after {rec.IneffectiveRefinements} refinement cycles - disabling it and suppressing further learning");
            // Role is informational only here - the applier locates entries by LearnedId
            var marker = existing ?? new CoordinationValue { Option = CoordinationDirective.KeepOut, LearnedId = rec.LearnedEntryId };
            adjustments.Add(new(AdjustmentKind.DisableEntry, obs.Fingerprint, deadRoles[0], obs.Fingerprint.StateID, start, length, marker));
            if (rec.LearnedGoToId.Length > 0)
                adjustments.Add(new(AdjustmentKind.DisableEntry, obs.Fingerprint, deadRoles[0], obs.Fingerprint.StateID, start, length,
                    new CoordinationValue { Option = CoordinationDirective.GoTo, LearnedId = rec.LearnedGoToId }));
            return;
        }

        var sheet = input.Shapes.GetShape(obs.Cast.ID);
        if (sheet?.Targeted == true)
        {
            ++observing; // same guard as the initial gate - target-anchored AOEs are never patched
            return;
        }

        var frame = FrameElection.Elect(rec, AllowBossFrame(input, obs));
        if (frame == LearnedFrame.None)
        {
            ++observing; // unstable geometry - never refine on it, even with an existing entry
            return;
        }

        var zone = ShapeInference.Infer(sheet, obs.Sample, input.ArenaRadius);
        if (existing == null && zone == null)
        {
            ++observing; // no geometry to build from - a zero-radius fallback would be an unbounded keep-out
            return;
        }

        var baseVal = existing ?? MakeKeepOut(frame, rec, zone!, rec.LearnedEntryId);
        var boss = frame == LearnedFrame.Boss;
        var refined = baseVal with // fresh instance - learned values are never mutated in place
        {
            Ref = boss ? PositionRef.Boss : PositionRef.ArenaCenter,
            Offset1 = boss ? Median(rec, p => p.BossFrameX) : Median(rec, p => p.ArenaX),
            Offset2 = boss ? Median(rec, p => p.BossFrameZ) : Median(rec, p => p.ArenaZ),
            RangeMax = RefinedRange(rec, frame, MathF.Max(baseVal.RangeMax, zone?.RangeMax ?? 0f), input.ArenaRadius),
            LearnedId = rec.LearnedEntryId,
        };
        foreach (var role in deadRoles)
            adjustments.Add(new(AdjustmentKind.RefineValue, obs.Fingerprint, role, obs.Fingerprint.StateID, start, length, refined));
    }

    // refined keep-out radius: bracket over the record's cumulative pulls, impact-relative (mirrors
    // ShapeInference.FromHitGeometry): hit samples bound the radius from below, unhit samples from
    // above; can shrink as well as grow, always inside the arena-area cap
    private static float RefinedRange(MechanicRecord rec, LearnedFrame frame, float current, float arenaRadius)
    {
        var boss = frame == LearnedFrame.Boss;
        var inner = float.MinValue;
        var outer = float.MaxValue;
        var anyHit = false;
        var anyUnhit = false;
        foreach (var p in rec.Pulls)
        {
            foreach (var r in p.Roles)
            {
                var dx = boss ? r.BossX - p.BossFrameX : r.ArenaX - p.ArenaX;
                var dz = boss ? r.BossZ - p.BossFrameZ : r.ArenaZ - p.ArenaZ;
                var d = MathF.Sqrt(dx * dx + dz * dz);
                if (r.Hit)
                {
                    anyHit = true;
                    inner = MathF.Max(inner, d);
                }
                else
                {
                    anyUnhit = true;
                    outer = MathF.Min(outer, d);
                }
            }
        }
        var cap = MathF.Sqrt(ShapeInference.MaxAreaFraction) * arenaRadius;
        var radius = anyHit && anyUnhit && outer > inner ? MathF.Min(inner + ShapeInference.Padding, outer) : current;
        return MathF.Min(cap, radius);
    }

    // the record's caster-relative frame only maps to PositionRef.Boss when the caster IS the
    // encounter's primary actor; add/helper casts would resolve against the wrong actor
    private static bool AllowBossFrame(AnalysisInput input, CastObservation obs)
        => obs.Fingerprint.SourceOID == input.Encounter.OID;

    // gate helper: every player the resolve actually hit must fall inside the inferred zone,
    // measured against the impact point (mirrors ShapeInference.Dist, which is impact-relative too)
    private static bool HitRolesInsideZone(PullSample s, InferredZone zone)
    {
        var reach = zone.Shape == ZoneShape.Rect
            ? MathF.Sqrt(zone.RectLenFront * zone.RectLenFront + zone.RectHalfWidth * zone.RectHalfWidth)
            : zone.RangeMax;
        foreach (var r in s.Roles)
        {
            if (!r.Hit)
                continue;
            var dx = r.ArenaX - s.ArenaX;
            var dz = r.ArenaZ - s.ArenaZ;
            if (dx * dx + dz * dz > reach * reach)
                return false;
        }
        return true;
    }

    // window [min cast start - reaction margin, max resolve] over the record's timing stats
    private static (float Start, float Length) Window(MechanicRecord rec)
    {
        var start = MathF.Max(0f, rec.Pulls.Min(p => p.CastStateTime) - ReactionMarginSec);
        var end = rec.Pulls.Max(p => p.ResolveStateTime);
        return (start, MathF.Max(0f, end - start));
    }

    private static CoordinationValue MakeKeepOut(LearnedFrame frame, MechanicRecord rec, InferredZone zone, string learnedId) => new()
    {
        Option = CoordinationDirective.KeepOut,
        Ref = frame == LearnedFrame.Boss ? PositionRef.Boss : PositionRef.ArenaCenter,
        Offset1 = frame == LearnedFrame.Boss ? Median(rec, p => p.BossFrameX) : Median(rec, p => p.ArenaX),
        Offset2 = frame == LearnedFrame.Boss ? Median(rec, p => p.BossFrameZ) : Median(rec, p => p.ArenaZ),
        Shape = zone.Shape,
        RangeMax = zone.RangeMax,
        SectorWidth = zone.SectorWidthDeg,
        RectLenFront = zone.RectLenFront,
        RectHalfWidth = zone.RectHalfWidth,
        LearnedId = learnedId,
        Comment = "learned",
    };

    private static CoordinationValue MakeGoTo(LearnedFrame frame, float x, float z, string learnedId) => new()
    {
        Option = CoordinationDirective.GoTo,
        Ref = frame == LearnedFrame.Boss ? PositionRef.Boss : PositionRef.ArenaCenter,
        Offset1 = x,
        Offset2 = z,
        Hard = false,
        LearnedId = learnedId,
        Comment = "learned",
    };

    private static CoordinationValue? FindLearnedValue(CoordinationPlan? plan, string learnedId)
    {
        if (plan == null || learnedId.Length == 0)
            return null;
        for (var role = 0; role < CoordinationPlan.NumRoles; ++role)
        {
            foreach (var lane in new[] { plan.Constraint[role], plan.Movement[role] })
            {
                foreach (var e in lane)
                {
                    if (e.Value is CoordinationValue cv && cv.LearnedId == learnedId)
                        return cv;
                }
            }
        }
        return null;
    }

    // GoTo destination: median position of this role across PREVIOUS pulls where it stood clear of
    // the mechanic (unhit and alive); the current pull is rec.Pulls' last element
    private static (float X, float Z) SurvivorMedian(MechanicRecord rec, LearnedFrame frame, int role)
    {
        var boss = frame == LearnedFrame.Boss;
        var xs = new List<float>();
        var zs = new List<float>();
        for (var i = 0; i < rec.Pulls.Count - 1; ++i)
        {
            foreach (var r in rec.Pulls[i].Roles)
            {
                if (r.Role != role || r.Hit || r.Died)
                    continue;
                xs.Add(boss ? r.BossX : r.ArenaX);
                zs.Add(boss ? r.BossZ : r.ArenaZ);
            }
        }
        return xs.Count > 0 ? (Median(xs), Median(zs)) : (float.NaN, float.NaN);
    }

    private static float Median(MechanicRecord rec, Func<PullSample, float> sel) => Median(rec.Pulls.Select(sel).ToList());

    private static float Median(List<float> values)
    {
        if (values.Count == 0)
            return 0f;
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : 0.5f * (values[mid - 1] + values[mid]);
    }
}
