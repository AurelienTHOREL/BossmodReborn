# Per-Fight Role Overrides and Per-Mechanic Role Remaps

**Date:** 2026-07-17
**Status:** Approved design
**Branch:** feat/coordination-planner-c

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
- Remap roles for a specific mechanic within a fight, triggered by a
  state-machine window or by an active boss component.
- The effective role is visible to **every** consumer: boss module AI hints,
  coordination plan lanes, module group assignments, autorotation
  `PartyByAssignment` targeting.
- All 8 multibox clients compute identical effective roles.

## Non-goals

- No change to the global "Party roles assignment" page semantics; it remains
  the baseline.
- No per-zone (CFC) keying; fights are identified by boss module type only.
- No new test project; verification is build + replay/UIDev (see Verification).

## Architecture

Three layers, resolved bottom-up by a new pure resolver:

```
global PartyRolesConfig            (baseline, unchanged)
  → PartyRolesPerFightConfig      (per-module override, per-player merge)
    → CoordinationPlan.RoleRemaps (live role→role permutations)
      = effective assignment      (consumed everywhere)
```

Chosen over two rejected alternatives: temporarily mutating
`PartyRolesConfig.Assignments` on pull (a crash mid-fight leaves the global
config swapped; mutation-based), and threading effective roles only through the
`BossModule.CalculateAIHints` assignment parameter (autorotation and
`GroupAssignment` would keep seeing global roles, so the same player would hold
two different roles in different systems).

## Data model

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
    // trigger A: state-machine window (used when Component == null)
    public uint StateID;
    public float TimeSinceActivation;
    public float WindowLength;
    // trigger B: active while the module has an active component of this type
    public string? Component;
    // full remap table: Map[(int)role] = effective role; must be a permutation
    public PartyRolesConfig.Assignment[] Map; // length 8 (MT..R2)
}
```

- One entry type, two trigger kinds. `Component == null` → timeline window
  anchored to a StateID, edited on the plan timeline like Movement/Constraint
  entries. `Component != null` → active while a `BossComponent` of that type is
  active on the module.
- `Map` is a full remap table; a simple M1↔M2 swap is a table with two
  non-identity entries. Permutation validity is enforced by the validator and
  the editor.
- Serialized by `JsonCoordinationPlanConverter` as a new optional section;
  plans without it deserialize with no remaps (forward compatible, mirrors the
  existing "non-default fields only" style).
- Multiple remaps active at the same instant compose **in list order**
  (applied sequentially). The validator warns on overlapping timeline windows.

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

1. Global `PartyRolesConfig` per-slot assignments.
2. If `module != null` and an override exists for its type: per-player merge.
3. If a `CoordinationPlan` is active for the encounter: apply every `RoleRemap`
   whose trigger is live now — timeline windows resolved against the module's
   `StateMachine` (same StateID+window→time mapping `CoordinationResolve`
   uses), component triggers against the module's active component list —
   composing in list order.

Pure function of (configs, active plan, module state, party): all multibox
clients with the same config + plan compute identical results, the same
determinism argument as `IMechanicResolver` and the coordination resolver.

### Consumers switched to the resolver

| Call site | Today |
|---|---|
| `AIHintsBuilder.Update` (assignment fed to `BossModule.CalculateAIHints`) | `_partyConfig[contentId]` |
| `AssignedMechanic.AssignmentFor` | reads global config directly |
| `CoordinationManager` / `CoordinationResolve` / `CoordinationOverlay` | `AssignmentsPerSlotPartial` / `SlotsPerAssignmentPartial` |
| `GroupAssignment.Resolve` / `BuildGroupMask` default overloads | global config |
| `RotationModuleManager` — `StrategyTarget.PartyByAssignment` | `_prc.SlotsPerAssignment` |
| `AssignmentValidator` | global config |

`ConfigUI` and the global "Party roles assignment" page keep reading the raw
global config: the editor edits the baseline, not the effective view.

### Edge cases

- **No active module** (overworld/trash): layers 2–3 inert, global roles apply.
- **Unassigned players**: remaps permute assigned roles only; `Unassigned`
  passes through untouched.
- **Invalid merged result** (duplicate role after an override edit): strict
  queries return `[]` exactly as `PartyRolesConfig` does today; consumers
  already handle it; the validator surfaces the error.
- **Phase jumps / module resync** (`StateMachine.JumpToState`): windows are
  recomputed from live state-machine time each query, so remaps re-evaluate
  naturally; no stuck swaps.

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

- Timeline-triggered remaps: a new "Role remap" lane; entries are created,
  moved, and resized like Movement/Constraint entries (StateID + offset +
  window).
- Selecting an entry opens the remap table editor: 8 role→role combos
  defaulting to identity, inline permutation validation (errors shown in red),
  and a "swap two roles" shortcut for the common case.
- Component-triggered remaps: a list under the timeline with a combo of the
  module's component types plus the same table editor.

## Multibox sync

- Plan-stored remaps ride the existing plan sync (0x01) unchanged; alts receive
  them with the plan.
- Per-fight config overrides are local config and would otherwise desync
  clients: when the main pushes a plan, it also broadcasts the per-fight
  override for that encounter as a new typed command-channel message (0x02
  pattern); alts write it into their own `PartyRolesPerFightConfig`.
  **Known limitation** (same as existing one-shot commands): late joiners only
  receive it with the next plan push.

## Validation

- `CoordinationValidator`: remap table must be a permutation (error per
  entry); warning on overlapping timeline remap windows; warning on a
  component trigger naming no component type of the encounter.
- `AssignmentValidator` / config page: merged per-fight override checked with
  the existing "exactly one player per role" logic.

## Verification

No test project exists for BossMod. Verification is:

1. Clean solution build (zero warnings).
2. Plan JSON round-trip: serialize a plan containing both trigger kinds of
   remaps, deserialize, compare.
3. Replay/UIDev walkthrough of an encounter with a per-fight override plus a
   remap window: confirm AI hints, coordination overlay lane labels, and
   autorotation targeting all follow the swapped roles inside the window and
   revert outside it.
