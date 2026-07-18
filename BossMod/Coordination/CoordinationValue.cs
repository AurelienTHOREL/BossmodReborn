using System.Text.Json;
using BossMod.Autorotation;

namespace BossMod.Coordination;

// directive types; serialized by name - append only, never reorder
public enum CoordinationDirective
{
    Disabled,      // no opinion
    GoTo,          // movement lane: move to the resolved position; window end = arrival deadline
    Drop,          // movement lane: same behavior as GoTo, semantically a bait/puddle placement
    KnockbackSpot, // movement lane: same behavior as GoTo, semantically "stand here before the knockback"
    KeepIn,        // constraint lane: confined to sector∩annulus around the anchor
    KeepOut,       // constraint lane: forbidden to enter that region
    HoldAt,        // boss lane: boss should stand at the resolved point, optionally facing FacingDeg
    DiveEnd,       // utility lane: DiveEnd invuln active while the window is (enabled on entry, released on exit)
}

// which lane an entry lives in (Movement/Constraint are per-role; Boss and Utility are single shared lanes)
public enum CoordinationLane
{
    Movement,
    Constraint,
    Boss,
    Utility,
}

public static class CoordinationDirectives
{
    public static bool IsMovement(this CoordinationDirective d) => d is CoordinationDirective.GoTo or CoordinationDirective.Drop or CoordinationDirective.KnockbackSpot;
    public static bool IsConstraint(this CoordinationDirective d) => d is CoordinationDirective.KeepIn or CoordinationDirective.KeepOut;
    public static bool IsBoss(this CoordinationDirective d) => d is CoordinationDirective.HoldAt;
    public static bool IsUtility(this CoordinationDirective d) => d is CoordinationDirective.DiveEnd;
    public static bool IsValidFor(this CoordinationDirective d, CoordinationLane lane) => lane switch
    {
        CoordinationLane.Movement => d.IsMovement(),
        CoordinationLane.Constraint => d.IsConstraint(),
        CoordinationLane.Utility => d.IsUtility(),
        _ => d.IsBoss(),
    };
}

// optional per-entry gate, evaluated every frame; a gated entry is inert while its condition is
// false, letting an overlapping unconditioned entry in the same lane act as the "else" branch.
// serialized by name - append only, never reorder
public enum CoordinationCondition
{
    None,          // always active
    SelfHasStatus, // the lane's own player has status CondStatus (boss lane: the assigned MT)
    RoleHasStatus, // the player assigned role CondRole has status CondStatus
}

// constraint zone shape (KeepIn/KeepOut); selects which parameter fields are read at
// resolve time - stale values in unused fields are ignored. SectorDir doubles as the
// rect rotation. serialized by name - append only, never reorder
public enum ZoneShape
{
    Circle,      // disc of radius RangeMax (0 = unbounded)
    Donut,       // annulus [RangeMin, RangeMax]
    Cone,        // sector SectorDir ± SectorWidth/2, radius RangeMax (0 = unbounded)
    DonutSector, // annulus [RangeMin, RangeMax] ∩ sector SectorDir ± SectorWidth/2
    Rect,        // RectLenFront along SectorDir + RectLenBack opposite it, ±RectHalfWidth across
}

// reference frame for resolving a directive's position from live world state each frame
public enum PositionRef
{
    Absolute,    // world coordinates in Offset1/Offset2
    ArenaCenter, // module arena center + world-frame offset
    Waymark,     // waymark RefParam (A..4) + world-frame offset; inert while unplaced
    Boss,        // primary actor, offsets in its facing frame (Offset1 = right, Offset2 = forward)
    BossFixed,   // primary actor, offsets in WORLD frame (does not rotate with the boss)
    PartyRole,   // party member assigned role RefParam (MT..R2) + world-frame offset
    EnemyByOID,  // closest enemy with OID RefParam to the resolving player + world-frame offset
}

