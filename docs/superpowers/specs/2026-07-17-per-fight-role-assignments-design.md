# Per-Fight Role Overrides and Per-Mechanic Role Remaps

**Date:** 2026-07-17 (revised after independent + Codex staff-engineer review)
**Status:** Implemented (deviations: GroupAssignment module-less overloads rewired through EffectiveAssignments instead of removed — 30+ unchanged call sites, identical effective-role outcome; permutation editor uses always-valid swap semantics instead of red-invalid states; multibox frame extension uses append-within-padding + EffectiveRolesValid sentinel instead of a layout version field (verified compatible in all old/new main×alt combinations))
**Branch:** feat/per-fight-roles (from feat/coordination-planner-c)

## Problem

Party role assignments (MT/OT/H1/H2/M1/M2/R1/R2) are a single global map
(`PartyRolesConfig.Assignments`, contentId → Assignment) applied to every duty.
Real groups deviate per encounter (a player who is globally H1 plays H2 in one
fight) and per mechanic within an encounter (a non-standard comp swaps M1/M2 for
one specific mechanic). Today the only recourse is manually re-editing the
global config, which desynchronizes multibox clients and cannot change
mid-fight.

## Goals

- Override the player→role map per fight (per boss module).
- Remap roles for a specific mechanic within a fight, anchored to a
  state-machine window.
- The effective role is visible to **every** consumer: boss module AI hints,
  coordination plan lanes, module group assignments, autorotation
  `PartyByAssignment` targeting — including encounter code inside
  `BossMod/Modules/`.
- All 8 multibox clients act on identical effective roles.

## Non-goals / deferred

- No change to the global "Party roles assignment" page semantics; it remains
  the baseline.
