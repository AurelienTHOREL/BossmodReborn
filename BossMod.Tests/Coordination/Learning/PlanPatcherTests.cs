using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BossMod.Coordination;
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

// Task 12: PlanPatcher.Apply + CoordinationPlanDatabase.TryModifyPlan (spec par.2.4)
public class PlanPatcherTests
{
    private static CoordinationPlan PlanWith(int role, uint stateId, float t, float len, CoordinationValue v)
    {
        var plan = new CoordinationPlan("test", typeof(object));
        var lane = v.Option.IsConstraint() ? plan.Constraint[role] : plan.Movement[role];
        lane.Add(new(v) { StateID = stateId, TimeSinceActivation = t, WindowLength = len });
        return plan;
    }

    private static byte[] SerializeValue(CoordinationValue v)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            v.SerializeFields(writer);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    // bullet 1: gap-fill refuses when a non-learned entry overlaps the window in the same StateID+lane+role
    [Fact]
    public void GapFillRefusesOverlapWithHandAuthoredConstraint()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut });
        var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 0, 0x10, 5f, 4f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
        var rejected = new List<string>();
        Assert.Null(PlanPatcher.Apply(plan, [adj], null, rejected));
        Assert.Single(rejected);
    }

    // non-overlapping window in the same lane/role is NOT a gap-fill conflict - should be added
    [Fact]
    public void GapFillAcceptsNonOverlappingWindow()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut });
        var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 0, 0x10, 20f, 4f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
        var rejected = new List<string>();
        var patched = PlanPatcher.Apply(plan, [adj], null, rejected);
        Assert.NotNull(patched);
        Assert.Empty(rejected);
        Assert.Equal(2, patched!.Constraint[0].Count);
    }

    // bullet 2: the returned plan shares no CoordinationValue reference with the input
    // (RangeMax set on the adjustment so this test exercises only the deep-clone bullet, not the
    // validation gate - an unbounded KeepOut would trip CoordinationValidator as a new warning and
    // is exercised separately by ValidationGateRejectsPatchIntroducingNewWarning below)
    [Fact]
    public void PatchedPlanSharesNoValueInstances()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.GoTo });
        var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 1, 0x10, 5f, 4f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        var originalValues = plan.Movement.Concat(plan.Constraint).SelectMany(l => l).Select(e => e.Value).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var lane in patched!.Movement.Concat(patched.Constraint))
            foreach (var e in lane)
                Assert.DoesNotContain(e.Value, originalValues);
    }

    // learned-vs-learned overlap sharing the same LearnedId replaces the existing entry instead of
    // duplicating it (distinct from bullet 1, which only refuses on NON-learned overlaps)
    [Fact]
    public void LearnedVsLearnedSameIdOverlapReplacesRatherThanAdds()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f });
        var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 9f });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        var entry = Assert.Single(patched!.Constraint[0]);
        Assert.Equal(9f, ((CoordinationValue)entry.Value).RangeMax);
    }

    // bullet 3: RefineValue targets the entry whose Value.LearnedId matches and swaps in the new value
    [Fact]
    public void RefineValueReplacesEntryByLearnedId()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f });
        var adj = new PlanAdjustment(AdjustmentKind.RefineValue, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 8f });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        var entry = Assert.Single(patched!.Constraint[0]);
        Assert.Equal(8f, ((CoordinationValue)entry.Value).RangeMax);
        Assert.False(entry.Disabled);
    }

    // I2 regression: a refine must not silently re-enable an entry the user manually disabled -
    // the new value applies, but Disabled stays true
    [Fact]
    public void RefineValuePreservesManuallyDisabledEntry()
    {
        var plan = new CoordinationPlan("test", typeof(object));
        plan.Constraint[0].Add(new(new CoordinationValue { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f })
        {
            StateID = 0x10,
            TimeSinceActivation = 3f,
            WindowLength = 6f,
            Disabled = true,
        });
        var adj = new PlanAdjustment(AdjustmentKind.RefineValue, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 8f });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        var entry = Assert.Single(patched!.Constraint[0]);
        Assert.Equal(8f, ((CoordinationValue)entry.Value).RangeMax);
        Assert.True(entry.Disabled);
    }

    // RefineValue must be able to locate entries across BOTH Movement and Constraint lanes for the role
    [Fact]
    public void RefineValueSearchesBothMovementAndConstraintLanes()
    {
        var plan = PlanWith(2, 0x10, 3f, 6f, new() { Option = CoordinationDirective.GoTo, LearnedId = "goto-x" });
        var adj = new PlanAdjustment(AdjustmentKind.RefineValue, new(0x10, 1, 1, 0), 2, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.GoTo, LearnedId = "goto-x", Offset1 = 12f });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        var entry = Assert.Single(patched!.Movement[2]);
        Assert.Equal(12f, ((CoordinationValue)entry.Value).Offset1);
    }

    // bullet 3: DisableEntry targets by LearnedId and sets Disabled = true on the replaced entry
    [Fact]
    public void DisableEntrySetsDisabledOnMatchedEntry()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f });
        var adj = new PlanAdjustment(AdjustmentKind.DisableEntry, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        var entry = Assert.Single(patched!.Constraint[0]);
        Assert.True(entry.Disabled);
    }

    // Task 11 mints ONE LearnedId per mechanic, shared by N per-role entries; a single RefineValue
    // carrying that id must update EVERY copy, not just the first-encountered one
    [Fact]
    public void RefineValueUpdatesAllEntriesSharingLearnedId()
    {
        var shared = new CoordinationValue { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f };
        var plan = new CoordinationPlan("test", typeof(object));
        foreach (var role in new[] { 0, 1, 2 })
            plan.Constraint[role].Add(new(shared) { StateID = 0x10, TimeSinceActivation = 3f, WindowLength = 6f });
        var adj = new PlanAdjustment(AdjustmentKind.RefineValue, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 9f });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        foreach (var role in new[] { 0, 1, 2 })
        {
            var entry = Assert.Single(patched!.Constraint[role]);
            Assert.Equal(9f, ((CoordinationValue)entry.Value).RangeMax);
        }
    }

    // Task 11 emits exactly ONE DisableEntry per id (the KeepOut/GoTo pair arrives as two
    // adjustments, ids X and Y) relying on the patcher to retire every copy across roles and lanes
    [Fact]
    public void DisableEntryPairRetiresAllCopiesAcrossRolesAndLanes()
    {
        var keepOut = new CoordinationValue { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f };
        var plan = new CoordinationPlan("test", typeof(object));
        foreach (var role in new[] { 0, 1, 2 })
            plan.Constraint[role].Add(new(keepOut) { StateID = 0x10, TimeSinceActivation = 3f, WindowLength = 6f });
        plan.Movement[1].Add(new(new CoordinationValue { Option = CoordinationDirective.GoTo, LearnedId = "y" })
        {
            StateID = 0x10,
            TimeSinceActivation = 3f,
            WindowLength = 6f,
        });
        var disableX = new PlanAdjustment(AdjustmentKind.DisableEntry, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
        var disableY = new PlanAdjustment(AdjustmentKind.DisableEntry, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.GoTo, LearnedId = "y" });
        var patched = PlanPatcher.Apply(plan, [disableX, disableY], null, []);
        Assert.NotNull(patched);
        foreach (var role in new[] { 0, 1, 2 })
            Assert.True(Assert.Single(patched!.Constraint[role]).Disabled);
        Assert.True(Assert.Single(patched!.Movement[1]).Disabled);
    }

    // window end is exclusive: an adjustment starting exactly where the hand-authored entry ends
    // ([3,9] vs start 9) touches but does not overlap - accepted
    [Fact]
    public void GapFillAcceptsWindowTouchingHandAuthoredEndpoint()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut });
        var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 0, 0x10, 9f, 4f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f });
        var rejected = new List<string>();
        var patched = PlanPatcher.Apply(plan, [adj], null, rejected);
        Assert.NotNull(patched);
        Assert.Empty(rejected);
        Assert.Equal(2, patched!.Constraint[0].Count);
    }

    // bullet 3: unknown LearnedId -> dropped with reason, nothing else applied means Apply returns null
    [Fact]
    public void RefineValueWithUnknownLearnedIdIsDroppedWithReason()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
        var adj = new PlanAdjustment(AdjustmentKind.RefineValue, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "does-not-exist" });
        var rejected = new List<string>();
        Assert.Null(PlanPatcher.Apply(plan, [adj], null, rejected));
        Assert.Single(rejected);
    }

    [Fact]
    public void DisableEntryWithUnknownLearnedIdIsDroppedWithReason()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
        var adj = new PlanAdjustment(AdjustmentKind.DisableEntry, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "does-not-exist" });
        var rejected = new List<string>();
        Assert.Null(PlanPatcher.Apply(plan, [adj], null, rejected));
        Assert.Single(rejected);
    }

    // bullet 4: warnings present in validate(patched) but not validate(base) -> reject the entire patch
    [Fact]
    public void ValidationGateRejectsPatchIntroducingNewWarning()
    {
        var plan = new CoordinationPlan("test", typeof(object));
        // unbounded KeepOut (default Shape=Circle, RangeMax=0) trips CoordinationValidator's
        // "unbounded keep-out forbids a huge area" warning, which is absent on the empty base plan
        var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 0, 0x10, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
        var rejected = new List<string>();
        Assert.Null(PlanPatcher.Apply(plan, [adj], null, rejected));
        Assert.Contains(rejected, r => r.Contains("validation"));
    }

    // a pre-existing warning on the base plan must NOT block a patch that doesn't add new ones
    [Fact]
    public void ValidationGateIgnoresWarningsAlreadyPresentOnBasePlan()
    {
        var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut }); // already unbounded
        var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 1, 0x20, 3f, 6f,
            new() { Option = CoordinationDirective.KeepOut, LearnedId = "x", RangeMax = 5f });
        var rejected = new List<string>();
        var patched = PlanPatcher.Apply(plan, [adj], null, rejected);
        Assert.NotNull(patched);
        Assert.Empty(rejected);
    }

    // Apply returns null when nothing applied (empty adjustment list)
    [Fact]
    public void ApplyReturnsNullWhenNoAdjustmentsGiven()
    {
        var plan = new CoordinationPlan("test", typeof(object));
        Assert.Null(PlanPatcher.Apply(plan, [], null, []));
    }

    // bullet 5: hand-authored entries are byte-identical in the output (serialize-compare) but not
    // reference-identical (DeepClone must copy them too, not just the newly-inserted entry)
    [Fact]
    public void HandAuthoredEntriesAreByteIdenticalButNotReferenceIdentical()
    {
        var handAuthored = new CoordinationValue { Option = CoordinationDirective.KeepOut, RangeMax = 5f, Comment = "authored" };
        var plan = PlanWith(0, 0x10, 3f, 6f, handAuthored);
        var adj = new PlanAdjustment(AdjustmentKind.AddMovement, new(0x10, 1, 1, 0), 1, 0x10, 5f, 4f,
            new() { Option = CoordinationDirective.GoTo, LearnedId = "x" });
        var patched = PlanPatcher.Apply(plan, [adj], null, []);
        Assert.NotNull(patched);
        var patchedEntry = Assert.Single(patched!.Constraint[0]);
        Assert.False(ReferenceEquals(handAuthored, patchedEntry.Value));
        Assert.Equal(SerializeValue(handAuthored), SerializeValue((CoordinationValue)patchedEntry.Value));
    }

    [Fact]
    public void TryModifyPlanPersistsThenSwapsAndFiresEvent()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bmr-coord-{Guid.NewGuid()}");
        try
        {
            var db = new CoordinationPlanDatabase(root);
            var plan = new CoordinationPlan("test", typeof(object)) { Guid = "p1" };
            db.ModifyPlan(null, plan);

            var modified = plan.MakeClone();
            modified.PhaseDurations.Add(5f);

            CoordinationPlan? firedOld = null;
            CoordinationPlan? firedNew = null;
            using var sub = db.PlanModified.Subscribe((o, n) => { firedOld = o; firedNew = n; });

            Assert.True(db.TryModifyPlan(plan, modified));
            Assert.Same(modified, db.GetPlans(typeof(object)).Plans[0]);
            Assert.Same(plan, firedOld);
            Assert.Same(modified, firedNew);

            var savedText = File.ReadAllText(Path.Combine(root, "p1.json"));
            Assert.Contains("5", savedText);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
            var manifest = root + ".manifest.json";
            if (File.Exists(manifest))
                File.Delete(manifest);
        }
    }

    [Fact]
    public void TryModifyPlanFailsAndDoesNotSwapWhenPersistFails()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bmr-coord-{Guid.NewGuid()}");
        try
        {
            var db = new CoordinationPlanDatabase(root);
            var plan = new CoordinationPlan("test", typeof(object)) { Guid = "p1" };
            db.ModifyPlan(null, plan);

            var modified = plan.MakeClone();
            modified.PhaseDurations.Add(5f);

            // simulate a persist failure: remove the plan store directory so the write throws
            Directory.Delete(root, true);

            var fired = false;
            using var sub = db.PlanModified.Subscribe((_, _) => fired = true);

            Assert.False(db.TryModifyPlan(plan, modified));
            Assert.False(fired);
            Assert.Same(plan, db.GetPlans(typeof(object)).Plans[0]);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
            var manifest = root + ".manifest.json";
            if (File.Exists(manifest))
                File.Delete(manifest);
        }
    }

    [Fact]
    public void TryModifyPlanFailsWhenGuidOrEncounterMismatch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bmr-coord-{Guid.NewGuid()}");
        try
        {
            var db = new CoordinationPlanDatabase(root);
            var plan = new CoordinationPlan("test", typeof(object)) { Guid = "p1" };
            db.ModifyPlan(null, plan);

            var wrongGuid = plan.MakeClone();
            wrongGuid.Guid = "different";

            Assert.False(db.TryModifyPlan(plan, wrongGuid));
            Assert.Same(plan, db.GetPlans(typeof(object)).Plans[0]);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
            var manifest = root + ".manifest.json";
            if (File.Exists(manifest))
                File.Delete(manifest);
        }
    }
}
