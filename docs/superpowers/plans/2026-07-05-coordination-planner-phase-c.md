# Coordination Planner Phase C Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The boss lane: a `HoldAt` directive that steers where the boss is tanked — drag phase (pull the boss toward the authored spot), hold phase (stand at the facing-derived tank spot), aggro-based acting-player detection, and boss facing — Phase C of the approved spec.

**Architecture:** Extends the Phase A/B `BossMod.Coordination` namespace in place: `CoordinationDirective` gains `HoldAt`, `CoordinationPlan` gains a single `BossLane` beside the per-role lanes, resolution gains a `ResolveHoldAt` geometry helper (destination + facing + tank stand point), and `CoordinationManager` gains the missing generic consumer for `AIHints.Enemy.DesiredPosition/DesiredRotation`: only the client of the player currently holding aggro (assigned MT pre-pull) emits movement hints, via the existing `PullTargetToLocation` goal (drag) or a hard `PlayerPlan` at the stand point (hold). Spec: `docs/superpowers/specs/2026-07-02-coordination-planner-design.md` (§4.2 boss lane, §5.1 HoldAt, §11 Phase C).

**Tech Stack:** C# / .NET 10 Dalamud plugin; ImGui; existing `AIHints.PullTargetToLocation` / `AssignmentHintBridge` / `MiniArena` primitives.

## Global Constraints

- Implementation branch: `feat/coordination-planner-c`, created from `feat/coordination-planner-b` (Phase B lives there, not yet merged to main).
- **Build verification is BASELINE-DIFF, not zero-errors.** Upstream code uses the C# preview collection-expression-arguments feature (`[with(n)]`) that SDK 10.0.103's Roslyn lacks — ~678 environmental diagnostics. Per task:
  ```bash
  rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) " | sort -u > .superpowers/sdd/build-current.txt
  comm -13 .superpowers/sdd/build-baseline.txt .superpowers/sdd/build-current.txt
  ```
  Expected: **empty output** (no NEW diagnostics; in particular none referencing files the task touched). `rtk proxy` is required — plain builds get rewritten by the rtk hook and lose line detail. The baseline is captured in Task 0. Never write `[with(...)]` syntax in new code.
- The working tree carries the user's uncommitted `BossMod/Debug/DebugAddon.cs`, `BossMod/Framework/WorldStateGameSync.cs`, and `BossMod/packages.lock.json` — NEVER stage or commit them. All `git add` commands list explicit paths.
- All Phase C runtime behavior is DOUBLE-gated: `CoordinationConfig.Enabled` AND a new `CoordinationConfig.EnableBossLane` (both default `false`) — spec §12 "Ship Phase C behind its own toggle".
- Safety invariant unchanged: player positioning only via `AssignmentHintBridge.Apply` and `hints.GoalZones.Add(...)`; never mutate existing hint collections. `HoldAt` never manipulates the boss actor — it positions the aggro tank so the boss follows (emergent behavior, spec §2).
- Determinism: resolution stays a pure function of (world state, plan, `PartyRolesConfig`). All clients compute the boss-lane intent; only the acting tank's client emits movement hints.
- Serialization: names not indices; enums append-only — `HoldAt` is APPENDED to `CoordinationDirective`, `Boss` is APPENDED to `CoordinationLane`; only non-default fields written.
- Angle convention for `FacingDeg`: degrees, 0 = south, increases CCW (same as `SectorDir`; converted via `.Degrees()` like the existing fields).
- Commit messages: `<type>(coordination): <description>`, imperative, ≤72 chars.
- Anchor edits by matching quoted code, not line numbers.

---

### Task 0: Preflight — branch and build baseline

**Files:** none (git + baseline bookkeeping).

**Interfaces:**
- Produces: branch `feat/coordination-planner-c`; `.superpowers/sdd/build-baseline.txt` (sorted unique diagnostics of the unmodified branch point).

- [ ] **Step 1: Verify tree state and branch off feat/coordination-planner-b**

Run: `git status --short` — expected: `M BossMod/Debug/DebugAddon.cs`, `M BossMod/Framework/WorldStateGameSync.cs`, `M BossMod/packages.lock.json` (user WIP, leave alone; anything else: stop and report).

```bash
git checkout -b feat/coordination-planner-c feat/coordination-planner-b
```

