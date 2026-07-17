using System.Linq;
using BossMod.Autorotation;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class ValidatorTests
{
    private sealed class FakeEncounter;

    // Synthetic "Holmgang" track (index 1): Options[1] Cooldown=240, MinLevel=42, Effect=0
    // (default) - used for recharge/min-level facts, matches the real WAR Holmgang cooldown so
    // the brief's original test timings (10s/60s apart, and 10s/300s apart) carry over unchanged.
    private static readonly RotationModuleRegistry.Entry UtilityEntry =
        SyntheticModules.Build()[SyntheticModules.UtilityType];

    private static readonly int HolmgangTrack = UtilityEntry.Definition.Configs.FindIndex(c =>
        c is StrategyConfigTrack t
        && t.AssociatedActions.Contains(ActionID.MakeSpell(WAR.AID.Holmgang)));

    private const int HolmgangOption = 1;

    // "Vengeance" track (index 0): Options[1] Cooldown=120, Effect=15, MinLevel=38 - the
    // Holmgang option has Effect=0, so party-overlap facts (which require Effect > 0) use this
    // track instead, per task-10 amendment B.
    private const int VengeanceTrack = 0;
    private const int VengeanceOption = 1;

    private static StateMachine BuildSM()
    {
        StateMachine.State s1 = new() { ID = 0x00000001u, Duration = 600, Name = "S1" };
        return new([new(s1, "P1", 600)]);
    }

    private static (Plan Plan, StateMachineTree Tree) PlanWithEntries(
        int trackIndex, int option, int level, params float[] times)
    {
        var plan = new Plan("test", typeof(FakeEncounter))
        {
            Guid = "g",
            Class = Class.WAR,
            Level = level,
        };
        var mi = plan.AddModule(
            SyntheticModules.UtilityType, UtilityEntry.Definition, UtilityEntry.Builder);
        foreach (var t in times)
        {
            plan.Modules[mi].Tracks[trackIndex].Add(new(new StrategyValueTrack { Option = option })
            {
                StateID = 0x00000001u,
                TimeSinceActivation = t,
                WindowLength = 10,
            });
        }
        return (plan, new StateMachineTree(BuildSM()));
    }

    [Fact]
    public void RechargeViolationFlagged()
    {
        // 50s apart, Holmgang cooldown is 240s -> violation
        var (plan, tree) = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10, 60);
        var issues = LogPlanValidator.Validate(plan, tree);
        Assert.True(issues.Any(i => i.Severity == "error" && i.Message.Contains("cooldown")),
            "recharge violation flagged");
    }

    [Fact]
    public void CleanPlanHasNoErrors()
    {
        // 290s apart, Holmgang cooldown is 240s -> no violation
        var (plan, tree) = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10, 300);
        Assert.Equal(0, LogPlanValidator.Validate(plan, tree).Count(i => i.Severity == "error"));
    }

    [Fact]
    public void MinLevelViolationFlagged()
    {
        // Holmgang option requires level 42, plan is level 10 -> violation
        var (plan, tree) = PlanWithEntries(HolmgangTrack, HolmgangOption, 10, 10);
        var issues = LogPlanValidator.Validate(plan, tree);
        Assert.True(issues.Any(i => i.Severity == "error" && i.Message.Contains("needs level")),
            "min level violation flagged");
    }

    [Fact]
    public void OrphanStateFlagged()
    {
        var (plan, tree) = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10);
        var e = plan.Modules[0].Tracks[HolmgangTrack][0];
        e.StateID = 0xDEADBEEFu;
        plan.Modules[0].Tracks[HolmgangTrack][0] = e;
        Assert.True(LogPlanValidator.Validate(plan, tree)
            .Any(i => i.Severity == "warning" && i.Message.Contains("unknown state")),
            "orphan state flagged");
    }

    [Fact]
    public void PartyOverlapFlaggedAcrossClasses()
    {
        // two different classes with an Effect>0 utility entry 2s apart -> warning
        var (planA, tree) = PlanWithEntries(VengeanceTrack, VengeanceOption, 100, 10);
        var (planB, _) = PlanWithEntries(VengeanceTrack, VengeanceOption, 100, 12);
        planB.Class = Class.PLD;
        var issues = LogPlanValidator.ValidateParty([(Class.WAR, planA), (Class.PLD, planB)], tree);
        Assert.True(issues.Any(i => i.Severity == "warning" && i.Message.Contains("overlap")),
            "cross-class overlap flagged");
    }

    [Fact]
    public void PartyOverlapCleanWhenStaggered()
    {
        var (planA, tree) = PlanWithEntries(VengeanceTrack, VengeanceOption, 100, 10);
        var (planC, _) = PlanWithEntries(VengeanceTrack, VengeanceOption, 100, 60);
        planC.Class = Class.PLD;
        var issues = LogPlanValidator.ValidateParty([(Class.WAR, planA), (Class.PLD, planC)], tree);
        Assert.Equal(0, issues.Count(i => i.Message.Contains("overlap")));
    }
}
