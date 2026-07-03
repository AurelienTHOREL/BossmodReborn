# Coordination Planner — Raid Positioning as an Evolution of the Cooldown Planner

**Status:** Design draft, awaiting user review.
**Date:** 2026-07-02
**Branch:** authored on `feat/m12s2-rep1-ai-assignment`; implementation on `feat/coordination-planner`.
**Companion doc:** `docs/AutonomousFightDesign.md` (the reactive Assignments layer this builds on).

## 1. Goal

Give a raid lead a **timeline-based planner for positioning and coordination**, authored
once and shared with the whole party, so that during a fight every player (AI-driven or
human) gets their own directive at the right time:

- **Move the boss** to a chosen position (and facing) — executed by the aggro tank.
- **Pre-position** — start walking to a spot *before* a mechanic, arriving by a deadline.
- **Per-player directives** — e.g. two stacks of 4: each player knows which stack is theirs.
- **Drop positioning** — where to place puddles/baits, as a sequence of timed spots.
- **Knockback positioning** — where to stand so a knockback carries you along the intended
  path.
- **Fixed or relative positions** — absolute arena coordinates, waymarks, arena center,
  boss-relative (including boss facing), or relative to another player.
- **Forced zones** — confine a player to a region for a time window.
- **Sector + range constraints** — "stay in the NE quadrant, far from the boss", so spreads
  resolve in a chosen pattern.

This is explicitly an **evolution of the cooldown planner**: it reuses the existing
timeline system (state-machine anchoring, phase durations, branches, the timeline editor
UI, the plan database pattern) and the existing runtime bridge from "resolved position" to
actual movement (`BossMod.Assignments`). No new timeline engine, no new movement engine.

## 2. Non-Goals

- **No changes to the existing cooldown plan format.** Coordination plans are a separate
  plan kind in a separate database; existing per-class plans are untouched.
- **No client-to-client networking for correctness.** Consistency comes from every client
  loading the same plan file + the same `PartyRolesConfig`, exactly like the Assignments
  layer (`AutonomousFightDesign.md` §5). The Multibox push channel stays a separate,
  optional feature.
- **No replacement of per-mechanic resolvers.** RNG-dependent mechanics (random tethers,
  debuffs, safe-tile rolls) remain the job of `IMechanicResolver`s; the planner covers
  *scripted* choreography known from the timeline. Both compose in `AIHints`.
- **No game-level boss control.** "Move the boss" means positioning the aggro tank so the
  boss follows — emergent behavior, not actor manipulation.
- **No safety regressions.** Directives only ever *add* goals or acceptance zones on top of
  the module-generated forbidden zones; the pathfinder still refuses to cross danger.
- **v1 has no automatic knockback-landing solver** — the pre-knockback spot is authored
  directly (see §5.4; solver deferred to §11 Phase D).

## 3. Why a new plan kind (approaches considered)

**A. Shared per-encounter coordination plan (recommended, this spec).** A new plan record
keyed by encounter only (not class/level), holding role-addressed directive tracks on the
existing timeline. One file, authored by the raid lead, imported by all 8 clients.

**B. New MiscAI tracks inside existing per-class cooldown plans.** Zero new plan
infrastructure (`MiscAI/NormalMovement.cs` already shows movement-as-a-track), but every
player would author/maintain their own plan file, 8 files must stay mutually consistent by
hand, there is no way to see or edit the *raid's* choreography in one view, and it only
works when an autorotation plan is active. Rejected: it fails the "each individual gets
their own directive from one shared source" requirement.

**C. Code-only resolvers per fight** (extend `AutonomousFightDesign.md` Phase 2/3 to cover
scripted positioning too). Maximum fidelity, but every spot change is a C# edit — a raid
lead cannot adjust "stack point A 2m left" without a rebuild. Rejected as the *authoring*
story; retained as the *runtime* substrate and for RNG mechanics.

A is B's data model with C's runtime: plan entries resolve into the same `PlayerPlan` →
`AssignmentHintBridge` path the resolvers already use.

## 4. Data model

New namespace `BossMod.Coordination`. Shapes mirror `Autorotation/Plan.cs` deliberately.