- [ ] **Step 2: Capture the build baseline**

```bash
mkdir -p .superpowers/sdd
rtk proxy dotnet build BossMod/BossModReborn.csproj -c Debug 2>&1 | grep -E ": (error|warning) " | sort -u > .superpowers/sdd/build-baseline.txt
wc -l .superpowers/sdd/build-baseline.txt
```

Expected: several hundred lines (environmental `[with(n)]` noise). Do not commit `.superpowers/`.

---

### Task 1: Data model — HoldAt directive, Boss lane, JSON round-trip

**Files:**
- Modify: `BossMod/Coordination/CoordinationValue.cs`
- Modify: `BossMod/Coordination/CoordinationPlan.cs`

**Interfaces:**
- Produces: `CoordinationDirective.HoldAt`; `CoordinationLane.Boss`; `CoordinationDirectives.IsBoss(this CoordinationDirective)`; `CoordinationDirectives.IsValidFor` handling all three lanes; `CoordinationPlan.BossLane` (`List<Plan.Entry>`), cloned by `MakeClone`, serialized as a top-level `"Boss"` array.

- [ ] **Step 1: Extend the directive/lane enums and helpers**

In `BossMod/Coordination/CoordinationValue.cs`, replace the two enums and the helper class:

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
    HoldAt,        // boss lane: boss should stand at the resolved point, optionally facing FacingDeg
}

// which lane an entry lives in (Movement/Constraint are per-role; Boss is a single shared lane)
public enum CoordinationLane
{
    Movement,
    Constraint,
    Boss,
}

public static class CoordinationDirectives
{
    public static bool IsMovement(this CoordinationDirective d) => d is CoordinationDirective.GoTo or CoordinationDirective.Drop or CoordinationDirective.KnockbackSpot;
    public static bool IsConstraint(this CoordinationDirective d) => d is CoordinationDirective.KeepIn or CoordinationDirective.KeepOut;
    public static bool IsBoss(this CoordinationDirective d) => d is CoordinationDirective.HoldAt;
    public static bool IsValidFor(this CoordinationDirective d, CoordinationLane lane) => lane switch
    {
        CoordinationLane.Movement => d.IsMovement(),
        CoordinationLane.Constraint => d.IsConstraint(),
        _ => d.IsBoss(),
    };
}
```

In the same file, update two field comments on `CoordinationValue` (behavior unchanged):

```csharp
    public float Radius = 2f; // acceptance radius for hard directives; HoldAt: boss position tolerance (drag until closer than this)
```
```csharp
    public float FacingDeg = float.NaN; // HoldAt: desired boss facing (NaN = keep the tank's current bearing); reserved on role lanes
```

- [ ] **Step 2: Add BossLane to the plan record**

In `BossMod/Coordination/CoordinationPlan.cs`, after the `Constraint` lanes field:

```csharp
    public List<Plan.Entry>[] Constraint = MakeLanes(); // indexed by (int)PartyRolesConfig.Assignment
    public List<Plan.Entry> BossLane = []; // single shared lane for the encounter's primary target (HoldAt)
```

Replace `MakeClone`:

```csharp
    public CoordinationPlan MakeClone() => this with
    {
        PhaseDurations = [.. PhaseDurations],
        Movement = [.. Movement.Select(l => new List<Plan.Entry>([.. l]))],
        Constraint = [.. Constraint.Select(l => new List<Plan.Entry>([.. l]))],
        BossLane = [.. BossLane]
    };
```

- [ ] **Step 3: Serialize the boss lane**

In `JsonCoordinationPlanConverter.Read`, after the `if (jdoc.RootElement.TryGetProperty("Lanes", out var jlanes)) { ... }` block and before `return res;`:

```csharp
        if (jdoc.RootElement.TryGetProperty("Boss", out var jboss))
            ReadLaneEntries(jboss, CoordinationLane.Boss, res.BossLane, name, "Boss lane");
```

In `Write`, after the `writer.WriteEndObject();` that closes the `"Lanes"` object and before the final `writer.WriteEndObject();`:

```csharp
        WriteLane(writer, "Boss", value.BossLane);
