# Coordination Planner Phase B Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Constraint zones (KeepIn/KeepOut sector∩annulus), Drop/KnockbackSpot directives, three new reference frames (BossFixed/PartyRole/EnemyByOID), multi-role stamping with light-party/pair templates, a live-arena overlay for human players, and editor preview-at-time — Phase B of the approved spec.

**Architecture:** Extends the Phase A `BossMod.Coordination` namespace in place: the reserved `CoordinationValue` fields (`RangeMin/RangeMax/SectorDir/SectorWidth`) go live, `CoordinationPlan` gains a per-role Constraint lane beside Movement, resolution gains a zone-geometry layer that feeds both `ShapeDistance` forbidden zones and arena outline drawing, and a single static hook added to `BossModule.DrawArena` renders directives for human players. Spec: `docs/superpowers/specs/2026-07-02-coordination-planner-design.md` (§4.2 constraint lane, §5.2 stamping, §6 preview, §8 human players, §11 Phase B).

**Tech Stack:** C# / .NET 10 Dalamud plugin; ImGui; existing `ShapeDistance` primitives (`SDDonutSector`/`SDInvertedDonutSector` etc.) and `MiniArena` drawing.

## Global Constraints

- Implementation branch: `feat/coordination-planner-b`, created from `main` (`0b36c3e0b` or later — Phase A is merged into main).
- **Build verification is BASELINE-DIFF, not zero-errors.** `main` no longer compiles clean on this machine's CLI SDK: upstream code uses the C# preview collection-expression-arguments feature (`[with(n)]`, e.g. `BaitAway.cs:48`) that SDK 10.0.103's Roslyn lacks — 678 environmental diagnostics. Per task:
  ```bash
  rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) " | sort -u > .superpowers/sdd/build-current.txt
  comm -13 .superpowers/sdd/build-baseline.txt .superpowers/sdd/build-current.txt
  ```
  Expected: **empty output** (no NEW diagnostics; in particular none referencing files the task touched). `rtk proxy` is required — plain builds get rewritten by the rtk hook and lose line detail. The baseline file is captured in Task 0. Never write `[with(...)]` syntax in new code — our files must compile on the older Roslyn.