```csharp
public sealed record class CoordinationPlan(string Name, Type Encounter)
{
    // same entry shape as Plan.Entry: anchored to a state, not raw time
    public record struct Entry(CoordinationValue Value)
    {
        public uint StateID;             // state-machine anchor (hex in JSON, like Plan)
        public float TimeSinceActivation;// offset from state entry
        public float WindowLength;       // directive active window
        public bool Disabled;
    }

    public string Guid;                  // filename stem / DB key
    public List<float> PhaseDurations = [];
    // 8 roles × 2 lanes, indexed [role][lane], + 1 boss lane
    public List<Entry>[,] RoleLanes = new List<Entry>[8, 2]; // [MT..R2][Movement|Constraint]
    public List<Entry> BossLane = [];
}
```

`CoordinationValue` plays the role of `StrategyValueTrack` (`Autorotation/Strategy.cs:244`)
and reuses its conventions — option index, reference target, two offsets, comment,
serialize-only-non-default:

```csharp
public sealed class CoordinationValue
{
    public int Option;                  // directive type; 0 = Disabled (lane-specific enum)
    public PositionRef Ref;             // reference frame, see below
    public int RefParam;                // waymark index / assignment index / enemy OID
    public float Offset1, Offset2;      // x/z offset, or r/phi — same convention as StrategyValueTrack
    public float Radius = 2f;           // acceptance radius (movement) — matches PlayerPlan default
    public bool Hard;                   // true = inverted-forbidden-zone "must reach/stay"
    public float Weight = 2f;           // soft-goal weight (AssignmentHintBridge.DefaultSoftWeight)
    public float RangeMin, RangeMax;    // annulus band for constraints (0/0 = unbounded)
    public float SectorDir, SectorWidth;// degrees; sector for constraints (width 0 = full circle)
    public float FacingDeg = float.NaN; // desired facing (boss lane: boss facing; role lanes: player facing)
    public string Comment = "";
}
```

### 4.1 Reference frames (`PositionRef`)

Resolved each frame from live `WorldState`, so "relative" directives track their anchor:

| Ref | Anchor | Uses | Existing primitive |
|---|---|---|---|
| `Absolute` | world coords in Offset1/2 | fixed strat spots | `StrategyTarget.PointAbsolute` semantics |
| `ArenaCenter` | `Module.Center` + offset | center-relative strats | `StrategyTarget.PointCenter` semantics |
| `Waymark` | `WorldState.Waymarks[RefParam]` + offset | PF-placed markers | `Data/WaymarkState.cs:63` indexer |
| `Boss` | primary actor position; offsets in its **facing frame** (Offset1 = right, Offset2 = forward) | flank/rear spots, quadrants that rotate with the boss | actor position + `Rotation` |
| `BossFixed` | primary actor position; offsets in **world frame** | quadrants that do not rotate | actor position |
| `PartyRole` | position of the player assigned `RefParam` (MT..R2) + offset | "stack on H1", "anchor on MT" | `PartyRolesConfig.SlotsPerAssignment` |
| `EnemyByOID` | closest enemy with OID `RefParam` + offset | adds/orbs | `StrategyTarget.EnemyByOID` semantics |

Unresolvable anchors (waymark not placed, actor dead/absent) make the directive inert for
that frame — never a fallback to a guessed position. The validator (§9) warns pre-pull.

Truly *mechanic-relative* positions (relative to a cast origin, tether, or debuff) remain
`IMechanicResolver` territory — the planner cannot know RNG. The two layers compose (§7).

### 4.2 Lanes and directive types

Each of the 8 roles (`PartyRolesConfig.Assignment` MT..R2) gets two lanes; within a lane,
overlapping entries resolve latest-start-wins, same as `PlanExecution.GetEntryAt`
(`PlanExecution.cs:179`).

**Movement lane** — "be at a point" (one active point at a time):

