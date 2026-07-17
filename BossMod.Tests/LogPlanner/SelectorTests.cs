using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class SelectorTests
{
    // build a synthetic spec-ranking file for one job with given (reportId, fightId, comp, deaths)
    private static RaalmSpecRanking File_(
        string spec, params (string Rep, int Fight, string[] Comp, int Deaths)[] fights)
        => new()
        {
            SpecSlug = spec,
            Reports = [.. fights.GroupBy(f => f.Rep).Select(g => new RaalmReport
            {
                ReportId = g.Key,
                Fights = [.. g.Select(f => new RaalmFight
                {
                    FightId = f.Fight,
                    DurationMS = 1_000_000,
                    Composition = [.. f.Comp],
                    Players = [new RaalmPlayer
                    {
                        ClassSlug = spec.Split('-')[0], SpecSlug = spec,
                        Casts = [new RaalmCast { SpellId = 118, TimestampMS = 100 }],
                        Deaths = [.. Enumerable.Repeat(
                            JsonDocument.Parse("{}").RootElement, f.Deaths)],
                    }],
                })],
            })],
        };

    private static readonly string[] CompAB = ["bard-bard", "sage-sage"];

    [Fact]
    public void SelectorJoinsAcrossFiles()
    {
        var files = new Dictionary<Class, RaalmSpecRanking>
        {
            [Class.BRD] = File_("bard-bard", ("R1", 7, CompAB, 0), ("R2", 1, CompAB, 0)),
            [Class.SGE] = File_("sage-sage", ("R1", 7, CompAB, 0)),
        };
        var ranked = LogCandidateSelector.Rank(files, [Class.BRD, Class.SGE]);
        Assert.True(ranked.Count >= 2, "both reports are candidates");
        Assert.Equal("R1", ranked[0].ReportId);
        Assert.Equal(2, ranked[0].Coverage);
        Assert.Equal(1, ranked[1].Coverage);
    }

    [Fact]
    public void SelectorSkipsDeaths()
    {
        var files = new Dictionary<Class, RaalmSpecRanking>
        {
            [Class.BRD] = File_("bard-bard", ("R1", 7, CompAB, 2), ("R2", 1, CompAB, 0)),
        };
        var ranked = LogCandidateSelector.Rank(files, [Class.BRD]);
        Assert.Single(ranked);
        Assert.Equal("R2", ranked[0].ReportId);
    }

    [Fact]
    public void SelectorCompMatchMultiset()
    {
        string[] comp = ["bard-bard", "bard-bard", "sage-sage"];
        Assert.Equal(2, LogCandidateSelector.CompMatchScore(comp, [Class.BRD, Class.BRD]));
        Assert.Equal(1, LogCandidateSelector.CompMatchScore(comp, [Class.BRD, Class.WAR]));
    }

    [Fact]
    public void SelectorFillins()
    {
        var files = new Dictionary<Class, RaalmSpecRanking>
        {
            [Class.BRD] = File_("bard-bard", ("R1", 7, CompAB, 0)),
            [Class.SGE] = File_("sage-sage", ("R9", 3, CompAB, 0)),
        };
        var ranked = LogCandidateSelector.Rank(files, [Class.BRD, Class.SGE]);
        var chosen = ranked[0]; // R1, covers BRD only
        var fill = LogCandidateSelector.FillIns(files, [Class.BRD, Class.SGE], chosen);
        Assert.Single(fill);
        Assert.Equal("R9", fill[Class.SGE].ReportId);
    }
}