```

Split `ReadLane` so the boss lane (a top-level array, not a role-keyed object) reuses the entry parsing — replace the existing `ReadLane` method with:

```csharp
    private static void ReadLane(JsonElement jrole, string laneKey, CoordinationLane lane, List<Plan.Entry> dest, string planName, string roleName)
    {
        if (jrole.TryGetProperty(laneKey, out var jlane))
            ReadLaneEntries(jlane, lane, dest, planName, $"{laneKey} lane for {roleName}");
    }

    private static void ReadLaneEntries(JsonElement jlane, CoordinationLane lane, List<Plan.Entry> dest, string planName, string laneDesc)
    {
        foreach (var js in jlane.EnumerateArray())
        {
            var optName = js.GetProperty(nameof(CoordinationValue.Option)).GetString() ?? "";
            if (!Enum.TryParse<CoordinationDirective>(optName, out var opt) || !Enum.IsDefined(opt) || (opt != CoordinationDirective.Disabled && !opt.IsValidFor(lane)))
            {
                Service.Log($"Error while deserializing coordination plan {planName}: invalid directive {optName} in {laneDesc}");
                continue;
            }

            var e = new Plan.Entry(new CoordinationValue() { Option = opt });
            ReadEntryFields(ref e, js);
            dest.Add(e);
        }
    }
```

- [ ] **Step 4: Build gate** (baseline-diff empty)

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/CoordinationValue.cs BossMod/Coordination/CoordinationPlan.cs
git commit -m "feat(coordination): boss lane data model and HoldAt directive"
```

---

### Task 2: Execution — boss lane accessors

**Files:**
- Modify: `BossMod/Coordination/CoordinationPlanExecution.cs`

**Interfaces:**
- Consumes: `CoordinationPlan.BossLane`, `CoordinationDirectives.IsBoss` (Task 1).
- Produces: `ActiveBoss()` → `(CoordinationValue Value, float ExpireIn)?`; `PreviewBossAt(float t)` → `CoordinationValue?`.

- [ ] **Step 1: Build boss-lane entries and add accessors**

In `BossMod/Coordination/CoordinationPlanExecution.cs`, after the `_constraint` field:

```csharp
    private readonly List<PlanExecution.EntryData> _boss;
```

In the constructor, after the role-lane loop:

```csharp
        _boss = plan != null ? _timeline.BuildEntries(plan.BossLane) : [];
```

Refactor the per-role accessors to route through list-based helpers and add the boss accessors — replace everything from `public (CoordinationValue Value, float ExpireIn)? ActiveMovement` to the end of the class with:

```csharp
    // active movement directive for a role, plus seconds until its window ends (= arrival deadline);
    // overlapping entries resolve latest-start-wins, same as cooldown plan tracks
    public (CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role)
        => role < PartyRolesConfig.Assignment.Unassigned ? ActiveIn(_movement[(int)role], static d => d.IsMovement()) : null;

    // active constraint directive for a role (KeepIn/KeepOut), plus seconds until its window ends
    public (CoordinationValue Value, float ExpireIn)? ActiveConstraint(PartyRolesConfig.Assignment role)
        => role < PartyRolesConfig.Assignment.Unassigned ? ActiveIn(_constraint[(int)role], static d => d.IsConstraint()) : null;

    // active boss directive (HoldAt), plus seconds until its window ends
    public (CoordinationValue Value, float ExpireIn)? ActiveBoss() => ActiveIn(_boss, static d => d.IsBoss());

    private (CoordinationValue Value, float ExpireIn)? ActiveIn(List<PlanExecution.EntryData> lane, Func<CoordinationDirective, bool> laneFilter)
    {
        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        var entry = _timeline.GetEntryAt(lane, t, s);
        return entry?.Value is CoordinationValue v && laneFilter(v.Option)
            ? (v, entry.WindowEnd - t)
            : null;
    }

    // preview accessors: evaluate the plan at an arbitrary virtual time, ignoring branch filtering
    // (the editor preview has no live branch context; latest-start-wins is preserved)
    public CoordinationValue? PreviewMovementAt(PartyRolesConfig.Assignment role, float t)
        => role < PartyRolesConfig.Assignment.Unassigned ? PreviewIn(_movement[(int)role], t, static d => d.IsMovement()) : null;
    public CoordinationValue? PreviewConstraintAt(PartyRolesConfig.Assignment role, float t)
        => role < PartyRolesConfig.Assignment.Unassigned ? PreviewIn(_constraint[(int)role], t, static d => d.IsConstraint()) : null;
    public CoordinationValue? PreviewBossAt(float t) => PreviewIn(_boss, t, static d => d.IsBoss());

    private static CoordinationValue? PreviewIn(List<PlanExecution.EntryData> lane, float t, Func<CoordinationDirective, bool> laneFilter)
    {
        PlanExecution.EntryData? best = null;
        foreach (var e in lane)
            if (t >= e.WindowStart && t <= e.WindowEnd && (best == null || e.WindowStart > best.WindowStart))
                best = e;
        return best?.Value is CoordinationValue v && laneFilter(v.Option) ? v : null;
    }
```

