namespace BossMod.Coordination.Learning;

public sealed record class ActionShapeInfo(ZoneShape Shape, float Radius, float SectorWidthDeg,
    float RectLength, float RectHalfWidth, bool SelfCentered, bool Targeted);

public interface IActionShapeProvider
{
    ActionShapeInfo? GetShape(ActionID id);
}

public sealed record class InferredZone(ZoneShape Shape, float RangeMax, float SectorWidthDeg,
    float RectLenFront, float RectHalfWidth);

// derives a conservative KeepOut geometry for a mechanic: sheet data first, hit/miss geometry
// fallback; padded first estimates, clipped by the arena-area cap (spec par.2.2/2.4)
public static class ShapeInference
{
    public const float Padding = 2f;
    public const float MaxAreaFraction = 0.3f;

    public static InferredZone? Infer(ActionShapeInfo? sheet, PullSample sample, float arenaRadius)
    {
        var zone = sheet != null ? FromSheet(sheet) : FromHitGeometry(sample);
        return zone == null ? null : ClipToAreaCap(zone, arenaRadius);
    }

    private static InferredZone? FromSheet(ActionShapeInfo s) => s.Shape switch
    {
        ZoneShape.Circle => new(ZoneShape.Circle, s.Radius + Padding, 0f, 0f, 0f),
        ZoneShape.Cone => new(ZoneShape.Cone, s.Radius + Padding, Math.Min(360f, s.SectorWidthDeg + 15f), 0f, 0f),
        ZoneShape.Rect => new(ZoneShape.Rect, 0f, 0f, s.RectLength + Padding, s.RectHalfWidth + Padding),
        _ => null,
    };

    private static InferredZone? FromHitGeometry(PullSample sample)
    {
        var hitDists = sample.Roles.Where(r => r.Hit).Select(r => Dist(r, sample)).ToList();
        var unhitDists = sample.Roles.Where(r => !r.Hit).Select(r => Dist(r, sample)).ToList();
        if (hitDists.Count == 0 || unhitDists.Count == 0)
            return null; // nothing to bracket against - everyone hit (raidwide) or nobody
        var inner = hitDists.Max();
        var outer = unhitDists.Min();
        if (outer <= inner)
            return null; // not a distance-based shape (cone/line/spread) - needs sheet data or more pulls
        return new(ZoneShape.Circle, Math.Min(inner + Padding, outer), 0f, 0f, 0f);
    }

    // impact-relative: bracket against the sample's actual impact point, not the arena origin
    // (mirrors WipeAnalyzer.RefinedRange/HitRolesInsideZone, which already do this correctly)
    private static float Dist(RoleSample r, PullSample s)
    {
        var dx = r.ArenaX - s.ArenaX;
        var dz = r.ArenaZ - s.ArenaZ;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private static InferredZone ClipToAreaCap(InferredZone z, float arenaRadius)
    {
        var arenaArea = MathF.PI * arenaRadius * arenaRadius;
        var maxArea = MaxAreaFraction * arenaArea;
        return z.Shape switch
        {
            ZoneShape.Circle => ClipCircle(z, maxArea),
            ZoneShape.Cone => ClipCone(z, maxArea),
            ZoneShape.Rect => ClipRect(z, maxArea),
            _ => z,
        };
    }

    private static InferredZone ClipCircle(InferredZone z, float maxArea)
    {
        var area = MathF.PI * z.RangeMax * z.RangeMax;
        return area <= maxArea ? z : z with { RangeMax = MathF.Sqrt(maxArea / MathF.PI) };
    }

    private static InferredZone ClipCone(InferredZone z, float maxArea)
    {
        var area = MathF.PI * z.RangeMax * z.RangeMax * z.SectorWidthDeg / 360f;
        return area <= maxArea ? z : z with { RangeMax = MathF.Sqrt(maxArea * 360f / (MathF.PI * z.SectorWidthDeg)) };
    }

    private static InferredZone ClipRect(InferredZone z, float maxArea)
    {
        var area = z.RectLenFront * 2f * z.RectHalfWidth;
        return area <= maxArea ? z : z with { RectHalfWidth = maxArea / (2f * z.RectLenFront) };
    }
}
