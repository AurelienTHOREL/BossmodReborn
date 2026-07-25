using System;
using System.IO;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class MitPlanFileTests
{
    private const string ValidDoc = """
    {
      "schemaVersion": "mitplan-1",
      "module": "TestModule",
      "threshold": 0.5,
      "pullsUsed": 3,
      "feasible": true,
      "events": [
        {
          "stateId": 100,
          "aid": 1001,
          "occurrence": 1,
          "name": "Big Aoe",
          "t": 12.5,
          "kind": "raidwide",
          "dmgType": "magic",
          "unmitPerTarget": 50000,
          "maxHp": 100000,
          "highVariance": false,
          "tools": [
            { "slot": 0, "owner": "Alice", "job": "WHM", "aid": 2001, "name": "Divine Benison" },
            { "slot": 1, "owner": "Bob", "job": "SCH", "aid": 2002, "name": "Succor" }
          ],
          "projectedFraction": 0.8,
          "stateEnter": 10.0
        },
        {
          "stateId": 200,
          "aid": 1002,
          "occurrence": 1,
          "name": "Tankbuster",
          "t": 30.0,
          "kind": "tankbuster",
          "dmgType": "physical",
          "unmitPerTarget": 80000,
          "maxHp": 100000,
          "highVariance": true,
          "tools": [],
          "projectedFraction": 1.1
        }
      ],
      "deficits": [
        { "stateId": 200, "aid": 1002, "occurrence": 1, "t": 30.0, "missingFraction": 0.1 }
      ]
    }
    """;

    [Fact]
    public void ParsesRepresentativeDoc()
    {
        var path = WriteTemp(ValidDoc);
        var plan = MitPlanFile.Load(path, out var error);

        Assert.Null(error);
        Assert.NotNull(plan);
        Assert.Equal("TestModule", plan!.Module);
        Assert.Equal(0.5f, plan.Threshold);
        Assert.Equal(3, plan.PullsUsed);
        Assert.True(plan.Feasible);
        Assert.Equal(1, plan.DeficitCount);
        Assert.Equal(2, plan.Events.Count);

        var first = plan.Events[0];
        Assert.Equal(100u, first.StateId);
        Assert.Equal(1001u, first.Aid);
        Assert.Equal(1, first.Occurrence);
        Assert.Equal("Big Aoe", first.Name);
        Assert.Equal(12.5f, first.T);
        Assert.Equal(10.0f, first.StateEnter);
        Assert.Equal(2, first.Tools.Count);
        Assert.Equal(new MitPlanTool(0, "Alice", "WHM", 2001u, "Divine Benison"), first.Tools[0]);
        Assert.Equal(new MitPlanTool(1, "Bob", "SCH", 2002u, "Succor"), first.Tools[1]);

        var second = plan.Events[1];
        Assert.Equal(200u, second.StateId);
        Assert.Null(second.StateEnter);
        Assert.Empty(second.Tools);
    }

    [Fact]
    public void WrongSchemaVersionFails()
    {
        var doc = ValidDoc.Replace("\"mitplan-1\"", "\"mitplan-2\"");
        var path = WriteTemp(doc);
        var plan = MitPlanFile.Load(path, out var error);

        Assert.Null(plan);
        Assert.NotNull(error);
        Assert.Contains("mitplan-1", error);
    }

    [Fact]
    public void MalformedJsonFails()
    {
        var path = WriteTemp("{ not valid json");
        var plan = MitPlanFile.Load(path, out var error);

        Assert.Null(plan);
        Assert.NotNull(error);
        Assert.Contains(path, error);
    }

    [Fact]
    public void MissingFileFails()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mitplan-missing-{Guid.NewGuid():N}.json");
        var plan = MitPlanFile.Load(path, out var error);

        Assert.Null(plan);
        Assert.NotNull(error);
    }

    [Fact]
    public void EmptyEventsFails()
    {
        var doc = """
        {
          "schemaVersion": "mitplan-1",
          "module": "TestModule",
          "threshold": 0.5,
          "pullsUsed": 1,
          "feasible": true,
          "events": [],
          "deficits": []
        }
        """;
        var path = WriteTemp(doc);
        var plan = MitPlanFile.Load(path, out var error);

        Assert.Null(plan);
        Assert.NotNull(error);
    }

    [Fact]
    public void ParsesFromStringWithSourceLabel()
    {
        var plan = MitPlanFile.Parse(ValidDoc, "pasted text", out var error);

        Assert.Null(error);
        Assert.NotNull(plan);
        Assert.Equal("TestModule", plan!.Module);
        Assert.Equal(2, plan.Events.Count);
        Assert.Equal(1, plan.DeficitCount);
    }

    [Fact]
    public void ParseLabelsSchemaMismatchWithSource()
    {
        var doc = ValidDoc.Replace("mitplan-1", "mitplan-9", StringComparison.Ordinal);

        var plan = MitPlanFile.Parse(doc, "pasted text", out var error);

        Assert.Null(plan);
        Assert.Equal(
            "pasted text: unsupported schemaVersion 'mitplan-9', expected 'mitplan-1'", error);
    }

    [Fact]
    public void ParseLabelsMalformedJsonWithSource()
    {
        var plan = MitPlanFile.Parse("{ not valid json", "pasted text", out var error);

        Assert.Null(plan);
        Assert.NotNull(error);
        Assert.StartsWith("pasted text: failed to parse mitplan json:", error);
    }

    private static string WriteTemp(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mitplan-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        return path;
    }
}
