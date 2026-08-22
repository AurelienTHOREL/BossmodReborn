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

    // share of pooled role samples allowed to sit on the wrong side of the inferred boundary before
    // the inference is rejected. Real pulls always produce a few: a player clipped at the edge, an
    // invulnerable tank standing inside, a rez that moved someone mid-resolve.
    public const float OutlierFraction = 0.15f;

    public static InferredZone? Infer(ActionShapeInfo? sheet, PullSample sample, float arenaRadius)
        => Infer(sheet, [sample], arenaRadius);

    // pools every recorded pull of the mechanic rather than only the newest one. Without sheet data
    // (the headless/offline case - Lumina rows are only populated inside the plugin host) a single
    // pull almost never brackets, which parked every candidate on the observation-only path forever.
    public static InferredZone? Infer(ActionShapeInfo? sheet, IReadOnlyList<PullSample> pulls, float arenaRadius)
    {
        var zone = sheet != null ? FromSheet(sheet) : FromHitGeometry(pulls);
        return zone == null ? null : ClipToAreaCap(zone, arenaRadius);
    }

    // true when the zone accounts for the roles that actually got hit, within the same outlier
    // budget the inference itself uses. Guards against emitting a keep-out that does not cover the
    // observed casualties (a cone or line mistaken for a circle, say).
    public static bool Explains(InferredZone zone, IReadOnlyList<PullSample> pulls)
    {
        var reach = zone.Shape == ZoneShape.Rect
            ? MathF.Sqrt(zone.RectLenFront * zone.RectLenFront + zone.RectHalfWidth * zone.RectHalfWidth)
            : zone.RangeMax;
        int hit = 0, outside = 0;
        foreach (var p in pulls)
        {
            foreach (var r in p.Roles)
            {
                if (!r.Hit)
                    continue;
                ++hit;
                if (Dist(r, p) > reach)
                    ++outside;
            }
        }
        return hit > 0 && outside <= MaxOutliers(hit);
    }

    private static int MaxOutliers(int count) => Math.Max(1, (int)(count * OutlierFraction));

    private static InferredZone? FromSheet(ActionShapeInfo s) => s.Shape switch
    {
        ZoneShape.Circle => new(ZoneShape.Circle, s.Radius + Padding, 0f, 0f, 0f),
        ZoneShape.Cone => new(ZoneShape.Cone, s.Radius + Padding, Math.Min(360f, s.SectorWidthDeg + 15f), 0f, 0f),
        ZoneShape.Rect => new(ZoneShape.Rect, 0f, 0f, s.RectLength + Padding, s.RectHalfWidth + Padding),
        _ => null,
    };

    private static InferredZone? FromHitGeometry(IReadOnlyList<PullSample> pulls)
    {
        var samples = new List<(float Dist, bool Hit)>();
        foreach (var p in pulls)
            foreach (var r in p.Roles)
                samples.Add((Dist(r, p), r.Hit));

        var hits = samples.Count(s => s.Hit);
        if (hits == 0 || hits == samples.Count)
            return null; // nothing to bracket against - everyone hit (raidwide) or nobody

        // pick the radius that misclassifies the fewest pooled samples, rather than demanding
        // max(hit) < min(unhit). That strict test only gets harder as pulls accumulate - one
        // clipped or invulnerable player inverts it permanently - so it never fired on real logs.
        samples.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        var bestErrors = int.MaxValue;
        var bestIndex = -1;
        var hitsBelow = 0;
        for (var i = 0; i <= samples.Count; ++i)
        {
            var errors = (i - hitsBelow) + (hits - hitsBelow); // unhit inside + hit outside
            if (errors < bestErrors)
            {
                bestErrors = errors;
                bestIndex = i;
            }
            if (i < samples.Count && samples[i].Hit)
                ++hitsBelow;
        }

        // index 0 is a zero-radius zone, index Count an unbounded one - neither describes a shape
        if (bestIndex <= 0 || bestIndex >= samples.Count || bestErrors > MaxOutliers(samples.Count))
            return null; // not a distance-based shape (cone/line/spread) - needs sheet data

        var inner = samples[bestIndex - 1].Dist;
        var outer = samples[bestIndex].Dist;
        var radius = MathF.Min(inner + Padding, outer); // never past the nearest survivor
        return radius > 0f ? new(ZoneShape.Circle, radius, 0f, 0f, 0f) : null;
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
