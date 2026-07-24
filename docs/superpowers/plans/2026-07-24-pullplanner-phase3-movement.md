# Pullplanner Phase 3 — Movement Learning Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close the spec's movement-learning phase: wire the deliberately-deferred wipe-learning backfill (`ReplayDump learn` → the existing in-plugin `LearningBackfill`), and build the imitation half — cluster successful positioning from the user's pulls per (state, role) into frame-relative waypoints, emitted as `moveplan-1` JSON and imported in-game as soft, provenance-tagged coordination-plan GoTo entries.

**Architecture (recorded spec deviation — maximal reuse):** The spec's phase 3 imagined Python wipe-mining + an offline `ReplayDump validate`. Since then, the in-plugin coordination-learning stack shipped and was reviewed (WipeAnalyzer/ShapeInference/LearningStore/PlanPatcher, learned KeepOut/GoTo with `LearnedId` provenance, soft weights, module-hints-win + 30%-area validation at execution). Phase 3 therefore: (a) completes the spec's own deferred item — an external-harness subcommand calling `LearningBackfill.ProcessReplay` per replay — instead of re-implementing wipe mining in Python; (b) builds the genuinely new imitation pipeline in Python (successful-segment sampling → reference-frame election → clustering → waypoints); (c) imports via a `/bmr moveplan` command mirroring the proven mitplan-import pattern, emitting SOFT Movement-lane entries with `LearnedId` provenance so the existing in-game validator/override machinery is the enforcement point. Offline `validate` is dropped (deviation): every imported entry is soft and passes through `CoordinationValidator` + module-hints-win at execution, which is the spec's stated safety intent.

**Tech Stack:** C# (`Tools/ReplayDump` + `BossMod/Coordination`), Python (`Tools/pullplanner`, no new deps — clustering is a small hand-rolled DBSCAN; numpy already ships transitively but plain lists suffice).

**Spec:** `docs/superpowers/specs/2026-07-19-pullplanner-design.md` §Movement learning + §Validation loop (as amended above).

## Global Constraints