- The working tree carries the user's uncommitted `BossMod/Framework/WorldStateGameSync.cs` and `BossMod/packages.lock.json` — NEVER stage or commit them. All `git add` commands list explicit paths.
- All new runtime behavior stays behind `CoordinationConfig.Enabled` (default `false`). The overlay additionally respects a new `ShowOverlay` toggle. With `Enabled` off, the only runtime additions are cheap early-out calls.
- Safety invariant unchanged: player positioning via `AssignmentHintBridge.Apply`; constraint zones via `hints.AddForbiddenZone(ShapeDistance, ...)` only — never mutate existing hint collections. `ShapeDistance` sign convention: negative = inside = forbidden (`BossMod/Util/ShapeDistance/ShapeDistance.cs:3-5`).
- Determinism: resolution stays a pure function of (world state, plan, `PartyRolesConfig`).
- Serialization: names not indices; enums append-only (never reorder `CoordinationDirective`/`PositionRef`); only non-default fields written.
- Angle convention for `SectorDir`/`Offset2`-direction fields: degrees, 0 = south, increases CCW (same as the cooldown planner's direction fields, `UIStrategyValue.cs` tooltip).
- Commit messages: `<type>(coordination): <description>`, imperative, ≤72 chars.
- Phase A files are on main unchanged since `f7e38d210`; quote-anchored edits below match their current content. Upstream files (e.g. `BossModule.cs`) drifted during the user's merge — always anchor by matching quoted code, not line numbers.

---

### Task 0: Preflight — branch and build baseline

**Files:** none (git + baseline bookkeeping).

**Interfaces:**
- Produces: branch `feat/coordination-planner-b`; `.superpowers/sdd/build-baseline.txt` (sorted unique diagnostics of the unmodified branch point).

- [ ] **Step 1: Verify tree state and branch off main**

Run: `git status --short` — expected: `M BossMod/Framework/WorldStateGameSync.cs`, `M BossMod/packages.lock.json` (user WIP, leave alone; anything else: stop and report).

```bash
git checkout -b feat/coordination-planner-b main
```

- [ ] **Step 2: Capture the build baseline**

```bash
mkdir -p .superpowers/sdd
rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) " | sort -u > .superpowers/sdd/build-baseline.txt
wc -l < .superpowers/sdd/build-baseline.txt
```

Expected: ~678 lines, all `CS0103 'with'` plus one `DebugAddon.cs` CS0117. Spot-check that NO line references `BossMod/Coordination/`.

---

### Task 1: Data model — new directives, lanes, constraint entries

**Files:**
- Modify: `BossMod/Coordination/CoordinationValue.cs` (extend both enums, add lane helpers)
- Modify: `BossMod/Coordination/CoordinationPlan.cs` (Constraint lanes + converter)

**Interfaces:**
- Consumes: existing `CoordinationValue` reserved fields `RangeMin/RangeMax/SectorDir/SectorWidth` (already serialized), `Plan.Entry`.
- Produces: `CoordinationDirective { Disabled, GoTo, Drop, KnockbackSpot, KeepIn, KeepOut }`; `enum CoordinationLane { Movement, Constraint }`; extension methods `IsMovement(this CoordinationDirective)` / `IsConstraint(this CoordinationDirective)` / `IsValidFor(this CoordinationDirective, CoordinationLane)`; `PositionRef { Absolute, ArenaCenter, Waymark, Boss, BossFixed, PartyRole, EnemyByOID }`; `CoordinationPlan.Constraint` (`List<Plan.Entry>[8]`); JSON `Lanes.{role}.Constraint` arrays. Every later task builds on these exact names.

- [ ] **Step 1: Extend the enums and add lane helpers in `CoordinationValue.cs`**

Replace the two enum declarations (currently `CoordinationDirective { Disabled, GoTo }` and `PositionRef { Absolute, ArenaCenter, Waymark, Boss }`) with:

```csharp
// directive types; serialized by name - append only, never reorder
public enum CoordinationDirective
{
    Disabled,      // no opinion
    GoTo,          // movement lane: move to the resolved position; window end = arrival deadline
    Drop,          // movement lane: same behavior as GoTo, semantically a bait/puddle placement
    KnockbackSpot, // movement lane: same behavior as GoTo, semantically "stand here before the knockback"
    KeepIn,        // constraint lane: confined to sector∩annulus around the anchor
    KeepOut,       // constraint lane: forbidden to enter that region
}

// which per-role lane an entry lives in
public enum CoordinationLane
{
    Movement,
    Constraint,
}

public static class CoordinationDirectives
{
    public static bool IsMovement(this CoordinationDirective d) => d is CoordinationDirective.GoTo or CoordinationDirective.Drop or CoordinationDirective.KnockbackSpot;
    public static bool IsConstraint(this CoordinationDirective d) => d is CoordinationDirective.KeepIn or CoordinationDirective.KeepOut;
    public static bool IsValidFor(this CoordinationDirective d, CoordinationLane lane) => lane == CoordinationLane.Movement ? d.IsMovement() : d.IsConstraint();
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
```

Also update the comment on the reserved fields: change `// reserved for phase B (constraints/facing); serialized now so future phases don't need converters` to `// constraint-zone parameters (KeepIn/KeepOut): annulus [RangeMin, RangeMax] ∩ sector SectorDir±SectorWidth/2; FacingDeg reserved for a later phase`.

- [ ] **Step 2: Add Constraint lanes to `CoordinationPlan`**

In the record body, after `public List<Plan.Entry>[] Movement = MakeLanes();` add:

```csharp
    public List<Plan.Entry>[] Constraint = MakeLanes(); // indexed by (int)PartyRolesConfig.Assignment
```

Replace `MakeClone()` with:

```csharp
    public CoordinationPlan MakeClone() => this with
    {
        PhaseDurations = [.. PhaseDurations],
        Movement = [.. Movement.Select(l => new List<Plan.Entry>([.. l]))],
        Constraint = [.. Constraint.Select(l => new List<Plan.Entry>([.. l]))]
    };
```

- [ ] **Step 3: Extend the JSON converter for the Constraint lane + lane validity**

In `JsonCoordinationPlanConverter.Read`, the role loop currently reads only `Movement`. Replace the `if (jrole.Value.TryGetProperty("Movement", out var jmovement)) { ... }` block with a two-lane loop (factoring the entry parsing into a local helper so the logic exists once):

```csharp
                ReadLane(jrole.Value, "Movement", CoordinationLane.Movement, res.Movement[(int)role], name, jrole.Name);
                ReadLane(jrole.Value, "Constraint", CoordinationLane.Constraint, res.Constraint[(int)role], name, jrole.Name);
```

and add the private helper to the converter class:

```csharp
    private static void ReadLane(JsonElement jrole, string laneKey, CoordinationLane lane, List<Plan.Entry> dest, string planName, string roleName)
    {
        if (!jrole.TryGetProperty(laneKey, out var jlane))
            return;

        foreach (var js in jlane.EnumerateArray())
        {
            var optName = js.GetProperty(nameof(CoordinationValue.Option)).GetString() ?? "";
            if (!Enum.TryParse<CoordinationDirective>(optName, out var opt) || !Enum.IsDefined(opt) || !opt.IsValidFor(lane))
            {
                Service.Log($"Error while deserializing coordination plan {planName}: invalid directive {optName} in {laneKey} lane for {roleName}");
                continue;
            }

            var e = new Plan.Entry(new CoordinationValue() { Option = opt });
            ReadEntryFields(ref e, js);
            dest.Add(e);
        }
    }
```

In `Write`, the role loop currently emits only the `Movement` array. Change the per-role block so a role is emitted when EITHER lane is non-empty, writing each non-empty lane (same entry-object shape):

```csharp
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var movement = value.Movement[i];
            var constraint = value.Constraint[i];
            if (movement.Count == 0 && constraint.Count == 0)
                continue;

            writer.WriteStartObject(((PartyRolesConfig.Assignment)i).ToString());
            WriteLane(writer, "Movement", movement);
            WriteLane(writer, "Constraint", constraint);
            writer.WriteEndObject();
        }
```

with the private helper:

```csharp
    private static void WriteLane(Utf8JsonWriter writer, string laneKey, List<Plan.Entry> lane)
    {
        if (lane.Count == 0)
            return;

        writer.WriteStartArray(laneKey);
        foreach (var e in lane)
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(CoordinationValue.Option), ((CoordinationValue)e.Value).Option.ToString());
            WriteEntryFields(writer, e);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
```

(Phase A plan files contain only `Movement` keys and still load — `ReadLane` no-ops on the missing `Constraint` property. Backward compatible.)

- [ ] **Step 4: Build gate**

Run the baseline-diff commands from Global Constraints. Expected: empty diff.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/CoordinationValue.cs BossMod/Coordination/CoordinationPlan.cs
git commit -m "feat(coordination): constraint lane data model and new directives"
```

---

### Task 2: Execution — constraint lanes + time-explicit preview accessors

**Files:**
- Modify: `BossMod/Coordination/CoordinationPlanExecution.cs`

**Interfaces:**
- Consumes: Task 1 (`Constraint` lanes, `IsMovement`/`IsConstraint`), `PlanExecution.BuildEntries/GetEntryAt/FindCurrentStateData/GetVirtualTime`.
- Produces: `ActiveConstraint(PartyRolesConfig.Assignment role)` → `(CoordinationValue Value, float ExpireIn)?`; branch-agnostic preview accessors `PreviewMovementAt(role, float t)` / `PreviewConstraintAt(role, float t)` → `CoordinationValue?` (Task 8 consumes these). `ActiveMovement` now filters `IsMovement()`.

- [ ] **Step 1: Extend the class**

Replace the class body below the constructor region with the following (keep the existing fields, add `_constraint`, build it in the ctor next to `_movement`):

Add field:
```csharp
    private readonly List<PlanExecution.EntryData>[] _constraint = new List<PlanExecution.EntryData>[CoordinationPlan.NumRoles];
```

In the ctor loop, replace the single-lane build with:
```csharp
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            _movement[i] = plan != null ? _timeline.BuildEntries(plan.Movement[i]) : [];
            _constraint[i] = plan != null ? _timeline.BuildEntries(plan.Constraint[i]) : [];
        }
```

Replace `ActiveMovement` and add the new members:

```csharp
    // active movement directive for a role, plus seconds until its window ends (= arrival deadline);
    // overlapping entries resolve latest-start-wins, same as cooldown plan tracks
    public (CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role) => ActiveIn(_movement, role, static d => d.IsMovement());

    // active constraint directive for a role (KeepIn/KeepOut), plus seconds until its window ends
    public (CoordinationValue Value, float ExpireIn)? ActiveConstraint(PartyRolesConfig.Assignment role) => ActiveIn(_constraint, role, static d => d.IsConstraint());

    private (CoordinationValue Value, float ExpireIn)? ActiveIn(List<PlanExecution.EntryData>[] lanes, PartyRolesConfig.Assignment role, Func<CoordinationDirective, bool> laneFilter)
    {
        if (role >= PartyRolesConfig.Assignment.Unassigned)
            return null;

        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        var entry = _timeline.GetEntryAt(lanes[(int)role], t, s);
        return entry?.Value is CoordinationValue v && laneFilter(v.Option)
            ? (v, entry.WindowEnd - t)
            : null;
    }

    // preview accessors: evaluate the plan at an arbitrary virtual time, ignoring branch filtering
    // (the editor preview has no live branch context; latest-start-wins is preserved)
    public CoordinationValue? PreviewMovementAt(PartyRolesConfig.Assignment role, float t) => PreviewIn(_movement, role, t, static d => d.IsMovement());
    public CoordinationValue? PreviewConstraintAt(PartyRolesConfig.Assignment role, float t) => PreviewIn(_constraint, role, t, static d => d.IsConstraint());

    private static CoordinationValue? PreviewIn(List<PlanExecution.EntryData>[] lanes, PartyRolesConfig.Assignment role, float t, Func<CoordinationDirective, bool> laneFilter)
    {
        if (role >= PartyRolesConfig.Assignment.Unassigned)
            return null;

        PlanExecution.EntryData? best = null;
        foreach (var e in lanes[(int)role])
            if (t >= e.WindowStart && t <= e.WindowEnd && (best == null || e.WindowStart > best.WindowStart))
                best = e;
        return best?.Value is CoordinationValue v && laneFilter(v.Option) ? v : null;
    }