| Option | Meaning | Emission |
|---|---|---|
| `Disabled` | no opinion | — |
| `GoTo` | move to resolved point; window end = arrival deadline | `PlayerPlan` hard/soft per value |
| `Drop` | same as `GoTo`, semantically a bait/puddle placement — distinct timeline color + hint text ("drop here"); sequences of drops are consecutive `Drop` entries | `PlayerPlan`; editor defaults `Hard = true` |
| `KnockbackSpot` | same as `GoTo`, semantically "stand here before the knockback"; deadline = window end (author sets it at cast resolve) | `PlayerPlan`; editor defaults `Hard = true` |

**Constraint lane** — "stay inside/outside a region" (composes with movement lane):

| Option | Meaning | Emission |
|---|---|---|
| `Disabled` | no opinion | — |
| `KeepIn` | confined to sector `SectorDir±SectorWidth/2` ∩ annulus `[RangeMin, RangeMax]` around the ref anchor | forbidden zone = inverted region |
| `KeepOut` | forbidden to enter that region | forbidden zone = region |

`KeepIn` with `Boss`/`BossFixed` ref expresses every spread idiom the user asked for:
"NE quadrant" = sector width 90°; "far" = RangeMin ≈ 15; "close" = RangeMax ≈ 5; a full
window over a mechanic makes 8 players spread deterministically without per-mechanic code.

**Boss lane** — one lane for the encounter's primary target:

| Option | Meaning | Emission |
|---|---|---|
| `Disabled` | no opinion | — |
| `HoldAt` | boss should stand at the resolved point, optionally facing `FacingDeg` | see §5.1; only the player currently holding aggro (or the assigned MT pre-pull) acts on it |

### 4.3 Storage & sharing

`CoordinationPlanDatabase` mirrors `PlanDatabase` (`Autorotation/PlanDatabase.cs`): one
JSON file per plan under its own root folder, a manifest with `version: 0` mapping
encounter FullName → ordered guids + `SelectedIndex`. Selection is per encounter only (no
class dimension). Serialization follows `Plan`'s conventions: `StateID` as hex, options and
lanes by internal name, non-default fields only — so plans survive enum reordering.

Sharing v1 = the proven path: clipboard export/import (as `CooldownPlannerColumns`
already does, `CooldownPlannerColumns.cs:243-265`) and file copy. Every client imports the
same file; determinism follows from identical inputs. Plan-hash verification over IPC is
future work (§11 Phase D).

## 5. Execution

`CoordinationManager` (static, mirroring `AssignmentManager`) owns the database and a
`CoordinationPlanExecution` for the active boss module. It is invoked from the same
per-frame path that already applies Assignments hints — after boss-module components
populate `AIHints`, before `AIBehaviour`/`NavigationDecision` consume them.

`CoordinationPlanExecution` is `PlanExecution` (`Autorotation/PlanExecution.cs`) re-hosted:
build `StateMachineTree`, apply `PhaseDurations`, convert entries to
`(WindowStart, WindowEnd, BranchID, NumBranches, Value)`, and per frame map
`ActiveState + TimeSinceTransition` → the active entry per lane, branch-aware. This class
reuses the existing tree/timing code as-is; only the value payload differs.

Per frame, for the **local player's** role (from `PartyRolesConfig`):

1. **Movement lane** → resolve ref → `PlayerPlan(targetPos, radius, activation: windowEnd,
   hard, weight)` → `AssignmentHintBridge.Apply` (`Assignments/AssignmentHintBridge.cs:25`).
   Hard directives become `SDInvertedCircle` forbidden zones with activation = deadline —
   the pathfinder's existing activation handling gives uptime-aware "leave as late as
   possible, arrive by T" movement for free. This is the **pre-move** primitive: window
   start = earliest departure, window end = deadline.
2. **Constraint lane** → resolve ref → build the sector∩annulus region as a
   `ShapeDistance` (compose from existing SD primitives; add an `SDInvertedDonutSector` if
   profiling shows composition is too slow) → `hints.AddForbiddenZone(...)` with immediate
   activation (the zone is in force for the whole active window) — inverted region for
   `KeepIn`, direct region for `KeepOut`.
3. **`FacingDeg` on role lanes** → `PlayerPlan.Facing` → the bridge's existing
   forbidden-direction arc emission.

All 8 players' directives are *computed* on every client (cheap; needed for drawing and
for boss-lane aggro checks) but **applied to `AIHints` only for the local slot**.

