namespace BossMod.Coordination.Learning;

// Lumina-backed IActionShapeProvider: maps an action's sheet CastType/EffectRange/XAxisModifier to
// the semantic shape WipeAnalyzer/ShapeInference need (spec par.2.2). Mirrors the CastType mapping
// used by ReplayAnalysis.AbilityInfo.DescribeShape and AIHintsBuilder.GuessShape, restricted to the
// subset representable by ZoneShape (Circle/Cone/Rect): 2 = self circle, 3 = cone, 4 = rect,
// 5 = target-anchored circle, 7 = "player ground-targeted circles a-la asylum" per its only
// in-repo description (AIHintsBuilder.GuessShape's commented-out case 7) - both anchored to a
// target rather than a fixed point, so Targeted: true keeps WipeAnalyzer on the observation-only
// path until frame election proves positional stability. CastType 6 has zero codebase precedent
// (AIHintsBuilder.GuessShape only notes "//6 => custom shapes", never enabled; AbilityInfo.
// DescribeShape has no case for it) and so is deliberately unmapped. Every unmapped CastType
// returns null, same as no sheet data at all (WipeAnalyzer falls back to hit/miss geometry
// inference, observation-only until it brackets).
public sealed class SheetShapeProvider : IActionShapeProvider
{
    private const float RectHalfWidthScale = 0.5f; // XAxisModifier is a full width; AOEShapeRect/AIHintsBuilder halve it the same way

    public ActionShapeInfo? GetShape(ActionID id)
    {
        if (id.Type != ActionType.Spell)
            return null;

        try
        {
            var row = Service.LuminaRow<Lumina.Excel.Sheets.Action>(id.ID);
            if (row == null)
                return null;

            var data = row.Value;
            return data.CastType switch
            {
                2 => new(ZoneShape.Circle, data.EffectRange, 0f, 0f, 0f, SelfCentered: true, Targeted: false),
                3 => new(ZoneShape.Cone, data.EffectRange, ConeAngleDeg(data), 0f, 0f, SelfCentered: true, Targeted: false),
                4 => new(ZoneShape.Rect, 0f, 0f, data.EffectRange, data.XAxisModifier * RectHalfWidthScale, SelfCentered: true, Targeted: false),
                5 or 7 => new(ZoneShape.Circle, data.EffectRange, 0f, 0f, 0f, SelfCentered: false, Targeted: true),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            // Lumina game data is only populated inside the plugin host; a minimal test host (or a
            // corrupt/missing row) must degrade to "no shape data", never throw (spec threading contract)
            Service.Log($"[Learning] failed to resolve action shape for {id}: {ex.Message}");
            return null;
        }
    }

    // parses the "fanNNN" omen path segment used by cone telegraphs; mirrors
    // ReplayAnalysis.AbilityInfo.DetermineConeAngle, returning the FULL cone width in degrees
    // (ActionShapeInfo.SectorWidthDeg is a full width, unlike AIHintsBuilder's half-angle AOEShapeCone
    // parameter) with the same 180-degree fallback AIHintsBuilder.DetermineConeAngle uses when the
    // omen path can't be parsed
    private static float ConeAngleDeg(Lumina.Excel.Sheets.Action data)
    {
        var path = data.Omen.ValueNullable?.Path.ToString() ?? "";
        var pos = path.IndexOf("fan", StringComparison.Ordinal);
        return pos >= 0 && pos + 6 <= path.Length && int.TryParse(path.AsSpan(pos + 3, 3), out var angle) ? angle : 180f;
    }
}
