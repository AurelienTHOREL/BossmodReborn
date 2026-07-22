using System;
using System.Collections.Generic;
using System.Linq;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class MitPlanImporterTests
{
    private sealed class FakeEncounter;

    private static readonly Dictionary<Class, Type> StandardModules = new()
    {
        [Class.WAR] = SyntheticModules.StandardType,
    };

    private static MitPlanFile MakeFile(List<MitPlanEvent> events, bool feasible = true,
        int deficitCount = 0) =>
        new("TestModule", 0.1f, 1, feasible, events, deficitCount);

    private static MitPlanEvent MakeEvent(uint stateId, float t, float? stateEnter,
        List<MitPlanTool> tools, string name = "Mechanic") =>
        new(stateId, Aid: 0, Occurrence: 1, name, t, stateEnter, tools);

    private static MitPlanTool MakeTool(string job, uint aid, int slot = 0,
        string owner = "Alice") =>
        new(slot, owner, job, aid, "Tool");

    private static List<ImportedMitPlan> Import(List<MitPlanEvent> events, bool feasible = true,
        int deficitCount = 0) =>
        MitPlanImporter.Import(MakeFile(events, feasible, deficitCount), typeof(FakeEncounter),
            100, StandardModules, SyntheticModules.Build());

    [Fact]
    public void TwoToolsOneJobOneEventProduceOnePlanWithExpectedEntries()
    {
        var tools = new List<MitPlanTool>
        {
            MakeTool("WAR", (uint)WAR.AID.Vengeance),
            MakeTool("WAR", (uint)WAR.AID.Holmgang),
        };
        var ev = MakeEvent(0x01000001u, t: 12f, stateEnter: 2f, tools);

        var result = Import([ev]);

        Assert.Single(result);
        var war = result[0];
        Assert.Equal(Class.WAR, war.Cls);
        var entries = war.Plan.Modules.SelectMany(m => m.Tracks.SelectMany(tr => tr)).ToList();
        Assert.Equal(2, entries.Count);
        foreach (var entry in entries)
        {
            Assert.Equal(0x01000001u, entry.StateID);
            // 12 - 2 - LeadSeconds(1) = 9
            Assert.Equal(9f, entry.TimeSinceActivation);
            Assert.Equal(LogPlanGenerator.WindowSeconds, entry.WindowLength);
        }
    }

    [Fact]
    public void MissingStateEnterYieldsZeroDelayAndWarning()
    {
        var tools = new List<MitPlanTool> { MakeTool("WAR", (uint)WAR.AID.Holmgang) };
        var ev = MakeEvent(0x01000001u, t: 12f, stateEnter: null, tools, name: "NoStateEnterMech");

        var result = Import([ev]);

        var war = Assert.Single(result);
        var entries = war.Plan.Modules.SelectMany(m => m.Tracks.SelectMany(tr => tr)).ToList();
        var entry = Assert.Single(entries);
        Assert.Equal(0f, entry.TimeSinceActivation);
        Assert.Contains(war.Warnings, w => w.Contains("NoStateEnterMech"));
    }

    [Fact]
    public void UnknownAidGoesToUnmappedWithoutEntry()
    {
        var tools = new List<MitPlanTool> { MakeTool("WAR", 999999u) };
        var ev = MakeEvent(0x01000001u, t: 12f, stateEnter: 2f, tools);

        var result = Import([ev]);

        var war = Assert.Single(result);
        Assert.Empty(war.Plan.Modules.SelectMany(m => m.Tracks.SelectMany(tr => tr)));
        Assert.Contains(war.Unmapped, u => u.Contains("999999"));
    }

    [Fact]
    public void UnknownJobStringWarnsAndProducesNoPlanForIt()
    {
        var tools = new List<MitPlanTool>
        {
            MakeTool("WAR", (uint)WAR.AID.Holmgang),
            MakeTool("Blorp", (uint)WAR.AID.Vengeance),
        };
        var ev = MakeEvent(0x01000001u, t: 12f, stateEnter: 2f, tools);

        var result = Import([ev]);

        var war = Assert.Single(result);
        Assert.Equal(Class.WAR, war.Cls);
        Assert.Contains(war.Warnings, w => w.Contains("Blorp"));
    }

    [Fact]
    public void ZeroStateIdEventSkippedWithWarning()
    {
        var tools = new List<MitPlanTool> { MakeTool("WAR", (uint)WAR.AID.Holmgang) };
        var ev = MakeEvent(stateId: 0, t: 12f, stateEnter: 2f, tools, name: "TailMech");

        var result = Import([ev]);

        var war = Assert.Single(result);
        Assert.Empty(war.Plan.Modules.SelectMany(m => m.Tracks.SelectMany(tr => tr)));
        Assert.Contains(war.Warnings, w => w.Contains("TailMech"));
    }

    [Fact]
    public void InfeasibleFileAddsLeadingDeficitWarning()
    {
        var tools = new List<MitPlanTool> { MakeTool("WAR", (uint)WAR.AID.Holmgang) };
        var ev = MakeEvent(0x01000001u, t: 12f, stateEnter: 2f, tools);

        var result = Import([ev], feasible: false, deficitCount: 3);

        var war = Assert.Single(result);
        Assert.Contains("UNSATISFIABLE", war.Warnings[0]);
        Assert.Contains("3 deficits", war.Warnings[0]);
    }

    [Fact]
    public void JobWithoutStandardModuleEntryWarnsAndSkips()
    {
        var tools = new List<MitPlanTool>
        {
            MakeTool("WAR", (uint)WAR.AID.Holmgang),
            MakeTool("SGE", (uint)WAR.AID.Vengeance), // SGE not in StandardModules
        };
        var ev = MakeEvent(0x01000001u, t: 12f, stateEnter: 2f, tools);

        var result = Import([ev]);

        var war = Assert.Single(result);
        Assert.Equal(Class.WAR, war.Cls);
        Assert.Contains(war.Warnings, w => w.Contains("SGE"));
    }
}
