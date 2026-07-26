# DMU moveplan from BMR replays + B_Static Forsaken strategy

Build a DMU movement plan from the user's own BMR replays only, and expose the P2 Forsaken
positioning as a new entry in the module's Forsaken strategy dropdown.

## Motivation

The existing DMU moveplan (`out/dmu-moveplan-monkey.json`) was learned from FFLogs kills by
another static. The user wants one learned from their own prog replays instead.

Three problems surfaced while scoping this.

### The two shared replays

The DMU corpus is 72 pulls from 13 BMR logs, 71 wipes and 1 unknown — no kills. Two of the
pulls come from logs whose comps are anonymized (`Player 2`, `Dark Knight`, `Monk`) rather
than the static's real names:

- `DancingMadUltimate_DNC100_Pl_2_2026_07_06_12_55_58.log`
- `DancingMadUltimate_DNC100_Ay_Ta_2026_07_24_10_56_26.log`

Both run ~1130s to the P5 enrage (`_Ability_ForsakenNull`, AID 47930) and wipe. They are
another group's run, and they are the only pulls with two melee, so today they contribute the
entire `M2` lane of the plan. They are excluded.

### Unstable role labels

`movement/segments.py:role_labels` orders players within a role group by `comp[].slot`. BMR
party slot order shuffles between pulls, so a player's lane is not stable across the corpus:

| player | job | observed labels |
|---|---|---|
| Ginko Vaseduva | DRK | MT ×41, OT ×28 |
| Arthur Law | PLD | OT ×41, MT ×28 |
| Jimmi Jam | BLM | R2 ×41, R3 ×28 |
| Miyu Aventine | SMN | R3 ×41, R2 ×19 |

Every tank waypoint is therefore a blend of two players, which is why states like
`Towers resolve` cluster at 0.58 / 0.55 confidence.

### An orphaned caster

The static runs one melee and three ranged/casters (MCH, BLM, SCH, SMN, SAM, DRK, PLD, WHM;
and MCH, BLM, SCH, PCT, NIN, DRK, PLD, WHM). `role_labels` buckets strictly by job role group,
so the third caster overflows to `R3` — not a canonical lane — and is dropped from the plan,
while `M2` sits empty. BMR's own `PartyRolesConfig` has no `R3`; with one melee, a caster
occupies the `M2` slot.

Measured effect of fixing the latter two, over the 69 pulls remaining after exclusion:

| | emitted | multimodal | low-confidence | orphaned to R3 |
|---|---|---|---|---|
| current | 436 | 243 | 169 | 121 |
| stable labels + DPS spill | 650 | 183 | 157 | 0 |

### Why Forsaken cannot be waypoints

P2 Forsaken is reached in 49 pulls with ~49 usable samples per lane, but nearly every cluster
is rejected as multimodal. Tower positions depend on each player's Cone/Spread/Stack icon,
which varies per pull — the reason the module already models Forsaken as branching strategy
logic rather than fixed positions. Fixed waypoints cannot express it, so the Forsaken states
are handled by a dropdown strategy and excluded from the emitted plan.

Shape icons are not in the extracted pull JSON. They are in the raw logs
(`ReplayParserLog.ParseActorIcon` → `Replay.Icons`), so the extractor must surface them before
the convention can be mined.

## Design

### Role labels (`pullplanner/movement/segments.py`)

Replace per-pull slot ordering with a corpus-stable one.

- Compute each player's modal `comp[].slot` across the corpus once, keyed by player name.
- Order within each role group by that modal slot. Substitutes inherit the lane of the player
  they replace, so the 9 NIN/PCT/Ignis pulls map onto the same M1/R2/H2 lanes as the 60
  SAM/SMN/Rune pulls.
- Spill overflow: extra Melee/Ranged members fill empty DPS lanes (`M1 M2 R1 R2`) in order;
  extra Tank/Healer members fill empty support lanes (`MT OT H1 H2`). The existing
  `T3`/`H3`/… fallback remains for comps that overflow a whole pool.

`role_labels` becomes a two-step call: a corpus pass producing the modal-slot ranking, then
per-pull labelling against it. `successful_samples` owns the corpus pass.