- No per-zone (CFC) keying; fights are identified by boss module type only.
- **Deferred: component-activity triggers.** There is no static per-encounter
  component catalog (`BossModule.Components` is a runtime list), so an editor
  picker cannot reliably enumerate component types, and component lifetimes can
  diverge from the state machine during resync. StateID windows subsume the use
  case (a component's active period corresponds to state windows). Revisit only
  if a concrete mechanic can't be expressed as a window.

## Architecture

Layers, resolved bottom-up by a new pure resolver; multibox alts additionally
receive an authoritative snapshot:

```
global PartyRolesConfig            (baseline, unchanged)
  → PartyRolesPerFightConfig      (per-module override, per-player merge)
    → CoordinationPlan.RoleRemaps (windowed role permutations, ≤1 active)
      = effective assignment      (consumed everywhere)

multibox alt: effective assignment ⟵ authoritative per-slot snapshot
              broadcast by main in the existing state frame (transient)
```

Chosen over two rejected alternatives: temporarily mutating
`PartyRolesConfig.Assignments` on pull (a crash mid-fight leaves the global
config swapped; mutation-based), and threading effective roles only through the
`BossModule.CalculateAIHints` assignment parameter (autorotation and
`GroupAssignment` would keep seeing global roles). A third alternative from
review — storing the fight-level override in the plan as a role permutation and
dropping the config node — was rejected because the per-fight layer must work
standalone, without a coordination plan.

## Data model

### `RolePermutation` (new value type, shared by both layers' tooling)

A validated wrapper around `Assignment[8]` where `Map[(int)role]` is the
effective role. **Fail-closed construction**: any candidate array that is
short, long, out-of-range, or not a permutation resolves to identity with a
logged error — malformed synced/imported JSON can never produce duplicate
roles at runtime. A simple M1↔M2 swap is a permutation with two non-identity
entries; simultaneous swaps (M1↔M2 and H1↔H2) are still one permutation, which
is why remaps never need to compose.

### Layer 1 — `PartyRolesPerFightConfig` (new config node)

File: `BossMod/Config/PartyRolesPerFightConfig.cs`

```csharp
// module full type name -> (contentId -> Assignment)
Dictionary<string, Dictionary<ulong, PartyRolesConfig.Assignment>> Overrides = [];
```

- Keyed by the encounter's `BossModule` `Type.FullName`, the same convention as
  coordination plans and strategy presets.
- **Per-player merge**: a player absent from the override inherits their global
  assignment. Only deviations from the global setup are recorded. The "exactly
  one player per role" validation runs on the merged result.
- Global `PartyRolesConfig` is never written by this feature.

### Layer 2 — `CoordinationPlan.RoleRemaps` (new plan section)

```csharp
public List<RoleRemap> RoleRemaps = [];

public sealed record class RoleRemap
{
    public uint StateID;              // state-machine anchor
    public float TimeSinceActivation; // window start offset
    public float WindowLength;
    public RolePermutation Map;
}
```

- Entries live on the plan timeline and are edited like Movement/Constraint
  entries (StateID + offset + window).
- **Half-open windows**: a remap is active for `start <= t < end` (unlike the
  end-inclusive `PlanExecution.EntryData.IsActive`), so adjacent windows can
  never both apply at the boundary instant.
- **At most one remap active at any instant.** Overlap (same-state windows
  intersecting under half-open semantics) is a validator **error**, not a
  warning. If invalid data reaches the resolver anyway, the earliest
  `WindowStart` wins (list order breaks ties) — deterministic on every client.
- Serialized by `JsonCoordinationPlanConverter` as a new optional section;
  plans without it deserialize with no remaps. Deserialization goes through
  `RolePermutation`'s fail-closed construction.
- `CoordinationPlan.MakeClone` deep-clones the remap list and each `Map` (the
  plan editor relies on clone isolation).

## Effective assignment resolution

New file: `BossMod/Assignments/EffectiveAssignments.cs` — a static, stateless
resolver mirroring the `PartyRolesConfig` query surface so call-site swaps are
mechanical:

```csharp
Assignment[] PerSlot(PartyState party, BossModule? module)          // strict, [] if invalid
Assignment[] PerSlotPartial(PartyState party, BossModule? module)   // relaxed (solo/light party)
int[] SlotsPerAssignment(PartyState party, BossModule? module)
int[] SlotsPerAssignmentPartial(PartyState party, BossModule? module)
Assignment For(ulong contentId, BossModule? module)                 // single-player lookup
```

Resolution per query (no cached state):

1. **Multibox alt with a live authoritative snapshot** (see Multibox sync):
   return the snapshot — the main's computation is authoritative.
2. Otherwise: global `PartyRolesConfig` per-slot assignments.
3. If `module != null` and an override exists for its type: per-player merge.
4. If a `CoordinationPlan` is active for the encounter: apply the single
   `RoleRemap` whose half-open window is live now (windows resolved against the
   module's `StateMachine`, the same StateID+window→time mapping
   `CoordinationResolve` uses).

Layering note: to avoid an Assignments→Coordination dependency cycle,
`CoordinationManager` registers a remap-provider delegate with
`EffectiveAssignments` at startup; the resolver never references Coordination
types directly.

For non-multibox groups, determinism across clients comes from shared inputs
(same plan, same configs) and the resolver being a pure function — the same
argument as `IMechanicResolver`. Keep the implementation allocation-light; it
is called every frame by several consumers (existing per-frame callers already
allocate similarly, so no caching layer up front).

### Consumers

The goal is **eliminating raw `PartyRolesConfig` role queries from encounter
and consumer code**, not just redirecting a fixed list. Framework call sites:

| Call site | Today |
|---|---|
| `AIHintsBuilder.Update` (assignment fed to `BossModule.CalculateAIHints`) | `_partyConfig[contentId]` |
| `AssignedMechanic.AssignmentFor` | reads global config directly |
| `CoordinationManager` / `CoordinationResolve` / `CoordinationOverlay` | `AssignmentsPerSlotPartial` / `SlotsPerAssignmentPartial` |
| `GroupAssignment.Resolve` / `BuildGroupMask` | global config; the module-less default overloads are **removed** and callers pass effective assignments (all callers are components with `Module` access) |
| `RotationModuleManager` — `StrategyTarget.PartyByAssignment` | `_prc.SlotsPerAssignment` |
| `AssignmentValidator` | global config |

Plus a **sweep of `BossMod/Modules/`** (~33 direct `Get<PartyRolesConfig>()`
call sites: DMU phases, FRU, DSW2, TEA-era, Criterion, T02):

- `BossModule`/`BossComponent` gain protected accessors (e.g.
  `EffectiveSlotsPerAssignment()`) so encounter code has an obvious,
  short-hand correct path.
- **Constructor-time caching of assignments is forbidden** (e.g.
  `Replication1Guidance` caches `AssignmentsPerSlot` in its ctor today):
  cached values can never see a mid-fight remap. Swept components re-query
  per use.

`ConfigUI` and the global "Party roles assignment" page keep reading the raw
global config: the editor edits the baseline, not the effective view.

### Edge cases

- **No active module** (overworld/trash): layers 3–4 inert, global roles apply.
- **Unassigned players**: remaps permute assigned roles only; `Unassigned`
  passes through untouched.
- **Invalid merged result** (duplicate role after an override edit): strict
  queries return `[]` exactly as `PartyRolesConfig` does today; consumers
  already handle it; the validator surfaces the error.
- **Phase jumps / module resync** (`StateMachine.JumpToState`): windows are
  recomputed from live state-machine time each query; no stuck swaps.
- **MT↔OT remaps** also flip `AIHintsBuilder`'s tank enemy-prioritization
  during the window. This is the intended "everything sees the effective role"
  semantics, but it changes targeting/aggro behavior mid-window — documented
  caveat, not a bug.

## UI

### Per-fight override — on the existing "Party roles assignment" config page

- New collapsible section with an encounter picker: searchable combo over
  `BossModuleRegistry`, defaulting to the currently active module, plus the
  list of encounters that already have overrides.
- The same 10-column radio grid as the global table, writing into
  `Overrides[moduleType]`. Rows display the merged effective value and mark
  overridden vs inherited players. Per-encounter "Clear override" button.
- The radio-grid drawing code is extracted from `PartyRolesConfig.DrawCustom`
  into a shared helper instead of duplicated.

### Per-mech remaps — in the coordination plan editor

- A new "Role remap" lane; entries are created, moved, and resized like
  Movement/Constraint entries.
- Selecting an entry opens the permutation editor: 8 role→role combos
  defaulting to identity, inline validation (a non-permutation shows the
  conflict in red and is not committed), and a "swap two roles" shortcut for
  the common case.

## Multibox sync

- Plan-stored remaps ride the existing plan sync (0x01) unchanged — plan
  messages are versioned and replay to late joiners.
- **Effective roles ride the existing per-frame state broadcast.** The main
  computes effective per-slot assignments and includes the 8-role snapshot in
  the state frame; alts feed it to `EffectiveAssignments` as the authoritative
  answer (resolution step 1). It is **transient** — never written into any alt
  config (unlike the existing own-slot assignment byte, which persists the
  baseline into `_mboxPrc` and is unchanged by this feature). Late joiners are
  covered automatically because state frames are continuous.
- No new command-channel (0x02) message: command messages intentionally do not
  replay to late joiners, which is exactly the wrong property for role state.
- Frame-layout caution: extending `MultiboxSyncState` must respect the
  existing payload-size/padding guard (512-byte legacy collision) — bump the
  layout version alongside the added bytes.
- **Caveat: editor preview ignores the remap lane.** The plan editor's preview
  accessors (`CoordinationPlanExecution.PreviewMovementAt`/etc.) evaluate
  movement/constraint/boss lanes at an arbitrary scrub time, but role labels
  shown while scrubbing reflect the live-time effective role, not what the
  remap lane would produce at the scrubbed time.
- **Caveat: multibox position overrides stay keyed by baseline roles.** A
  mid-fight remap moves coordination lanes (movement/constraint/boss) to their
  new effective role, but multibox position-override spots — which key off
  the pre-remap baseline role — do not follow the remap.

## Validation

- `RolePermutation`: enforced at construction (fail-closed to identity with a
  logged error) — invalid tables cannot exist at runtime.
- `CoordinationValidator`: overlapping remap windows (half-open, same state)
  are an **error**.
- `AssignmentValidator` / config page: merged per-fight override checked with
  the existing "exactly one player per role" logic.

## Verification

1. **New minimal test project** (first for BossMod, scoped strictly to pure
   logic — no Dalamud runtime dependencies in tests): `RolePermutation`
   fail-closed construction, half-open window activity math incl. adjacent
   windows, remap JSON round-trip and malformed-input handling,
   `MakeClone` isolation of remaps.
2. Clean solution build (zero warnings).
3. Replay/UIDev walkthrough of an encounter with a per-fight override plus a
   remap window: AI hints, coordination overlay lane labels, and autorotation
   targeting all follow the swapped roles inside the window and revert
   outside it.
4. Multibox smoke test: alt receives the effective snapshot, acts on swapped
   roles during the window, and a late-joining alt picks them up without a
   plan re-push.
