# Coordination Zone Shapes Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Explicit per-shape constraint zones (Circle / Donut / Cone / DonutSector / Rect) for the coordination planner's KeepIn/KeepOut directives, replacing the implicit annulus∩sector parameterization — per the approved spec `docs/superpowers/specs/2026-07-08-coordination-zone-shapes-design.md`.

**Architecture:** A new `ZoneShape` enum on `CoordinationValue` selects which parameter fields are read; existing fields (`RangeMin/RangeMax/SectorDir/SectorWidth`) are shared storage, three new fields describe the rect. `ResolveZoneGeometry` carries the shape into `ZoneGeometry`, `ResolveZone` maps each shape to its `ShapeDistance` (`SDRect`/`SDInvertedRect` are the only new mappings), the overlay draws rect outlines via `Arena.AddRect` + 4 world lines, and the editor UI shows per-shape fields. Pre-shape plans are migrated on load by deriving the shape from the legacy params.

**Tech Stack:** C# / .NET 10 Dalamud plugin; ImGui; existing `SDRect`/`SDInvertedRect` (`BossMod/Util/ShapeDistance/GenericShapes.cs:1108,1271`), `MiniArena.AddRect` (`BossMod/BossModule/MiniArena.cs:137`).

## Global Constraints

- Branch: `feat/coordination-planner-c` (current). Do not create a new branch.
- Build verification per task: `rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) "` — expected: **empty output** (SDK 10.0.301 builds this repo clean; the old baseline-diff workaround is obsolete). `rtk proxy` is required so the rtk hook doesn't strip line detail. Never write C# preview `[with(...)]` syntax.
- The working tree may carry unrelated user WIP outside `BossMod/Coordination/` — NEVER stage or commit files you did not change for this plan. All `git add` commands list explicit paths.
- Serialization: enums serialized by name, append-only — `ZoneShape` values are `Circle, Donut, Cone, DonutSector, Rect` in exactly that order, never reordered. Only non-default fields written, matching the file's existing style, EXCEPT `Shape`, which is always written for constraint entries (spec: omitting `Circle` would let stale sector params re-derive a different shape on load).
- Angle convention: degrees, 0 = south, increases CCW (same as existing `SectorDir`), converted via `.Degrees()`.
- `SectorDir` frame semantics are unchanged and now also govern the rect rotation: boss-facing-relative when `Ref == PositionRef.Boss`, world-absolute otherwise. This falls out of `ResolveZoneGeometry` — do not add per-shape frame logic.
- Commit messages: `<type>(coordination): <description>`, imperative, ≤72 chars.
- Anchor edits by matching quoted code, not line numbers (the tree may drift).
- No test project exists in this repo. Per-task verification is a clean build; end-to-end verification is the manual checklist in Task 5.

---

### Task 0: Preflight — commit pending condition-gate WIP, verify clean build

The working tree carries a complete, uncommitted condition-gate feature from a prior session in exactly the files this plan modifies. It must land as its own commit first so shape work isn't tangled with it.

**Files:**
- Commit (pre-existing WIP, do not modify):
  - `BossMod/Coordination/CoordinationPlanExecution.cs`
  - `BossMod/Coordination/CoordinationResolve.cs`
  - `BossMod/Coordination/CoordinationValidator.cs`
  - `BossMod/Coordination/CoordinationValue.cs`
  - `BossMod/Coordination/UICoordinationValue.cs`
  - `BossMod/Timeline/ColumnPlannerTrackCoordination.cs`

**Interfaces:**
- Produces: clean working tree for `BossMod/Coordination/` + verified-clean build; all later tasks assume both.

- [ ] **Step 1: Confirm the WIP is the condition-gate feature and nothing else**

Run: `git diff --stat`
Expected: only the six files listed above (plus possibly unrelated user WIP outside them — leave that alone). Spot-check: `git diff BossMod/Coordination/CoordinationValue.cs` should show only `CoordinationCondition` enum + `Condition/CondRole/CondStatus/CondInvert` fields and their (de)serialization. If the diff contains anything unrelated to condition gates, STOP and report.

- [ ] **Step 2: Verify the build is clean before changing anything**

