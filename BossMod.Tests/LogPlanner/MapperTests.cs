using System;
using System.Collections.Generic;
using BossMod.Autorotation;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

// Exercises LogActionMapper against a synthetic module dictionary (its test seam) instead of
// RotationModuleRegistry.Modules — building the real registry requires live game data (Lumina),
// which is unavailable in headless test runs. Shapes mirror the real ClassWARUtility tracks.
public class MapperTests
{
    private sealed class FakeUtilityModule;
    private sealed class FakeStandardModule;

    private enum FakeOption { None, A, B }

    private static StrategyConfigTrack Track_(
        string name, StrategyOption[] options, ActionID[] actions)
    {
        var track = new StrategyConfigTrack(typeof(FakeOption), name, name, 0, typeof(object));
        track.Options.AddRange(options);
        track.AssociatedActions.AddRange(actions);
        return track;
    }

    private static readonly ActionID FallbackSingleAction = new(ActionType.Spell, 777001u);
    private static readonly ActionID FallbackAmbiguousAction = new(ActionType.Spell, 777002u);
    private static readonly ActionID FallbackNoneAction = new(ActionType.Spell, 777003u);
    private static readonly ActionID DualClaimAction = new(ActionType.Spell, 777100u);

    private static Dictionary<Type, RotationModuleRegistry.Entry> Modules()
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

        // fallback tracks: AssociatedActions.Count != Options.Count - 1, forcing option
        // resolution through the level-filter branch instead of the index convention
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

        var std = new RotationModuleDefinition(
            "Standard WAR", "", "Standard rotation", "test",
            RotationModuleQuality.Good, BitMask.Build((int)Class.WAR), 100);
        std.Configs.Add(Track_("Potion",
            [new("None", ""), new("Use", "") { Cooldown = 270, Effect = 30 }],
            [new ActionID(ActionType.Item, 1049235u)]));
        std.Configs.Add(Track_("SharedStd",
            [new("None", ""), new("UseStd", "")], [DualClaimAction]));

        // standard module first, so the utility preference in Resolve is load-bearing
        return new()
        {
            [typeof(FakeStandardModule)] = new(std, (m, a) => null!),
            [typeof(FakeUtilityModule)] = new(util, (m, a) => null!),
        };
    }

    private static LogActionMapper Mapper(int level = 100) =>
        new(Class.WAR, level, typeof(FakeStandardModule), Modules());

    [Fact]
    public void MapperDefensiveResolvesToUtility()
    {
        var holmgang = Mapper().Resolve(ActionID.MakeSpell(WAR.AID.Holmgang));
        Assert.True(holmgang != null, "holmgang mapped");
        Assert.True(holmgang!.Binding.IsUtility, "holmgang bound to utility module");
        Assert.True(holmgang.OptionIndex > 0, "non-disabled option chosen");
    }

    [Fact]
    public void MapperLevelGatedOption()
    {
        var dmn = Mapper().Resolve(ActionID.MakeSpell(WAR.AID.Damnation)); // 92+ upgrade
        Assert.True(dmn != null, "damnation mapped");
        Assert.Equal("Damnation", dmn!.Option.InternalName);
    }

    [Fact]
    public void MapperUnknownActionNull()
    {
        Assert.True(Mapper().Resolve(new ActionID(ActionType.Spell, 999999u)) == null,
            "unknown -> null");
    }

    [Fact]
    public void MapperModuleStack()
    {
        var m = Mapper();
        Assert.True(m.ModuleTypes.Contains(typeof(FakeStandardModule)),
            "stack contains standard module");
        Assert.True(m.ModuleTypes.Contains(typeof(FakeUtilityModule)),
            "stack contains utility module");
    }

    [Fact]
    public void MapperPotionTrack()
    {
        var potion = Mapper().ResolvePotion();
        Assert.True(potion != null, "potion track resolved");
        Assert.False(potion!.Binding.IsUtility, "potion bound to standard module");
        Assert.Equal("Use", potion.Option.InternalName);
    }

    [Fact]
    public void MapperFallbackSingleValid()
    {
        var mapped = Mapper().Resolve(FallbackSingleAction);
        Assert.True(mapped != null, "single level-valid option resolved");
        Assert.Equal("Late", mapped!.Option.InternalName);
        Assert.False(mapped.Ambiguous, "single valid option is unambiguous");
    }

    [Fact]
    public void MapperFallbackAmbiguous()
    {
        var mapped = Mapper().Resolve(FallbackAmbiguousAction);
        Assert.True(mapped != null, "ambiguous track still resolves");
        Assert.Equal("A", mapped!.Option.InternalName);
        Assert.Equal(1, mapped.OptionIndex);
        Assert.True(mapped.Ambiguous, "two level-valid options flagged ambiguous");
    }

    [Fact]
    public void MapperFallbackNoneValid()
    {
        Assert.True(Mapper().Resolve(FallbackNoneAction) == null,
            "no level-valid option -> null");
    }

    [Fact]
    public void MapperDualClaimPrefersUtility()
    {
        var mapped = Mapper().Resolve(DualClaimAction);
        Assert.True(mapped != null, "dual-claimed action resolved");
        Assert.True(mapped!.Binding.IsUtility, "utility binding preferred over standard");
        Assert.Equal("Use", mapped.Option.InternalName);
    }
}