- [ ] **Step 2: Build gate** (baseline-diff empty)

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationPlanExecution.cs
git commit -m "feat(coordination): boss lane execution and preview accessors"
```

---

### Task 3: Resolution — HoldAt geometry

**Files:**
- Modify: `BossMod/Coordination/CoordinationResolve.cs`

**Interfaces:**
- Consumes: `ResolvePosition` (existing), `CoordinationValue.FacingDeg/Radius`.
- Produces: `CoordinationResolve.MeleeBuffer` (const float); `CoordinationResolve.HoldAtGeometry(WPos BossDest, Angle Facing, WPos TankSpot, float Tolerance, bool InPosition)`; `CoordinationResolve.ResolveHoldAt(CoordinationValue v, BossModule module, WPos tankPos)` → `HoldAtGeometry?`.

- [ ] **Step 1: Add the geometry helper**

In `BossMod/Coordination/CoordinationResolve.cs`, after the `ZoneGeometry` record declaration:

```csharp
    public const float MeleeBuffer = 2f; // tank stands this far outside the boss hitbox at the hold point

    // everything needed to execute/draw a HoldAt directive; null = boss dead or anchor unresolvable.
    // The boss faces its aggro target, so the tank standing at TankSpot (on the Facing bearing from
    // BossDest) IS the facing control - no actor manipulation (spec par.5.1).
    public readonly record struct HoldAtGeometry(WPos BossDest, Angle Facing, WPos TankSpot, float Tolerance, bool InPosition);

    public static HoldAtGeometry? ResolveHoldAt(CoordinationValue v, BossModule module, WPos tankPos)
    {
        var boss = module.PrimaryActor;
        if (boss.IsDeadOrDestroyed)
            return null;
        if (ResolvePosition(v, module, boss.Position) is not { } dest)
            return null;

        Angle facing;
        if (!float.IsNaN(v.FacingDeg))
        {
            facing = v.FacingDeg.Degrees();
        }
        else
        {
            // no authored facing: keep the tank's current bearing from the boss (or the boss's own rotation while stacked)
            var fromBoss = tankPos - boss.Position;
            facing = fromBoss.LengthSq() > 0.01f ? Angle.FromDirection(fromBoss) : boss.Rotation;
        }

        var tol = Math.Max(1f, v.Radius); // <1 would make the tank jitter between drag and hold
        var tankSpot = dest + facing.ToDirection() * (boss.HitboxRadius + MeleeBuffer);
        var inPosition = (boss.Position - dest).LengthSq() <= tol * tol;
        return new(dest, facing, tankSpot, tol, inPosition);
    }
```

- [ ] **Step 2: Build gate** (baseline-diff empty)

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationResolve.cs
git commit -m "feat(coordination): HoldAt drag/hold geometry resolution"
```

---

### Task 4: Runtime — config toggle, aggro detection, drag/hold application

**Files:**
- Modify: `BossMod/Coordination/CoordinationConfig.cs`
- Modify: `BossMod/Coordination/CoordinationManager.cs`

**Interfaces:**
- Consumes: `ActiveBoss()` (Task 2), `ResolveHoldAt` (Task 3), `AIHints.PullTargetToLocation(Actor, WPos, float)` (instance method returning `Func<WPos, float>`), `AIHints.FindEnemy(Actor?)`, `PartyState.FindSlot(ulong)`, `AssignmentHintBridge.Apply(in PlayerPlan, AIHints)`.
- Produces: `CoordinationConfig.EnableBossLane` (bool, default false); boss-lane application inside `CoordinationManager.Apply`.

