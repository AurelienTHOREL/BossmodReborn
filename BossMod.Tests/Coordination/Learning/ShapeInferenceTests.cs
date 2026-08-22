using System;
using System.Linq;
using BossMod.Coordination;
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class ShapeInferenceTests
{
    private static PullSample Sample(params (float ax, float az, bool hit)[] roles)
        => new(5f, 8f, 0f, 0f, 0f, 0f,
            [.. roles.Select((r, i) => new RoleSample(i, r.ax, r.az, r.ax, r.az, r.hit, false))]);

    [Fact]
    public void SheetShapeIsPaddedAndUsed()
    {
        var sheet = new ActionShapeInfo(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.Equal(ZoneShape.Circle, z!.Shape);
        Assert.Equal(8f + ShapeInference.Padding, z.RangeMax);
    }

    [Fact]
    public void FallbackBracketsRadiusBetweenHitAndUnhit()
    {
        // hit at 4m, unhit at 9m -> radius in (4, 9], padded but never past the unhit player
        var z = ShapeInference.Infer(null, Sample((4, 0, true), (9, 0, false)), arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.InRange(z!.RangeMax, 4f, 9f);
    }

    // I1 regression: FromHitGeometry must bracket relative to the sample's actual impact point, not
    // the arena origin. Impact at (10,0); hit role at (12,0) is 2m from impact, unhit role at (20,0)
    // is 10m from impact - bracket must be (2, 10], not the (12, 20] you'd get measuring from origin.
    [Fact]
    public void FallbackBracketsRadiusRelativeToImpactPointNotArenaOrigin()
    {
        var sample = new PullSample(5f, 8f, 0f, 0f, 10f, 0f,
        [
            new RoleSample(0, 12f, 0f, 12f, 0f, true, false),
            new RoleSample(1, 20f, 0f, 20f, 0f, false, false),
        ]);
        var z = ShapeInference.Infer(null, sample, arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.InRange(z!.RangeMax, 2f, 10f);
        Assert.Equal(MathF.Min(2f + ShapeInference.Padding, 10f), z.RangeMax);
    }

    [Fact]
    public void NoUnhitPlayersNoFallbackInference()
    {
        Assert.Null(ShapeInference.Infer(null, Sample((4, 0, true), (5, 0, true)), arenaRadius: 20f));
    }

    [Fact]
    public void AreaCapClipsOversizedZones()
    {
        // padded 18m circle in a 20m arena would cover 81% -> clipped to sqrt(0.3)*20 = ~10.95m
        var sheet = new ActionShapeInfo(ZoneShape.Circle, 16f, 0f, 0f, 0f, true, false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.True(z!.RangeMax <= MathF.Sqrt(ShapeInference.MaxAreaFraction) * 20f + 0.01f);
    }

    [Fact]
    public void ConeSheetIsPaddedAndWidened()
    {
        // radius 10 -> 12, width 90 -> 105; small enough in a 30m arena to stay unclipped
        var sheet = new ActionShapeInfo(ZoneShape.Cone, 10f, 90f, 0f, 0f, true, false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 30f);
        Assert.NotNull(z);
        Assert.Equal(ZoneShape.Cone, z!.Shape);
        Assert.Equal(12f, z.RangeMax);
        Assert.Equal(105f, z.SectorWidthDeg);
    }

    [Fact]
    public void AreaCapClipsOversizedCone()
    {
        // padded 27m / 195deg cone: pi*27^2*195/360 = ~1240 m^2 > 0.3 * pi*20^2 = ~377 m^2
        var sheet = new ActionShapeInfo(ZoneShape.Cone, 25f, 180f, 0f, 0f, true, false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 20f);
        Assert.NotNull(z);
        var maxArea = ShapeInference.MaxAreaFraction * MathF.PI * 20f * 20f;
        var expected = MathF.Sqrt(maxArea * 360f / (MathF.PI * 195f));
        Assert.Equal(expected, z!.RangeMax, 3);
        Assert.Equal(195f, z.SectorWidthDeg);
    }

    [Fact]
    public void RectSheetIsPadded()
    {
        // length 20 -> 22, halfWidth 3 -> 5; area 22*10 = 220 m^2 < ~377 m^2 cap -> unclipped
        var sheet = new ActionShapeInfo(ZoneShape.Rect, 0f, 0f, 20f, 3f, true, false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.Equal(ZoneShape.Rect, z!.Shape);
        Assert.Equal(22f, z.RectLenFront);
        Assert.Equal(5f, z.RectHalfWidth);
    }

    [Fact]
    public void AreaCapClipsOversizedRect()
    {
        // padded 42m x 16m rect: 672 m^2 > ~377 m^2 cap -> halfWidth shrinks, length untouched
        var sheet = new ActionShapeInfo(ZoneShape.Rect, 0f, 0f, 40f, 6f, true, false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 20f);
        Assert.NotNull(z);
        var maxArea = ShapeInference.MaxAreaFraction * MathF.PI * 20f * 20f;
        Assert.Equal(42f, z!.RectLenFront);
        Assert.Equal(maxArea / (2f * 42f), z.RectHalfWidth, 3);
    }

    // the reported failure mode: a single pull rarely brackets cleanly, and the old strict
    // max(hit) < min(unhit) test got HARDER with every extra pull, so mechanics were parked as
    // "observing" forever. Pooling pulls and tolerating a bounded number of outliers fixes both.
    [Fact]
    public void PoolsEveryRecordedPullWhenBracketing()
    {
        // neither pull can be bracketed on its own - A has no survivor, B has no casualty
        var a = Sample((2, 0, true), (3, 0, true));
        var b = Sample((10, 0, false), (12, 0, false));
        Assert.Null(ShapeInference.Infer(null, a, arenaRadius: 20f));
        Assert.Null(ShapeInference.Infer(null, b, arenaRadius: 20f));

        var pooled = ShapeInference.Infer(null, new[] { a, b }, arenaRadius: 20f);
        Assert.NotNull(pooled);
        Assert.InRange(pooled!.RangeMax, 3f, 10f);
    }

    [Fact]
    public void ToleratesASingleOutlierInsideTheZone()
    {
        // role at 1m survived (invulnerable, or rezzed after the snapshot) - strict bracketing gave up
        var sample = Sample((1, 0, false), (3, 0, true), (4, 0, true), (12, 0, false), (14, 0, false));
        var z = ShapeInference.Infer(null, sample, arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.InRange(z!.RangeMax, 4f, 12f);
    }

    [Fact]
    public void RefusesWhenHitAndUnhitAreThoroughlyInterleaved()
    {
        // a spread/stack marker: distance from the impact point carries no signal at all
        var sample = Sample((2, 0, true), (3, 0, false), (4, 0, true), (5, 0, false), (6, 0, true), (7, 0, false));
        Assert.Null(ShapeInference.Infer(null, sample, arenaRadius: 20f));
    }

    [Fact]
    public void ExplainsRejectsAZoneThatMissesTheCasualties()
    {
        var zone = new InferredZone(ZoneShape.Circle, 5f, 0f, 0f, 0f);
        var faraway = Sample((20, 0, true), (21, 0, true), (22, 0, true), (23, 0, true));
        Assert.False(ShapeInference.Explains(zone, [faraway]));
        Assert.True(ShapeInference.Explains(zone, [Sample((2, 0, true), (3, 0, true))]));
    }
}