```

- [ ] **Step 2: Build gate** (baseline-diff empty)

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationPlanExecution.cs
git commit -m "feat(coordination): constraint lane execution and preview accessors"
```

---

### Task 3: Resolution — new reference frames + zone geometry + shape builder

**Files:**
- Modify: `BossMod/Coordination/CoordinationResolve.cs`

**Interfaces:**
- Consumes: Task 1 enums; `module.Enemies(uint)` (`BossModule.cs:34`), `PartyRolesConfig.SlotsPerAssignment` (`PartyRolesConfig.cs:42`), `module.Raid[slot]`, `SDCircle/SDInvertedCircle/SDDonut/SDInvertedDonut/SDDonutSector/SDInvertedDonutSector` (`BossMod/Util/ShapeDistance/GenericShapes.cs:41,105,151,240,597,861`).
- Produces:
  - `WPos? ResolvePosition(CoordinationValue v, BossModule module, WPos near)` — signature gains `near` (used by `EnemyByOID`); ALL existing callers updated in Task 4.
  - `readonly record struct ZoneGeometry(WPos Anchor, float RMin, float RMax, Angle CenterDir, Angle HalfWidth, bool FullCircle)`
  - `ZoneGeometry? ResolveZoneGeometry(CoordinationValue v, BossModule module, WPos near)`
  - `ShapeDistance? ResolveZone(CoordinationValue v, BossModule module, WPos near)` — KeepIn → inverted region, KeepOut → direct region.
  - `const float DefaultZoneOuter = 100f` (annulus outer bound when `RangeMax` unset — larger than any arena).

- [ ] **Step 1: Rewrite the file**

```csharp
namespace BossMod.Coordination;

// resolves a directive's reference frame to live world geometry, every frame;
// pure function of (world state, value, resolving player's position) - keeps all 8 clients consistent.
// null = anchor unavailable (waymark unplaced, actor dead/absent) -> directive is inert this frame.
public static class CoordinationResolve
{
    public const float DefaultZoneOuter = 100f; // annulus outer bound when RangeMax is unset; larger than any arena

    // sector∩annulus zone parameters resolved to world space; consumed by the shape builder and the arena overlay
    public readonly record struct ZoneGeometry(WPos Anchor, float RMin, float RMax, Angle CenterDir, Angle HalfWidth, bool FullCircle);

    public static WPos? ResolvePosition(CoordinationValue v, BossModule module, WPos near) => v.Ref switch
    {
        PositionRef.Absolute => new WPos(v.Offset1, v.Offset2),
        PositionRef.ArenaCenter => module.Center + new WDir(v.Offset1, v.Offset2),
        PositionRef.Waymark => ResolveWaymark(v, module),
        PositionRef.Boss => ResolveBossRelative(v, module),
        PositionRef.BossFixed => ResolveBossFixed(v, module),
        PositionRef.PartyRole => ResolvePartyRole(v, module),
        PositionRef.EnemyByOID => ResolveEnemyByOID(v, module, near),
        _ => null
    };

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

    // KeepIn: forbid everywhere OUTSIDE the region (inverted shape); KeepOut: forbid the region itself.
    public static ShapeDistance? ResolveZone(CoordinationValue v, BossModule module, WPos near)
    {
        if (ResolveZoneGeometry(v, module, near) is not { } g)
            return null;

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
    }

    private static WPos? ResolveWaymark(CoordinationValue v, BossModule module)
    {
        if (v.RefParam is < 0 or >= (int)Waymark.Count)
            return null;
        return module.WorldState.Waymarks[(Waymark)v.RefParam] is { } wp
            ? new WPos(wp.X, wp.Z) + new WDir(v.Offset1, v.Offset2)
            : null;
    }

    private static WPos? ResolveBossRelative(CoordinationValue v, BossModule module)
    {
        var boss = module.PrimaryActor;
        if (boss.IsDeadOrDestroyed)
            return null;
        var forward = boss.Rotation.ToDirection();
        return boss.Position + forward.OrthoR() * v.Offset1 + forward * v.Offset2;
    }

    private static WPos? ResolveBossFixed(CoordinationValue v, BossModule module)
    {
        var boss = module.PrimaryActor;
        return boss.IsDeadOrDestroyed ? null : boss.Position + new WDir(v.Offset1, v.Offset2);
    }

    private static WPos? ResolvePartyRole(CoordinationValue v, BossModule module)
    {
        if (v.RefParam is < 0 or >= (int)PartyRolesConfig.Assignment.Unassigned)
            return null;
        var spa = Service.Config.Get<PartyRolesConfig>().SlotsPerAssignment(module.Raid);
        if (spa.Length == 0)
            return null;
        var actor = module.Raid[spa[v.RefParam]];
        return actor == null || actor.IsDeadOrDestroyed ? null : actor.Position + new WDir(v.Offset1, v.Offset2);
    }

    private static WPos? ResolveEnemyByOID(CoordinationValue v, BossModule module, WPos near)
    {
        Actor? best = null;
        var bestDistSq = float.MaxValue;
        var enemies = module.Enemies((uint)v.RefParam);
        for (var i = 0; i < enemies.Count; ++i)
        {
            var e = enemies[i];
            if (e.IsDeadOrDestroyed)
                continue;
            var distSq = (e.Position - near).LengthSq();
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = e;
            }
        }
        return best == null ? null : best.Position + new WDir(v.Offset1, v.Offset2);
    }
}
```

Note: this changes `ResolvePosition`'s signature — `CoordinationManager.Apply` (the only current caller) breaks until Task 4. Commit Tasks 3 and 4 TOGETHER if the intermediate build-gate diff shows a new error in `CoordinationManager.cs`; otherwise commit separately. (Recommended: implement Task 3 and 4 in one session, run the gate once, commit as two commits only if the gate passes after Task 3 alone — it will not — so: **do Task 3+4 as one commit-gated unit, two logical steps, one gate run, and use Task 4's commit step for both files.** Task 4's commit command includes this file.)

- [ ] **Step 2: proceed directly to Task 4** (shared build gate + commit).

---

### Task 4: Runtime — apply constraint zones, expose execution for the overlay

**Files:**
- Modify: `BossMod/Coordination/CoordinationManager.cs`

**Interfaces:**
- Consumes: Tasks 2, 3.
- Produces: `CoordinationPlanExecution? GetExecution(BossModule module)` (public — Task 5/8 overlay consumes it; returns the cached exec for the selected plan, rebuilding as needed); `Apply` now resolves the player actor, passes `player.Position` as `near`, and emits constraint forbidden zones.

- [ ] **Step 1: Rework `CoordinationManager`**

Replace the `Apply` method and add `GetExecution` (keep `Initialize`/`SelectedPlan`/fields as-is):

