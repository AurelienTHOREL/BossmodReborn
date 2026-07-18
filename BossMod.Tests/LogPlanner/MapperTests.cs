using System.Linq;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

// Exercises LogActionMapper against SyntheticModules (its test seam) instead of
// RotationModuleRegistry.Modules — building the real registry requires live game data (Lumina),
// which is unavailable in headless test runs.
public class MapperTests
{
    private static LogActionMapper Mapper(int level = 100) =>
        new(Class.WAR, level, SyntheticModules.StandardType, SyntheticModules.Build());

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
        Assert.True(m.ModuleTypes.Contains(SyntheticModules.StandardType),
            "stack contains standard module");
        Assert.True(m.ModuleTypes.Contains(SyntheticModules.UtilityType),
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
        var mapped = Mapper().Resolve(SyntheticModules.FallbackSingleAction);
        Assert.True(mapped != null, "single level-valid option resolved");
        Assert.Equal("Late", mapped!.Option.InternalName);
        Assert.False(mapped.Ambiguous, "single valid option is unambiguous");
    }

    [Fact]
    public void MapperFallbackAmbiguous()
    {
        var mapped = Mapper().Resolve(SyntheticModules.FallbackAmbiguousAction);
        Assert.True(mapped != null, "ambiguous track still resolves");
        Assert.Equal("A", mapped!.Option.InternalName);
        Assert.Equal(1, mapped.OptionIndex);
        Assert.True(mapped.Ambiguous, "two level-valid options flagged ambiguous");
    }

    [Fact]
    public void MapperFallbackNoneValid()
    {
        Assert.True(Mapper().Resolve(SyntheticModules.FallbackNoneAction) == null,
            "no level-valid option -> null");
    }

    [Fact]
    public void MapperDualClaimPrefersUtility()
    {
        var mapped = Mapper().Resolve(SyntheticModules.DualClaimAction);
        Assert.True(mapped != null, "dual-claimed action resolved");
        Assert.True(mapped!.Binding.IsUtility, "utility binding preferred over standard");
        Assert.Equal("Use", mapped.Option.InternalName);
    }

    [Fact]
    public void MapperFallbackPrefersHighestCooldownOverPositionalIndex()
    {
        // [Manual, AlignBuffs(cd 0), Immediate(cd 270)]: Options[1] (AlignBuffs) must NOT win
        // just because it's first - the fallback should pick Immediate for its higher cooldown.
        var mapped = Mapper().Resolve(SyntheticModules.BurstWindowAction);
        Assert.True(mapped != null, "burst window action resolved");
        Assert.Equal("Immediate", mapped!.Option.InternalName);
    }

    [Fact]
    public void MapperTrackMaxCooldownIndependentOfResolvedOption()
    {
        // convention path resolves to the Cooldown = 0 "Zero" option, but the track's other
        // option ("Big", cd 120) must still drive TrackMaxCooldown for hold detection.
        var mapped = Mapper().Resolve(SyntheticModules.HoldTrackZeroAction);
        Assert.True(mapped != null, "hold-track zero action resolved");
        Assert.Equal("Zero", mapped!.Option.InternalName);
        Assert.Equal(0f, mapped.Option.Cooldown);
        Assert.Equal(120f, mapped.TrackMaxCooldown);
    }
}
