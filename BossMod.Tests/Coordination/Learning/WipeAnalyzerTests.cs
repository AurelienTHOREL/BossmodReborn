using System.Collections.Generic;
using System.Linq;
using BossMod.Autorotation;
using BossMod.Coordination;
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class WipeAnalyzerTests
{
    private sealed class StubShapes(ActionShapeInfo? shape) : IActionShapeProvider
    {
        public ActionShapeInfo? GetShape(ActionID id) => shape;
    }

    private static readonly ActionShapeInfo UntargetedCircle = new(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false);

    private static AnalysisInput MakeInput(Replay replay, Replay.Encounter enc, Dictionary<ulong, int> roles,
        ActionShapeInfo? shape = null, CoordinationPlan? plan = null, Dictionary<MechanicFingerprint, bool>? moduleCovered = null)
        => new(replay, enc, plan, roles, moduleCovered ?? [], new StubShapes(shape), ArenaCenter: new(100f, 100f), ArenaRadius: 20f);

    // standard single-death pull: role 0 near the boss gets hit and dies, role 1 stands safely away
    private static (Replay replay, Replay.Encounter enc, Dictionary<ulong, int> roles) BuildDeathPull(
        float castStart = 5f, float castEnd = 8f, float victimX = 103f)
        => new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, victimX, 100f)
            .MovePlayer(1, 1f, 115f, 100f)
            .AddCast(0x4501, 111, castStart, castEnd, 100f, 100f, (0, true))
            .KillPlayer(0, castEnd + 0.1f)
            .Build();

    // bullet 1: observations land in the store even when nobody died to them
    [Fact]
    public void EveryObservationIsStoredBeforeAdjustmentDerivation()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 103f, 100f)
            .MovePlayer(1, 1f, 104f, 100f)
            .AddCast(0x4501, 111, 2f, 4f, 100f, 100f, (0, true, 0.3f)) // survivable graze, no death
            .AddCast(0x4501, 222, 10f, 13f, 100f, 100f, (1, true))
            .KillPlayer(1, 13.1f)
            .Build();
        var store = new LearningStore();

        var result = WipeAnalyzer.Analyze(MakeInput(replay, enc, roles, UntargetedCircle), store);

        Assert.Equal(2, store.Records.Count);
        var harmless = store.Records[new MechanicFingerprint(0x10, 0x4501, 111, 0).ToString()];
        Assert.Equal(1, harmless.PullsObserved);
        Assert.Single(harmless.Pulls);
        var deadly = store.Records[new MechanicFingerprint(0x10, 0x4501, 222, 0).ToString()];
        Assert.Equal(1, deadly.PullsObserved);
        Assert.Single(deadly.Pulls);
        // only the deadly mechanic produced an adjustment, derived from the refreshed store state
        var adj = Assert.Single(result.Adjustments);
        Assert.Equal(222u, adj.Fingerprint.ActionID);
    }

    // bullet 2: brief example test, verbatim
    [Fact]
    public void UnambiguousUncoveredDeathEmitsKeepOut()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 103f, 100f)
            .MovePlayer(1, 1f, 115f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        var input = new AnalysisInput(replay, enc, Plan: null, roles,
            ModuleCovered: new Dictionary<MechanicFingerprint, bool>(),
            new StubShapes(new(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false)),
            ArenaCenter: new(100f, 100f), ArenaRadius: 20f);
        var store = new LearningStore();

        var result = WipeAnalyzer.Analyze(input, store);

        var adj = Assert.Single(result.Adjustments);
        Assert.Equal(AdjustmentKind.AddConstraint, adj.Kind);
        Assert.Equal(0, adj.Role);
        Assert.Equal(0x10u, adj.StateID);
        Assert.Equal(CoordinationDirective.KeepOut, adj.Value.Option);
        Assert.Equal(PositionRef.Boss, adj.Value.Ref);
        Assert.True(adj.Value.IsLearned);
        Assert.Equal(5f - WipeAnalyzer.ReactionMarginSec, adj.TimeSinceActivation, 2);
        Assert.Equal(adj.Value.LearnedId, store.Records.Values.Single().LearnedEntryId);
    }

    // a deadly self-centered cast from an add (OID != enc.OID): PositionRef.Boss resolves against
    // module.PrimaryActor at runtime, so a boss-frame zone here would surround the wrong actor
    [Fact]
    public void AddSourcedCastIsNeverAnchoredToThePrimaryBoss()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .AddBoss(0x4502, 110f, 108f)
            .MovePlayer(0, 1f, 111f, 108f)
            .MovePlayer(1, 1f, 90f, 100f)
            .AddCast(0x4502, 333, 5f, 8f, 110f, 108f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        var store = new LearningStore();

        var result = WipeAnalyzer.Analyze(MakeInput(replay, enc, roles, UntargetedCircle), store);

        var keepOut = result.Adjustments.Where(a => a.Kind == AdjustmentKind.AddConstraint).ToList();
        Assert.NotEmpty(keepOut);
        Assert.All(keepOut, a => Assert.Equal(PositionRef.ArenaCenter, a.Value.Ref));
    }

    // bullet 3: targeted AOE fails the gate - observed but never patched
    [Fact]
    public void TargetedAoeFailsGateAndIsOnlyObserved()
    {
        var (replay, enc, roles) = BuildDeathPull();
        var targeted = new ActionShapeInfo(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: false, Targeted: true);
        var store = new LearningStore();

        var result = WipeAnalyzer.Analyze(MakeInput(replay, enc, roles, targeted), store);

        Assert.Empty(result.Adjustments);
        Assert.Equal(1, result.MechanicsObserving);
        Assert.Single(store.Records.Values.Single().Pulls); // still recorded for future corroboration
        Assert.Equal("", store.Records.Values.Single().LearnedEntryId);
    }

    // bullet 4: a mechanic that is ambiguous on pull 1 (no sheet, no hit/unhit bracket) becomes
    // patchable on pull 2 once the store holds corroborating data - the gate consults the store
    [Fact]
    public void CorroboratingPullsUnlockPreviouslyAmbiguousMechanic()
    {
        var store = new LearningStore();

        // pull 1: hit player farther out than the unhit one -> no bracket, gate fails
        var (replay1, enc1, roles1) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 109f, 100f)
            .MovePlayer(1, 1f, 104f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        var result1 = WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, shape: null), store);
        Assert.Empty(result1.Adjustments);
        Assert.Equal(1, result1.MechanicsObserving);

        // pull 2: clean bracket (hit at 4m, unhit at 9m) and a frame stable across both pulls
        var (replay2, enc2, roles2) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 104f, 100f)
            .MovePlayer(1, 1f, 109f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, shape: null), store);

        var adj = result2.Adjustments.Single(a => a.Kind == AdjustmentKind.AddConstraint);
        Assert.Equal(0, adj.Role);
        Assert.Equal(CoordinationDirective.KeepOut, adj.Value.Option);
        Assert.Equal(2, store.Records.Values.Single().Pulls.Count);
    }

    // bullet 5: deaths after a learned entry exists -> RefineValue, bookkeeping, then DisableEntry
    [Fact]
    public void RepeatedDeathsRefineThenDisableTheLearnedEntry()
    {
        var store = new LearningStore();

        // pull 1: learn the KeepOut
        var (replay1, enc1, roles1) = BuildDeathPull(castStart: 5f);
        var learned = Assert.Single(WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, UntargetedCircle), store).Adjustments);
        var learnedId = learned.Value.LearnedId;
        Assert.NotEqual("", learnedId);

        // pull 2: same mechanic kills again (earlier cast start widens the timing stats) -> refine
        var (replay2, enc2, roles2) = BuildDeathPull(castStart: 4f, victimX: 104f);
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, UntargetedCircle), store);
        var refine = Assert.Single(result2.Adjustments);
        Assert.Equal(AdjustmentKind.RefineValue, refine.Kind);
        Assert.Equal(learnedId, refine.Value.LearnedId);
        Assert.NotSame(learned.Value, refine.Value);
        Assert.Equal(4f - WipeAnalyzer.ReactionMarginSec, refine.TimeSinceActivation, 2);
        Assert.Equal(8f - (4f - WipeAnalyzer.ReactionMarginSec), refine.WindowLength, 2);
        var rec = store.Records.Values.Single();
        Assert.Equal(1, rec.DeathsSinceEntry);
        Assert.Equal(1, rec.IneffectiveRefinements);
        Assert.False(rec.Suppressed);

        // pull 3: still dying -> IneffectiveLimit reached, entry disabled and record suppressed
        var (replay3, enc3, roles3) = BuildDeathPull();
        var result3 = WipeAnalyzer.Analyze(MakeInput(replay3, enc3, roles3, UntargetedCircle), store);
        var disable = Assert.Single(result3.Adjustments);
        Assert.Equal(AdjustmentKind.DisableEntry, disable.Kind);
        Assert.Equal(learnedId, disable.Value.LearnedId);
        Assert.True(rec.Suppressed);
        Assert.NotEmpty(result3.Warnings);

        // pull 4: suppressed record stays silent
        var (replay4, enc4, roles4) = BuildDeathPull();
        var result4 = WipeAnalyzer.Analyze(MakeInput(replay4, enc4, roles4, UntargetedCircle), store);
        Assert.Empty(result4.Adjustments);
    }

    // bullet 6: hand-authored directive already covers the death window -> warning only
    [Fact]
    public void HandAuthoredCoverageProducesWarningNotAdjustment()
    {
        var (replay, enc, roles) = BuildDeathPull();
        var plan = new CoordinationPlan("test", typeof(object));
        plan.Constraint[0].Add(new(new CoordinationValue { Option = CoordinationDirective.KeepOut, RangeMax = 5f })
        {
            StateID = 0x10,
            TimeSinceActivation = 0f,
            WindowLength = 30f,
        });
        var store = new LearningStore();

        var result = WipeAnalyzer.Analyze(MakeInput(replay, enc, roles, UntargetedCircle, plan: plan), store);

        Assert.Empty(result.Adjustments);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("role 0", warning);
        Assert.Contains("111", warning);
        Assert.Contains("00000010", warning);
        Assert.Equal("", store.Records.Values.Single().LearnedEntryId);
    }

    // bullet 7: module already covers the mechanic and the plan is uninvolved -> diagnosis warning only
    [Fact]
    public void ModuleCoveredDeathWarnsWithoutAdjustment()
    {
        var (replay, enc, roles) = BuildDeathPull();
        var covered = new Dictionary<MechanicFingerprint, bool> { [new(0x10, 0x4501, 111, 0)] = true };
        var store = new LearningStore();

        var result = WipeAnalyzer.Analyze(MakeInput(replay, enc, roles, UntargetedCircle, moduleCovered: covered), store);

        Assert.Empty(result.Adjustments);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("module", warning);
        Assert.Equal("", store.Records.Values.Single().LearnedEntryId);
    }

    // critical fix: refinement with no plan entry AND no inferable zone must never fabricate a
    // zero-radius (= unbounded) keep-out - bookkeeping only
    [Fact]
    public void RefinementWithoutGeometryDoesBookkeepingOnly()
    {
        var store = new LearningStore();

        var (replay1, enc1, roles1) = BuildDeathPull();
        Assert.Single(WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, UntargetedCircle), store).Adjustments);

        // pull 2: sheet unavailable and everyone hit -> no bracket, Infer yields null
        var (replay2, enc2, roles2) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 103f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f,
                (0, true, 0.5f), (1, true, 0.3f), (2, true, 0.3f), (3, true, 0.3f),
                (4, true, 0.3f), (5, true, 0.3f), (6, true, 0.3f), (7, true, 0.3f))
            .KillPlayer(0, 8.1f)
            .Build();
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, shape: null), store);

        Assert.Empty(result2.Adjustments); // no RefineValue, and especially no RangeMax=0 zone
        Assert.Equal(1, result2.MechanicsObserving);
        var rec = store.Records.Values.Single();
        Assert.Equal(1, rec.DeathsSinceEntry);
        Assert.Equal(1, rec.IneffectiveRefinements);
    }

    // important 1: refinement radius comes from the cumulative hit/unhit bracket around the impact
    // point and may tighten below the padded first estimate
    [Fact]
    public void RefinementTightensRadiusFromCumulativeBracket()
    {
        var store = new LearningStore();

        // pull 1: sheet circle 8 -> learned RangeMax 10 (padded); hit at 3m, unhit at 15m
        var (replay1, enc1, roles1) = BuildDeathPull();
        var learned = Assert.Single(WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, UntargetedCircle), store).Adjustments);
        Assert.Equal(10f, learned.Value.RangeMax, 2);

        // pull 2: hit at 4m -> cumulative bracket inner=4, outer=15 -> min(4+Padding, 15) = 6
        var (replay2, enc2, roles2) = BuildDeathPull(victimX: 104f);
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, UntargetedCircle), store);

        var refine = Assert.Single(result2.Adjustments);
        Assert.Equal(AdjustmentKind.RefineValue, refine.Kind);
        Assert.Equal(4f + ShapeInference.Padding, refine.Value.RangeMax, 2);
    }

    // important 2: disabling an ineffective mechanic must retire its GoTo entry as well
    [Fact]
    public void DisableRetiresGoToEntryToo()
    {
        var store = new LearningStore();

        // pull 1: role 0 survives safely -> survivor sample banked, nobody dies
        var (replay1, enc1, roles1) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 112f, 100f)
            .MovePlayer(1, 1f, 103f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (1, true, 0.3f))
            .Build();
        WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, UntargetedCircle), store);

        // pull 2: role 0 dies -> KeepOut + GoTo learned
        var (replay2, enc2, roles2) = BuildDeathPull();
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, UntargetedCircle), store);
        var keepOutId = result2.Adjustments.Single(a => a.Kind == AdjustmentKind.AddConstraint).Value.LearnedId;
        var goToId = result2.Adjustments.Single(a => a.Kind == AdjustmentKind.AddMovement).Value.LearnedId;
        Assert.NotEqual(keepOutId, goToId);

        // pull 3: refine; pull 4: ineffective limit -> BOTH learned entries disabled
        var (replay3, enc3, roles3) = BuildDeathPull();
        var refine = Assert.Single(WipeAnalyzer.Analyze(MakeInput(replay3, enc3, roles3, UntargetedCircle), store).Adjustments);
        Assert.Equal(AdjustmentKind.RefineValue, refine.Kind);
        var (replay4, enc4, roles4) = BuildDeathPull();
        var result4 = WipeAnalyzer.Analyze(MakeInput(replay4, enc4, roles4, UntargetedCircle), store);

        Assert.Equal(2, result4.Adjustments.Count);
        Assert.All(result4.Adjustments, a => Assert.Equal(AdjustmentKind.DisableEntry, a.Kind));
        var ids = result4.Adjustments.Select(a => a.Value.LearnedId).ToHashSet();
        Assert.Contains(keepOutId, ids);
        Assert.Contains(goToId, ids);
    }

    // important 3a: when the plan carries the learned entry, refinement clones it (with-clone base)
    [Fact]
    public void RefinementClonesExistingPlanEntry()
    {
        var store = new LearningStore();

        var (replay1, enc1, roles1) = BuildDeathPull();
        var learned = Assert.Single(WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, UntargetedCircle), store).Adjustments);
        var learnedId = learned.Value.LearnedId;

        // simulate the applier having written the learned entry into the plan; Weight=5 marks it
        var existingValue = new CoordinationValue
        {
            Option = CoordinationDirective.KeepOut,
            Ref = PositionRef.Boss,
            RangeMax = 10f,
            Weight = 5f,
            LearnedId = learnedId,
        };
        var plan = new CoordinationPlan("test", typeof(object));
        plan.Constraint[0].Add(new(existingValue) { StateID = 0x10, TimeSinceActivation = 3.5f, WindowLength = 4.5f });

        var (replay2, enc2, roles2) = BuildDeathPull(victimX: 104f);
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, UntargetedCircle, plan: plan), store);

        var refine = Assert.Single(result2.Adjustments);
        Assert.Equal(AdjustmentKind.RefineValue, refine.Kind);
        Assert.Equal(learnedId, refine.Value.LearnedId);
        Assert.NotSame(existingValue, refine.Value); // fresh with-clone, never mutated in place
        Assert.Equal(5f, refine.Value.Weight);       // cloned from the plan's entry
        Assert.Equal(4f + ShapeInference.Padding, refine.Value.RangeMax, 2);
    }

    // important 3b: an unstable frame blocks refinement even when the plan holds the learned entry
    [Fact]
    public void UnstableFrameBlocksRefinementEvenWithExistingEntry()
    {
        var store = new LearningStore();

        var (replay1, enc1, roles1) = BuildDeathPull();
        var learned = Assert.Single(WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, UntargetedCircle), store).Adjustments);
        var plan = new CoordinationPlan("test", typeof(object));
        plan.Constraint[0].Add(new(new CoordinationValue
        {
            Option = CoordinationDirective.KeepOut,
            Ref = PositionRef.Boss,
            RangeMax = 10f,
            LearnedId = learned.Value.LearnedId,
        })
        { StateID = 0x10, TimeSinceActivation = 3.5f, WindowLength = 4.5f });

        // pull 2: impact jumps 10m -> both frames unstable (stddev 5 > 2) -> election yields None
        var (replay2, enc2, roles2) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 108f, 100f)
            .MovePlayer(1, 1f, 125f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 110f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, UntargetedCircle, plan: plan), store);

        Assert.Empty(result2.Adjustments);
        Assert.Equal(1, result2.MechanicsObserving);
        Assert.Equal(1, store.Records.Values.Single().IneffectiveRefinements); // bookkeeping still advances
    }

    // bullet 8: GoTo only appears once a previous pull holds a same-role survivor sample
    [Fact]
    public void GoToRequiresSameRoleSurvivorFromPreviousPull()
    {
        var store = new LearningStore();

        // pull 1: role 0 stands safely at +12 boss-east and survives; role 1 grazes the AOE, nobody dies
        var (replay1, enc1, roles1) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 112f, 100f)
            .MovePlayer(1, 1f, 103f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (1, true, 0.3f))
            .Build();
        var result1 = WipeAnalyzer.Analyze(MakeInput(replay1, enc1, roles1, UntargetedCircle), store);
        Assert.Empty(result1.Adjustments);

        // pull 2: role 0 dies inside the AOE -> KeepOut plus GoTo toward pull 1's survivor spot
        var (replay2, enc2, roles2) = BuildDeathPull();
        var result2 = WipeAnalyzer.Analyze(MakeInput(replay2, enc2, roles2, UntargetedCircle), store);

        Assert.Equal(2, result2.Adjustments.Count);
        Assert.Single(result2.Adjustments, a => a.Kind == AdjustmentKind.AddConstraint);
        var goTo = result2.Adjustments.Single(a => a.Kind == AdjustmentKind.AddMovement);
        Assert.Equal(0, goTo.Role);
        Assert.Equal(CoordinationDirective.GoTo, goTo.Value.Option);
        Assert.Equal(PositionRef.Boss, goTo.Value.Ref);
        Assert.False(goTo.Value.Hard);
        // 12m world-east of a rot-0 boss is boss-frame (-12, 0) under CastExtraction.ToFrame's convention
        Assert.Equal(-12f, goTo.Value.Offset1, 1);
        Assert.Equal(0f, goTo.Value.Offset2, 1);
    }
}
