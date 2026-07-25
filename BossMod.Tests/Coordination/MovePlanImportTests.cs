using System;
using System.IO;
using System.Linq;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests.Coordination;

public class MovePlanImportTests
{
    // head of a real pullplanner run (Tools/pullplanner/out/dmu-moveplan.json), truncated to a
    // couple of entries per role so the parser test exercises genuine field values/precision.
    private const string ValidDoc = """
    {
      "schemaVersion": "moveplan-1",
      "module": "BossMod.Dawntrail.Ultimate.DMU.DMU",
      "pullsUsed": 72,
      "roles": {
        "MT": [
          {
            "stateId": 285221376,
            "name": "Left/Right Cleave",
            "stateEnter": 109.76792,
            "stateDuration": 4.5200175,
            "ref": "Waymark",
            "refParam": 4,
            "offset1": -9.097039125,
            "offset2": 4.77389570833333,
            "radius": 2.270864274922688,
            "confidence": 0.8571428571428571,
            "multimodal": false,
            "samples": 28
          },
          {
            "stateId": 285229056,
            "name": "Boss disappears",
            "stateEnter": 186.48145,
            "stateDuration": 11.07081,
            "ref": "Waymark",
            "refParam": 0,
            "offset1": -0.13674683333333743,
            "offset2": 3.046891444444441,
            "radius": 1.3432502047367676,
            "confidence": 0.9,
            "multimodal": false,
            "samples": 20
          }
        ],
        "H1": [
          {
            "stateId": 0,
            "name": "Cast start: 50179",
            "stateEnter": 0.0,
            "stateDuration": 10.17472,
            "ref": "BossFixed",
            "refParam": 0,
            "offset1": -5.365423770491803,
            "offset2": 3.266082311475409,
            "radius": 1.7316310538159378,
            "confidence": 0.8714285714285714,
            "multimodal": false,
            "samples": 70
          }
        ]
      }
    }
    """;