### Moveplan filters (`pullplanner/cli.py`)

- `--exclude-replay SUBSTR`, repeatable. Drops pulls whose `meta.replayPath` contains the
  substring. Reported on stderr like the existing non-standard-comp skip.
- `--exclude-state ID`, repeatable, integer. Drops waypoints for those state IDs.

Integer IDs rather than name matching, because "Tower Set" also names three unrelated P3/P4
states (`67109200`, `67109216`, `67109232`) that should stay in the plan.

The eight P2 Forsaken states, all in phase 1:

    16777264  1st Tower Set          16777360  5th Tower Set + baits
    16777280  2nd Tower Set          16777472  6th Tower Set
    16777312  3rd Tower Set + baits  16777504  7th Tower Set + baits
    16777328  4th Tower Set          16777520  8th Tower Set

### Icon capture (`Tools/ReplayDump`, `pull.schema.json`)

`PullExtractor` emits an `icons` array from `Replay.EncounterIcons(enc)`, each entry
`{t, stateId, iconId, targetId}` on the same time base as `casts`. `pull.schema.json` bumps
`schemaVersion` to `"3"` with `icons` required; `ingest/fflogs_norm.py` emits `"3"` with an
empty list, since FFLogs carries no icon events.

`icons` is required rather than optional so stale v2 pulls fail loudly on load instead of
silently mining zero shapes.

### Forced re-ingest (`pullplanner/cli.py`)

`ingest --force` bypasses `PullStore.log_needs_processing`'s mtime check. Needed because an
extractor change does not alter log mtimes, and the documented alternative — deleting
`pulls.duckdb` — would orphan the 20 indexed FFLogs M10S pulls, whose JSON files on disk are
not re-indexed by `ingest`.

### Mining the convention

A throwaway scratchpad script (not committed) correlates, per pull and per tower set:

- each lane's shape, from icon `715` Stack / `716` Spread / `717` Cone;
- which tower it soaked, from position at `ThePathOfLight` resolve, classified SW vs SE by the
  same tower-midpoint `OrthoL` dot-product test as `PathOfLight.Update`.

The resulting table — shape combination × tower-set parity × support/DPS pair → SW/SE, with a
consistency rate across the 49 pulls — is reviewed by the user before any C# is written. The
strategy branch is the durable artifact; the mining script is not.

### The B_Static strategy (`BossMod/Modules/Dawntrail/Ultimate/DMU`)

- `DMUConfig.P2ForsakenStrategy.B_Static` with a `[PropertyDisplay]` label.
- A `TowerRole.Taker` branch in `ForsakenShapes.Update` (`Phase2.cs`) setting
  `swSoakers`/`seSoakers`, alongside the existing `Meow_*` and `Kroxy_Rinon_Melee_Flex` blocks.
- Final-set (`currentTowerSet == 9`) handling in `AllThingsEnding.DrawArenaForeground`
  (`P2Forsaken.cs`) — either the waymark-A form the Meow strategies use or the
  `lastKnownTowerMidPoint` form Kroxy uses, per the confirmed convention.

No C# tests: none of the existing strategies have any, and the branch is pure configuration
dispatch over data the component already owns.

## Testing

Python, in `Tools/pullplanner/tests/`:

- role labels are stable when the same comp is presented with shuffled slots;
- a 1-melee/3-ranged comp fills `M2` and produces no `R3`;
- a substitute at the same modal slot inherits the replaced player's lane;
- a comp that overflows a whole pool still falls back to `T3`/`H3`;
- `--exclude-replay` drops matching pulls and reports the count;
- `--exclude-state` drops exactly the named states;
- `ingest --force` re-processes a log whose mtime is unchanged;
- schema v3 round-trips `icons`, and a v2 payload fails validation.

## Out of scope

- Deriving MT/OT from behaviour (boss target) rather than modal slot. Modal slot is stable,
  which is what clustering needs; whether it matches the user's in-game `PartyRolesConfig`
  assignment is reported at the mining checkpoint and corrected by hand if wrong.
- Re-learning the FFLogs-sourced plan. `out/dmu-moveplan-monkey.json` is left as-is.