```csharp
    // cached execution for (module, selected plan); rebuilt when either changes. Also used by the arena overlay.
    public static CoordinationPlanExecution? GetExecution(BossModule module)
    {
        var plan = SelectedPlan(module.GetType());
        if (plan == null)
        {
            _exec = null;
            return null;
        }
        if (_exec == null || _exec.Module != module || _exec.Plan != plan)
            _exec = new(module, plan);
        return _exec;
    }

    // called once per frame after boss module components have populated hints
    public static void Apply(BossModule? module, AIHints hints)
    {
        if (module == null || !Service.Config.Get<CoordinationConfig>().Enabled)
        {
            _exec = null;
            return;
        }

        var exec = GetExecution(module);
        if (exec == null)
            return;

        var roles = Service.Config.Get<PartyRolesConfig>().AssignmentsPerSlot(module.Raid);
        if (roles.Length == 0)
            return; // roles unassigned/duplicated; the arena overlay surfaces this

        var player = module.Raid[PartyState.PlayerSlot];
        if (player == null || player.IsDead)
            return;

        var role = roles[PartyState.PlayerSlot];
        if (exec.ActiveMovement(role) is { } active && CoordinationResolve.ResolvePosition(active.Value, module, player.Position) is { } pos)
        {
            var playerPlan = new PlayerPlan(
                targetPos: pos,
                radius: active.Value.Radius,
                activation: module.WorldState.CurrentTime.AddSeconds(active.ExpireIn),
                hard: active.Value.Hard,
                weight: active.Value.Weight);
            AssignmentHintBridge.Apply(playerPlan, hints);
        }

        if (exec.ActiveConstraint(role) is { } constraint && CoordinationResolve.ResolveZone(constraint.Value, module, player.Position) is { } zone)
            hints.AddForbiddenZone(zone); // immediate activation: in force for the whole active window
    }
```

Also update the stale comment `// roles unassigned/duplicated; AssignmentStatusHint surfaces this pre-pull` — the referenced component is never instantiated (dead code); the replacement comment above ("the arena overlay surfaces this") reflects the Task 5 warning.

- [ ] **Step 2: Build gate** (covers Tasks 3+4 together; baseline-diff empty)

- [ ] **Step 3: Commit (both files)**

```bash
git add BossMod/Coordination/CoordinationResolve.cs BossMod/Coordination/CoordinationManager.cs
git commit -m "feat(coordination): new reference frames and constraint zone runtime"
```

---

### Task 5: Live-arena overlay + BossModule hook + config toggles

**Files:**
- Create: `BossMod/Coordination/CoordinationOverlay.cs`
- Modify: `BossMod/BossModule/BossModule.cs` (ONE inserted line)
- Modify: `BossMod/Coordination/CoordinationConfig.cs` (two new toggles)

**Interfaces:**
- Consumes: `CoordinationManager.GetExecution` (Task 4), `CoordinationResolve` (Task 3), `MiniArena.AddCircle/AddLine/AddDonutCone/TextWorld/TextScreen` (`BossMod/BossModule/MiniArena.cs:110,146,171,483,490`), `Colors.Safe/Danger/TextColor1` (`BossMod/Util/Color.cs`).
- Produces: `static class CoordinationOverlay` with `void DrawArenaOverlay(BossModule module, int pcSlot, Actor pc)` and static preview state `float? PreviewTime` / `CoordinationPlan? PreviewPlan` (consumed/written by Task 8). The `BossModule` hook line.

- [ ] **Step 1: Write `CoordinationOverlay.cs`**

```csharp
namespace BossMod.Coordination;

// draws the coordination plan on the live arena: the local player's active directive (and optionally
// everyone's), plus the editor's preview-at-time. Pure display - never touches AIHints.
public static class CoordinationOverlay
{
    // set by the plan editor while scrubbing; non-null switches the overlay to all-roles preview mode
    public static float? PreviewTime;
    // the editor's live (possibly unsaved) plan clone; preview uses it instead of the selected plan
    public static CoordinationPlan? PreviewPlan;

    private static CoordinationPlanExecution? _previewExec;

    public static void DrawArenaOverlay(BossModule module, int pcSlot, Actor pc)
    {
        var config = Service.Config.Get<CoordinationConfig>();
        if (!config.Enabled || !config.ShowOverlay)
            return;

        var roles = Service.Config.Get<PartyRolesConfig>().AssignmentsPerSlot(module.Raid);

        if (PreviewTime is { } previewTime && PreviewPlan is { } previewPlan && previewPlan.Encounter == module.GetType())
        {
            if (_previewExec == null || _previewExec.Module != module || _previewExec.Plan != previewPlan)
                _previewExec = new(module, previewPlan);
            DrawPreview(module, _previewExec, previewTime, roles);
            return;
        }
        _previewExec = null;

        if (roles.Length == 0)
        {
            // TextScreen takes absolute screen coordinates; ScreenCenter/ScreenHalfSize are public (MiniArena.cs:45,49)
            module.Arena.TextScreen(module.Arena.ScreenCenter + new Vector2(0, -module.Arena.ScreenHalfSize - 20f), "Coordination: party roles unassigned", Colors.Danger);
            return;
        }

        var exec = CoordinationManager.GetExecution(module);
        if (exec == null)
            return;

        for (var slot = 0; slot < roles.Length; ++slot)
        {
            var isSelf = slot == pcSlot;
            if (!isSelf && !config.ShowAllPlayers)
                continue;

            var actor = module.Raid[slot];
            if (actor == null)
                continue;

            var role = roles[slot];
            var color = isSelf ? Colors.Safe : Colors.TextColor1;

            if (exec.ActiveMovement(role) is { } move && CoordinationResolve.ResolvePosition(move.Value, module, actor.Position) is { } pos)
            {
                module.Arena.AddCircle(pos, move.Value.Radius, color, isSelf ? 2f : 1f);
                module.Arena.AddLine(actor.Position, pos, color);
                if (!isSelf || move.Value.Option != CoordinationDirective.GoTo)
                    module.Arena.TextWorld(pos, isSelf ? move.Value.Option.ToString() : role.ToString(), color, 12f);
            }

            if (isSelf && exec.ActiveConstraint(role) is { } zone && CoordinationResolve.ResolveZoneGeometry(zone.Value, module, actor.Position) is { } g)
                DrawZoneOutline(module, g, zone.Value.Option == CoordinationDirective.KeepIn ? Colors.Safe : Colors.Danger);
        }
    }

    private static void DrawPreview(BossModule module, CoordinationPlanExecution exec, float t, PartyRolesConfig.Assignment[] roles)
    {
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            // best-effort anchor for EnemyByOID resolution: the role's live actor if roles are assigned, else arena center
            var near = module.Center;
            if (roles.Length != 0)
                for (var slot = 0; slot < roles.Length; ++slot)
                    if (roles[slot] == role && module.Raid[slot] is { } actor)
                        near = actor.Position;

            if (exec.PreviewMovementAt(role, t) is { } move && CoordinationResolve.ResolvePosition(move, module, near) is { } pos)
            {
                module.Arena.AddCircle(pos, move.Radius, Colors.Safe);
                module.Arena.TextWorld(pos, role.ToString(), Colors.Safe, 12f);
            }

            if (exec.PreviewConstraintAt(role, t) is { } zone && CoordinationResolve.ResolveZoneGeometry(zone, module, near) is { } g)
                DrawZoneOutline(module, g, zone.Option == CoordinationDirective.KeepIn ? Colors.Safe : Colors.Danger);
        }
    }

    private static void DrawZoneOutline(BossModule module, CoordinationResolve.ZoneGeometry g, uint color)
    {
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
    }
}
```