- [ ] **Step 1: Add the Phase C toggle**

In `BossMod/Coordination/CoordinationConfig.cs`, after the `Enabled` property:

```csharp
    [PropertyDisplay("Enable boss positioning lane (HoldAt)", tooltip: "Lets the coordination plan steer where the boss is tanked. Only the player currently holding aggro (or the assigned MT before pull) acts on it. Best-effort: bosses move at their own speed, some cast-root or leash - author windows with drag time to spare.")]
    public bool EnableBossLane = false;
```

- [ ] **Step 2: Apply the boss lane in CoordinationManager**

In `BossMod/Coordination/CoordinationManager.cs`, replace the start of `Apply` so the config is captured (it is needed twice now):

```csharp
    public static void Apply(BossModule? module, AIHints hints)
    {
        var config = Service.Config.Get<CoordinationConfig>();
        if (module == null || !config.Enabled)
        {
            _exec = null;
            return;
        }
```

At the end of `Apply`, after the constraint-lane block, add:

```csharp
        if (config.EnableBossLane)
            ApplyBossLane(module, hints, exec);
```

Then add the method below `Apply`:

```csharp
    // boss lane (HoldAt, spec par.5.1): every client computes the intent (feeds Enemy.DesiredPosition/
    // DesiredRotation for the visualizer and overlay), but only the acting tank's client - the player
    // the boss currently targets, or the assigned MT before pull - emits movement hints.
    private static void ApplyBossLane(BossModule module, AIHints hints, CoordinationPlanExecution exec)
    {
        if (exec.ActiveBoss() is not { } active)
            return;

        var boss = module.PrimaryActor;
        var actingSlot = module.Raid.FindSlot(boss.TargetID);
        if (actingSlot < 0)
        {
            // boss not targeting a party member (pre-pull, downtime): the assigned MT pre-positions
            var spa = Service.Config.Get<PartyRolesConfig>().SlotsPerAssignment(module.Raid);
            actingSlot = spa.Length > 0 ? spa[(int)PartyRolesConfig.Assignment.MT] : -1;
        }
        if (actingSlot < 0)
            return;

        var actingTank = module.Raid[actingSlot];
        if (actingTank == null || actingTank.IsDead)
            return;

        if (CoordinationResolve.ResolveHoldAt(active.Value, module, actingTank.Position) is not { } g)
            return;

        // publish the intent on every client - the debug visualizer and future consumers see it
        if (hints.FindEnemy(boss) is { } enemy)
        {
            enemy.DesiredPosition = g.BossDest;
            enemy.DesiredRotation = g.Facing;
        }

        if (actingSlot != PartyState.PlayerSlot)
            return;

        if (!g.InPosition)
        {
            // drag phase: walk toward a point past the destination so the boss follows
            hints.GoalZones.Add(hints.PullTargetToLocation(boss, g.BossDest, g.Tolerance));
        }
        else
        {
            // hold phase: stand on the facing bearing so the boss stays put and faces FacingDeg
            AssignmentHintBridge.Apply(new PlayerPlan(targetPos: g.TankSpot, radius: 1f, hard: true), hints);
        }
    }
```

- [ ] **Step 3: Build gate** (baseline-diff empty)

- [ ] **Step 4: Commit**

```bash
git add BossMod/Coordination/CoordinationConfig.cs BossMod/Coordination/CoordinationManager.cs
git commit -m "feat(coordination): HoldAt runtime with aggro-based acting tank"
```

---

### Task 5: Editor — Boss column and HoldAt properties

**Files:**
- Modify: `BossMod/Timeline/ColumnPlannerTrackCoordination.cs`
- Modify: `BossMod/Timeline/CoordinationPlannerColumns.cs`
- Modify: `BossMod/Coordination/UICoordinationValue.cs`

**Interfaces:**
- Consumes: `CoordinationLane.Boss`, `CoordinationDirective.HoldAt` (Task 1).
- Produces: 17th timeline column "Boss" (visible by default, no role stamping); `UICoordinationValue.DrawEditor` renders tolerance + optional facing for `HoldAt`; distinct entry color.

- [ ] **Step 1: Default value and color for the boss lane track**

