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

        var std = new RotationModuleDefinition(
            "Standard WAR", "", "Standard rotation", "test",
            RotationModuleQuality.Good, BitMask.Build((int)Class.WAR), 100);
        std.Configs.Add(Track_("Potion",
            [new("None", ""), new("Use", "") { Cooldown = 270, Effect = 30 }],
            [new ActionID(ActionType.Item, 1049235u)]));

        return new()
        {
            [typeof(FakeUtilityModule)] = new(util, (m, a) => null!),
            [typeof(FakeStandardModule)] = new(std, (m, a) => null!),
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
}
