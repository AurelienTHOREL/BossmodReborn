using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class RaalmSlugsTests
{
    [Fact]
    public void SlugsAllCombatJobs()
    {
        Class[] jobs = [Class.PLD, Class.WAR, Class.DRK, Class.GNB, Class.WHM, Class.SCH,
            Class.AST, Class.SGE, Class.MNK, Class.DRG, Class.NIN, Class.SAM, Class.RPR,
            Class.VPR, Class.BRD, Class.MCH, Class.DNC, Class.BLM, Class.SMN, Class.RDM,
            Class.PCT];
        foreach (var j in jobs)
            Assert.True(RaalmSlugs.SpecSlug(j) != null, $"spec slug for {j}");
        Assert.Equal("bard-bard", RaalmSlugs.SpecSlug(Class.BRD)!);
        Assert.Equal("darkknight-darkknight", RaalmSlugs.SpecSlug(Class.DRK)!);
        Assert.True(RaalmSlugs.SpecSlug(Class.None) == null, "no slug for None");
    }

    [Fact]
    public void SlugsReverseLookup()
    {
        Assert.Equal(Class.SGE, RaalmSlugs.ClassBySpecSlug["sage-sage"]);
        Assert.Equal(Class.PLD, RaalmSlugs.ClassBySpecSlug["paladin-paladin"]);
    }

    [Fact]
    public void SlugsUrl()
    {
        Assert.Equal(
            "https://raalm.com/m-spec/data/spec_ranking_bard-bard_dancing-mad.json",
            RaalmSlugs.Url("bard-bard", "dancing-mad"));
    }
}