### 5.1 Boss positioning (`HoldAt`)

Confirmed gap: `AIHints.Enemy.DesiredPosition/DesiredRotation` (`AIHints.cs:30-31`) exist
and legacy fight modules set them, but **nothing in this fork consumes them generically**;
`AIHints.PullTargetToLocation` (`AIHints.cs:609`) has one caller. `HoldAt` supplies the
missing consumer, scoped to the planner:

- Determine the acting player: the party member the primary target is currently
  auto-attacking / has top aggro on; pre-positioning before pull falls to the assigned MT.
  Only that player's client emits movement hints for this directive.
- Compute the tank's stand point: `bossDest + facingDir * (boss.HitboxRadius + meleeBuffer)`
  where `facingDir = FacingDeg` direction (boss faces its aggro target, so tank position
  *is* boss facing). If `FacingDeg` is NaN, keep the tank's current bearing from the boss.
- Emit `AIHints.PullTargetToLocation(boss, bossDest)` as the goal zone while the boss is
  far from `bossDest` (drag phase), switching to a hard stand-point plan once the boss is
  within tolerance (hold phase). Also set `Enemy.DesiredPosition/DesiredRotation` so the
  debug visualizer and any future consumers see the intent.
- Everyone else ignores the boss lane (their own lanes may reference `Boss`-relative
  positions, which naturally follow the repositioning).

Caveat documented for authors: bosses move at their own speed, some cast-root or leash;
`HoldAt` is best-effort steering, and window lengths must allow for drag time.

### 5.2 Group directives (2 stacks of 4, light parties, pairs)

Groups are **an authoring concept, not a runtime concept**: a "stack of 4 at point A" is
the same `GoTo`/`Drop` entry stamped onto 4 role lanes. The runtime stays per-role —
which is exactly what makes "each individual has their own directive" true.

Editor support so this isn't tedious (§6): the entry editor has an "apply to roles"
multi-select (writes copies to the chosen lanes, then edits propagate on request), and
stamp templates seeded from the existing `Config/GroupAssignment.cs` presets
(`GroupAssignmentLightParties.DefaultLightParties`, `GroupAssignmentDDSupportPairs`,
`GroupAssignmentUnique`) so "two light-party stacks" is two clicks.

### 5.3 Drop sequences (puddle trains)

A puddle train is consecutive `Drop` entries on the same movement lane: drop 1 at state
S+2.0s for 3s, drop 2 at S+5.0s for 3s, etc. Latest-start-wins makes the handoff between
consecutive entries automatic. No new "path" primitive — YAGNI; if authors end up wanting
one, a path directive can compile down to exactly this.

### 5.4 Knockback positioning

v1: `KnockbackSpot` is an authored position — the raid lead knows where to stand so the
knockback carries along the intended path, and places the entry so its window ends at the
knockback snapshot. The engine already freezes navigation while a knockback is pending
(`AIBehaviour.cs:89`, `NormalMovement.cs:114`), so the AI stands still through resolution.

An automatic solver ("given desired landing point, back-compute the stand point from
`Components.GenericKnockback` origin/distance/kind data" — `Components/Knockback.cs:20-43`,
`CalculateMovements` at 180) is deliberately deferred (§11 Phase D): it is net-new geometry
with immunity/wall edge cases, and the authored spot covers the stated need.

## 6. Authoring UI

Reuse the timeline editor wholesale:

- `UICoordinationPlanEditorWindow` mirrors `UIPlanEditorWindow` (`Autorotation/UIPlanEditorWindow.cs`):
  a `Timeline` with `ColumnStateMachineBranch` + new `CoordinationPlannerColumns`.
- `CoordinationPlannerColumns` mirrors `CooldownPlannerColumns`: 17 columns — per role
  MT..R2 a Movement and a Constraint column, plus Boss — with the existing column
  visibility toggles (default: constraint columns hidden until used), phase-duration
  controls, and clipboard export/import.
- Each column is a `ColumnPlannerTrack` subclass, inheriting all interactions users already
  know from the cooldown planner: drag-to-create on empty space, edge-drag to move/resize
  windows, right-click disable, shift-right-click delete, double-click properties popup
  (`Timeline/ColumnPlannerTrack.cs:34-163`).