(`ScreenHalfSize` and `ScreenCenter` are verified public members — `MiniArena.cs:45,49`.)

- [ ] **Step 2: Add the BossModule hook**

In `BossMod/BossModule/BossModule.cs`, inside `DrawArena(...)`, find the component foreground loop (anchor by code, not line):

```csharp
        DrawArenaForeground(pcSlot, pc);
```
followed by the `for` loop calling `Components[i].DrawArenaForeground(pcSlot, pc);`. Immediately AFTER that loop's closing brace (and before the melee-range-indicator `if (WindowConfig.ShowMeleeRangeIndicator)` block), insert:

```csharp
        Coordination.CoordinationOverlay.DrawArenaOverlay(this, pcSlot, pc);
```

This is the ONLY change to `BossModule.cs`. Verify with `git diff BossMod/BossModule/BossModule.cs` — exactly one inserted line.

- [ ] **Step 3: Add the config toggles**

In `BossMod/Coordination/CoordinationConfig.cs`, after the `Enabled` property add:

```csharp
    [PropertyDisplay("Draw directives on the arena", tooltip: "Shows your active movement/constraint directive on the boss module arena. Works for human-controlled players too - AI mode is not required.")]
    public bool ShowOverlay = true;

    [PropertyDisplay("Also draw other party members' directives")]
    public bool ShowAllPlayers = false;
```

- [ ] **Step 4: Build gate** (baseline-diff empty; fix the `ScreenHalfSize` note if it surfaces)

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/CoordinationOverlay.cs BossMod/BossModule/BossModule.cs BossMod/Coordination/CoordinationConfig.cs
git commit -m "feat(coordination): live arena overlay for directives and zones"
```

---

### Task 6: Editor — constraint columns, lane-aware value editor, column visibility

**Files:**
- Modify: `BossMod/Timeline/ColumnPlannerTrackCoordination.cs` (lane parameter)
- Modify: `BossMod/Coordination/UICoordinationValue.cs` (lane-filtered editor + constraint fields + new ref params)
- Modify: `BossMod/Timeline/CoordinationPlannerColumns.cs` (16 columns + visibility popup + two-lane sync/marshal)

**Interfaces:**
- Consumes: Task 1 (`CoordinationLane`, `IsValidFor`), `UICombo.Enum(..., filter:)`, `BossModuleRegistry.Info?.ObjectIDType` (for the OID dropdown, mirroring `UIStrategyValue.cs:186-195`).
- Produces: `ColumnPlannerTrackCoordination` ctor becomes `(Timeline, StateMachineTree, List<int>, string, CoordinationLane lane, BossModuleRegistry.Info? moduleInfo)`; `UICoordinationValue.DrawEditor(CoordinationValue v, CoordinationLane lane, BossModuleRegistry.Info? moduleInfo)`; `CoordinationPlannerColumns` builds 8 movement + 8 constraint columns (constraint hidden by default, `Width = 0`) with a "Column visibility" popup. Task 7 extends the same files.

- [ ] **Step 1: Lane-aware track column**

Replace `ColumnPlannerTrackCoordination.cs` content with:

```csharp
using BossMod.Autorotation;
using BossMod.Coordination;

namespace BossMod;

// one timeline column = one role's movement OR constraint lane in a coordination plan
public sealed class ColumnPlannerTrackCoordination(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name, CoordinationLane lane, BossModuleRegistry.Info? moduleInfo)
    : ColumnPlannerTrack(timeline, tree, phaseBranches, name)
{
    public readonly CoordinationLane Lane = lane;

    protected override StrategyValue GetDefaultValue() => new CoordinationValue() { Option = Lane == CoordinationLane.Movement ? CoordinationDirective.GoTo : CoordinationDirective.KeepIn };

    protected override void RefreshElement(Element e)
    {
        if (e.Value is CoordinationValue v)
        {
            e.Window.Color = v.Option switch
            {
                CoordinationDirective.GoTo => Timeline.Colors.PlannerWindow[0],
                CoordinationDirective.Drop => Timeline.Colors.PlannerWindow[1 % Timeline.Colors.PlannerWindow.Length],
                CoordinationDirective.KnockbackSpot => Timeline.Colors.PlannerWindow[2 % Timeline.Colors.PlannerWindow.Length],
                CoordinationDirective.KeepIn => Timeline.Colors.PlannerWindow[3 % Timeline.Colors.PlannerWindow.Length],
                CoordinationDirective.KeepOut => Timeline.Colors.PlannerWindow[4 % Timeline.Colors.PlannerWindow.Length],
                _ => Timeline.Colors.PlannerFallback
            };
            e.EffectLength = 0;
            e.CooldownLength = 0;
        }
    }

    protected override List<string> DescribeElement(Element e) => e.Value is CoordinationValue v ? UICoordinationValue.Preview(v) : [];

    protected override bool EditElement(Element e) => (e.Value is CoordinationValue v && UICoordinationValue.DrawEditor(v, Lane, moduleInfo)) | EditElementWindow(e);
}
```

- [ ] **Step 2: Lane-aware value editor**

In `UICoordinationValue.cs`:

Extend `Preview` to describe zones — replace the `Mode:` line logic:

```csharp
    public static List<string> Preview(CoordinationValue v) => [
        $"Directive: {v.Option}",
        $"Position: {DescribeRef(v)}",
        v.Option.IsConstraint()
            ? $"Zone: range {v.RangeMin:f1}-{(v.RangeMax > v.RangeMin ? v.RangeMax : 0):f1}, sector {v.SectorDir:f0}° ±{v.SectorWidth * 0.5f:f0}°"
            : $"Mode: {(v.Hard ? $"hard, radius {v.Radius:f1}" : $"soft, weight {v.Weight:f1}")}",
        $"Comment: {v.Comment}"
    ];