Run: `rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) "`
Expected: empty output. If NOT empty, save the output to `.superpowers/sdd/build-baseline.txt` and treat "no NEW lines vs baseline" as the pass criterion for all later tasks; report the discrepancy in the task summary.

- [ ] **Step 3: Commit the condition-gate WIP**

```bash
git add BossMod/Coordination/CoordinationPlanExecution.cs BossMod/Coordination/CoordinationResolve.cs BossMod/Coordination/CoordinationValidator.cs BossMod/Coordination/CoordinationValue.cs BossMod/Coordination/UICoordinationValue.cs BossMod/Timeline/ColumnPlannerTrackCoordination.cs
git commit -m "feat(coordination): per-entry status condition gates"
```

Run: `git status --short -- BossMod/Coordination BossMod/Timeline` — expected: no modified files remain under these paths.

---

### Task 1: Data model — `ZoneShape` enum, rect fields, serialization + legacy migration

**Files:**
- Modify: `BossMod/Coordination/CoordinationValue.cs`

**Interfaces:**
- Produces: `public enum ZoneShape { Circle, Donut, Cone, DonutSector, Rect }` (namespace `BossMod.Coordination`); fields on `CoordinationValue`: `ZoneShape Shape`, `float RectLenFront`, `float RectLenBack`, `float RectHalfWidth`. Later tasks read all four.

- [ ] **Step 1: Add the `ZoneShape` enum**

Insert after the closing brace of the `CoordinationCondition` enum (the block ending with `RoleHasStatus, // the player assigned role CondRole has status CondStatus` + `}`):

```csharp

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
```

- [ ] **Step 2: Add the fields**

In `CoordinationValue`, after the line `public float SectorWidth;`, insert:

```csharp
    public ZoneShape Shape;    // constraint zone shape; selects which zone fields above/below are read
    public float RectLenFront; // Rect: extent along SectorDir from the anchor
    public float RectLenBack;  // Rect: extent opposite SectorDir from the anchor
    public float RectHalfWidth; // Rect: half-width perpendicular to SectorDir
```

Also update the class doc comment: replace the sentence fragment `RangeMin/RangeMax/SectorDir/SectorWidth are
// constraint-zone parameters (KeepIn/KeepOut): annulus [RangeMin, RangeMax] ∩ sector SectorDir±SectorWidth/2;` with `Shape selects the constraint-zone geometry
// (KeepIn/KeepOut) and which of RangeMin/RangeMax/SectorDir/SectorWidth/Rect* are read;`.

- [ ] **Step 3: Deserialize + legacy shape derivation**

In `DeserializeFields`, after the `SectorWidth` block:

```csharp
        if (js.TryGetProperty(nameof(SectorWidth), out var jswidth))
            SectorWidth = jswidth.GetSingle();
```

insert (MUST come after the `RangeMin`/`RangeMax`/`SectorWidth` blocks — the derivation reads them):

```csharp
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
```

(The derivation also runs for non-constraint entries, where all four params are 0 → `Circle` — harmless, the fields are never read there.)

- [ ] **Step 4: Serialize**

In `SerializeFields`, after the `SectorWidth` block:

```csharp
        if (SectorWidth != 0)
            writer.WriteNumber(nameof(SectorWidth), SectorWidth);
```

insert:

```csharp
        if (Option.IsConstraint()) // always written: omitting Circle would let stale sector params re-derive a different shape on load
            writer.WriteString(nameof(Shape), Shape.ToString());
        if (RectLenFront != 0)
            writer.WriteNumber(nameof(RectLenFront), RectLenFront);
        if (RectLenBack != 0)
            writer.WriteNumber(nameof(RectLenBack), RectLenBack);
        if (RectHalfWidth != 0)
            writer.WriteNumber(nameof(RectHalfWidth), RectHalfWidth);
```

- [ ] **Step 5: Verify clean build**

Run: `rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) "`
Expected: empty output.

- [ ] **Step 6: Commit**

```bash
git add BossMod/Coordination/CoordinationValue.cs
git commit -m "feat(coordination): ZoneShape enum with legacy shape migration"
```