In `BossMod/Timeline/ColumnPlannerTrackCoordination.cs`, replace `GetDefaultValue`:

```csharp
    protected override StrategyValue GetDefaultValue() => new CoordinationValue()
    {
        Option = Lane switch
        {
            CoordinationLane.Movement => CoordinationDirective.GoTo,
            CoordinationLane.Constraint => CoordinationDirective.KeepIn,
            _ => CoordinationDirective.HoldAt,
        }
    };
```

In `RefreshElement`, add a case to the color switch before the `_ =>` arm:

```csharp
                CoordinationDirective.HoldAt => Timeline.Colors.PlannerWindow[5 % Timeline.Colors.PlannerWindow.Length],
```

- [ ] **Step 2: Add the Boss column to the column group**

In `BossMod/Timeline/CoordinationPlannerColumns.cs`, after the `_colsConstraint` field:

```csharp
    private readonly ColumnPlannerTrackCoordination _colBoss;
```

In the constructor, after the constraint-column loop and before `SyncCreateImport();`:

```csharp
        _colBoss = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, "Boss", CoordinationLane.Boss, moduleInfo));
        _colBoss.Width = _trackWidth;
        _colBoss.NotifyModified = OnBossModified;
        // no StampRoles: the boss lane is shared, copying it to role lanes makes no sense
```

In `DrawCommonControls`, inside the column-visibility popup after the role loop:

```csharp
                var bv = _colBoss.Width > 0;
                if (ImGui.Checkbox("Boss", ref bv))
                    _colBoss.Width = bv ? _trackWidth : 0;
```

In `DrawPhaseControls`, the phase-duration slider refresh loop gains the boss column — after the two `foreach` loops over `_colsMovement`/`_colsConstraint`:

```csharp
            _colBoss.UpdateAllElements();
```

In `SyncCreateImport`, after the role-lane loop:

```csharp
        SyncLane(Plan.BossLane, _colBoss);
```

Add the modification handler next to `OnModified`:

```csharp
    private void OnBossModified()
    {
        Modified = true;
        ++ModCount;
        Plan.BossLane.Clear();
        foreach (var e in _colBoss.Elements)
            Plan.BossLane.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }
```

- [ ] **Step 3: HoldAt fields in the properties popup**

In `BossMod/Coordination/UICoordinationValue.cs`, replace the mode line in `Preview` (the `v.Option.IsConstraint() ? ... : ...` ternary) with:

```csharp
        v.Option.IsConstraint()
            ? $"Zone: range {v.RangeMin:f1}-{(v.RangeMax > v.RangeMin ? v.RangeMax : 0):f1}, sector {v.SectorDir:f0}° ±{v.SectorWidth * 0.5f:f0}°"
            : v.Option.IsBoss()
                ? $"Boss: tolerance {v.Radius:f1}, facing {(float.IsNaN(v.FacingDeg) ? "keep current" : $"{v.FacingDeg:f0}°")}"
                : $"Mode: {(v.Hard ? $"hard, radius {v.Radius:f1}" : $"soft, weight {v.Weight:f1}")}",
```

In `DrawEditor`, replace the trailing `if (v.Option.IsConstraint()) { ... } else { ... }` block with:

```csharp
        if (v.Option.IsConstraint())
        {
            modified |= ImGui.DragFloat("Range min", ref v.RangeMin, 0.5f, 0, 50);
            modified |= ImGui.DragFloat("Range max (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
            modified |= ImGui.DragFloat("Sector direction (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
            modified |= ImGui.DragFloat("Sector width (deg, 0 = full circle)", ref v.SectorWidth, 1f, 0, 360);
        }
        else if (v.Option.IsBoss())
        {
            modified |= ImGui.DragFloat("Position tolerance (drag until boss is this close)", ref v.Radius, 0.1f, 1f, 10f);
            var hasFacing = !float.IsNaN(v.FacingDeg);
            if (ImGui.Checkbox("Set boss facing", ref hasFacing))
            {
                v.FacingDeg = hasFacing ? 0f : float.NaN;
                modified = true;
            }
            if (hasFacing)
                modified |= ImGui.DragFloat("Facing (deg, 0=S, CCW+)", ref v.FacingDeg, 1f, -180, 180);
        }
        else
        {
            modified |= ImGui.Checkbox("Hard (must reach, costs uptime)", ref v.Hard);
            if (v.Hard)
                modified |= ImGui.DragFloat("Acceptance radius", ref v.Radius, 0.1f, 0.5f, 10f);
            else
                modified |= ImGui.DragFloat("Attraction weight", ref v.Weight, 0.1f, 0.1f, 20f);
        }
```

