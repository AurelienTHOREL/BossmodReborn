using System.Collections.Generic;
using ReplayDump;
using Xunit;

namespace BossMod.Tests;

public class PullDataTests
{
    internal static PullData Sample() => new(
        new("3", "bmr", "/replays/a.log", 0, 0x4640u, "BossMod.Modules.Dawntrail.Savage.M09SVampFatale.M09SVampFatale", 1234, "2026.07.01.0000.0000", "abc1234", 512.3f, "wipe", 1u, 15.9f,
            [new(0x1000_0001ul, "Tank One", "WAR", "Tank", 100, 0)],
            new([100f, 100f], "ArenaBoundsCircle", 20f, null, null),
            new Dictionary<string, float[]> { ["A"] = [100f, 0f, 90f] }),
        [new(1u, "VampStomp", "raidwide", 0f, 12.5f, 0)],
        [new(0x1000_0001ul, 0u, true, [new(0f, 1u, [100f, 0f, 95f], 1.57f)])],
        [new(40001u, 0x4000_0001ul, false, 5f, 10f, 1u, [100f, 0f, 90f], 0f, [100f, 0f, 91f], 0.1f, null, [100f, 0f, 100f])],
        [new(12.5f, 1u, 40001u, 0x4000_0001ul, [100f, 0f, 91f], 0.1f, "mag", [new(0x1000_0001ul, [100f, 0f, 95f], 1.57f, 85000, 12000, 143000u, 168000u, 12000u, [new(1193u, 0x1000_0002ul, (ushort)0)])])],
        [new(0x1000_0001ul, 13f, 1u, [100f, 0f, 95f], 40001u)],
        [new(8f, 1u, 716u, 0x1000_0001ul, 0x1000_0001ul)]);

    [Fact]
    public void JsonRoundTrip_PreservesStructure()
    {
        var json = Sample().ToJson();
        Assert.Contains("\"schemaVersion\":\"3\"", json);
        Assert.Contains("\"damageEvents\"", json);
        Assert.Contains("\"dmgType\":\"mag\"", json);

        var back = PullData.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal("wipe", back.Meta.Outcome);
        Assert.Equal(1u, back.Meta.WipeStateId);
        Assert.Equal("Tank", back.Meta.Comp[0].Role);
        Assert.Single(back.Timeline);
        Assert.Single(back.DamageEvents);
        Assert.Equal(85000, back.DamageEvents[0].Targets[0].Taken);
        Assert.Equal(12000, back.DamageEvents[0].Targets[0].Absorbed);
        Assert.Single(back.Deaths);
        Assert.Single(back.Icons);
        Assert.Equal(716u, back.Icons[0].IconId);
        Assert.Equal(0x1000_0001ul, back.Icons[0].TargetId);
    }
}