---

### Task 2: Resolve + overlay — shape-aware geometry, `SDRect` zones, rect outlines

These two files change together because `ZoneGeometry`'s signature changes (the `FullCircle` flag becomes a `Shape` discriminator) and the overlay is its only consumer.

**Files:**
- Modify: `BossMod/Coordination/CoordinationResolve.cs`
- Modify: `BossMod/Coordination/CoordinationOverlay.cs`

**Interfaces:**
- Consumes: `ZoneShape`, `v.Shape`, `v.RectLenFront/RectLenBack/RectHalfWidth` (Task 1).
- Produces: `public readonly record struct ZoneGeometry(WPos Anchor, ZoneShape Shape, float RMin, float RMax, Angle CenterDir, Angle HalfWidth, float RectLenFront, float RectLenBack, float RectHalfWidth)`. `ResolveZone`/`ResolveZoneGeometry` signatures unchanged (callers: `CoordinationManager`, overlay).

- [ ] **Step 1: Replace `ZoneGeometry` and `ResolveZoneGeometry` in `CoordinationResolve.cs`**

Replace:

```csharp
    // sector∩annulus zone parameters resolved to world space; consumed by the shape builder and the arena overlay
    public readonly record struct ZoneGeometry(WPos Anchor, float RMin, float RMax, Angle CenterDir, Angle HalfWidth, bool FullCircle);
```

with:

```csharp
    // constraint zone parameters resolved to world space; consumed by the shape builder and the arena overlay.
    // CenterDir doubles as the rect rotation; RMin/RMax and rect dims are exclusive per Shape
    public readonly record struct ZoneGeometry(WPos Anchor, ZoneShape Shape, float RMin, float RMax, Angle CenterDir, Angle HalfWidth, float RectLenFront, float RectLenBack, float RectHalfWidth);
```

Replace the body of `ResolveZoneGeometry`:

```csharp
    public static ZoneGeometry? ResolveZoneGeometry(CoordinationValue v, BossModule module, WPos near)
    {
        if (ResolvePosition(v, module, near) is not { } anchor)
            return null;

        var rMin = Math.Max(0, v.RangeMin);
        var rMax = v.RangeMax > rMin ? v.RangeMax : DefaultZoneOuter;
        var fullCircle = v.SectorWidth <= 0 || v.SectorWidth >= 360;
        // sector bisector: boss-facing-relative for the rotating Boss frame, world-absolute otherwise
        var centerDir = v.SectorDir.Degrees() + (v.Ref == PositionRef.Boss ? module.PrimaryActor.Rotation : default);
        var halfWidth = fullCircle ? 180f.Degrees() : (v.SectorWidth * 0.5f).Degrees();
        return new(anchor, rMin, rMax, centerDir, halfWidth, fullCircle);
    }
```

with:

```csharp
    public static ZoneGeometry? ResolveZoneGeometry(CoordinationValue v, BossModule module, WPos near)
    {
        if (ResolvePosition(v, module, near) is not { } anchor)
            return null;

        // the shape strictly selects which stored params are read; stale values in unused fields are ignored
        var rMin = v.Shape is ZoneShape.Donut or ZoneShape.DonutSector ? Math.Max(0, v.RangeMin) : 0;
        var rMax = v.RangeMax > rMin ? v.RangeMax : DefaultZoneOuter;
        // sector bisector / rect rotation: boss-facing-relative for the rotating Boss frame, world-absolute otherwise
        var centerDir = v.SectorDir.Degrees() + (v.Ref == PositionRef.Boss ? module.PrimaryActor.Rotation : default);
        var halfWidth = v.Shape is ZoneShape.Cone or ZoneShape.DonutSector ? (Math.Clamp(v.SectorWidth, 0f, 360f) * 0.5f).Degrees() : 180f.Degrees();
        return new(anchor, v.Shape, rMin, rMax, centerDir, halfWidth, v.RectLenFront, v.RectLenBack, v.RectHalfWidth);
    }
```

- [ ] **Step 2: Replace the body of `ResolveZone`**

Replace:

```csharp
        var keepIn = v.Option == CoordinationDirective.KeepIn;
        if (g.FullCircle)
        {
            if (g.RMin <= 0)
                return keepIn ? new SDInvertedCircle(g.Anchor, g.RMax) : new SDCircle(g.Anchor, g.RMax);
            return keepIn ? new SDInvertedDonut(g.Anchor, g.RMin, g.RMax) : new SDDonut(g.Anchor, g.RMin, g.RMax);
        }
        return keepIn
            ? new SDInvertedDonutSector(g.Anchor, g.RMin, g.RMax, g.CenterDir, g.HalfWidth)
            : new SDDonutSector(g.Anchor, g.RMin, g.RMax, g.CenterDir, g.HalfWidth);
```

with:

```csharp
        var keepIn = v.Option == CoordinationDirective.KeepIn;
        switch (g.Shape)
        {
            case ZoneShape.Circle:
                return keepIn ? new SDInvertedCircle(g.Anchor, g.RMax) : new SDCircle(g.Anchor, g.RMax);
            case ZoneShape.Donut:
                return keepIn ? new SDInvertedDonut(g.Anchor, g.RMin, g.RMax) : new SDDonut(g.Anchor, g.RMin, g.RMax);
            case ZoneShape.Rect:
                return keepIn
                    ? new SDInvertedRect(g.Anchor, g.CenterDir, g.RectLenFront, g.RectLenBack, g.RectHalfWidth)
                    : new SDRect(g.Anchor, g.CenterDir, g.RectLenFront, g.RectLenBack, g.RectHalfWidth);
            default: // Cone (RMin forced 0 by ResolveZoneGeometry), DonutSector
                return keepIn
                    ? new SDInvertedDonutSector(g.Anchor, g.RMin, g.RMax, g.CenterDir, g.HalfWidth)
                    : new SDDonutSector(g.Anchor, g.RMin, g.RMax, g.CenterDir, g.HalfWidth);
        }
```

- [ ] **Step 3: Shape-aware radar outline in `CoordinationOverlay.cs`**

Replace the body of `DrawZoneOutline`:

```csharp
        if (g.FullCircle)
        {
            if (g.RMin > 0)
                module.Arena.AddCircle(g.Anchor, g.RMin, color);
            if (g.RMax < CoordinationResolve.DefaultZoneOuter)
                module.Arena.AddCircle(g.Anchor, g.RMax, color);
        }
        else
        {
            module.Arena.AddDonutCone(g.Anchor, g.RMin, Math.Min(g.RMax, CoordinationResolve.DefaultZoneOuter), g.CenterDir, g.HalfWidth, color);
        }
```

with:

```csharp
        switch (g.Shape)
        {
            case ZoneShape.Circle:
            case ZoneShape.Donut:
                if (g.RMin > 0)
                    module.Arena.AddCircle(g.Anchor, g.RMin, color);
                if (g.RMax < CoordinationResolve.DefaultZoneOuter)
                    module.Arena.AddCircle(g.Anchor, g.RMax, color);
                break;
            case ZoneShape.Rect:
                module.Arena.AddRect(g.Anchor, g.CenterDir.ToDirection(), g.RectLenFront, g.RectLenBack, g.RectHalfWidth, color);
                break;
            default: // Cone, DonutSector
                module.Arena.AddDonutCone(g.Anchor, g.RMin, Math.Min(g.RMax, CoordinationResolve.DefaultZoneOuter), g.CenterDir, g.HalfWidth, color);
                break;
        }
```

- [ ] **Step 4: Shape-aware in-world outline**

Replace the body of `DrawWorldZone`:

```csharp
        if (module != CoordinationManager.LiveModule || Camera.Instance is not { } cam)
            return;
        var center = g.Anchor.ToVec3(pc.PosRot.Y);
        if (g.FullCircle)
        {
            if (g.RMin > 0)
                cam.DrawWorldCircle(center, g.RMin, color, 2f);
            if (g.RMax < CoordinationResolve.DefaultZoneOuter)
                cam.DrawWorldCircle(center, g.RMax, color, 2f);
            return;
        }

        var rMax = Math.Min(g.RMax, CoordinationResolve.DefaultZoneOuter);
        DrawWorldArc(cam, center, g.RMin, g.CenterDir, g.HalfWidth, color);
        DrawWorldArc(cam, center, rMax, g.CenterDir, g.HalfWidth, color);
        var edge1 = (g.CenterDir - g.HalfWidth).ToDirection().ToVec3();
        var edge2 = (g.CenterDir + g.HalfWidth).ToDirection().ToVec3();
        cam.DrawWorldLine(center + g.RMin * edge1, center + rMax * edge1, color, 2f);
        cam.DrawWorldLine(center + g.RMin * edge2, center + rMax * edge2, color, 2f);
```

with:

```csharp
        if (module != CoordinationManager.LiveModule || Camera.Instance is not { } cam)
            return;
        var center = g.Anchor.ToVec3(pc.PosRot.Y);
        switch (g.Shape)
        {
            case ZoneShape.Circle:
            case ZoneShape.Donut:
                if (g.RMin > 0)
                    cam.DrawWorldCircle(center, g.RMin, color, 2f);
                if (g.RMax < CoordinationResolve.DefaultZoneOuter)
                    cam.DrawWorldCircle(center, g.RMax, color, 2f);
                break;
            case ZoneShape.Rect:
            {
                var dir = g.CenterDir.ToDirection();
                var side = g.RectHalfWidth * dir.OrthoR();
                var front = g.Anchor + g.RectLenFront * dir;
                var back = g.Anchor - g.RectLenBack * dir;
                var y = pc.PosRot.Y;
                var c1 = (front + side).ToVec3(y);
                var c2 = (front - side).ToVec3(y);
                var c3 = (back - side).ToVec3(y);
                var c4 = (back + side).ToVec3(y);
                cam.DrawWorldLine(c1, c2, color, 2f);
                cam.DrawWorldLine(c2, c3, color, 2f);
                cam.DrawWorldLine(c3, c4, color, 2f);
                cam.DrawWorldLine(c4, c1, color, 2f);
                break;
            }
            default: // Cone, DonutSector
            {
                var rMax = Math.Min(g.RMax, CoordinationResolve.DefaultZoneOuter);
                DrawWorldArc(cam, center, g.RMin, g.CenterDir, g.HalfWidth, color);
                DrawWorldArc(cam, center, rMax, g.CenterDir, g.HalfWidth, color);
                var edge1 = (g.CenterDir - g.HalfWidth).ToDirection().ToVec3();
                var edge2 = (g.CenterDir + g.HalfWidth).ToDirection().ToVec3();
                cam.DrawWorldLine(center + g.RMin * edge1, center + rMax * edge1, color, 2f);
                cam.DrawWorldLine(center + g.RMin * edge2, center + rMax * edge2, color, 2f);
                break;
            }
        }
```

- [ ] **Step 5: Verify clean build**

Run: `rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) "`
Expected: empty output. In particular no leftover reference to `g.FullCircle` anywhere (`grep -rn "FullCircle" BossMod/Coordination/` must return nothing).

- [ ] **Step 6: Commit**

```bash
git add BossMod/Coordination/CoordinationResolve.cs BossMod/Coordination/CoordinationOverlay.cs
git commit -m "feat(coordination): shape-aware zone resolve and rect outlines"
```

---

### Task 3: Editor UI — shape combo, per-shape fields, tooltip preview

**Files:**
- Modify: `BossMod/Coordination/UICoordinationValue.cs`

**Interfaces:**
- Consumes: `ZoneShape`, `v.Shape`, `v.RectLenFront/RectLenBack/RectHalfWidth` (Task 1).
- Produces: nothing new for later tasks.

- [ ] **Step 1: Per-shape constraint fields in `DrawEditor`**

Replace:

```csharp
        if (v.Option.IsConstraint())
        {
            modified |= ImGui.DragFloat("Range min", ref v.RangeMin, 0.5f, 0, 50);
            modified |= ImGui.DragFloat("Range max (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
            modified |= ImGui.DragFloat("Sector direction (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
            modified |= ImGui.DragFloat("Sector width (deg, 0 = full circle)", ref v.SectorWidth, 1f, 0, 360);
        }
```