- The properties popup (`UICoordinationValue`, modeled on `UIStrategyValue.DrawEditorTarget`,
  `Autorotation/UIStrategyValue.cs:149`) edits: directive option, reference frame + param
  (waymark picker / role picker / OID field), offsets, radius, hard/soft + weight,
  sector/range fields (constraint lane), facing, comment, and the "apply to roles"
  multi-select (§5.2).
- Entry colors: by directive type (GoTo / Drop / KnockbackSpot / KeepIn / KeepOut /
  HoldAt), so a raid's choreography is readable at a glance.
- A "preview at time T" overlay: scrubbing the timeline draws the resolved points/zones of
  all 8 roles on the boss module arena mini-map for that virtual time (frames that need
  live actors — `PartyRole`, `EnemyByOID` — preview at authoring-time actor positions or
  are drawn as labeled placeholders). This is the raid lead's sanity check that spreads
  don't collide.

## 7. Composition & precedence

Everything composes through `AIHints`; there is no separate arbiter:

1. **Module forbidden zones (AOEs) always win.** The bridge only adds goals/acceptance
   zones; `NavigationDecision.Build` rasterizes forbidden zones before goals. A bad plan
   costs positioning, never survival (same guarantee as `AutonomousFightDesign.md` §4.4).
2. **Hard directives compose by intersection** (each is a forbidden zone). Plan hard +
   resolver hard + tower inverted zones must overlap to be satisfiable; the pre-pull
   validator flags obviously-empty authored intersections (movement ∩ constraint per
   role), and at runtime an over-constrained map degrades to the pathfinder's existing
   least-danger behavior.
3. **Soft directives sum as weighted goals.** Plan weight default 2 matches
   `AssignmentHintBridge.DefaultSoftWeight`; authors raise weight to dominate uptime
   attraction, resolvers keep their own weights. No new rules.
4. **Planner vs resolver on the same mechanic:** prefer the resolver (it sees RNG) — the
   guidance is simply "don't author a plan entry for a window a resolver owns". Resolver
   activity isn't knowable pre-pull (it's gated on live casts), so this is detected at
   runtime: when a hard plan directive and a hard resolver plan are emitted for the same
   slot in the same frame, log it and surface a hint so the author can shorten the entry.

## 8. Human players (mixed parties)

The same active directives render for non-AI players: destination arrow + acceptance
circle (`AssignedMechanic.DrawArenaForeground` already draws exactly this for resolver
plans, `Assignments/AssignedMechanic.cs:25-34`), constraint region outline, and the
existing movement-hint text channel. A party can mix AI-driven and human clients and
everyone follows one plan — this is the core multiplayer improvement even before full
autonomy.

## 9. Validation

Extend the existing pre-pull validation (`Assignments/AssignmentValidator.cs`, surfaced
via `AssignmentStatusHint`):

- Roles incomplete / duplicated → existing check.
- No coordination plan selected for this encounter → info-level (planner is optional).
- Plan references a waymark that is not placed → warning listing the marks.
- Authored hard movement point outside its own constraint region, or constraint region
  empty (RangeMin ≥ RangeMax, width ≤ 0) → warning at save time and pre-pull.
- Same-lane overlapping enabled entries → info (legal, latest-start-wins, but usually
  unintended).

## 10. File map

```
BossMod/Coordination/CoordinationPlan.cs           // record + Entry + JSON converter (Plan.cs conventions)
BossMod/Coordination/CoordinationValue.cs          // directive payload + PositionRef enum
BossMod/Coordination/CoordinationPlanDatabase.cs   // per-file JSON + manifest (PlanDatabase pattern)
BossMod/Coordination/CoordinationPlanExecution.cs  // state-machine window mapping (PlanExecution re-host)
BossMod/Coordination/CoordinationManager.cs        // active plan lookup, per-frame apply for local slot
BossMod/Coordination/CoordinationResolve.cs        // PositionRef -> WPos, constraint ShapeDistance builder
BossMod/Coordination/UICoordinationValue.cs        // entry properties popup
BossMod/Timeline/CoordinationPlannerColumns.cs     // 17-column editor group
BossMod/Coordination/UICoordinationPlanEditorWindow.cs
BossMod/Framework/Plugin.cs                        // CoordinationManager.Initialize + frame hook (next to AssignmentManager)
```

