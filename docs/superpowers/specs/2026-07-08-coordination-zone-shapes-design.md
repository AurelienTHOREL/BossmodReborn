# Coordination planner: explicit zone shapes (Circle / Donut / Cone / DonutSector / Rect)

Date: 2026-07-08
Status: approved
Scope: constraint lane (KeepIn/KeepOut) only

## Problem

Constraint zones are authored today as raw annulus∩sector parameters (`RangeMin`,
`RangeMax`, `SectorDir`, `SectorWidth`). This implicitly supports circle, donut, cone
and donut-sector zones, but the UI never says so — a user wanting a protein-spread
cone does not discover that "sector width 40" is the answer. And a rectangle (role-side
arena split, cleave lane, safe strip) is not expressible at all.

## Decision

Add an explicit per-shape enum to `CoordinationValue`. The shape determines which
parameter fields are shown in the editor and which are read at resolve time.

Rejected alternatives:
- Two-mode enum (`Sector`|`Rect`) keeping the implicit annulus∩sector authoring —
  cheaper, but keeps the cone-discoverability problem in the UI.
- Generic polygon/composite zones — authoring UX out of proportion with the need.

## Data model (`CoordinationValue.cs`)

```csharp
// serialized by name - append only, never reorder
public enum ZoneShape { Circle, Donut, Cone, DonutSector, Rect }
```

New fields on `CoordinationValue`:

- `ZoneShape Shape` — default `Circle`
- `float RectLenFront` — rect extent along `SectorDir` from the anchor
- `float RectLenBack` — rect extent opposite `SectorDir` from the anchor
- `float RectHalfWidth` — rect half-width perpendicular to `SectorDir`

Existing fields are shared storage; the shape strictly selects which are read
(ignored stored values are never consulted at resolve time):

| Shape       | Reads                                             |
|-------------|---------------------------------------------------|
| Circle      | RangeMax (radius; 0 = unbounded → DefaultZoneOuter)|
| Donut       | RangeMin, RangeMax                                 |
| Cone        | RangeMax, SectorDir, SectorWidth                   |
| DonutSector | RangeMin, RangeMax, SectorDir, SectorWidth         |
| Rect        | SectorDir (rotation), RectLenFront/Back/HalfWidth  |

### Serialization & migration

- `SerializeFields` always writes `Shape` when `Option.IsConstraint()`. Omitting it
  when `Shape == Circle` would be wrong: stale (ignored) sector params would make the
  legacy derivation reconstruct a different shape on the next load.
- `DeserializeFields`: when `Shape` is absent (pre-shape plans), derive it from the
  legacy implicit parameters exactly as `ResolveZoneGeometry` classifies them today:
  - full circle (`SectorWidth <= 0 || >= 360`), `RangeMin <= 0` → `Circle`
  - full circle, `RangeMin > 0` → `Donut`
  - sector, `RangeMin <= 0` → `Cone`
  - sector, `RangeMin > 0` → `DonutSector`
  Old plans load into identical geometry; no version bump, no data rewrite.
- Rect fields serialize only when non-zero, matching the file's existing style.

## Resolve (`CoordinationResolve.cs`)

`ZoneGeometry` gains a `Shape` discriminator and the rect dimensions.
`SectorDir` keeps its existing frame semantics — boss-facing-relative when
`Ref == PositionRef.Boss`, world-absolute otherwise — and this now applies to the
rect rotation too: a Rect anchored on the boss rotates with the boss (cleave lanes),
a Rect on `ArenaCenter`/waymark stays world-fixed.

`ResolveZone` mapping (KeepIn = inverted, KeepOut = plain, as today):

| Shape             | ShapeDistance                                      |
|-------------------|----------------------------------------------------|
| Circle            | `SDCircle` / `SDInvertedCircle`                    |
| Donut             | `SDDonut` / `SDInvertedDonut`                      |
| Cone, DonutSector | `SDDonutSector` / `SDInvertedDonutSector` (cone: RMin = 0) |
| Rect              | `SDRect` / `SDInvertedRect`                        |

Unbounded radii keep clamping to `DefaultZoneOuter` where applicable.

## UI (`UICoordinationValue.cs`)

The constraint section starts with a `Shape` combo, then shows only that shape's
fields with concrete labels:

- Circle: "Radius (0 = unbounded)"
- Donut: "Inner radius", "Outer radius"
- Cone: "Direction (deg, 0=S, CCW+)", "Width (deg)", "Radius"
- DonutSector: cone fields + "Inner radius"
- Rect: "Rotation (deg, 0=S, CCW+)", "Length forward", "Length backward", "Half-width"

`Preview` (tooltip) describes the zone in words per shape, e.g.
"Zone: cone 40° facing 0°, radius 8", "Zone: rect 30.0 fwd / 0.0 back × ±10.0 rotated 90°".

## Overlay (`CoordinationOverlay.cs`)

`DrawZoneOutline` (radar) and `DrawWorldZone` (in-world 3D) switch on shape:

- Circle/Donut: existing circle paths
- Cone/DonutSector: existing `AddDonutCone` / arc paths
- Rect: `Arena.AddRect` on the radar; in-world, 4 `DrawWorldLine` segments between
  the rect corners at the player's altitude

## Validator (`CoordinationValidator.cs`)

Shape-aware checks replace the blanket constraint checks:

- Donut/DonutSector with outer ≤ inner: NOT empty — resolve falls back to the
  unbounded outer (`DefaultZoneOuter`), preserving legacy behavior; warn that the
  outer is treated as unbounded
- Cone/DonutSector: width outside (0, 360]
- Rect: `RectLenFront + RectLenBack <= 0` or `RectHalfWidth <= 0` → empty zone
- KeepOut with an effectively unbounded outer edge (Circle/Cone/DonutSector with
  `RangeMax <= 0`), unless the fallback warning above already fired: "forbids a
  huge area" warning. Rect is always bounded

## Out of scope

- Movement lane stays point + acceptance radius.
- No Cross/polygon/composite shapes.

## Verification

No test project exists in this repo; verification is:

1. `dotnet build` clean (zero warnings policy)
2. Editor preview: author one zone of each shape, scrub the timeline, confirm radar
   and in-world outlines match the authored geometry (including boss-relative rect
   rotation with ref = Boss)
3. Load a pre-shape plan (from git stash or an existing saved plan) and confirm the
   derived shapes reproduce the old geometry unchanged