// payload of one coordination plan entry; plays the role StrategyValueTrack plays for
// cooldown plans (spec 2026-07-02-coordination-planner-design.md par.4). Shape selects the constraint-zone geometry
// (KeepIn/KeepOut) and which of RangeMin/RangeMax/SectorDir/SectorWidth/Rect* are read; FacingDeg
// is the HoldAt boss-facing field (still reserved on role lanes).
public sealed record class CoordinationValue : StrategyValue
{
    public CoordinationDirective Option;
    public PositionRef Ref;
    public int RefParam;      // waymark index for PositionRef.Waymark
    public float Offset1;     // x (world frame) or right (boss frame)
    public float Offset2;     // z (world frame) or forward (boss frame)
    public float Radius = 0.01f;      // acceptance radius for movement directives (exact placement by default); HoldAt: boss position tolerance, floored to 1 at resolve time
    public bool Hard;                 // true = inverted forbidden zone (must reach), false = soft attraction
    public float Weight = 2f;         // soft-goal weight (AssignmentHintBridge.DefaultSoftWeight)
    public bool Teleport;             // movement lane: snap to the resolved position (raw SetPosition) instead of pathfinding there
    public bool Randomize;            // movement lane: offset the destination by a random amount, rolled once per activation
    public float RandomRadius = 0.5f; // max random offset distance when Randomize is on
    public float RangeMin;
    public float RangeMax;
    public float SectorDir;
    public float SectorWidth;
    public ZoneShape Shape;    // constraint zone shape; selects which zone fields above/below are read
    public float RectLenFront; // Rect: extent along SectorDir from the anchor
    public float RectLenBack;  // Rect: extent opposite SectorDir from the anchor
    public float RectHalfWidth; // Rect: half-width perpendicular to SectorDir
    public float FacingDeg = float.NaN; // HoldAt: desired boss facing (NaN = keep the tank's current bearing); reserved on role lanes
    public CoordinationCondition Condition; // gate: the entry is inert while this evaluates false
    public int CondRole;              // subject role for RoleHasStatus
    public uint CondStatus;           // status id to test
    public bool CondInvert;           // true = require the status to be ABSENT
    public string LearnedId = "";     // non-empty = machine-generated (spec 2026-07-17-coordination-learning-design.md par.3); links to the LearningStore record

    public bool IsLearned => LearnedId.Length > 0;

    public override bool IsDefault() => Option == CoordinationDirective.Disabled;

    public override void DeserializeFields(JsonElement js)
    {
        if (js.TryGetProperty(nameof(Ref), out var jref))
            Ref = Enum.Parse<PositionRef>(jref.GetString() ?? "");
        if (js.TryGetProperty(nameof(RefParam), out var jrp))
            RefParam = jrp.GetInt32();
        if (js.TryGetProperty(nameof(Offset1), out var joff1))
            Offset1 = joff1.GetSingle();
        if (js.TryGetProperty(nameof(Offset2), out var joff2))
            Offset2 = joff2.GetSingle();
        if (js.TryGetProperty(nameof(Radius), out var jrad))
            Radius = jrad.GetSingle();
        if (js.TryGetProperty(nameof(Hard), out var jhard))
            Hard = jhard.GetBoolean();
        if (js.TryGetProperty(nameof(Weight), out var jweight))
            Weight = jweight.GetSingle();
        if (js.TryGetProperty(nameof(Teleport), out var jtp))
            Teleport = jtp.GetBoolean();
        if (js.TryGetProperty(nameof(Randomize), out var jrand))
            Randomize = jrand.GetBoolean();
        if (js.TryGetProperty(nameof(RandomRadius), out var jrrad))
            RandomRadius = jrrad.GetSingle();
        if (js.TryGetProperty(nameof(RangeMin), out var jrmin))
            RangeMin = jrmin.GetSingle();
        if (js.TryGetProperty(nameof(RangeMax), out var jrmax))
            RangeMax = jrmax.GetSingle();
        if (js.TryGetProperty(nameof(SectorDir), out var jsdir))
            SectorDir = jsdir.GetSingle();
        if (js.TryGetProperty(nameof(SectorWidth), out var jswidth))
            SectorWidth = jswidth.GetSingle();
        if (js.TryGetProperty(nameof(Shape), out var jshape))
            Shape = Enum.Parse<ZoneShape>(jshape.GetString() ?? "");
        else // pre-shape plan: reconstruct the shape the implicit annulus∩sector params produced
            Shape = SectorWidth <= 0 || SectorWidth >= 360
                ? RangeMin <= 0 ? ZoneShape.Circle : ZoneShape.Donut
                : RangeMin <= 0 ? ZoneShape.Cone : ZoneShape.DonutSector;
        if (js.TryGetProperty(nameof(RectLenFront), out var jrlf))
            RectLenFront = jrlf.GetSingle();
        if (js.TryGetProperty(nameof(RectLenBack), out var jrlb))
            RectLenBack = jrlb.GetSingle();
        if (js.TryGetProperty(nameof(RectHalfWidth), out var jrhw))
            RectHalfWidth = jrhw.GetSingle();
        if (js.TryGetProperty(nameof(FacingDeg), out var jfacing))
            FacingDeg = jfacing.GetSingle();
        if (js.TryGetProperty(nameof(Condition), out var jcond))
            Condition = Enum.Parse<CoordinationCondition>(jcond.GetString() ?? "");
        if (js.TryGetProperty(nameof(CondRole), out var jcrole))
            CondRole = jcrole.GetInt32();
        if (js.TryGetProperty(nameof(CondStatus), out var jcstatus))
            CondStatus = jcstatus.GetUInt32();
        if (js.TryGetProperty(nameof(CondInvert), out var jcinv))
            CondInvert = jcinv.GetBoolean();
        if (js.TryGetProperty(nameof(LearnedId), out var jlid))
            LearnedId = jlid.GetString() ?? "";
        if (js.TryGetProperty(nameof(Comment), out var jcomment))
            Comment = jcomment.GetString() ?? "";
    }