Reused unchanged: `StateMachineTree`, `Timeline`/`ColumnPlannerTrack`, `PlayerPlan` +
`AssignmentHintBridge`, `PartyRolesConfig`, `GroupAssignment` presets, `WaymarkState`,
`AIHints` goal/forbidden APIs, `PullTargetToLocation`.

## 11. Phasing

- **Phase A — movement core.** Plan record + database + execution; Movement lane with
  `GoTo` only; `Absolute`/`ArenaCenter`/`Waymark`/`Boss` refs; editor with role movement
  columns + properties popup; clipboard sharing; validator basics. Proof: author
  "pre-position 8 players at 8 spots before mechanic X" for an M12S mechanic and watch 8
  clients take their own spots with no per-fight code.
- **Phase B — constraints & groups.** Constraint lane (`KeepIn`/`KeepOut`), sector/annulus
  shapes, `PartyRole`/`EnemyByOID`/`BossFixed` refs, `Drop`/`KnockbackSpot` options,
  multi-role stamping + `GroupAssignment` templates, preview-at-time overlay.
- **Phase C — boss lane.** `HoldAt` drag/hold behavior (§5.1), aggro detection, facing.
- **Phase D — polish & beyond.** Knockback auto-solver; IPC plan-hash verification (reuse
  Multibox transport or Dalamud IPC); FFLogs inference emitting coordination plans
  (extends `Assignments/FFLogs` scaffold); per-role additional lanes if real plans
  demonstrate the two-lane limit.

Each phase is config-gated and default-off, matching the shipped Assignments wirings
(`M12S2LindwurmConfig.Experimental*` precedent).

## 12. Risks & open questions

- **Over-constrained maps.** Hard plan zone ∩ AOE forbidden zones can be momentarily
  empty; behavior degrades to existing least-danger pathing. Mitigation: validator +
  author guidance (prefer soft unless survival requires exact spots) — same posture as
  the Assignments layer.
- **Boss drag fidelity.** `HoldAt` depends on boss chase behavior (speed, cast roots,
  leashing). Ship Phase C behind its own toggle; tune on real fights.
- **Anchor volatility.** `PartyRole`-relative directives wobble if the anchor player is
  themselves moving; authors should anchor chains on stable references. Documented, not
  enforced.
- **Plan drift across clients.** A stale file on one client silently desyncs the raid until
  IPC hash-checking (Phase D) lands. Mitigation: plan name + hash shown in the pre-pull
  status hint so raids can eyeball it.
- **Editor scale.** 17 columns is wide; visibility toggles and default-hidden constraint
  columns keep it usable, but real-plan feedback may motivate a per-mechanic grouping UI.
- **ToS.** Unchanged from `AutonomousFightDesign.md` §8: fully unattended clearing is
  against the game's ToS; this planner also serves the assist/overlay mode (§8 human
  players), but the product-level caveat stands.

## 13. Assumptions made (user to confirm)

Authored autonomously; these are the load-bearing choices to challenge:

1. **One shared per-encounter plan file** (approach A) rather than tracks inside each
   player's cooldown plan — chosen for single-source-of-truth authoring and mixed
   human/AI parties.
2. **Two lanes per role** (movement + constraint) with latest-start-wins inside a lane —
   chosen over one lane (can't express "zone for the phase + moves inside it") and over
   N lanes (YAGNI).
3. **Groups are stamped, not modeled** — no runtime group entity; templates make stamping
   cheap (§5.2).
4. **Knockback spots are authored, not solved** in v1 (§5.4).
5. **Boss facing is expressed via tank stand-point geometry**, not a separate facing
   directive for the boss (§5.1).
6. **Directive windows anchor to state IDs** exactly like cooldown plan entries — so the
   planner inherits branch handling and phase-duration stretching, and a plan survives
   timeline variation the same way cooldown plans do.