```

Replace `DrawEditor` with the lane-aware version:

```csharp
    public static bool DrawEditor(CoordinationValue v, CoordinationLane lane, BossModuleRegistry.Info? moduleInfo)
    {
        var modified = UICombo.Enum("Directive", ref v.Option, filter: d => d == CoordinationDirective.Disabled || d.IsValidFor(lane));
        if (v.Option == CoordinationDirective.Disabled)
            return modified;

        modified |= UICombo.Enum("Position reference", ref v.Ref);
        using (ImRaii.PushIndent())
        {
            switch (v.Ref)
            {
                case PositionRef.Waymark:
                    var wm = (Waymark)v.RefParam;
                    if (UICombo.Enum("Waymark", ref wm, filter: w => w != Waymark.Count))
                    {
                        v.RefParam = (int)wm;
                        modified = true;
                    }
                    break;
                case PositionRef.PartyRole:
                    var role = (PartyRolesConfig.Assignment)Math.Clamp(v.RefParam, 0, (int)PartyRolesConfig.Assignment.Unassigned - 1);
                    if (UICombo.Enum("Anchor role", ref role, filter: r => r != PartyRolesConfig.Assignment.Unassigned))
                    {
                        v.RefParam = (int)role;
                        modified = true;
                    }
                    break;
                case PositionRef.EnemyByOID:
                    if (moduleInfo?.ObjectIDType != null)
                    {
                        var oid = (Enum)Enum.ToObject(moduleInfo.ObjectIDType, (uint)v.RefParam);
                        if (UICombo.Enum("OID", ref oid))
                        {
                            v.RefParam = (int)(uint)(object)oid;
                            modified = true;
                        }
                    }
                    else
                    {
                        modified |= ImGui.InputInt("Enemy OID", ref v.RefParam);
                    }
                    break;
            }

            switch (v.Ref)
            {
                case PositionRef.Absolute:
                    modified |= ImGui.InputFloat("X", ref v.Offset1);
                    modified |= ImGui.InputFloat("Z", ref v.Offset2);
                    break;
                case PositionRef.Boss:
                    modified |= ImGui.DragFloat("Right offset", ref v.Offset1, 0.1f, -30, 30);
                    modified |= ImGui.DragFloat("Forward offset", ref v.Offset2, 0.1f, -30, 30);
                    break;
                default:
                    modified |= ImGui.DragFloat("X offset", ref v.Offset1, 0.1f, -30, 30);
                    modified |= ImGui.DragFloat("Z offset", ref v.Offset2, 0.1f, -30, 30);
                    break;
            }
        }

        if (v.Option.IsConstraint())
        {
            modified |= ImGui.DragFloat("Range min", ref v.RangeMin, 0.5f, 0, 50);
            modified |= ImGui.DragFloat("Range max (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
            modified |= ImGui.DragFloat("Sector direction (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
            modified |= ImGui.DragFloat("Sector width (deg, 0 = full circle)", ref v.SectorWidth, 1f, 0, 360);
        }
        else
        {
            modified |= ImGui.Checkbox("Hard (must reach, costs uptime)", ref v.Hard);
            if (v.Hard)
                modified |= ImGui.DragFloat("Acceptance radius", ref v.Radius, 0.1f, 0.5f, 10f);
            else
                modified |= ImGui.DragFloat("Attraction weight", ref v.Weight, 0.1f, 0.1f, 20f);
        }

        modified |= ImGui.InputText("Comment", ref v.Comment, 256);
        return modified;
    }
```

(Keep `DescribeRef` and extend its switch with the three new refs:)

```csharp
        PositionRef.BossFixed => $"boss (fixed) + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.PartyRole => $"{(PartyRolesConfig.Assignment)Math.Clamp(v.RefParam, 0, 8)} + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.EnemyByOID => $"enemy 0x{(uint)v.RefParam:X} + ({v.Offset1:f1}, {v.Offset2:f1})",
```

- [ ] **Step 3: Two-lane column group**

In `CoordinationPlannerColumns.cs`:
- Add field `private readonly ColumnPlannerTrackCoordination[] _colsConstraint = new ColumnPlannerTrackCoordination[CoordinationPlan.NumRoles];` next to `_colsMovement`.
- In the ctor, resolve `var moduleInfo = BossModuleRegistry.FindByType(plan.Encounter);` once, then build both column sets (movement first, then constraint; constraint hidden by default):

```csharp
        var moduleInfo = BossModuleRegistry.FindByType(plan.Encounter);
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            var lane = i;
            var mcol = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, role.ToString(), CoordinationLane.Movement, moduleInfo));
            mcol.Width = _trackWidth;
            mcol.NotifyModified = () => OnModified(CoordinationLane.Movement, lane);
            _colsMovement[i] = mcol;
        }
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            var lane = i;
            var ccol = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, $"{role}*", CoordinationLane.Constraint, moduleInfo));
            ccol.Width = 0; // constraint columns hidden until used (spec par.6)
            ccol.NotifyModified = () => OnModified(CoordinationLane.Constraint, lane);
            _colsConstraint[i] = ccol;
        }
        SyncCreateImport();
```

- Replace `OnModified(int lane)` with the lane-kind-aware version, and replace `SyncCreateImport` with the two-lane version:

```csharp
    private void OnModified(CoordinationLane kind, int lane)
    {
        Modified = true;
        var entries = kind == CoordinationLane.Movement ? Plan.Movement[lane] : Plan.Constraint[lane];
        var col = kind == CoordinationLane.Movement ? _colsMovement[lane] : _colsConstraint[lane];
        entries.Clear();
        foreach (var e in col.Elements)
            entries.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }

    private void SyncCreateImport()
    {
        for (var i = Plan.PhaseDurations.Count; i < _tree.Phases.Count; ++i)
            Plan.PhaseDurations.Add(_tree.Phases[i].Duration);
        _tree.ApplyTimings(Plan.PhaseDurations);

        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            SyncLane(Plan.Movement[i], _colsMovement[i]);
            SyncLane(Plan.Constraint[i], _colsConstraint[i]);
            if (Plan.Constraint[i].Count > 0 && _colsConstraint[i].Width == 0)
                _colsConstraint[i].Width = _trackWidth; // reveal constraint columns that have entries
        }
    }

    private void SyncLane(List<Plan.Entry> laneEntries, ColumnPlannerTrackCoordination col)
    {
        // snapshot first: RemoveElement fires NotifyModified, which rewrites the lane from
        // the shrinking element list and would otherwise clear the freshly imported entries
        var entries = new List<Plan.Entry>(laneEntries);
        while (col.Elements.Count > 0)
            col.RemoveElement(0);
        laneEntries.Clear();
        laneEntries.AddRange(entries);
        foreach (var e in entries)
        {
            var state = _tree.Nodes.GetValueOrDefault(e.StateID);
            if (state != null)
                col.AddElement(state, e.TimeSinceActivation, e.WindowLength, e.Disabled, e.Value);
        }
    }
```
- In `DrawCommonControls`, add a "Column visibility" button + popup before the export button, mirroring `CooldownPlannerColumns.cs`'s columns popup:

```csharp
        if (ImGui.Button("Column visibility"))
            ImGui.OpenPopup("columns");
        ImGui.SameLine();
        ...existing buttons...

        using (var popup = ImRaii.Popup("columns"))
        {
            if (popup)
            {
                for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
                {
                    var role = (PartyRolesConfig.Assignment)i;
                    var mv = _colsMovement[i].Width > 0;
                    if (ImGui.Checkbox($"{role} move", ref mv))
                        _colsMovement[i].Width = mv ? _trackWidth : 0;
                    ImGui.SameLine();
                    var cv = _colsConstraint[i].Width > 0;
                    if (ImGui.Checkbox($"{role} zone", ref cv))
                        _colsConstraint[i].Width = cv ? _trackWidth : 0;
                }
            }
        }
