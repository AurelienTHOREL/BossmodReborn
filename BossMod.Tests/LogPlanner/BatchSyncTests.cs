using System;
using System.IO;
using System.Linq;
using BossMod.Autorotation;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class BatchSyncTests
{
    // module-free plans: the DB-level behaviors under test (upsert by guid, per-class
    // selection, re-push dedup, garbage->null) don't need module content, and building
    // module-free plans avoids touching RotationModuleRegistry.Modules (which cascades
    // into ActionDefinitions/Lumina and needs live game data, unavailable headless).
    private static Plan MakePlan(Type enc, Class cls, string guid) =>
        new($"batch test {cls}", enc) { Guid = guid, Class = cls, Level = 100 };

    private static Type PickEncounter() =>
        BossModuleRegistry.RegisteredModules.Values.First(i => i.PlanLevel > 0).ModuleType;

    private static PlanDatabase MakeDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "logplanner-tests",
            Guid.NewGuid().ToString("N"), "autorot");
        return new PlanDatabase(dir);
    }

    [Fact]
    public void RoundtripUpsertSelect()
    {
        var enc = PickEncounter();
        var db = MakeDb();
        var json = LogPlanBatchSync.Serialize(42, enc,
            [MakePlan(enc, Class.WAR, "guid-war"), MakePlan(enc, Class.SGE, "guid-sge")]);

        var applied = LogPlanBatchSync.Apply(json, db, Class.WAR);

        Assert.True(applied != null, "apply ok");
        Assert.Equal(42L, applied!.Value.BatchId);
        Assert.True(applied.Value.PlanName != null, "war plan applied");
        var list = db.GetPlans(enc, Class.WAR);
        Assert.Single(list.Plans);
        Assert.Equal("guid-war", list.Plans[0].Guid);
        Assert.Equal(0, list.SelectedIndex);
        Assert.Empty(db.GetPlans(enc, Class.SGE).Plans);
    }

    [Fact]
    public void RepushOverwrites()
    {
        var enc = PickEncounter();
        var db = MakeDb();
        var json1 = LogPlanBatchSync.Serialize(1, enc, [MakePlan(enc, Class.WAR, "g1")]);
        var json2 = LogPlanBatchSync.Serialize(2, enc, [MakePlan(enc, Class.WAR, "g1")]);
        LogPlanBatchSync.Apply(json1, db, Class.WAR);
        LogPlanBatchSync.Apply(json2, db, Class.WAR);

        Assert.Single(db.GetPlans(enc, Class.WAR).Plans);
    }

    [Fact]
    public void ClassMismatch()
    {
        var enc = PickEncounter();
        var db = MakeDb();
        var r = LogPlanBatchSync.Apply(
            LogPlanBatchSync.Serialize(7, enc, [MakePlan(enc, Class.WAR, "g1")]), db, Class.BRD);

        Assert.True(r != null && r.Value.PlanName == null, "mismatch ack with no plan");
    }

    [Fact]
    public void GarbageNull()
    {
        var db = MakeDb();
        Assert.True(LogPlanBatchSync.Apply("not json", db, Class.WAR) == null, "garbage -> null");
    }

    [Fact]
    public void MaliciousGuidSkipped()
    {
        var enc = PickEncounter();
        var db = MakeDb();
        var json = LogPlanBatchSync.Serialize(9, enc, [MakePlan(enc, Class.WAR, "../evil")]);

        var applied = LogPlanBatchSync.Apply(json, db, Class.WAR);

        Assert.True(applied != null, "batch itself still parses");
        Assert.True(applied!.Value.PlanName == null, "malicious item skipped, nothing applied");
        Assert.Empty(db.GetPlans(enc, Class.WAR).Plans);
    }
}
