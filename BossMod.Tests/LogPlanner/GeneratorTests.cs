using System.Linq;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class GeneratorTests
{
    private sealed class FakeEncounter;

    private static StateMachine BuildSM()
    {
        StateMachine.State s2 = new() { ID = 0x00000002u, Duration = 10, Name = "S2" };
        StateMachine.State s1 = new()
        {
            ID = 0x00000001u,
            Duration = 10,
            Name = "S1",
            NextStates = [s2],
        };
        StateMachine.State s3 = new() { ID = 0x01000001u, Duration = 300, Name = "S3" };
        return new([new(s1, "P1", 20), new(s3, "P2", 300)]);
    }

    private static RaalmFight WarFight() => new()
    {
        FightId = 1,
        DurationMS = 320_000,
        Phases =
        [
            new() { TimestampMS = 1, Name = "P1" },
            new() { TimestampMS = 20_000, Name = "P2" },
        ],
        Composition = ["warrior-warrior"],
        Players = [new()
        {
            ClassSlug = "warrior", SpecSlug = "warrior-warrior",
            Casts =
            [
                new() { SpellId = (long)WAR.AID.Holmgang, TimestampMS = 30_000 },
                new() { SpellId = RaalmCast.ItemIdBase + 1049236, TimestampMS = 5_000 }, // potion
                new() { SpellId = 999_999, TimestampMS = 6_000 }, // unmappable
            ],
        }],
    };

    private static GeneratedPlan GenerateWarFight() => LogPlanGenerator.Generate(
        typeof(FakeEncounter), 100, Class.WAR, SyntheticModules.StandardType,
        WarFight(), "R1", BuildSM(), SyntheticModules.Build());

    // single delayed cast of a track whose RESOLVED option carries Cooldown = 0 (a scheduling
    // option, not the ability's real recharge) while the track's other, unresolved option
    // carries the real cooldown (120s) - regression for hold detection going inert when it uses
    // the resolved option's own Cooldown instead of the track-wide max.
    private static RaalmFight HoldTrackFight() => new()
    {
        FightId = 2,
        DurationMS = 320_000,
        Phases =
        [
            new() { TimestampMS = 1, Name = "P1" },
            new() { TimestampMS = 20_000, Name = "P2" },
        ],
        Composition = ["warrior-warrior"],
        Players = [new()
        {
            ClassSlug = "warrior", SpecSlug = "warrior-warrior",
            Casts = [new() { SpellId = 777300, TimestampMS = 50_000 }], // past opener slack (30s)
        }],
    };

    [Fact]
    public void GeneratorHoldDetectionUsesTrackMaxCooldownNotResolvedOptionCooldown()
    {
        var g = LogPlanGenerator.Generate(
            typeof(FakeEncounter), 100, Class.WAR, SyntheticModules.StandardType,
            HoldTrackFight(), "R2", BuildSM(), SyntheticModules.Build());

        var stdModule = g.Plan.Modules.First(m => m.Type == SyntheticModules.StandardType);
        var trackIndex = stdModule.Definition.Configs.FindIndex(c => c.InternalName == "HoldTrack");
        Assert.True(trackIndex >= 0, "HoldTrack registered");
        Assert.NotEmpty(stdModule.Tracks[trackIndex]);
    }

    [Fact]
    public void GeneratorEmitsPlan()
    {
        var g = GenerateWarFight();
        Assert.Equal(Class.WAR, g.Plan.Class);
        Assert.Equal(100, g.Plan.Level);
        Assert.True(g.Plan.Guid.Length > 0, "guid assigned");
        Assert.Equal(2, g.Plan.PhaseDurations.Count);
        Assert.Equal(2, g.Plan.Modules.Count);
        Assert.True(g.Plan.Modules.Any(m => m.Type == SyntheticModules.UtilityType),
            "utility module present");
        Assert.True(g.Plan.Modules.Any(m => m.Type == SyntheticModules.StandardType),
            "standard module present");
        Assert.True(!g.UsedFallbackAnchoring, "phase-aligned");
    }

    [Fact]
    public void GeneratorDefensiveEntry()
    {
        var g = GenerateWarFight();
        // Holmgang at 30s = 10s into P2, minus 1s lead -> S3 delay ~9
        var entries = g.Plan.Modules.SelectMany(m => m.Tracks.SelectMany(t => t)).ToList();
        Assert.True(entries.Count >= 2, "holmgang + potion entries");
        var holm = entries.Find(e => e.StateID == 0x01000001u && e.TimeSinceActivation > 5);
        Assert.True(holm.StateID != 0, "holmgang anchored in P2 state");
        Assert.Equal(10f, holm.WindowLength);
    }

    [Fact]
    public void GeneratorReportsUnmapped()
    {
        var g = GenerateWarFight();
        Assert.Single(g.UnmappedActions);
        Assert.True(g.UnmappedActions[0].Contains("999999"), "spell id in report");
    }
}