```

- In `DrawPhaseControls`, update all elements of both column arrays on phase-duration change.

- [ ] **Step 4: Build gate** (baseline-diff empty)

- [ ] **Step 5: Commit**

```bash
git add BossMod/Timeline/ColumnPlannerTrackCoordination.cs BossMod/Coordination/UICoordinationValue.cs BossMod/Timeline/CoordinationPlannerColumns.cs
git commit -m "feat(coordination): constraint lane editor columns and zone fields"
```

---

### Task 7: Multi-role stamping with group templates

**Files:**
- Modify: `BossMod/Timeline/ColumnPlannerTrackCoordination.cs` (stamp callback + popup section)
- Modify: `BossMod/Timeline/CoordinationPlannerColumns.cs` (stamp implementation)

**Interfaces:**
- Consumes: `GroupAssignmentLightParties.DefaultLightParties()` / `GroupAssignmentDDSupportPairs.DefaultOneMeleePerPair()` (`BossMod/Config/GroupAssignment.cs:71,96` — `Assignments` is `int[]` role→group indexed by `(int)Assignment`), `BitMask`.
- Produces: `ColumnPlannerTrackCoordination.StampRoles` — `public Action<Element, BitMask>? StampRoles;` (BitMask bit i = copy to role i); stamp UI inside the entry popup; `CoordinationPlannerColumns` clones entries into the same-lane columns of the target roles.

- [ ] **Step 1: Stamp UI in the track column**

In `ColumnPlannerTrackCoordination.cs`, add `using Dalamud.Bindings.ImGui;` to the file's usings (first ImGui use in this file), add the field, and extend `EditElement`:

```csharp
    public Action<Element, BitMask>? StampRoles; // bit i = copy this element to role i's same-kind lane

    protected override bool EditElement(Element e)
    {
        var modified = (e.Value is CoordinationValue v && UICoordinationValue.DrawEditor(v, Lane, moduleInfo)) | EditElementWindow(e);
        if (StampRoles != null)
        {
            ImGui.Separator();
            ImGui.TextUnformatted("Copy to roles:");
            for (var i = 0; i < 8; ++i)
            {
                if (i > 0)
                    ImGui.SameLine();
                if (ImGui.SmallButton(((PartyRolesConfig.Assignment)i).ToString()))
                    StampRoles(e, new BitMask(1ul << i));
            }
            if (ImGui.SmallButton("All"))
                StampRoles(e, new BitMask(0xfful));
            ImGui.SameLine();
            if (ImGui.SmallButton("Light party 1"))
                StampRoles(e, GroupMask(GroupAssignmentLightParties.DefaultLightParties().Assignments, 0));
            ImGui.SameLine();
            if (ImGui.SmallButton("Light party 2"))
                StampRoles(e, GroupMask(GroupAssignmentLightParties.DefaultLightParties().Assignments, 1));
            ImGui.SameLine();
            if (ImGui.SmallButton("Supports"))
                StampRoles(e, new BitMask(0x0ful)); // MT,OT,H1,H2
            ImGui.SameLine();
            if (ImGui.SmallButton("DDs"))
                StampRoles(e, new BitMask(0xf0ul)); // M1,M2,R1,R2
        }
        return modified;
    }

    private static BitMask GroupMask(int[] roleToGroup, int group)
    {
        BitMask mask = default;
        for (var i = 0; i < roleToGroup.Length; ++i)
            if (roleToGroup[i] == group)
                mask.Set(i);
        return mask;
    }
```

(This requires making the primary-ctor `moduleInfo` accessible in `EditElement` — primary constructor parameters are captured automatically; no change needed.)

- [ ] **Step 2: Stamp implementation in the column group**

In `CoordinationPlannerColumns`'s ctor, in each of the two column-creation loops (Task 6 Step 3), wire the callback right after `NotifyModified` using the same captured `lane` copy:

```csharp
            mcol.StampRoles = (elem, mask) => Stamp(CoordinationLane.Movement, lane, elem, mask);
```
```csharp
            ccol.StampRoles = (elem, mask) => Stamp(CoordinationLane.Constraint, lane, elem, mask);
```

and add the method (uses the `BitMask` indexer; `BitMask(ulong raw)` primary ctor verified at `BossMod/Util/BitMask.cs:6`):

```csharp
    private void Stamp(CoordinationLane kind, int sourceRole, ColumnPlannerTrack.Element elem, BitMask targetRoles)
    {
        if (elem.Value is not CoordinationValue v)
            return;

        var cols = kind == CoordinationLane.Movement ? _colsMovement : _colsConstraint;
        for (var role = 0; role < CoordinationPlan.NumRoles; ++role)
        {
            if (role == sourceRole || !targetRoles[role])
                continue;
            var copy = v with { }; // record shallow clone: all fields are value types or strings - independent copy
            cols[role].AddElement(elem.Window.AttachNode, elem.Window.Delay, elem.WindowLength, elem.Disabled, copy);
            if (cols[role].Width == 0)
                cols[role].Width = _trackWidth; // reveal the column the stamp landed in
            OnModified(kind, role);
        }
        Modified = true;
    }
```

- [ ] **Step 3: Build gate** (baseline-diff empty)

- [ ] **Step 4: Commit**

```bash
git add BossMod/Timeline/ColumnPlannerTrackCoordination.cs BossMod/Timeline/CoordinationPlannerColumns.cs
git commit -m "feat(coordination): multi-role stamping with group templates"
```

---

### Task 8: Editor preview-at-time

**Files:**
- Modify: `BossMod/Coordination/UICoordinationPlanEditorWindow.cs`
- Modify: `BossMod/Framework/Plugin.cs` (`HandleCoordinationCommand` passes the module)

**Interfaces:**
- Consumes: `Timeline.CurrentTime` (`float?`, seed-then-detect pattern from `ReplayTimelineWindow.cs:49-55`), `CoordinationOverlay.PreviewTime/PreviewPlan` (Task 5), `UIWindow.Dispose(bool)` virtual (`BossMod/Util/UIWindow.cs:82`).
- Produces: scrubbing the editor timeline draws all 8 roles' resolved spots/zones on the live arena; closing the window clears the preview.

- [ ] **Step 1: Extend the editor window**

- Change the ctor signature to also take the live module (nullable so config-time editing keeps working):

```csharp
    public UICoordinationPlanEditorWindow(CoordinationPlanDatabase db, CoordinationPlan plan, StateMachine sm, WorldState? ws = null, BossModule? liveModule = null)
```
storing `private readonly BossModule? _liveModule = liveModule;` (keep `_ws` as-is). In the ctor body, seed the timeline cursor: `_timeline.CurrentTime = 0;`

- In `Draw()`, add a preview checkbox + push the preview state each frame. Insert after the validation-warnings loop:

```csharp
        ImGui.Checkbox("Preview at timeline cursor (drag the marker on the time axis)", ref _previewEnabled);
        if (_previewEnabled && _liveModule != null)
        {
            CoordinationOverlay.PreviewTime = _timeline.CurrentTime;
            CoordinationOverlay.PreviewPlan = _planner.Plan;
        }
        else if (_ownsPreview)
        {
            ClearPreview();
        }
        _ownsPreview = _previewEnabled && _liveModule != null;