    public override void SerializeFields(Utf8JsonWriter writer)
    {
        if (Ref != PositionRef.Absolute)
            writer.WriteString(nameof(Ref), Ref.ToString());
        if (RefParam != 0)
            writer.WriteNumber(nameof(RefParam), RefParam);
        if (Offset1 != 0)
            writer.WriteNumber(nameof(Offset1), Offset1);
        if (Offset2 != 0)
            writer.WriteNumber(nameof(Offset2), Offset2);
        if (Radius != 0.01f)
            writer.WriteNumber(nameof(Radius), Radius);
        if (Hard)
            writer.WriteBoolean(nameof(Hard), Hard);
        if (Weight != 2f)
            writer.WriteNumber(nameof(Weight), Weight);
        if (Teleport)
            writer.WriteBoolean(nameof(Teleport), Teleport);
        if (Randomize)
            writer.WriteBoolean(nameof(Randomize), Randomize);
        if (RandomRadius != 0.5f)
            writer.WriteNumber(nameof(RandomRadius), RandomRadius);
        if (RangeMin != 0)
            writer.WriteNumber(nameof(RangeMin), RangeMin);
        if (RangeMax != 0)
            writer.WriteNumber(nameof(RangeMax), RangeMax);
        if (SectorDir != 0)
            writer.WriteNumber(nameof(SectorDir), SectorDir);
        if (SectorWidth != 0)
            writer.WriteNumber(nameof(SectorWidth), SectorWidth);
        if (Option.IsConstraint()) // always written: omitting Circle would let stale sector params re-derive a different shape on load
            writer.WriteString(nameof(Shape), Shape.ToString());
        if (RectLenFront != 0)
            writer.WriteNumber(nameof(RectLenFront), RectLenFront);
        if (RectLenBack != 0)
            writer.WriteNumber(nameof(RectLenBack), RectLenBack);
        if (RectHalfWidth != 0)
            writer.WriteNumber(nameof(RectHalfWidth), RectHalfWidth);
        if (!float.IsNaN(FacingDeg))
            writer.WriteNumber(nameof(FacingDeg), FacingDeg);
        if (Condition != CoordinationCondition.None)
            writer.WriteString(nameof(Condition), Condition.ToString());
        if (CondRole != 0)
            writer.WriteNumber(nameof(CondRole), CondRole);
        if (CondStatus != 0)
            writer.WriteNumber(nameof(CondStatus), CondStatus);
        if (CondInvert)
            writer.WriteBoolean(nameof(CondInvert), CondInvert);
        if (LearnedId.Length > 0)
            writer.WriteString(nameof(LearnedId), LearnedId);
        if (Comment.Length > 0)
            writer.WriteString(nameof(Comment), Comment);
    }
}
