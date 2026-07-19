# Pullplanner — Offline Coordination & Cooldown Plan Generation

**Date:** 2026-07-19
**Status:** Approved design
**Location:** `tools/ReplayDump/` (C#) + `tools/pullplanner/` (Python), inside the BossmodReborn repo

## Problem

Coordination plans and cooldown plans are currently authored by a human. The in-plugin
learning layer (`feat/coordination-planner-c`) runs module code on a background thread
inside the game process, which proved fragile (threading/UAF class of bugs) and is limited
to learning from the current session's wipes. We want plan generation moved **outside the
plugin** into an offline pipeline that learns from many pulls — both our own BossmodReborn
`.log` replays and FFLogs top kills — and emits plans the plugin simply imports.

## Goals

- Turn pulls into two plugin-importable artifacts per fight:
  - a **coordination plan**: per-role positioning through the fight's mechanic timeline;
  - a **cooldown plan**: per-job mitigation assignments covering the damage timeline;
  - plus a **human-readable report** explaining every decision and every dropped entry.
- Targets: prove on M9S–M12S (mature modules, abundant logs), then DMU (Kefka Ultimate).
- Consumption path: emit JSON in the plugin's existing plan formats; the user reviews and
  imports. No live push loop, no new plugin-side ingestion channel.

## Non-goals

- No in-game/live re-planning between pulls.
- No full damage-formula simulation (stat-scaled shields, EHP curves).
- No Python re-implementation of AOE/zone/module semantics — C# stays the single source
  of truth for game logic.

## Architecture

**Split:** fat C# extractor/validator, Python owns all intelligence. The boundary is one
JSON schema (`pull.json`). C# does everything that needs game types; Python does
ingestion, storage, learning, solving, and emission.

```
tools/
  ReplayDump/            # C# .NET console app (promoted headless harness)
    extract   <replay.log> → pull.json      # one per encounter in the log
    validate  <plan.json> <pull.json> → violations.json
  pullplanner/           # Python 3.13, uv-managed
    ingest/     bmr.py (walks replay dir → invokes ReplayDump), fflogs.py (GraphQL v2)
    store/      pulls.py (parquet/duckdb pull database, idempotent)
    movement/   clustering + per-mechanic waypoint extraction + wipe mining
    mitigation/ damage timeline builder + coverage solver (OR-tools CP-SAT)
    emit/       coordination_plan.py, cd_plan.py (plugin JSON formats), report.py
    cli.py      `pullplanner plan <fight> --comp comp.json`
```

`ReplayDump` reuses the proven headless recipe: reference the built `BossModReborn.dll`
directly (not ProjectReference — InteropGenerator fails externally), resolve Dalamud deps
at runtime from the XIV-on-Mac hooks dir, run with `Service.LuminaGameData` null. The two
previously-temporary guards (`ClientState` ctor `SupportedItems` loop, `ActionID.GetSpellData`
null row) become permanent `if (Service.LuminaGameData != null)`-style checks in the repo —
they are no-ops in-game.

## The `pull.json` contract

Everything downstream keys off the module's **state machine**, not wall-clock time — this
is what makes plans transferable between pulls of different speeds.

- `meta`: zone/CFC, module type name, comp (job + role per slot), duration, outcome
  (kill / wipe + wipe state), **arena bounds/center from the module**, **active waymark
  set**, and the git SHA of the `BossModReborn.dll` used for extraction.
- `timeline`: ordered `{stateId, name, enterT, exitT}` from the module run over the replay.
- `tracks`: per-actor samples downsampled to ~4 Hz: `{t, stateId, pos, heading}`.
- `casts` (boss and player): `{aid, sourceId, sourcePos, sourceHeading, targetId | targetLoc,
  startT, resolveT}` — source position/heading captured at both cast start and resolve.
- `damage_events`: `{t, stateId, sourceAid, sourcePos, sourceHeading, targets: [{actor, pos,
  taken, absorbed, activeStatuses[]}]}` — target `pos` at snapshot is the ground truth for
  movement imitation.
- `deaths`: `{actor, t, stateId, pos, killingAid}`.

Positions are emitted absolute; `meta` carries the reference frames (boss / arena-center /
waymarks) so Python can re-express per mechanic.

FFLogs ingestion normalizes into the **same shape**: rich `damage_events`/`casts`, sparse
or empty `tracks` (FFLogs only carries coordinates on some events). State anchoring for
FFLogs pulls is done by matching boss cast sequences against the module timeline, with a
confidence score; logs anchoring below threshold are used for mitigation math only, never
movement.

## Movement learning (imitation)

Per fight, per state-machine node, per **role slot** (effective assignments, not raw job):

1. Collect position observations from **successful resolutions** — pulls or pull segments
   where the group passed that state without deaths/avoidable damage. A wipe at state 40
   still contributes clean data for states 1–39.
2. Express each observation in candidate reference frames (boss-relative / arena-center /
   waymark); pick the frame with lowest cross-pull variance.
3. Cluster (DBSCAN or similar). Dominant-cluster centroid → candidate waypoint; cluster
   variance → radius (tight = precise spot, loose = soft area zone).
4. **Wipe mining** (inverse signal): cluster death and damage-taken positions on failed
   resolutions → candidate KeepOut zones with provenance strings
   ("7/9 wipes to Hyperdrive died within 3y of here").
5. Output: ordered waypoint/zone entries per role anchored to stateIds, with confidence
   scores — low confidence emits as soft hints, high confidence as plan directives.

Movement learning leans on BMR replays (exact, continuous positions); FFLogs contributes
only where its event coordinates are dense enough.

## Mitigation solver

1. **Damage profile**: per damaging state, estimate per-target unmitigated damage by
   reversing observed `taken + absorbed` through the active-status mitigation product at
   snapshot. Median across pulls; flag high-variance events in the report.
2. **Static action table**: in-repo YAML (~40 rows, hand-maintained): mitigation action →
   job, mitigation %, shield potency class, duration, cooldown, scope (party/self/target).
3. **Solve** as a constraint problem (OR-tools CP-SAT): every raidwide must reach a
   survivability threshold (post-mit damage ≤ a configurable fraction of max HP, default
   80%, leaving headroom for bleeds/latency), tankbusters per
   invuln/mitigation rotation, cooldowns respected across the **expected kill time from our
   own pulls** (not top-log kill times — slower DPS repeats events). Objective: maximize
   slack on the scariest hits; prefer even distribution across jobs.
4. **FFLogs prior**: seed the solver with top-group assignments; flag any event where the
   solver diverges wildly from observed practice.

## Validation loop

Every candidate coordination plan runs through `ReplayDump validate` before emission:
replay the module against a reference pull's world states and check each plan waypoint
against the module's actual AI-hint forbidden zones at resolve time, plus:

- reachability: distance / walk-speed between consecutive waypoints;
- the 30%-forbidden-area cap (guard against the coordination-hard-zone-freeze class).

Violations either auto-soften the entry (directive → soft hint) or drop it; every such
action is logged in the report. Cooldown plans get a cheaper check: no assignment violates
a cooldown; no assignment lands on a job that is dead at that time in the reference pulls.

## Error handling & edge cases

- **Malformed/partial replays**: `extract` never dies mid-batch; a failing encounter is
  recorded in the pull DB with status `failed` plus the parse error, and the batch moves
  on. Idempotence key is `path|EncounterTypeFullName` (matches the backfill convention):
  re-runs skip clean entries, retry failures.
- **Module/timeline desync**: if the module errors during replay or the state machine
  desyncs, the pull is truncated at the last clean state; earlier data is still used.
  The report surfaces per-fight desync rates — a high rate means the module needs fixing
  before its plans are trusted.
- **FFLogs**: rate-limit backoff; raw GraphQL responses cached on disk forever
  (re-normalization is free, API points are not).
- **Comp mismatch**: plans are generated for an explicit `comp.json`. If the solver cannot
  satisfy a hit with that comp's toolkit, the report says so explicitly with options
  ("needs 15% more mit at 8:32 — pot earlier / accept a death / re-time") instead of
  silently emitting an unsatisfiable plan.
- **Version drift**: outputs carry the extractor's `BossModReborn.dll` git SHA; the report
  warns when pulls extracted under different module versions are mixed.

## Testing

- **C#**: golden tests reuse the env-guarded pattern (`BMR_REPLAY_DIR`) — extract a known
  replay, assert timeline/positions/damage against checked-in golden JSON. `validate` gets
  synthetic tests: a hand-built plan with a waypoint deliberately inside a known AOE must
  be flagged.
- **Python**: pytest with checked-in fixture `pull.json` files (small synthetic + one real
  anonymized). Clustering tested property-style (hypothesis): known clusters + noise in →
  centroid recovery out. Solver tested on hand-solvable mini-fights (3 raidwides, 2 tools →
  known-optimal assignment) plus infeasibility cases. FFLogs client tested against recorded
  responses only — no live API in tests.
- **End-to-end**: one M9S run from real replays → emitted plans must schema-validate
  against the C# serializers via a round-trip check on the `validate` side.

## Phasing

1. **Extractor** — promote the harness; `extract` + pull DB + a plain damage/state
   timeline report. Independently useful (doubles as the module-building tool).
2. **Mitigation solver on M9S–M12S** — FFLogs ingestion + damage profile + CP-SAT → CD
   plans. First plugin-importable artifact; easiest to judge ("does it cover Sunrise?").
3. **Movement learning on M9S–M12S** — clustering + wipe mining + `validate` →
   coordination plans.
4. **DMU** — point the pipeline at Kefka as the module matures; wipe mining carries the
   weight since no kill logs of this comp exist.

Each phase ships something usable before the next starts.
