# Coordination Learning — Design

> Status: approved design (2026-07-17), revised after staff-engineer review
> (Codex cross-review + independent self-review; see §7 for disposition).
> Extends the coordination planner (spec 2026-07-02-coordination-planner-design.md)
> with a replay-driven learning layer that prevents a multibox group of 8 from
> dying twice to the same positional mistake.

## 1. Goal

After every encounter end, the main client analyzes the pull's replay data,
infers why party members died, and automatically creates or refines
coordination-plan entries so the next pull avoids the mistake.

v1 scope, stated honestly: **prevent repeated positional execution failures**.
It is heuristic + statistical learning over replays, not a trained model; it
does not learn role assignments, mitigation, healing, or DPS checks. It is the
positional layer of the autonomous-progression north star
(docs/AutonomousFightDesign.md), not the whole of it.

Requirements settled during brainstorming:

- **Layered learning**: a deterministic wipe-cause analysis produces a
  corrective entry immediately when the evidence is unambiguous (useful from
  pull #2); a statistical layer refines positions and timing as observations
  accumulate across pulls.
- **In-game, main client, between pulls**: analysis runs right after the pull
  ends and the corrected plan syncs to alts before the next pull. Alts never
  analyze.
- **Auto-apply, review later**: generated entries go straight into the active
  plan, marked as learned; the human inspects/edits/deletes them in the plan
  editor whenever convenient.
- **Additive & subordinate**: learned entries never modify, disable, or shadow
  hand-authored ones. Learned movement is always soft-weighted so module AI
  hints win. Learned constraints are inserted only into windows where no
  hand-authored constraint could be shadowed (§2.4), because the constraint
  lane selects a single active entry per role
  (CoordinationPlanExecution.Select).
- **Relative, not absolute**: learned positions use relative `PositionRef`
  frames; `Absolute` is never emitted. v1 emits only `Boss` (the only frame
  that rotates with the caster, CoordinationResolve.ResolveZoneGeometry) and
  `ArenaCenter`. `EnemyByOID` is excluded: it resolves world-frame offsets
  against the enemy nearest to *each resolving player*, so 8 clients can anchor
  to different actors.
- **Module-aware both ways**: when the module already covered the danger, the
  analyzer diagnoses the movement failure; when the module had no warning, it
  learns the danger zone from replay evidence.

## 2. Architecture

Four components in `BossMod/Coordination/Learning/`, main-client only.
Execution (`CoordinationManager`, resolve, hint bridge) is unchanged; learned
entries are ordinary plan entries.

```
encounter end → PullObserver (buffered ops) → off-thread Replay + hint
                reconstruction → WipeAnalyzer ⇄ LearningStore
                                       ↓
                                PlanAdjustments
                                       ↓
                 PlanPatcher (main thread, between pulls, CAS)
                                       ↓
                        plan DB save → swap → 0x01 sync → next pull
```

### 2.1 PullObserver — buffered op capture

During the pull the observer only **buffers**: at pull start it captures the
initial world snapshot (`WorldState.CompareToInitial()` — the same seeding the
replay recorder performs; a builder fed only mid-pull ops would see an empty
world) and then appends every world-state operation. No second module instance
runs during combat.

On encounter end (wipe *or* clear — clean pulls are survivor data), the buffer
is handed to a background thread that replays it through `ReplayBuilder`
(`Start`/`AddOp`/`Finish`) to produce the in-memory `Replay`. Because that
replay pass runs the boss module anyway, it also reconstructs, per cast of
interest, whether the module's `AIHints` forbade the impact zone at the time —
giving the analyzer *exact* module-coverage classification instead of a
heuristic.

The identical analyzer runs offline from `ReplayParserLog` output for tests
and backfill.

### 2.2 WipeAnalyzer — deterministic layer

Pure function:
`(Replay, hint-coverage data, CoordinationPlan, LearningStore) → PlanAdjustment[]`.

**Death detection & attribution.** Party participants' `DeadHistory`
false→true transitions inside the encounter. Attribution considers every
damaging *avoidable positional* hit within 6s before death or costing ≥40% of
max HP (initial constants, tuned later), not just the killing blow — a player who eats an avoidable
AOE and then dies to the raidwide died to the AOE, not the raidwide.

**Mechanic fingerprint.** Every observation and learned entry is keyed by
`(StateID, source OID, ActionID, occurrence index)` — occurrence index
separates repeated casts of the same action within one state (clustered by
time-within-state), so five sequential exaflares don't smear into one record.

**Window anchoring.** Cast start mapped onto `Replay.Encounter.States` →
`StateID + TimeSinceActivation + WindowLength`. Learned KeepOut windows end at
cast resolve: anchors resolve live while most AOEs snapshot at cast start, so
bounding the window bounds the drift.

**Cause classification.**

- **R1 — plan-caused death**: a Movement/Constraint directive for the victim's
  role resolved into (or pinned them near) the killing AOE. A *learned*
  directive is adjusted; a *hand-authored* directive is never touched — log a
  warning and surface it in the plan editor.
- **R2 — no plan coverage**: create a learned **KeepOut** for the roles that
  died — but only when the immediate-patch gate passes.

**Immediate-patch gate.** A first-pull corrective entry is emitted only when
the evidence is unambiguous: sheet-derived shape available
(CastType + EffectRange), source is the primary actor or a stationary caster,
cast is untargeted or self-centered (not player-baited), and all hit players
fall inside the inferred shape. Everything else — baited/targeted AOEs,
unknown shapes, moving casters — is **observation-only** until ≥2 pulls
corroborate a stable frame and shape. If the AOE position shows high variance
in *both* candidate frames across pulls, it is target-anchored or random: log,
never patch. This trades a small delay on ambiguous mechanics for never
learning garbage.

**GoTo entries** (safe-spot attraction) are emitted only from **same-role**
survivor samples accumulated across pulls — survivors of other roles stood at
their own spots, which for spreads is exactly where the dead role must not go.
First response to a death is KeepOut-only.

**Shape inference.** Primary: action sheet (the `AbilityInfo` analysis idiom).
Fallback: hit/miss geometry brackets (max hit distance vs min unhit distance).
First estimates are padded conservatively, then tightened; padding is clipped
by the area cap (§2.4).

**Explicitly ignored** (logged, never patched): raidwide/dot/enrage deaths,
tank-buster mitigation, and deaths inside a module-forbidden zone with no plan
involvement (pathfinding/latency issue — logged with the movement trace).

### 2.3 LearningStore — statistical layer

One JSON per encounter next to the plan database
(`coordination/learning/<EncounterType>.json`), keyed by mechanic fingerprint.
Each record holds:

- **Cast timing stats** — observed `TimeSinceActivation` per pull → window
  start = earliest cast − reaction margin (initial constant 1.5s), end =
  latest resolve.
- **Per-role position samples** at cast resolve, in both candidate frames,
  tagged hit/survived.
- **Frame election evidence** — the frame with lower cross-pull variance wins;
  no stable frame → observation-only.
- **Link to plan entries** — the `LearnedId` (§3) of any entry generated from
  this record, so refinement targets the exact entry (no duplicates, no
  ever-widening windows).
- **Confidence & effectiveness** — pulls observed; deaths to this mechanic
  since the entry was created.

Refinement runs on every analysis, including clean resolutions:

- Learned GoTo offsets converge to the per-role **median** of same-role
  survivor positions.
- Learned KeepOut shapes tighten from the padded estimate toward the observed
  hit/miss boundary.
- Windows widen/shift from timing stats.
- **Effectiveness check**: deaths repeating while a learned entry was active →
  re-converge from latest data; after 2 ineffective refinement cycles the
  entry is auto-disabled (standard `Plan.Entry.Disabled`) and flagged for
  human review — the system never keeps doubling down on a bad idea.

The analyzer writes observations first, then reads refined values back when
emitting adjustments — pull #2 uses 1-sample statistics; the same code path
gets smarter with data. No mode switch between layers.

**Backfill**: the headless replay harness gains a subcommand that batch-
processes existing `.log` files into a LearningStore, keyed by log path/hash
so reprocessing is idempotent. (Sheet-based shape inference may be unavailable
headless; the hit-geometry fallback covers it.)

### 2.4 PlanPatcher — auto-apply

- Runs on the **main thread, between pulls** (module inactive). Compare-and-
  swap on plan identity + revision: if the selected plan changed since the
  analysis snapshot (user edit, sync), the patch is dropped; observations are
  kept.
- Produces a modified plan by **deep replacement**: every touched entry gets a
  fresh `CoordinationValue` (`with`-clone). `MakeClone()` copies entry lists
  but shares value instances (`Plan.Entry` is a record struct holding a class
  reference), so in-place mutation would corrupt the live plan — forbidden.
- **Validation gate**: the patched plan must pass `CoordinationValidator` with
  zero warnings attributable to learned entries; otherwise the whole patch is
  rejected and logged. Additional learned-only checks: KeepOut area ≤ 30% of
  arena area (a padded zone in a small arena must not recreate the hard-zone
  freeze), learned movement `Hard = false` always, weight below the module-
  hint-safe cap (constant, not config).
- **Persistence before visibility**: save via `CoordinationPlanDatabase` must
  succeed *before* the in-memory swap and the 0x01 sync push; a failed save
  aborts the patch (no swap, no sync). Alts see an ordinary plan edit.
- **Gap-fill rule (both lanes)**: a learned entry is inserted only if the
  role's lane has no hand-authored entry overlapping the window. This now
  covers the Constraint lane too — the lane selects a single active entry, so
  an overlapping learned constraint would shadow or be shadowed by the
  hand-authored one rather than combine with it. If a hand-authored constraint
  occupies the window, the human owns that window: log, don't patch.
  Learned-vs-learned overlap is resolved by the patcher itself via `LearnedId`
  (refine/replace, never accumulate).
- Multiple deaths to the same mechanic occurrence produce one deduplicated
  adjustment per (fingerprint, role).

## 3. Plan model & UI changes

- `CoordinationValue` gains a `LearnedId` string (empty = hand-authored;
  serialized only when non-empty; append-only field). It is both the
  provenance flag and the stable link to the LearningStore record. Only
  entries with a `LearnedId` may be machine-modified.
- Editor renders learned entries in a distinct color with a tag; context menu:
  **promote to hand-authored** (clears `LearnedId`, freezing it from machine
  edits) and **delete**.
- Post-analysis feedback: one log line + overlay toast, e.g. *"Learned: 2 new
  entries, 1 refined (Heavy Blast @ P2 Towers), 1 warning (hand-authored R1
  entry in AOE), 3 mechanics observing"*.
- `CoordinationConfig` gains `EnableLearning` (master switch; only the main
  client analyzes).

## 4. Error handling

- Analysis is background-threaded and wrapped end-to-end: any failure logs
  with context and skips the pull. A broken analyzer can never block
  re-pulling or corrupt a plan.
- PullObserver failure mid-pull disables itself for the session (logged);
  coordination execution is unaffected.
- LearningStore reads tolerate corrupt/missing files (start empty, log);
  writes are atomic (write-temp-then-rename).
- Patch application order guarantees: validate → persist → swap → sync; any
  failure aborts the remaining steps.

## 5. Testing

The analyzer is a pure function of `Replay` (+ reconstructed hint coverage),
so the core is fully testable offline:

- **Golden replay tests**: real wipe `.log` files → `ReplayParserLog` →
  WipeAnalyzer; assert emitted adjustments (death found, contributing hit
  attributed, fingerprint/occurrence separation, state anchor, frame
  election, gate decisions). The existing replay corpus is the fixture
  library.
- **Unit tests**: frame election on synthetic samples (caster-locked,
  arena-locked, target-baited → no patch), shape-inference fallback brackets,
  median convergence, window widening, gap-fill refusal on both lanes,
  R1 vs R2 classification, immediate-patch gate, effectiveness auto-disable,
  deep-replacement invariants (patched plan shares no `CoordinationValue`
  instance with the source), area cap.
- **Store tests**: round-trip serialization, corrupt-file tolerance, backfill
  idempotence.
- In-game glue (PullObserver wiring, sync push) stays thin — no logic to test.

## 6. Out of scope

- Trained models (neural/RL) — rejected during brainstorming: needs a training
  pipeline and lots of per-encounter data, and results are hard to explain or
  keep deterministic across 8 clients. If real ML is ever wanted, the shape is
  a constrained contextual bandit over vetted offset/timing parameters, not
  free-form AOE reconstruction.
- Role-assignment learning — refinement is limited to positions + timing.
- Learning from other groups' replays / sharing learned stores.
- Non-positional death causes (mitigation, healing, enrage DPS checks).
- Execution-side changes (multi-active constraints, soft avoidance zones) —
  deliberately avoided in v1 via the gap-fill rule; revisit only if gap-fill
  proves too restrictive in practice.

## 7. Review disposition (2026-07-17)

Accepted from cross-review: buffered ops + initial snapshot instead of a live
`ReplayBuilder` (missing `CompareToInitial()` seed; no per-frame second module
stack); exact hint reconstruction for module-coverage classification; mechanic
fingerprint + `LearnedId` identity; deep replacement over mutation
(`MakeClone()` shares value instances); persist-before-swap/sync; blocking
validation gate (the validator alone is warnings-only); constraint lane is
single-active per role, so "constraints are additive" was wrong — gap-fill
extended to both lanes; `EnemyByOID` excluded from emitted frames; honest v1
scope naming; observation-only handling of ambiguous mechanics.

Overridden: a separate learned overlay plan (brainstorming explicitly chose
additive-in-plan; mutation-safety objections are addressed by deep
replacement + CAS + gate); blanket observation-only-until-corroborated
(conflicts with the pull-#2 requirement; replaced by the immediate-patch gate
for unambiguous mechanics only).