- [ ] **Step 4: Build gate** (baseline-diff empty)

- [ ] **Step 5: Commit**

```bash
git add BossMod/Timeline/ColumnPlannerTrackCoordination.cs BossMod/Timeline/CoordinationPlannerColumns.cs BossMod/Coordination/UICoordinationValue.cs
git commit -m "feat(coordination): boss lane editor column and HoldAt properties"
```

---

### Task 6: Overlay — draw the boss directive live and in preview

**Files:**
- Modify: `BossMod/Coordination/CoordinationOverlay.cs`

**Interfaces:**
- Consumes: `ActiveBoss()`/`PreviewBossAt(float)` (Task 2), `ResolveHoldAt` (Task 3), `CoordinationConfig.EnableBossLane` (Task 4).
- Produces: destination circle + boss→destination line + facing tick + tank-spot marker on the live arena; same drawing (minus aggro lookup) in editor preview.

- [ ] **Step 1: Draw the live boss directive**

In `BossMod/Coordination/CoordinationOverlay.cs`, `DrawArenaOverlay`, after the `for (var slot = 0; ...)` role loop closes, add:

```csharp
        if (config.EnableBossLane && exec.ActiveBoss() is { } bossActive)
            DrawBossDirective(module, bossActive.Value, pcSlot);
```

Add the method after `DrawPreview`:

```csharp
    // destination circle (red while dragging, green once the boss is in position), drag line,
    // facing tick, and the acting tank's stand spot
    private static void DrawBossDirective(BossModule module, CoordinationValue v, int pcSlot)
    {
        var boss = module.PrimaryActor;
        var actingSlot = module.Raid.FindSlot(boss.TargetID);
        var tankPos = (actingSlot >= 0 ? module.Raid[actingSlot] : null)?.Position ?? module.Raid[pcSlot]?.Position ?? boss.Position;
        if (CoordinationResolve.ResolveHoldAt(v, module, tankPos) is not { } g)
            return;

        var color = g.InPosition ? Colors.Safe : Colors.Danger;
        module.Arena.AddCircle(g.BossDest, g.Tolerance, color, 2f);
        module.Arena.AddLine(boss.Position, g.BossDest, color);
        module.Arena.AddLine(g.BossDest, g.BossDest + g.Facing.ToDirection() * 3f, color);
        module.Arena.TextWorld(g.BossDest, "Boss", color, 12f);
        module.Arena.AddCircle(g.TankSpot, 1f, Colors.Safe);
    }
```

- [ ] **Step 2: Draw the boss directive in editor preview**

In `DrawPreview`, after the per-role `for` loop closes, add:

```csharp
        if (exec.PreviewBossAt(t) is { } bossVal && CoordinationResolve.ResolveHoldAt(bossVal, module, module.Center) is { } g)
        {
            module.Arena.AddCircle(g.BossDest, g.Tolerance, Colors.Safe);
            module.Arena.AddLine(g.BossDest, g.BossDest + g.Facing.ToDirection() * 3f, Colors.Safe);
            module.Arena.TextWorld(g.BossDest, "Boss", Colors.Safe, 12f);
        }
```

(Preview intentionally ignores `EnableBossLane` — authoring should always show what the plan expresses.)

- [ ] **Step 3: Build gate** (baseline-diff empty)

- [ ] **Step 4: Commit**

```bash
git add BossMod/Coordination/CoordinationOverlay.cs
git commit -m "feat(coordination): draw HoldAt directive on arena and preview"
```

---

### Task 7: Validator — boss lane checks

**Files:**
- Modify: `BossMod/Coordination/CoordinationValidator.cs`

**Interfaces:**
- Consumes: `CoordinationPlan.BossLane` (Task 1), existing `Overlaps` helper.
- Produces: warnings for self-referential anchors, moving-player anchors, unplaced waymarks, sub-1 tolerance, overlapping entries in the boss lane.