with:

```csharp
        if (v.Option.IsConstraint())
        {
            modified |= UICombo.Enum("Shape", ref v.Shape);
            using (ImRaii.PushIndent())
            {
                switch (v.Shape)
                {
                    case ZoneShape.Circle:
                        modified |= ImGui.DragFloat("Radius (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.Donut:
                        modified |= ImGui.DragFloat("Inner radius", ref v.RangeMin, 0.5f, 0, 50);
                        modified |= ImGui.DragFloat("Outer radius", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.Cone:
                        modified |= ImGui.DragFloat("Direction (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
                        modified |= ImGui.DragFloat("Width (deg)", ref v.SectorWidth, 1f, 1, 360);
                        modified |= ImGui.DragFloat("Radius (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.DonutSector:
                        modified |= ImGui.DragFloat("Direction (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
                        modified |= ImGui.DragFloat("Width (deg)", ref v.SectorWidth, 1f, 1, 360);
                        modified |= ImGui.DragFloat("Inner radius", ref v.RangeMin, 0.5f, 0, 50);
                        modified |= ImGui.DragFloat("Outer radius (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.Rect:
                        modified |= ImGui.DragFloat("Rotation (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
                        modified |= ImGui.DragFloat("Length forward", ref v.RectLenFront, 0.5f, 0, 60);
                        modified |= ImGui.DragFloat("Length backward", ref v.RectLenBack, 0.5f, 0, 60);
                        modified |= ImGui.DragFloat("Half-width", ref v.RectHalfWidth, 0.5f, 0, 30);
                        break;
                }
            }
        }
```

- [ ] **Step 2: Shape-aware tooltip line in `Preview`**

Replace the constraint branch of the ternary in `Preview`:

```csharp
            v.Option.IsConstraint()
                ? $"Zone: range {v.RangeMin:f1}-{(v.RangeMax > v.RangeMin ? v.RangeMax : 0):f1}, sector {v.SectorDir:f0}° ±{v.SectorWidth * 0.5f:f0}°"
```

with:

```csharp
            v.Option.IsConstraint()
                ? $"Zone: {DescribeZone(v)}"
```

and add this method after `DescribeCondition`:

```csharp
    public static string DescribeZone(CoordinationValue v) => v.Shape switch
    {
        ZoneShape.Circle => $"circle, radius {DescribeOuter(v)}",
        ZoneShape.Donut => $"donut {v.RangeMin:f1}-{v.RangeMax:f1}",
        ZoneShape.Cone => $"cone {v.SectorWidth:f0}° facing {v.SectorDir:f0}°, radius {DescribeOuter(v)}",
        ZoneShape.DonutSector => $"donut sector {v.RangeMin:f1}-{DescribeOuter(v)}, {v.SectorDir:f0}° ±{v.SectorWidth * 0.5f:f0}°",
        ZoneShape.Rect => $"rect {v.RectLenFront:f1} fwd / {v.RectLenBack:f1} back × ±{v.RectHalfWidth:f1}, rotated {v.SectorDir:f0}°",
        _ => "?"
    };

    private static string DescribeOuter(CoordinationValue v) => v.RangeMax > 0 ? $"{v.RangeMax:f1}" : "unbounded";
```

- [ ] **Step 3: Verify clean build**

Run: `rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) "`
Expected: empty output.

- [ ] **Step 4: Commit**

```bash
git add BossMod/Coordination/UICoordinationValue.cs
git commit -m "feat(coordination): per-shape zone editor and tooltip preview"
```

---

### Task 4: Validator — shape-aware zone checks

**Files:**
- Modify: `BossMod/Coordination/CoordinationValidator.cs`

**Interfaces:**
- Consumes: `ZoneShape`, `v.Shape`, `v.RectLenFront/RectLenBack/RectHalfWidth` (Task 1).
- Produces: nothing new for later tasks.

- [ ] **Step 1: Replace the blanket constraint checks in `ValidateLane`**

Replace:

