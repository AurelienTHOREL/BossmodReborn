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

    // "Vengeance" track (index 0): Options[1] Cooldown=120, Effect=15, MinLevel=38 - a personal
    // defensive; party-overlap facts must NOT fire for it despite Effect > 0.
    private const int VengeanceTrack = 0;
    private const int VengeanceOption = 1;

    // "ShakeItOff" track: whitelisted party mitigation - party-overlap facts use this
    private static readonly int ShakeItOffTrack = UtilityEntry.Definition.Configs.FindIndex(c =>
        c is StrategyConfigTrack t && t.InternalName == "ShakeItOff");
    private const int ShakeItOffOption = 1;

    private static StateMachine BuildSM()
    {
        StateMachine.State s1 = new() { ID = 0x00000001u, Duration = 600, Name = "S1" };
        return new([new(s1, "P1", 600)]);
    }

    private static StateMachine BuildTwoPhaseSM()
    {
        StateMachine.State s1 = new() { ID = 0x00000001u, Duration = 600, Name = "S1" };
        StateMachine.State s2 = new() { ID = 0x00000002u, Duration = 600, Name = "S2" };
        return new([new(s1, "P1", 600), new(s2, "P2", 600)]);
    }

    private static Plan PlanWithEntries(int trackIndex, int option, int level, params float[] times)
    {
        var plan = new Plan("test", typeof(FakeEncounter))
        {
            Guid = "g",
            Class = Class.WAR,
            Level = level,
        };
        plan.AddModule(SyntheticModules.UtilityType, UtilityEntry.Definition, UtilityEntry.Builder);
        foreach (var t in times)
            AddEntry(plan, trackIndex, option, 0x00000001u, t);
        return plan;
    }

    private static void AddEntry(Plan plan, int trackIndex, int option, uint stateId, float t)
        => plan.Modules[0].Tracks[trackIndex].Add(new(new StrategyValueTrack { Option = option })
        {
            StateID = stateId,
            TimeSinceActivation = t,
            WindowLength = 10,
        });

    [Fact]
    public void RechargeViolationFlagged()
    {
        // 50s apart, Holmgang cooldown is 240s -> violation
        var plan = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10, 60);
        var issues = LogPlanValidator.Validate(plan, BuildSM());
        Assert.True(issues.Any(i => i.Severity == "error" && i.Message.Contains("cooldown")),
            "recharge violation flagged");
    }

    [Fact]
    public void CleanPlanHasNoErrors()
    {
        // 290s apart, Holmgang cooldown is 240s -> no violation
        var plan = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10, 300);
        Assert.Equal(0, LogPlanValidator.Validate(plan, BuildSM()).Count(i => i.Severity == "error"));
    }

    [Fact]
    public void MinLevelViolationFlagged()
    {
        // Holmgang option requires level 42, plan is level 10 -> violation
        var plan = PlanWithEntries(HolmgangTrack, HolmgangOption, 10, 10);
        var issues = LogPlanValidator.Validate(plan, BuildSM());
        Assert.True(issues.Any(i => i.Severity == "error" && i.Message.Contains("needs level")),
            "min level violation flagged");
    }

    [Fact]
    public void OrphanStateFlagged()
    {
        var plan = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10);
        var e = plan.Modules[0].Tracks[HolmgangTrack][0];
        e.StateID = 0xDEADBEEFu;
        plan.Modules[0].Tracks[HolmgangTrack][0] = e;
        Assert.True(LogPlanValidator.Validate(plan, BuildSM())
            .Any(i => i.Severity == "warning" && i.Message.Contains("unknown state")),
            "orphan state flagged");
    }

    [Fact]
    public void CrossPhaseEntriesUseThePlanTimeline()
    {
        // Holmgang in P1 at 10s and P2 at 10s: the plan's phase durations put them 300s apart,
        // beyond the 240s cooldown - collapsing every phase onto t=0 would false-flag this
        var plan = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10);
        plan.PhaseDurations.AddRange([300f, 300f]);
        AddEntry(plan, HolmgangTrack, HolmgangOption, 0x00000002u, 10);
        Assert.Equal(0, LogPlanValidator.Validate(plan, BuildTwoPhaseSM())
            .Count(i => i.Severity == "error"));
    }

    [Fact]
    public void CrossPhaseViolationUsesPlanDurationsNotExpected()
    {
        // same entries, but the plan's P1 lasted only 100s -> 100s apart -> violation; the
        // module's expected 600s phase duration would hide it
        var plan = PlanWithEntries(HolmgangTrack, HolmgangOption, 100, 10);
        plan.PhaseDurations.AddRange([100f, 600f]);
        AddEntry(plan, HolmgangTrack, HolmgangOption, 0x00000002u, 10);
        Assert.True(LogPlanValidator.Validate(plan, BuildTwoPhaseSM())
            .Any(i => i.Severity == "error" && i.Message.Contains("cooldown")),
            "cross-phase recharge violation flagged");
    }

    [Fact]
    public void PartyOverlapFlaggedAcrossClasses()
    {
        // two different classes with a party-mit entry 2s apart -> warning
        var planA = PlanWithEntries(ShakeItOffTrack, ShakeItOffOption, 100, 10);
        var planB = PlanWithEntries(ShakeItOffTrack, ShakeItOffOption, 100, 12);
        planB.Class = Class.PLD;
        var issues = LogPlanValidator.ValidateParty([(Class.WAR, planA), (Class.PLD, planB)], BuildSM());
        Assert.True(issues.Any(i => i.Severity == "warning" && i.Message.Contains("overlap")),
            "cross-class overlap flagged");
    }

    [Fact]
    public void PartyOverlapCleanWhenStaggered()
    {
        var planA = PlanWithEntries(ShakeItOffTrack, ShakeItOffOption, 100, 10);
        var planC = PlanWithEntries(ShakeItOffTrack, ShakeItOffOption, 100, 60);
        planC.Class = Class.PLD;
        var issues = LogPlanValidator.ValidateParty([(Class.WAR, planA), (Class.PLD, planC)], BuildSM());
        Assert.Equal(0, issues.Count(i => i.Message.Contains("overlap")));
    }

    [Fact]
    public void PartyOverlapIgnoresPersonalDefensives()
    {
        // Vengeance has Effect > 0 but is self-targeted; two tanks popping personal defensives
        // together is normal play, not a mit-coverage disagreement
        var planA = PlanWithEntries(VengeanceTrack, VengeanceOption, 100, 10);
        var planB = PlanWithEntries(VengeanceTrack, VengeanceOption, 100, 12);
        planB.Class = Class.PLD;
        var issues = LogPlanValidator.ValidateParty([(Class.WAR, planA), (Class.PLD, planB)], BuildSM());
        Assert.Equal(0, issues.Count(i => i.Message.Contains("overlap")));
    }

    [Fact]
    public void PartyOverlapSeparatesEntriesInDifferentPhases()
    {
        // WAR mit at P1 t=10 vs PLD mit at P2 t=8: 600s expected phases put them ~600s apart -
        // collapsing phases onto t=0 would read them as 2s apart and false-flag an overlap
        var planA = PlanWithEntries(ShakeItOffTrack, ShakeItOffOption, 100, 10);
        var planB = PlanWithEntries(ShakeItOffTrack, ShakeItOffOption, 100);
        planB.Class = Class.PLD;
        AddEntry(planB, ShakeItOffTrack, ShakeItOffOption, 0x00000002u, 8);
        var issues = LogPlanValidator.ValidateParty(
            [(Class.WAR, planA), (Class.PLD, planB)], BuildTwoPhaseSM());
        Assert.Equal(0, issues.Count(i => i.Message.Contains("overlap")));
    }
}