    private static string WriteTemp(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"moveplan-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void ParsesRepresentativeDoc()
    {
        var path = WriteTemp(ValidDoc);
        var file = MovePlanFile.Load(path, out var error);

        Assert.Null(error);
        Assert.NotNull(file);
        Assert.Equal("BossMod.Dawntrail.Ultimate.DMU.DMU", file!.Module);
        Assert.Equal(72, file.PullsUsed);
        Assert.Equal(2, file.Roles.Count);

        var mt = file.Roles["MT"];
        Assert.Equal(2, mt.Count);
        var cleave = mt[0];
        Assert.Equal(285221376u, cleave.StateId);
        Assert.Equal("Left/Right Cleave", cleave.Name);
        Assert.Equal(109.76792f, cleave.StateEnter);
        Assert.Equal(4.5200175f, cleave.StateDuration);
        Assert.Equal("Waymark", cleave.Ref);
        Assert.Equal(4, cleave.RefParam);
        Assert.Equal(-9.097039125f, cleave.Offset1);
        Assert.Equal(4.77389570833333f, cleave.Offset2);
        Assert.Equal(2.270864274922688f, cleave.Radius);
        Assert.Equal(28, cleave.Samples);

        var h1 = file.Roles["H1"];
        var castStart = Assert.Single(h1);
        Assert.Equal(0u, castStart.StateId);
        Assert.Equal(0f, castStart.StateEnter);
    }

    [Fact]
    public void WrongSchemaVersionFails()
    {
        var doc = ValidDoc.Replace("\"moveplan-1\"", "\"moveplan-0\"");
        var path = WriteTemp(doc);
        var file = MovePlanFile.Load(path, out var error);

        Assert.Null(file);
        Assert.NotNull(error);
        Assert.Contains("moveplan-1", error);
    }

    [Fact]
    public void MalformedJsonFails()
    {
        var path = WriteTemp("{ not valid json");
        var file = MovePlanFile.Load(path, out var error);

        Assert.Null(file);
        Assert.NotNull(error);
        Assert.Contains(path, error);
    }

    [Fact]
    public void MissingFileFails()
    {
        var path = Path.Combine(Path.GetTempPath(), $"moveplan-missing-{Guid.NewGuid():N}.json");
        var file = MovePlanFile.Load(path, out var error);

        Assert.Null(file);
        Assert.NotNull(error);
    }

    [Fact]
    public void EmptyRolesFails()
    {
        var doc = """
        {
          "schemaVersion": "moveplan-1",
          "module": "TestModule",
          "pullsUsed": 1,
          "roles": {}
        }
        """;
        var path = WriteTemp(doc);
        var file = MovePlanFile.Load(path, out var error);

        Assert.Null(file);
        Assert.NotNull(error);
    }

    [Fact]
    public void ParsesFromStringWithSourceLabel()
    {
        var file = MovePlanFile.Parse(ValidDoc, "pasted text", out var error);

        Assert.Null(error);
        Assert.NotNull(file);
        Assert.NotEmpty(file!.Roles);
    }

    [Fact]
    public void ParseLabelsSchemaMismatchWithSource()
    {
        var doc = ValidDoc.Replace("moveplan-1", "moveplan-9", StringComparison.Ordinal);

        var file = MovePlanFile.Parse(doc, "pasted text", out var error);

        Assert.Null(file);
        Assert.Equal(
            "pasted text: unsupported schemaVersion 'moveplan-9', expected 'moveplan-1'", error);
    }

    [Fact]
    public void ParseLabelsMalformedJsonWithSource()
    {
        var file = MovePlanFile.Parse("{ not valid json", "pasted text", out var error);

        Assert.Null(file);
        Assert.NotNull(error);
        Assert.StartsWith("pasted text: failed to parse moveplan json:", error);
    }

    // --- Importer -----------------------------------------------------------------------------

    private static MovePlanEntry MakeEntry(uint stateId, string name = "Mechanic",
        float? stateEnter = 2f, float? stateDuration = 8f, string @ref = "Waymark",
        int refParam = 1, float offset1 = 3f, float offset2 = -1f, float radius = 1.5f) =>
        new(stateId, name, stateEnter, stateDuration, @ref, refParam, offset1, offset2, radius,
            Confidence: 1f, Multimodal: false, Samples: 10);

    private static MovePlanFile MakeFile(string module, params (string Role, MovePlanEntry[] Entries)[] roles) =>
        new(module, 1, roles.ToDictionary(r => r.Role, r => r.Entries.ToList()));

    [Fact]
    public void ImportProducesEntryInCorrectRoleLaneWithExpectedFields()
    {
        var entry = MakeEntry(0x1234u, name: "Puddle", stateEnter: 5f, stateDuration: 7f,
            @ref: "Waymark", refParam: 2, offset1: 4f, offset2: -2f, radius: 1.25f);
        var file = MakeFile("TestModule", ("H1", [entry]));
        var plan = new CoordinationPlan("test", typeof(object));

        var result = MovePlanImporter.Import(file, plan);

        var lane = result.Plan.Movement[(int)PartyRolesConfig.Assignment.H1];
        var imported = Assert.Single(lane);
        Assert.Equal(0x1234u, imported.StateID);
        Assert.Equal(0f, imported.TimeSinceActivation);
        Assert.Equal(7f, imported.WindowLength);

        var value = Assert.IsType<CoordinationValue>(imported.Value);
        Assert.Equal(CoordinationDirective.GoTo, value.Option);
        Assert.Equal(PositionRef.Waymark, value.Ref);
        Assert.Equal(2, value.RefParam);
        Assert.Equal(4f, value.Offset1);
        Assert.Equal(-2f, value.Offset2);
        Assert.Equal(1.25f, value.Radius);
        Assert.False(value.Hard);
        Assert.Equal(2f, value.Weight); // untouched default
        Assert.Equal("moveplan TestModule 1234 H1", value.LearnedId);

        Assert.Equal(0, result.ReplacedCount);
        Assert.Single(result.ImportedByRole);
        Assert.Equal((PartyRolesConfig.Assignment.H1, 1), result.ImportedByRole[0]);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void MissingStateDurationDefaultsWindowLengthToTen()
    {
        var entry = MakeEntry(0x10u, stateDuration: null);
        var file = MakeFile("TestModule", ("MT", [entry]));
        var plan = new CoordinationPlan("test", typeof(object));

        var result = MovePlanImporter.Import(file, plan);

        var imported = Assert.Single(result.Plan.Movement[(int)PartyRolesConfig.Assignment.MT]);
        Assert.Equal(10f, imported.WindowLength);
    }

    [Fact]
    public void MissingStateEnterYieldsZeroDelayAndWarning()
    {
        var entry = MakeEntry(0x10u, name: "NoTimingMech", stateEnter: null);
        var file = MakeFile("TestModule", ("MT", [entry]));
        var plan = new CoordinationPlan("test", typeof(object));

        var result = MovePlanImporter.Import(file, plan);

        var imported = Assert.Single(result.Plan.Movement[(int)PartyRolesConfig.Assignment.MT]);
        Assert.Equal(0f, imported.TimeSinceActivation);
        Assert.Contains(result.Warnings, w => w.Contains("NoTimingMech"));
    }

    [Fact]
    public void UnknownRoleLabelWarnsAndSkipsWithoutTouchingAnyLane()
    {
        var entry = MakeEntry(0x10u);
        var file = MakeFile("TestModule", ("Bard4", [entry]));
        var plan = new CoordinationPlan("test", typeof(object));

        var result = MovePlanImporter.Import(file, plan);

        Assert.All(result.Plan.Movement, lane => Assert.Empty(lane));
        Assert.Empty(result.ImportedByRole);
        Assert.Contains(result.Warnings, w => w.Contains("Bard4"));
    }

    // Command-level guard seam (fix wave: empty-import guard): when every role label in the file
    // fails to map, MovePlanImporter.Import still returns a clone with prior "moveplan " entries
    // stripped (RemoveExistingMovePlanEntries runs unconditionally before role resolution) - that
    // clone must NEVER be the thing MovePlanCommand persists. ImportedByRole.Count == 0 is the
    // signal MovePlanCommand checks to skip TryModifyPlan entirely and leave the STORED plan (this
    // test's untouched 'plan', not 'result.Plan') as-is. This test pins both halves of that
    // contract: the discardable clone is emptied, but the caller's own plan reference never is.
    [Fact]
    public void AllRolesUnmappableEmptiesTheDiscardableCloneButNeverTheInputPlan()
    {
        var stale = new CoordinationValue
        {
            Option = CoordinationDirective.GoTo,
            LearnedId = "moveplan TestModule 10 MT",
        };
        var plan = new CoordinationPlan("test", typeof(object));
        plan.Movement[(int)PartyRolesConfig.Assignment.MT].Add(new(stale)
        {
            StateID = 0x10,
            TimeSinceActivation = 0f,
            WindowLength = 8f,
        });

        var entry = MakeEntry(0x20u);
        var file = MakeFile("TestModule", ("Bard4", [entry])); // only an unknown role label

        var result = MovePlanImporter.Import(file, plan);

        // the returned clone lost its prior moveplan entry...
        Assert.Empty(result.Plan.Movement[(int)PartyRolesConfig.Assignment.MT]);
        Assert.Equal(1, result.ReplacedCount);
        // ...but nothing new was imported, which is exactly what tells MovePlanCommand to discard
        // result.Plan and never call TryModifyPlan with it.
        Assert.Empty(result.ImportedByRole);
        // the caller's original plan is untouched regardless of what the command decides
        Assert.Single(plan.Movement[(int)PartyRolesConfig.Assignment.MT]);
    }

    [Fact]
    public void UnassignedRoleLabelIsTreatedAsUnknown()
    {
        var entry = MakeEntry(0x10u);
        var file = MakeFile("TestModule", ("Unassigned", [entry]));
        var plan = new CoordinationPlan("test", typeof(object));

        var result = MovePlanImporter.Import(file, plan);

        Assert.All(result.Plan.Movement, lane => Assert.Empty(lane));
        Assert.Contains(result.Warnings, w => w.Contains("Unassigned"));
    }

    [Fact]
    public void UnknownRefWarnsAndSkipsEntryWithoutFailingWholeImport()
    {
        var good = MakeEntry(0x10u, name: "Good");
        var bad = MakeEntry(0x20u, name: "Bad", @ref: "NotARealRef");
        var file = MakeFile("TestModule", ("MT", [good, bad]));
        var plan = new CoordinationPlan("test", typeof(object));

        var result = MovePlanImporter.Import(file, plan);

        var imported = Assert.Single(result.Plan.Movement[(int)PartyRolesConfig.Assignment.MT]);
        Assert.Equal(0x10u, imported.StateID);
        Assert.Contains(result.Warnings, w => w.Contains("Bad") && w.Contains("NotARealRef"));
    }

    [Fact]
    public void ReimportReplacesPriorMovePlanEntriesWithoutDuplicating()
    {
        var entryV1 = MakeEntry(0x10u, offset1: 1f);
        var fileV1 = MakeFile("TestModule", ("MT", [entryV1]));
        var plan = new CoordinationPlan("test", typeof(object));
        var afterFirst = MovePlanImporter.Import(fileV1, plan).Plan;

        var entryV2 = MakeEntry(0x10u, offset1: 99f);
        var fileV2 = MakeFile("TestModule", ("MT", [entryV2]));
        var result = MovePlanImporter.Import(fileV2, afterFirst);

        var lane = result.Plan.Movement[(int)PartyRolesConfig.Assignment.MT];
        var imported = Assert.Single(lane);
        Assert.Equal(99f, ((CoordinationValue)imported.Value).Offset1);
        Assert.Equal(1, result.ReplacedCount);
    }

    [Fact]
    public void ReimportDoesNotTouchHandAuthoredEntries()
    {
        var handAuthored = new CoordinationValue { Option = CoordinationDirective.GoTo, Offset1 = 42f };
        var plan = new CoordinationPlan("test", typeof(object));
        plan.Movement[(int)PartyRolesConfig.Assignment.MT].Add(new(handAuthored)
        {
            StateID = 0x99,
            TimeSinceActivation = 3f,
            WindowLength = 5f,
        });

        var entry = MakeEntry(0x10u);
        var file = MakeFile("TestModule", ("MT", [entry]));
        var result = MovePlanImporter.Import(file, plan);

        var lane = result.Plan.Movement[(int)PartyRolesConfig.Assignment.MT];
        Assert.Equal(2, lane.Count);
        Assert.Contains(lane, e => ReferenceEquals(e.Value, handAuthored));
        Assert.Equal(0, result.ReplacedCount);
    }

    [Fact]
    public void ImportDoesNotMutateInputPlan()
    {
        var plan = new CoordinationPlan("test", typeof(object));
        var entry = MakeEntry(0x10u);
        var file = MakeFile("TestModule", ("MT", [entry]));

        MovePlanImporter.Import(file, plan);

        Assert.Empty(plan.Movement[(int)PartyRolesConfig.Assignment.MT]);
    }
}