```csharp
            if (v.Option.IsConstraint())
            {
                if (v.RangeMax > 0 && v.RangeMax <= v.RangeMin)
                    res.Add($"{role} {laneName}: empty zone (range max {v.RangeMax:f1} <= range min {v.RangeMin:f1})");
                if (v.SectorWidth is < 0 or > 360)
                    res.Add($"{role} {laneName}: sector width {v.SectorWidth:f0} outside [0, 360]");
                if (v.Option == CoordinationDirective.KeepOut && v.RangeMax <= 0)
                    res.Add($"{role} {laneName}: keep-out without range max forbids a huge area (set range max)");
            }
```

with:

```csharp
            if (v.Option.IsConstraint())
            {
                if (v.Shape is ZoneShape.Donut or ZoneShape.DonutSector && v.RangeMax <= v.RangeMin)
                    res.Add($"{role} {laneName}: empty zone (outer {v.RangeMax:f1} <= inner {v.RangeMin:f1})");
                if (v.Shape is ZoneShape.Cone or ZoneShape.DonutSector && v.SectorWidth is <= 0 or > 360)
                    res.Add($"{role} {laneName}: sector width {v.SectorWidth:f0} outside (0, 360]");
                if (v.Shape == ZoneShape.Rect && (v.RectLenFront + v.RectLenBack <= 0 || v.RectHalfWidth <= 0))
                    res.Add($"{role} {laneName}: empty rect zone (lengths {v.RectLenFront:f1}+{v.RectLenBack:f1}, half-width {v.RectHalfWidth:f1})");
                if (v.Option == CoordinationDirective.KeepOut && v.Shape is ZoneShape.Circle or ZoneShape.Cone or ZoneShape.DonutSector && v.RangeMax <= 0)
                    res.Add($"{role} {laneName}: unbounded keep-out forbids a huge area (set the radius)");
            }
```

(Rect is always bounded; Donut with outer 0 hits the empty-zone warning since `RangeMax <= RangeMin` covers it.)

- [ ] **Step 2: Verify clean build**

Run: `rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) "`
Expected: empty output.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationValidator.cs
git commit -m "feat(coordination): shape-aware constraint zone validation"
```

---

### Task 5: End-to-end verification (manual, spec §Verification)

**Files:** none.

**Interfaces:**
- Consumes: everything above.
- Produces: verified feature; report results to the user.

No test project exists — this task is a scripted manual check plus a serialization round-trip sanity check that CAN be automated.

- [ ] **Step 1: Migration round-trip sanity check via grep**

Confirm the legacy derivation matches the old resolve classification by re-reading both side by side:

Run: `grep -n "SectorWidth <= 0 || SectorWidth >= 360" BossMod/Coordination/CoordinationValue.cs`
Expected: 1 hit inside `DeserializeFields` (the derivation). The four branches must map: full-circle+no-inner→Circle, full-circle+inner→Donut, sector+no-inner→Cone, sector+inner→DonutSector — exactly the classification the pre-change `ResolveZoneGeometry` used.

- [ ] **Step 2: Report the manual in-game checklist to the user**

The remaining verification needs the game/replay and is the user's to run. Report it verbatim:

1. Open the coordination plan editor on any module with a saved pre-shape plan (or restore one via `git stash`/backup): every existing KeepIn/KeepOut entry must show the derived shape (circle/donut/cone/donut sector) and resolve to the SAME geometry as before on the radar preview.
2. Author one zone of each shape, scrub the preview timeline: radar outline and in-world 3D outline must match the authored geometry for all five shapes.
3. Rect anchored on `Boss` ref: rotate the boss (or scrub a replay) — the rect must rotate with the boss facing. Rect on `ArenaCenter`: must stay world-fixed.
4. Save the plan, reload the plugin (or re-select the plan): all shapes must survive the round-trip, including a `Circle` entry that previously had non-zero sector params.
5. Validator pane: a Donut with outer ≤ inner, a Cone with width 0, a Rect with half-width 0, and an unbounded KeepOut circle must each produce their warning.

- [ ] **Step 3: Final state check**

Run: `git status --short -- BossMod/Coordination` — expected: clean.
Run: `git log --oneline -6` — expected: the condition-gate commit plus four `feat(coordination)` shape commits on top.