```

with fields `private bool _previewEnabled; private bool _ownsPreview;` and:

```csharp
    private void ClearPreview()
    {
        CoordinationOverlay.PreviewTime = null;
        CoordinationOverlay.PreviewPlan = null;
        _ownsPreview = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (_ownsPreview)
            ClearPreview();
        base.Dispose(disposing);
    }
```

- [ ] **Step 2: Pass the module from the command**

In `Plugin.cs` `HandleCoordinationCommand`, change the final construction line to:

```csharp
        _ = new Coordination.UICoordinationPlanEditorWindow(db, plan, module.StateMachine, _ws, module);
```

(Only this one line changes in `Plugin.cs`; verify with `git diff BossMod/Framework/Plugin.cs`.)

- [ ] **Step 3: Build gate** (baseline-diff empty)

- [ ] **Step 4: Commit**

```bash
git add BossMod/Coordination/UICoordinationPlanEditorWindow.cs BossMod/Framework/Plugin.cs
git commit -m "feat(coordination): editor preview-at-time on the live arena"
```

---

### Task 9: Validator extensions

**Files:**
- Modify: `BossMod/Coordination/CoordinationValidator.cs`

**Interfaces:**
- Consumes: Tasks 1-3.
- Produces: `Validate(plan, ws)` additionally checks both lanes and reports: constraint range/sector sanity, PartyRole/EnemyByOID ref-param sanity, and same-lane overlapping enabled entries (info-level).

- [ ] **Step 1: Extend `Validate`**

Rework the loop to iterate both lanes and add the new checks:

```csharp
    public static List<string> Validate(CoordinationPlan plan, WorldState? ws)
    {
        List<string> res = [];
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            ValidateLane(res, role, "movement", plan.Movement[i], ws);
            ValidateLane(res, role, "constraint", plan.Constraint[i], ws);
        }
        return res;
    }

    private static void ValidateLane(List<string> res, PartyRolesConfig.Assignment role, string laneName, List<Plan.Entry> lane, WorldState? ws)
    {
        for (var i = 0; i < lane.Count; ++i)
        {
            var e = lane[i];
            if (e.Disabled || e.Value is not CoordinationValue v || v.Option == CoordinationDirective.Disabled)
                continue;

            switch (v.Ref)
            {
                case PositionRef.Waymark:
                    if (v.RefParam is < 0 or >= (int)Waymark.Count)
                        res.Add($"{role} {laneName}: entry references invalid waymark index {v.RefParam}");
                    else if (ws != null && ws.Waymarks[(Waymark)v.RefParam] == null)
                        res.Add($"{role} {laneName}: waymark {(Waymark)v.RefParam} is not placed");
                    break;
                case PositionRef.PartyRole:
                    if (v.RefParam is < 0 or >= (int)PartyRolesConfig.Assignment.Unassigned)
                        res.Add($"{role} {laneName}: entry references invalid anchor role {v.RefParam}");
                    else if ((PartyRolesConfig.Assignment)v.RefParam == role)
                        res.Add($"{role} {laneName}: entry anchors on its own role");
                    break;
                case PositionRef.EnemyByOID:
                    if (v.RefParam <= 0)
                        res.Add($"{role} {laneName}: entry has no enemy OID set");
                    break;
            }

            if (v.Option.IsMovement() && v.Hard && v.Radius <= 0)
                res.Add($"{role} {laneName}: hard entry with non-positive acceptance radius");

            if (v.Option.IsConstraint())
            {
                if (v.RangeMax > 0 && v.RangeMax <= v.RangeMin)
                    res.Add($"{role} {laneName}: empty zone (range max {v.RangeMax:f1} <= range min {v.RangeMin:f1})");
                if (v.SectorWidth is < 0 or > 360)
                    res.Add($"{role} {laneName}: sector width {v.SectorWidth:f0} outside [0, 360]");
            }

            for (var j = i + 1; j < lane.Count; ++j)
                if (!lane[j].Disabled && Overlaps(e, lane[j]))
                {
                    res.Add($"{role} {laneName}: overlapping enabled entries (latest-start-wins applies)");
                    break;
                }
        }
    }

    // conservative same-state overlap check; entries on different states are not compared
    // (their absolute windows depend on phase timings the validator does not model)
    private static bool Overlaps(in Plan.Entry a, in Plan.Entry b)
        => a.StateID == b.StateID
        && a.TimeSinceActivation < b.TimeSinceActivation + b.WindowLength
        && b.TimeSinceActivation < a.TimeSinceActivation + a.WindowLength;
```

- [ ] **Step 2: Build gate** (baseline-diff empty)

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationValidator.cs
git commit -m "feat(coordination): validate constraint zones and lane overlaps"
```

---

## Manual In-Game Verification (Phase B additions)

For the user after the build ships; assumes the Phase A checklist passes.

| # | Setup | Action | Expected |
|---|---|---|---|
| 1 | Editor open (`/bmr coord`) | Column visibility popup | 8 "move" + 8 "zone" checkboxes; zone columns appear when checked |
| 2 | Constraint entry: KeepIn, Boss ref, range 15-0, sector 90° at direction 0 | Enable + pull, AI on | Player confined to the far south quadrant relative to boss facing; quadrant rotates as boss turns |
| 3 | Same, BossFixed ref | Boss turns | Quadrant does NOT rotate |
| 4 | KeepOut, ArenaCenter, range 0-10, full circle | Pull | AI never enters the center circle while the window is active |
| 5 | Movement entry, PartyRole ref (anchor H1, offset 3,0) | Pull | Player holds position 3 units east of H1, following H1's movement |
| 6 | Movement entry, EnemyByOID ref (an add's OID) | Adds phase | Player moves relative to the closest living add |
| 7 | Drop entries ×3 consecutive on one lane | Bait mechanic | Distinct timeline colors; player walks each drop spot in sequence |
| 8 | Entry popup → "Light party 1" stamp | Check MT/H1/M1/R1 lanes | Entry copied to the light-party roles at the same window; hidden columns reveal |
| 9 | Overlay on, AI OFF (human control) | Reach a directive window | Own destination circle + line + zone outline drawn on the arena; no forced movement |
| 10 | "Also draw other party members' directives" on | Any directive window | Other roles' spots drawn dim with role labels |
| 11 | Editor: preview checkbox + drag time marker | Scrub through a mechanic | All 8 roles' spots/zones drawn on the live arena at the scrubbed time, updating live with unsaved edits |
| 12 | Close editor | — | Preview disappears from the arena |
| 13 | Roles unassigned + Enabled | In instance | "party roles unassigned" warning on the arena |
| 14 | Export → import a plan with both lanes | Round-trip | Constraint entries survive; Phase A (movement-only) files still import |

## Deferred (explicitly NOT in this plan)

Per spec §11: boss lane `HoldAt` (Phase C); knockback auto-solver, IPC plan-hash verification, FFLogs import (Phase D). `FacingDeg` remains a reserved field (bridge supports facing; not exposed in the editor yet).
