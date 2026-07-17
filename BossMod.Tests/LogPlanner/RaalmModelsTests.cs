using System.IO;
using System.Linq;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class RaalmModelsTests
{
    [Fact]
    public void RaalmParseFixture()
    {
        using var s = File.OpenRead(TestData.FixturePath("raalm_trimmed.json"));
        var r = RaalmSpecRanking.Parse(s);
        Assert.True(r != null, "fixture parses");
        Assert.Equal("bard-bard", r!.SpecSlug);
        Assert.Equal("dancing-mad", r.BossSlug);
        Assert.Single(r.Reports);
        var f = r.Reports[0].Fights[0];
        Assert.Equal(8, f.Players.Count);
        Assert.Equal(8, f.Composition.Count);
        Assert.True(f.Phases.Count >= 2, "has phases");
        Assert.True(f.DurationMS > 60_000, "duration plausible");
        var ranked = f.RankedPlayer;
        Assert.True(ranked != null && ranked!.Casts!.Count > 100, "ranked player has casts");
        Assert.Equal(1, f.Players.Count(p => p.Casts != null));
    }

    [Fact]
    public void RaalmItemDecode()
    {
        var pot = new RaalmCast { SpellId = 34603667, TimestampMS = 114969 };
        Assert.True(pot.IsItem, "pot is item");
        Assert.Equal(1049235u, pot.ItemId);
        var spell = new RaalmCast { SpellId = 118 };
        Assert.True(!spell.IsItem, "spell not item");
    }

    [Fact]
    public void RaalmParseGarbage()
    {
        using var s = new MemoryStream("{\"nope\": true}"u8.ToArray());
        var r = RaalmSpecRanking.Parse(s);
        Assert.True(r == null || r.Reports.Count == 0, "garbage yields null or empty");
    }
}