- Work in a WORKTREE: `git worktree add .claude/worktrees/movement -b feat/pullplanner-movement` from repo root (the user commits to main mid-stream constantly; C# tasks touch plugin code). All tasks run there.
- Headless rule (hard): tests never touch `RotationModuleRegistry` or Lumina-dependent statics. `LearningBackfill`/`LearningStore` are proven headless-safe (their existing tests run in BossMod.Tests) — mirror those tests' construction patterns.
- Sampling contract: a (pull, state) segment is SUCCESSFUL iff the pull's timeline contains the state AND no death in `deaths[]` has that `stateId`. The position sample per (state, role-slot) is the LAST track sample whose `stateId` matches (the arrival stance). Role identity = `meta.comp[].role` + slot order (slot within role: tanks by slot asc = MT/OT, etc. — v1 keys on `(role, index-within-role)` labels `MT OT H1 H2 M1 M2 R1 R2` in comp-slot order).
- Frames: candidates per sample are `ArenaCenter` (world offset from `meta.arena.center`, skip if arena absent), `BossFixed` (world offset from the boss track's position at sample time; skip if no boss sample), `Waymark <X>` (world offset from each placed waymark), `Absolute`. Frame election per (state, role): the frame minimizing the dominant cluster's RMS spread. Boss-FACING-relative (`Boss`) is deliberately NOT emitted v1 (heading noise; `BossFixed` covers position-follow).
- Clustering: hand-rolled DBSCAN on 2D world-frame points per candidate frame's offset space; `eps = 2.5` (yalms), `min_pts = max(2, ceil(0.3 * samples))`. Dominant cluster = largest; `multimodal` = second cluster ≥ 40% of dominant. Waypoint: mean offset of dominant cluster, `radius = max(0.5, p90 distance to mean)`, `confidence = dominant_size / total_samples`.
- `moveplan-1` JSON: `{schemaVersion: "moveplan-1", module, pullsUsed, roles: {label: [{stateId, name, stateEnter?, stateDuration?, ref ("ArenaCenter"|"BossFixed"|"Waymark"|"Absolute"), refParam (waymark index, else 0), offset1, offset2, radius, confidence, multimodal, samples}]}}` — camelCase, times absolute seconds as elsewhere.
- Import: SOFT entries only (`Hard=false`, default `Weight`), `Option=GoTo`, `LearnedId = f"moveplan {module} {stateId:X} {label}"`, window `[max(0, stateEnter-derived offset), state duration]` mirroring mitplan's `TimeSinceActivation` math with `WindowLength = stateDuration` (fallback 10s); entries below `--min-confidence` (default 0.5 at emission) or `multimodal` are NOT emitted (listed in the report instead — the aggregate.py "do not use the mean of mirrored strats" lesson).
- Zero warnings everywhere; TDD; conventional commits ≤72-char subject, no attribution; each task stages only its named files; NEVER stage files you did not author (user WIP may appear mid-stream — if a file you must edit turns dirty underneath you, STOP and report).

---

### Task 1: `ReplayDump learn` — the deferred backfill hookup

**Files:**
- Modify: `Tools/ReplayDump/Program.cs` (new subcommand `learn <replay.log|dir> --store <dir>`)
- Test: `BossMod.Tests/ReplayDumpLearnTests.cs` (create)

**Interfaces:**
- Consumes: `LearningBackfill.ProcessReplay(Replay, Type encounterType, LearningStore, ...)` — READ `BossMod/Coordination/Learning/LearningBackfill.cs` and its existing tests FIRST for the exact signature, store construction, and idempotence-key behavior (`path|EncounterTypeFullName`); mirror the tests' construction pattern. `Program.LoadReplay`, `BossModuleRegistry.FindByOID`, `HeadlessEnv.Initialize`.
- Produces: `ReplayDump learn` — per module-matched encounter prints `LEARNED {module} {n} record(s)` or `SKIP {module} (already processed)`; batch semantics mirror `extract` (per-encounter isolation, `learned N, skipped M, failed K` summary, exit 0 iff failed==0). Store dir passed through to `LearningStore` however its ctor takes it.

- [ ] Step 1: read `LearningBackfill.cs` + its tests; write failing tests: (a) synthetic-replay path — if the existing backfill tests build synthetic replays headless, reuse that fixture pattern to prove `learn`'s core loop calls ProcessReplay and reports counts (extract a testable `LearnCommand.Run(replay, store, ...)` seam if Program-level testing is awkward — record the shape); (b) idempotence: second run on the same input reports SKIP/0 new.
- [ ] Step 2: RED → implement → GREEN; full BossMod.Tests suite; plugin + ReplayDump build 0W.
- [ ] Step 3: real-data smoke: `dotnet run --project Tools/ReplayDump -c Release -- learn /Volumes/Data/Git/BossmodReborn/Replay --store /tmp/learn-store` → expect learned records from the DMU wipes (WipeAnalyzer output); paste summary lines into the report. Second run → all SKIP.
- [ ] Step 4: commit `feat: add learn subcommand wiring replays into LearningBackfill`.

---

### Task 2: Python — successful segments + reference frames

**Files:**
- Create: `Tools/pullplanner/pullplanner/movement/__init__.py` (empty), `segments.py`, `frames.py`
- Test: `Tools/pullplanner/tests/test_move_segments.py`, `tests/test_move_frames.py`

**Interfaces (binding):**
- `segments.role_labels(comp: list[dict]) -> dict[int, str]` — actor id → label (`MT OT H1 H2 M1 M2 R1 R2` by role then comp-slot order; roles beyond 2 per group get `T3`/`H3`/... — degenerate comps still label deterministically).
- `segments.successful_samples(pulls: list[dict]) -> dict[tuple[int, str], list[Sample]]` — key `(state_id, role_label)`; `Sample` frozen dataclass: `pull_index: int, pos: tuple[float, float]` (x, z world), `t: float, boss_pos: tuple[float, float] | None, waymarks: dict[str, tuple[float, float]], arena_center: tuple[float, float] | None`. Per pull: skip states with a death of that stateId; sample = last track sample of the role's actor in that state; boss_pos = boss track sample nearest that t (None if absent); waymarks/arena from meta.
- `frames.offsets(samples: list[Sample], frame: Frame) -> list[tuple[float, float]] | None` — `Frame` = `("Absolute", 0) | ("ArenaCenter", 0) | ("BossFixed", 0) | ("Waymark", index)`; None when any sample lacks the frame's anchor (all-or-nothing per frame).
- `frames.candidate_frames(samples) -> list[Frame]` — Absolute always; ArenaCenter/BossFixed/each waymark only when every sample has the anchor.
- Pure; TDD with synthetic pulls built on the fixture (as in test_mit_profile.py).

- [ ] Step 1: failing tests: role labeling (8-man standard comp → exact labels; comp order shuffled → stable by slot), death-in-state exclusion, last-sample-in-state selection, boss/waymark anchor presence gating, offset math per frame (worked numeric examples: waymark at (100,90), sample (103,94) → offset (3,4)).
- [ ] Step 2: implement; gates (`uv run pytest -q`, ruff, format, ty); commit `feat: extract successful positioning samples with reference frames`.

---

### Task 3: Python — clustering + frame election → waypoints

**Files:**
- Create: `Tools/pullplanner/pullplanner/movement/cluster.py`
- Test: `Tools/pullplanner/tests/test_move_cluster.py`

**Interfaces (binding):**
- `dbscan(points: list[tuple[float, float]], eps: float = 2.5, min_pts: int = 2) -> list[int]` — cluster label per point, `-1` = noise; deterministic (iteration in input order).
- `Waypoint` frozen dataclass: `state_id: int, role: str, ref: str, ref_param: int, offset: tuple[float, float], radius: float, confidence: float, multimodal: bool, samples: int`
- `build_waypoints(samples_by_key: dict[tuple[int, str], list[Sample]]) -> list[Waypoint]` — per key: for each candidate frame, dbscan the frame offsets with `min_pts = max(2, ceil(0.3*n))`; pick dominant cluster; elect the frame with minimal RMS spread of its dominant cluster (ties: frame order Waymark < ArenaCenter < BossFixed < Absolute — most transferable first); waypoint fields per Global Constraints (mean offset, p90 radius floored at 0.5, confidence = dominant/total, multimodal = second ≥ 0.4*dominant). Keys with n < 2 samples produce nothing.
- Full DBSCAN code in this plan is the contract (transcribe):

```python
def dbscan(points, eps=2.5, min_pts=2):
    n = len(points)
    labels = [None] * n
    def neighbors(i):
        xi, zi = points[i]
        return [j for j in range(n) if (points[j][0]-xi)**2 + (points[j][1]-zi)**2 <= eps*eps]
    cluster = -1
    for i in range(n):
        if labels[i] is not None:
            continue
        nb = neighbors(i)
        if len(nb) < min_pts:
            labels[i] = -1
            continue
        cluster += 1
        labels[i] = cluster
        queue = [j for j in nb if j != i]
        while queue:
            j = queue.pop()
            if labels[j] == -1:
                labels[j] = cluster
            if labels[j] is not None:
                continue
            labels[j] = cluster
            nb_j = neighbors(j)
            if len(nb_j) >= min_pts:
                queue.extend(nb_j)
    return [-1 if l is None else l for l in labels]
```

- [ ] Step 1: failing tests: two well-separated blobs + noise → labels partition correctly (property-style: known synthetic clusters recovered); border-point absorption; frame election prefers the tight frame (construct samples tight in waymark space, loose in absolute); multimodal flag on 50/50 mirrored blobs; radius/confidence numerics on a worked example.
- [ ] Step 2: implement `build_waypoints`; gates; commit `feat: cluster successful positions into frame-relative waypoints`.

---

### Task 4: Python — moveplan emission + CLI + real-data run

**Files:**
- Create: `Tools/pullplanner/pullplanner/emit/moveplan.py`
- Modify: `Tools/pullplanner/pullplanner/cli.py`
- Test: `Tools/pullplanner/tests/test_moveplan_cli.py`

**Interfaces (binding):**
- `emit.moveplan.render_json(waypoints, module, pulls_used, timelines) -> str` — `moveplan-1` shape per Global Constraints; `stateEnter`/`stateDuration` medians derived from pull timelines (reuse the profile's approach); emitted entries filtered to `confidence >= min_confidence and not multimodal` (filter applied by the CLI before render — render takes what it gets).
- `emit.moveplan.render_markdown(waypoints, module, pulls_used, dropped) -> str` — table per role/state incl. dropped entries with reasons (low confidence / multimodal) — the human review surface.
- CLI: `pullplanner moveplan --data-dir --module [--min-confidence 0.5] [--out] [--json-out]` — own-source pulls only (`meta.source != "fflogs"` — FFLogs tracks are empty by contract); no pulls → exit 1; exit 0 when any waypoint emitted, 2 when everything was dropped (explicit "nothing confident enough" message).
- [ ] Step 1: failing CLI tests (fake-ingest fixture pulls with tracks constructed to cluster; assert JSON shape, markdown dropped-section, exit codes incl. 2).
- [ ] Step 2: implement; gates.
- [ ] Step 3: REAL run: re-ingest the replay dir first (`pullplanner ingest --replay-dir /Volumes/Data/Git/BossmodReborn/Replay --data-dir out` — 3 new logs since last time), then `pullplanner moveplan --data-dir out --module DMU --out out/dmu-moveplan.md --json-out out/dmu-moveplan.json`; paste the report head + waypoint counts per confidence bucket into the task report. Any crash = fix; sparse/empty output on prog data is acceptable and informative.
- [ ] Step 4: commit `feat: add moveplan CLI emitting clustered movement waypoints`.

---

### Task 5: C# — `/bmr moveplan` import

**Files:**
- Create: `BossMod/Coordination/MovePlanFile.cs`, `BossMod/Coordination/MovePlanImporter.cs`, `BossMod/Coordination/MovePlanCommand.cs`
- Modify: `BossMod/Framework/Plugin.cs` (dispatch, beside `mitplan`)
- Test: `BossMod.Tests/Coordination/MovePlanImportTests.cs`

**Interfaces:**
- Mirror the mitplan-import pattern file-for-file (`MitPlanFile`/`MitPlanImporter`/`MitPlanCommand` are the canonical sources — read them first): tolerant explicit-JsonDocument parser (`schemaVersion "moveplan-1"`); importer maps role labels → the plan's per-role Movement lanes producing `CoordinationValue` entries (`Option=GoTo`, `Ref` parsed from the emitted string via `Enum.Parse<PositionRef>`, `RefParam`, `Offset1/2`, `Radius`, `Hard=false`, default `Weight`, `LearnedId = $"moveplan {module} {stateId:X} {role}"`), entry window from `stateEnter`/`stateDuration` mirroring mitplan's TimeSinceActivation math with `WindowLength = stateDuration ?? 10f`; command loads → imports into the SELECTED coordination plan for the encounter via `PlanPatcher`-style replace-by-LearnedId-prefix semantics (READ `PlanPatcher.cs` — if it exposes a reusable replace/patch entry point for learned entries, use it; if its API is PullObserver-specific, STOP and report NEEDS_CONTEXT with the actual code rather than duplicating patch logic). Re-import must replace prior moveplan entries (same LearnedId space), not duplicate — this is why LearnedId provenance is mandatory. Chat feedback per role lane + warnings; role labels with no assigned slot in the current plan → warning, skipped. Sync rides the existing PlanModified auto-push (verify by reading how PlanPatcher-patched changes propagate; do not add new sync code).
- Headless tests: parser + importer only (synthetic CoordinationPlan construction — mirror existing Coordination tests' patterns); command is smoke-checklist territory.
- [ ] Step 1: read canon (mitplan trio, PlanPatcher, CoordinationPlan/Value, one existing Coordination test file); failing tests: parse representative doc; import produces entries in the right role lanes with exact field values incl. LearnedId; re-import replaces (no duplicates); unknown role label warned+skipped; low-schemaVersion rejected.
- [ ] Step 2: implement; full suite; builds 0W.
- [ ] Step 3: commit `feat: add /bmr moveplan import into coordination plans`.

---

### Task 6: Docs + gates + smoke checklist

**Files:**
- Modify: `Tools/pullplanner/README.md` (moveplan usage + import command), `BossMod/Coordination/README.md` if present else `BossMod/LogPlanner/README.md` (moveplan import section)
- Create (NOT committed): `.superpowers/sdd/moveplan-import-smoke.md` in the MAIN checkout —
```
# /bmr moveplan + learn smoke checklist (in-game)
1. ReplayDump learn over Replay/ with a persistent --store; confirm learned wipe entries appear
   in the coordination editor after the store dir is wired per LearningStore's config (check
   CoordinationConfig.EnableLearning gate)
2. uv run pullplanner moveplan --data-dir out --module DMU --json-out out/dmu-moveplan.json
3. /bmr moveplan <abs path> — per-role import lines; entries visible in the coordination plan
   editor Movement lanes as soft GoTo with LearnedId "moveplan ..."
4. Pull: waypoints attract (soft) without fighting module hints; overlay shows resolved points
5. Alts receive the patched plan via the normal plan sync
6. Re-import after regenerating: entries replaced, not duplicated
```
- [ ] Final gates: worktree build 0W/0E, full BossMod.Tests, full pullplanner pytest/ruff/ty; commit READMEs `docs: document movement learning pipeline`.

---

## Self-Review Notes (already applied)

- Spec coverage: imitation clustering per (state, role) with frame election and variance-based radii (Tasks 2-4 — spec §Movement learning items 1-3, 5); wipe mining via the existing reviewed stack, now reachable offline (Task 1 — item 4 + the spec's own deferred backfill note); soft/confidence-gated output with provenance (Global Constraints — item 5); validation deviation recorded up top (in-game CoordinationValidator + module-hints-win replaces offline `validate`; spec's safety intent preserved, mechanism changed).
- Deliberate v1 simplifications: success = no-death-in-state (avoidable-damage classification deferred); one sample per (pull, state, role) at arrival stance; Boss facing-relative frame excluded; multimodal keys dropped rather than split into per-strat waypoints (report lists them for human authoring); role labels positional within role.
- Type consistency: `Sample` (Task 2) → `build_waypoints` (Task 3) → `render_json/markdown` (Task 4) → `MovePlanFile` field names camelCase-mirrored (Task 5); LearnedId format string identical in Task 5 code and Global Constraints.
