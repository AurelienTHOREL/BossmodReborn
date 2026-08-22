using System.Collections.Generic;
using BossMod.Dawntrail.Savage.M10STheXtremes;
using Xunit;

namespace BossMod.Tests;

// Cutback Blaze aims at the furthest living player as it resolves, so the module's only positioning
// job is getting the boss - the cone origin - off the Flame Floater voidzones before it fires. These
// pin the search that picks where the tank drags it to.
public class M10SCutbackBlazeTests
{
    private static readonly WPos Center = new(100f, 100f);
    private static readonly AOEShapeRect FlameFloaterShape = new(60f, 4f);

    [Fact]
    public void TankDragsTheBossOutOfAFlameFloaterRect()
    {
        // rect starts at the boss and runs the length of the arena, so the boss is deep inside it
        var boss = new WPos(100f, 82f);
        List<ShapeDistance> zones = [FlameFloaterShape.Distance(boss, default)];

        var hold = CutbackBlaze.ClearestHold(Center, boss, zones);

        Assert.NotNull(hold);
        Assert.True(zones[0].Distance(hold.Value) >= CutbackBlaze.MinBossClearance,
            $"hold spot {hold} is still within {zones[0].Distance(hold.Value)} of the voidzone");
    }

    [Fact]
    public void NoOpinionWhenTheBossIsAlreadyClear()
    {
        var boss = new WPos(112f, 100f);
        List<ShapeDistance> zones = [FlameFloaterShape.Distance(new WPos(100f, 82f), default)];

        Assert.Null(CutbackBlaze.ClearestHold(Center, boss, zones));
    }

    [Fact]
    public void NoOpinionWhenNothingIsClear()
    {
        var boss = Center;
        // a circle swallowing the whole arena leaves nothing worth dragging the boss to
        List<ShapeDistance> zones = [new SDCircle(Center, 40f)];

        Assert.Null(CutbackBlaze.ClearestHold(Center, boss, zones));
    }

    // the search is biased towards the boss's current spot, so a nearby clear pocket must beat a
    // marginally roomier one on the other side of the arena - otherwise the tank walks the boss out
    // of melee range of the party mid-cast
    [Fact]
    public void HoldSpotPrefersTheNearestClearGround()
    {
        var boss = new WPos(100f, 82f);
        List<ShapeDistance> zones = [FlameFloaterShape.Distance(boss, default)];

        var hold = CutbackBlaze.ClearestHold(Center, boss, zones);

        Assert.NotNull(hold);
        Assert.True((hold.Value - boss).Length() < 20f, $"tank dragged the boss {(hold.Value - boss).Length()} yalms");
    }
}
