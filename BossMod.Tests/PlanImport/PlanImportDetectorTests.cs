using BossMod.PlanImport;
using Xunit;

namespace BossMod.Tests.PlanImport;

public class PlanImportDetectorTests
{
    private const string MitDoc = """
    {
      "schemaVersion": "mitplan-1",
      "module": "BossMod.Dawntrail.Savage.M10STheXtremes.M10STheXtremes",
      "threshold": 0.8,
      "pullsUsed": 22,
      "feasible": false,
      "events": [ { "aid": 1 }, { "aid": 2 }, { "aid": 3 } ],
      "deficits": []
    }
    """;

    private const string MoveDoc = """
    {
      "schemaVersion": "moveplan-1",
      "module": "BossMod.Dawntrail.Ultimate.DMU.DMU",
      "pullsUsed": 71,
      "roles": { "MT": [ { "stateId": 1 } ], "H1": [] }
    }
    """;

    [Fact]
    public void DetectsMitPlan()
    {
        var probe = PlanImportDetector.Probe(MitDoc);

        Assert.Equal(PlanImportKind.MitPlan, probe.Kind);
        Assert.Null(probe.Error);
        Assert.Equal("BossMod.Dawntrail.Savage.M10STheXtremes.M10STheXtremes", probe.Module);
        Assert.Equal("mitplan-1 / M10STheXtremes (22 pulls, 3 events)", probe.Summary);
    }

    [Fact]
    public void DetectsMovePlan()
    {
        var probe = PlanImportDetector.Probe(MoveDoc);

        Assert.Equal(PlanImportKind.MovePlan, probe.Kind);
        Assert.Null(probe.Error);
        Assert.Equal("moveplan-1 / DMU (71 pulls, 2 roles)", probe.Summary);
    }

    [Fact]
    public void EmptyTextIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("   ");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("nothing to import - paste a plan first", probe.Error);
    }

    [Fact]
    public void GarbageTextIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("hello world");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.NotNull(probe.Error);
        Assert.StartsWith("failed to parse json:", probe.Error);
    }

    [Fact]
    public void TruncatedJsonIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe(MitDoc[..40]);

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.NotNull(probe.Error);
        Assert.StartsWith("failed to parse json:", probe.Error);
    }

    [Fact]
    public void JsonWithoutSchemaVersionIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("""{ "module": "X" }""");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("not a plan document (no schemaVersion)", probe.Error);
    }

    [Fact]
    public void UnsupportedSchemaVersionIsReportedVerbatim()
    {
        var probe = PlanImportDetector.Probe("""{ "schemaVersion": "mitplan-9" }""");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("unsupported schemaVersion 'mitplan-9'", probe.Error);
    }

    [Fact]
    public void JsonArrayIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("[1, 2, 3]");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("not a plan document (expected a json object)", probe.Error);
    }

    [Fact]
    public void WrongTypedPullsUsedDoesNotThrow()
    {
        var probe = PlanImportDetector.Probe("""
        { "schemaVersion": "mitplan-1", "module": "X.M10STheXtremes", "pullsUsed": "22",
          "events": [ { "aid": 1 } ] }
        """);

        Assert.Equal(PlanImportKind.MitPlan, probe.Kind);
        Assert.Null(probe.Error);
        Assert.Equal("mitplan-1 / M10STheXtremes (0 pulls, 1 events)", probe.Summary);
    }

    [Fact]
    public void WrongTypedSchemaVersionIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("""{ "schemaVersion": 1 }""");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("not a plan document (no schemaVersion)", probe.Error);
    }

    [Fact]
    public void MissingModuleStillDetectsMitPlan()
    {
        var probe = PlanImportDetector.Probe("""
        { "schemaVersion": "mitplan-1", "pullsUsed": 22,
          "events": [ { "aid": 1 }, { "aid": 2 }, { "aid": 3 } ] }
        """);

        Assert.Equal(PlanImportKind.MitPlan, probe.Kind);
        Assert.Null(probe.Error);
        Assert.Equal("mitplan-1 /  (22 pulls, 3 events)", probe.Summary);
    }
}