- [ ] **Step 1: Validate the boss lane**

In `BossMod/Coordination/CoordinationValidator.cs`, in `Validate`, after the role loop and before `return res;`:

```csharp
        ValidateBossLane(res, plan.BossLane, ws);
```

Add the method after `ValidateLane`:

```csharp
    private static void ValidateBossLane(List<string> res, List<Plan.Entry> lane, WorldState? ws)
    {
        for (var i = 0; i < lane.Count; ++i)
        {
            var e = lane[i];
            if (e.Disabled || e.Value is not CoordinationValue v || v.Option == CoordinationDirective.Disabled)
                continue;

            switch (v.Ref)
            {
                case PositionRef.Boss:
                case PositionRef.BossFixed:
                    res.Add("Boss lane: destination anchored on the boss itself - the drag target moves with the boss and never converges");
                    break;
                case PositionRef.PartyRole:
                    res.Add("Boss lane: destination anchored on a moving player - prefer a fixed reference");
                    break;
                case PositionRef.Waymark:
                    if (v.RefParam is < 0 or >= (int)Waymark.Count)
                        res.Add($"Boss lane: entry references invalid waymark index {v.RefParam}");
                    else if (ws != null && ws.Waymarks[(Waymark)v.RefParam] == null)
                        res.Add($"Boss lane: waymark {(Waymark)v.RefParam} is not placed");
                    break;
            }

            if (v.Radius < 1f)
                res.Add("Boss lane: position tolerance below 1 makes the tank jitter between drag and hold (runtime clamps to 1)");

            for (var j = i + 1; j < lane.Count; ++j)
                if (!lane[j].Disabled && Overlaps(e, lane[j]))
                {
                    res.Add("Boss lane: overlapping enabled entries (latest-start-wins applies)");
                    break;
                }
        }
    }
```

- [ ] **Step 2: Build gate** (baseline-diff empty)

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationValidator.cs
git commit -m "feat(coordination): validate boss lane entries"
```

---

## Manual In-Game Verification (Phase C additions)

For the user after the build ships; assumes the Phase A/B checklists pass. All rows need `Enabled` + `EnableBossLane` on and a tank with role MT assigned.

| # | Setup | Action | Expected |
|---|---|---|---|
| 1 | Editor open (`/bmr coord`) | Look at columns | "Boss" column visible after the 8 role pairs; visibility popup has a Boss checkbox |
| 2 | Drag-create on the Boss column | Open entry popup | Directive defaults to HoldAt; popup shows position ref, tolerance, "Set boss facing" checkbox; no Hard/Weight/stamp buttons |
| 3 | HoldAt entry, ArenaCenter ref, no facing | Pull as MT, AI on | Tank walks past the center point, boss follows; once boss is within tolerance the tank holds a spot ~hitbox+2 from the destination; arena shows red circle turning green |
| 4 | Same entry, facing set to 0° (south) | Boss in position | Tank stands south of the destination point; boss faces south (toward the tank) |
| 5 | Same, playing a non-tank | Same window | No forced movement for you; boss destination + facing tick drawn on the arena |
| 6 | OT provokes mid-window | Aggro swaps | MT's client stops emitting HoldAt movement; OT's client takes over (drag/hold) |
| 7 | Pre-pull with a HoldAt window at pull | Countdown | Assigned MT pre-positions toward the drag point before the boss targets anyone |
| 8 | HoldAt entry with Boss ref | Editor / pre-pull | Validator warning: destination anchored on the boss itself |
| 9 | `EnableBossLane` off, `Enabled` on | Same plan | Role lanes work as in Phase B; boss lane fully inert, nothing drawn |
| 10 | Export → import the plan | Round-trip | Boss entries survive; Phase A/B files (no `"Boss"` key) still import |
| 11 | Editor preview + scrub over the HoldAt window | — | Boss destination circle + facing tick + "Boss" label drawn at the scrubbed time |

## Deferred (explicitly NOT in this plan)

Per spec §11: knockback auto-solver, IPC plan-hash verification, FFLogs import (Phase D). `FacingDeg` on ROLE lanes stays reserved (the bridge supports player facing; still not exposed in the editor). `PreferProvoking`/tank-swap orchestration is out of scope — HoldAt follows aggro, it never forces it.
