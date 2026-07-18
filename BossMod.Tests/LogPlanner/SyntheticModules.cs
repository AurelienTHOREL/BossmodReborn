using System;
using System.Collections.Generic;
using BossMod.Autorotation;

namespace BossMod.Tests.LogPlanner;

// Synthetic module registry shared by tests that exercise LogPlanner components against
// LogActionMapper's test seam (IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>) instead
// of RotationModuleRegistry.Modules — building the real registry requires live game data
// (Lumina), which is unavailable in headless test runs. Shapes mirror the real ClassWARUtility
// tracks.
internal static class SyntheticModules
{
    private sealed class FakeUtilityModule;
    private sealed class FakeStandardModule;

    private enum FakeOption { None, A, B }

    internal static readonly Type UtilityType = typeof(FakeUtilityModule);
    internal static readonly Type StandardType = typeof(FakeStandardModule);

    // fallback tracks: AssociatedActions.Count != Options.Count - 1, forcing option
    // resolution through the level-filter branch instead of the index convention
    internal static readonly ActionID FallbackSingleAction = new(ActionType.Spell, 777001u);
    internal static readonly ActionID FallbackAmbiguousAction = new(ActionType.Spell, 777002u);
    internal static readonly ActionID FallbackNoneAction = new(ActionType.Spell, 777003u);
    internal static readonly ActionID DualClaimAction = new(ActionType.Spell, 777100u);

    // fallback track shaped like a real potion/burst-window track: a single associated action
    // mapped against 2 non-default options, one of which (the scheduling option) has Cooldown = 0
    // and the other (the direct-cast option) carries the real recharge time - the fallback must
    // pick the latter, not Options[1] by position.
    internal static readonly ActionID BurstWindowAction = new(ActionType.Spell, 777200u);

    // convention track (2 associated actions <-> 2 non-default options) where the action actually
    // being resolved maps to a Cooldown = 0 option, while the track's OTHER option carries the
    // ability's real cooldown - exercises TrackMaxCooldown independent of the resolved option.
    internal static readonly ActionID HoldTrackZeroAction = new(ActionType.Spell, 777300u);
    internal static readonly ActionID HoldTrackBigAction = new(ActionType.Spell, 777301u);

    private static StrategyConfigTrack Track_(
        string name, StrategyOption[] options, ActionID[] actions)
    {
        var track = new StrategyConfigTrack(typeof(FakeOption), name, name, 0, typeof(object));
        track.Options.AddRange(options);
        track.AssociatedActions.AddRange(actions);
        return track;
    }

    internal static Dictionary<Type, RotationModuleRegistry.Entry> Build()
    {
        var util = new RotationModuleDefinition(
            "Utility: WAR", "", "Utility for planner", "test",
            RotationModuleQuality.Good, BitMask.Build((int)Class.WAR), 100);
        util.Configs.Add(Track_("Vengeance",
            [new("None", ""),
             new("Vengeance", "") { Cooldown = 120, Effect = 15, MinLevel = 38, MaxLevel = 91 },
             new("Damnation", "") { Cooldown = 120, Effect = 15, MinLevel = 92 }],
            [ActionID.MakeSpell(WAR.AID.Vengeance), ActionID.MakeSpell(WAR.AID.Damnation)]));
        util.Configs.Add(Track_("Holmgang",
            [new("None", ""), new("Holmgang", "") { Cooldown = 240, MinLevel = 42 }],
            [ActionID.MakeSpell(WAR.AID.Holmgang)]));
        util.Configs.Add(Track_("FallbackSingle",
            [new("None", ""),
             new("Early", "") { MinLevel = 1, MaxLevel = 90 },
             new("Late", "") { MinLevel = 92 }],
            [FallbackSingleAction]));
        util.Configs.Add(Track_("FallbackAmbiguous",
            [new("None", ""), new("A", ""), new("B", "")],
            [FallbackAmbiguousAction]));
        util.Configs.Add(Track_("FallbackNone",
            [new("None", ""), new("High", "") { MinLevel = 200 }],
            [FallbackNoneAction, new ActionID(ActionType.Spell, 777004u)]));
        util.Configs.Add(Track_("SharedUtil",
            [new("None", ""), new("Use", "")], [DualClaimAction]));
        // party-wide mitigation track: name matches LogPlanValidator's party-mit whitelist, so
        // party-overlap facts use this while self-only Vengeance above must never trigger them
        util.Configs.Add(Track_("ShakeItOff",
            [new("None", ""), new("Use", "") { Cooldown = 90, Effect = 30 }],
            [ActionID.MakeSpell(WAR.AID.ShakeItOff)]));

        var std = new RotationModuleDefinition(
            "Standard WAR", "", "Standard rotation", "test",
            RotationModuleQuality.Good, BitMask.Build((int)Class.WAR), 100);
        std.Configs.Add(Track_("Potion",
            [new("None", ""), new("Use", "") { Cooldown = 270, Effect = 30 }],
            [new ActionID(ActionType.Item, 1049235u)]));
        std.Configs.Add(Track_("SharedStd",
            [new("None", ""), new("UseStd", "")], [DualClaimAction]));
        // offensive (non-utility) tracks: hold detection only runs for these, so the
        // Cooldown = 0 vs TrackMaxCooldown distinction is only observable here in generator tests
        std.Configs.Add(Track_("BurstWindow",
            [new("Manual", ""),
             new("AlignBuffs", "") { Cooldown = 0 },
             new("Immediate", "") { Cooldown = 270 }],
            [BurstWindowAction]));
        std.Configs.Add(Track_("HoldTrack",
            [new("None", ""),
             new("Zero", "") { Cooldown = 0 },
             new("Big", "") { Cooldown = 120 }],
            [HoldTrackZeroAction, HoldTrackBigAction]));

        // standard module first, so the utility preference in Resolve is load-bearing
        return new()
        {
            [StandardType] = new(std, (m, a) => null!),
            [UtilityType] = new(util, (m, a) => null!),
        };
    }
}
