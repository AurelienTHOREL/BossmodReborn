# Pullplanner Phase 3b — FFLogs Movement Learning Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Learn movement waypoints from FFLogs clears of ONE chosen group and feed them through the existing phase-3 clustering pipeline (`successful_samples` → `build_waypoints` → `moveplan-1` → `/bmr moveplan`), so DMU states the user has not reached yet still get soft GoTo waypoints.

**Architecture:** FFLogs v2 events carry actor positions when queried with `includeResources: true` (proven in `Tools/fflogs_positions/fetch_positions.py` — coords are game units ×100, event `y` maps to world Z). We add positions + deaths to the existing fflogs fetch, synthesize sparse position tracks in `normalize_fight` (player casts' `sourceResources` + damage-taken `targetResources`; boss track from enemy casts' `sourceResources`), stabilize role slots across a group's reports (MT by hits-taken, others by mean angle — the fflogs_positions "pair_order" lesson), and tag every ingested pull with a group label. `moveplan --fflogs-group <label>` then runs the untouched clustering pipeline over that one group's kills. Everything downstream — frame election (Waymark self-excludes: fflogs pulls have `waymarks: {}` and `candidate_frames` is all-or-nothing per anchor), multimodal gating, `moveplan-1` emission, `/bmr moveplan` import — needs no changes. **No C# work in this plan.**

**One-group rule (design invariant):** never pool multiple groups into one clustering run — different strats produce multimodal (dropped) or, worse, merged-mean waypoints ("do not use the mean of mirrored strats"). One `--fflogs-group` label = one strat = one moveplan. Compare groups by generating one moveplan per group.

**Tech Stack:** Python only (`Tools/pullplanner`, no new deps).

**Spec:** `docs/superpowers/specs/2026-07-19-pullplanner-design.md` §Movement learning, extended by this plan's architecture note (FFLogs as a successful-segment source). Phase-3 plan (landed): `docs/superpowers/plans/2026-07-24-pullplanner-phase3-movement.md`.

## Global Constraints

- Work in a WORKTREE: `git worktree add .claude/worktrees/fflogs-movement -b feat/pullplanner-fflogs-movement` from repo root (the user commits to main mid-stream constantly). All tasks run there; all commands below run from `Tools/pullplanner` inside the worktree.
- Gates per task: `uv run pytest -q`, `uv run ruff check .`, `uv run ruff format --check .`, `uv run ty check` — all clean, zero warnings.
- Position decoding contract (from the proven `Tools/fflogs_positions` implementation): FFLogs `sourceResources`/`targetResources` carry `x`/`y` as **game coordinates ×100**; world pos = `(x/100, 0.0, y/100)` (FFLogs `y` → world Z). Reject missing resources and the `(0, 0)` sentinel. Track sample `heading` is always `0.0` (schema requires the field; nothing in movement consumes it — the Boss facing frame is excluded by phase-3 design).
- Role-slot stability contract: within one group's reports, `(role_label)` identity must be consistent or clustering pools different players. Slot order is canonical `MT OT H1 H2 M1 M2 R1 R2` assigned by: MT = tank with MORE damage-taken events (auto-attack proxy; tie → lower actor id); H1/H2, M1/M2, R1/R2 = ascending mean angle `atan2(dx, -dz)` around the arena center (clockwise from north; fallback center = mean of all player samples). Casters merge into the R group after phys-ranged, matching `segments._ROLE_GROUP`.
- Group identity: new OPTIONAL `meta.group` string on fflogs pulls (absent on bmr pulls and old fflogs pulls; readers use `.get("group")`). Default label = the report code — one report ≈ one group; an explicit `--group` spans a static's multiple reports.
- Staleness contract: fflogs tracks are sparse (samples only at combat events), so "last sample in state" can be mid-movement. A sample is stale when the state has a timeline entry and `exit - sample.t > max_staleness`; fflogs moveplan runs use `max_staleness=4.0` s; own-replay runs pass `None` (behavior unchanged — continuous tracks).
- Fight-blob cache: adding `includeResources`/deaths changes blob content → new cache filenames `{code}_{fight}_v2.json`. Old `{code}_{fight}.json` files are simply never read again (leave them; the cache dir is disposable).
- Existing behavior preserved: `moveplan` with no new flags = own-source pulls only, exactly as today; `mitplan`/`fflogs` rankings mode keep working (the prior consumes the same fight blobs and ignores resources).
- Zero warnings; TDD; conventional commits ≤72-char subject, no attribution; each task stages only its named files; NEVER stage files you did not author (user WIP may appear mid-stream — if a file you must edit turns dirty underneath you, STOP and report).

---

### Task 1: Fetch positions + deaths + report-mode fights

**Files:**
- Modify: `Tools/pullplanner/pullplanner/ingest/fflogs.py`
- Test: `Tools/pullplanner/tests/test_fflogs_fetch.py` (extend)

**Interfaces:**
- Consumes: `GraphQLClient` protocol (unchanged), existing `_fetch_events`/`_fetch_fight`/`fetch_top_fights`.
- Produces (Task 2/4 rely on these):
  - `_EVENT_PAGE_QUERY` gains `includeResources: true` in the `events(...)` call → every event row may carry `sourceResources`/`targetResources` dicts with `x`, `y`.
  - Fight blob gains key `"deaths"`: `_fetch_events(client, code, fid, start, end, "Deaths", "Friendlies")` — rows carry `targetID`, `timestamp`, and (when known) `abilityGameID`/`killingAbilityGameID` of the killing blow.
  - `fetch_report_fights(client: GraphQLClient, code: str, encounter_id: int, cache_dir: Path) -> list[dict]` — every KILL fight of one report matching `encounter_id`, same blob shape as `fetch_top_fights` items, each cached as `{code}_{fid}_v2.json`. Report fights query:

```python
_REPORT_FIGHTS_QUERY = """
query($code: String!) {
  reportData { report(code: $code) {
    fights { id startTime endTime kill encounterID }
  } }
}
"""
```

  - `fetch_top_fights` switches its per-fight cache name to `f"{r['code']}_{r['fight']}_v2.json"`.

- [ ] **Step 1: Write the failing tests** (extend `test_fflogs_fetch.py`, reusing its existing fake-client pattern — read the file first; the fakes record `graphql(query, variables)` calls):

```python
def test_event_query_requests_resources_and_deaths():
    client = FakeClient(...)  # mirror the file's existing fake construction
    fflogs._fetch_fight(client, "AAA", 7, None)
    event_queries = [q for q, _ in client.calls if "events(" in q]
    assert all("includeResources: true" in q for q in event_queries)
    death_calls = [v for q, v in client.calls if v.get("dataType") == "Deaths"]
    assert death_calls and death_calls[0]["hostility"] == "Friendlies"

def test_fetch_fight_blob_has_deaths_key():
    fight = fflogs._fetch_fight(FakeClient(...), "AAA", 7, None)
    assert "deaths" in fight

def test_fetch_report_fights_filters_encounter_and_kills(tmp_path):
    # fake returns fights: [{id:1, kill:True, encounterID:99}, {id:2, kill:False,
    # encounterID:99}, {id:3, kill:True, encounterID:42}]
    fights = fflogs.fetch_report_fights(client, "AAA", 99, tmp_path)
    assert [f["fight"] for f in fights] == [1]
    assert (tmp_path / "AAA_1_v2.json").exists()

def test_top_fights_cache_uses_v2_suffix(tmp_path):
    fflogs.fetch_top_fights(client, 99, 1, tmp_path)
    assert list(tmp_path.glob("*_v2.json"))
```

- [ ] **Step 2: Run to verify they fail**: `uv run pytest tests/test_fflogs_fetch.py -q` → new tests FAIL (missing `includeResources`, no `deaths` key, `fetch_report_fights` undefined).
- [ ] **Step 3: Implement**: add `includeResources: true` to `_EVENT_PAGE_QUERY`; add the `"deaths"` fetch line to `_fetch_fight`; add `_REPORT_FIGHTS_QUERY` + `fetch_report_fights` (query report fights, filter `f["kill"] and f["encounterID"] == encounter_id`, then reuse `_fetch_fight` + the same `_read_cache`/`_write_cache` helpers per fight with the `_v2` name); rename the cache file in `fetch_top_fights`.
- [ ] **Step 4: Run gates**: `uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check` → all pass.
- [ ] **Step 5: Commit**:

```bash
git add pullplanner/ingest/fflogs.py tests/test_fflogs_fetch.py
git commit -m "feat: fetch positions, deaths and report fights from fflogs"
```

---

### Task 2: Normalize — tracks, deaths, arena, stable slots, group tag

**Files:**
- Modify: `Tools/pullplanner/pullplanner/ingest/fflogs_norm.py`
- Modify: `Tools/pullplanner/pullplanner/mitigation/anchor.py` (ReferenceAnchors gains `arena`)
- Modify: `Tools/pullplanner/pullplanner/schema/pull.schema.json` (optional `meta.group`)
- Test: `Tools/pullplanner/tests/test_fflogs_norm.py` (extend), `tests/test_anchor.py` (extend)

**Interfaces:**
- Consumes: fight blob from Task 1 (`player_casts`/`damage_taken`/`enemy_casts` rows now carrying resources; `deaths` rows; tolerate absence via `.get(...)` so old fixtures still normalize), `anchor_fight`, `_anchored_state_at`.
- Produces (Task 3/4 rely on these):
  - `ReferenceAnchors` gains a final field `arena: dict | None = None` (frozen dataclass, default keeps existing constructions valid). `build_reference` sets it to the first own pull's non-null `meta.get("arena")`.
  - `normalize_fight(fight, reference, min_confidence=0.5, group: str | None = None)` — unchanged returns; the pull dict additionally carries:
    - `meta.arena` = `reference.arena` (enables the ArenaCenter frame downstream),
    - `meta.group` = `group` (key present only when not None),
    - `tracks`: one player track per comp actor with ≥1 decoded sample + one non-player track per enemy `sourceID` with ≥1 decoded sample (`oid: 0`), samples `{t, stateId, pos, heading: 0.0}` time-sorted, `stateId` via `_anchored_state_at`,
    - `deaths`: `[{id: targetID, t, stateId, pos: _ZERO3, killingAid: <ability id or None>}]`,
    - `comp` slots in canonical order (see Global Constraints) so `segments.role_labels` reproduces `MT OT H1 H2 M1 M2 R1 R2` identically across the group's reports.
  - Position decoder (transcribe — this is the contract, from the proven fflogs_positions implementation):

```python
def _resource_pos(res: dict | None) -> tuple[float, float] | None:
    """FFLogs resources carry x/y as game coords * 100; y maps to world Z."""
    if not res:
        return None
    x, y = res.get("x"), res.get("y")
    if x is None or y is None or (x == 0 and y == 0):
        return None
    return (x / 100.0, y / 100.0)
```

  - Slot ordering (transcribe the core; `samples_by_actor` = decoded `(t, x, z)` lists, `hits_taken` = count of `damage_taken` rows per `targetID`):

```python
def _canonical_actor_order(
    members: dict[str, list[dict]],           # role group -> comp entries (insertion order)
    samples_by_actor: dict[int, list[tuple[float, float, float]]],
    hits_taken: dict[int, int],
    center: tuple[float, float],
) -> list[int]:
    """Actor ids in MT OT H1 H2 M1 M2 R1 R2 order (overflow appended within group)."""
    def mean_angle(actor_id: int) -> float:
        pts = samples_by_actor.get(actor_id) or []
        if not pts:
            return math.inf  # sampleless actors sort last, deterministically
        mx = sum(p[1] for p in pts) / len(pts) - center[0]
        mz = sum(p[2] for p in pts) / len(pts) - center[1]
        return math.atan2(mx, -mz)  # clockwise from north

    tanks = sorted(
        (m["id"] for m in members.get("Tank", [])),
        key=lambda a: (-hits_taken.get(a, 0), a),
    )
    ordered = list(tanks)
    for group in ("Healer", "Melee", "Ranged"):
        ordered.extend(sorted((m["id"] for m in members.get(group, [])), key=mean_angle))
    return ordered
```

    where the `"Ranged"` bucket lists phys-ranged comp entries first, then casters (matching `segments._ROLE_GROUP`'s merge), and `center` = `reference.arena["center"]` when available, else the mean over all player samples. Comp entries are then emitted in this order with `slot = index`.
  - Schema: `meta.properties` gains `"group": {"type": "string"}` (NOT added to `required`).

- [ ] **Step 1: Write the failing tests** (extend the existing `fight()`/`reference()` builders in `test_fflogs_norm.py` — give actor events resources; worked numbers):

```python
def test_tracks_decoded_from_resources():
    # player cast at t=5s with sourceResources {x: 10300, y: 9400}
    # -> track sample pos [103.0, 0.0, 94.0], heading 0.0, stateId from anchoring
def test_zero_zero_resource_rejected():
    # sourceResources {x: 0, y: 0} -> no sample emitted for that event
def test_boss_track_from_enemy_cast_resources():
    # enemy cast sourceResources -> one non-player track (player=False, oid=0)
def test_deaths_mapped_with_state():
    # deaths row targetID=2 at t inside anchored state 32 ->
    # {"id": 2, "stateId": 32, "pos": [0,0,0], ...}
def test_mt_is_tank_with_more_hits_taken():
    # two Warriors; actor 1 takes 30 damage_taken rows, actor 2 takes 4
    # -> comp slot 0 (MT) is actor 1 even when actor 2 appears first in actors[]
def test_pairs_ordered_by_angle():
    # two Sages, samples clustered west vs east of center -> deterministic H1/H2
    # by atan2(dx, -dz) ascending, regardless of actors[] order
def test_arena_and_group_propagated(tmp_path):
    # reference built from pull with meta.arena -> normalized meta["arena"] == it;
    # group="statics-a" -> meta["group"] == "statics-a"; result passes load_pull
def test_old_fixture_without_resources_still_normalizes():
    # events without resources / missing "deaths" key -> tracks [], deaths [],
    # schema-valid (regression guard for rankings-mode mitplan prior)
def test_reference_arena_from_own_pull():  # in test_anchor.py
    # build_reference picks the first non-null meta["arena"]; None when absent
```

- [ ] **Step 2: Run to verify they fail**: `uv run pytest tests/test_fflogs_norm.py tests/test_anchor.py -q` → new tests FAIL.
- [ ] **Step 3: Implement** in `fflogs_norm.py` (decoder + per-actor sample building from `player_casts` sourceResources by `sourceID` and `damage_taken` targetResources by `targetID`; boss samples from `enemy_casts` sourceResources by `sourceID`; deaths mapping reading `abilityGameID`/`killingAbilityGameID`, absent → None; canonical ordering; meta additions), `anchor.py` (field + build), schema (group property). Use `fight.get("deaths", [])` and `ev.get("sourceResources")` throughout — old blobs must keep working.
- [ ] **Step 4: Run gates** → all pass (existing norm tests must pass unchanged — the comp reorder must not break `test_normalize_produces_schema_valid_pull`; if a test asserted actors[]-order slots, fix the TEST expectation and say so in the commit body).
- [ ] **Step 5: Commit**:

```bash
git add pullplanner/ingest/fflogs_norm.py pullplanner/mitigation/anchor.py \
        pullplanner/schema/pull.schema.json tests/test_fflogs_norm.py tests/test_anchor.py
git commit -m "feat: build position tracks and stable role slots from fflogs"
```

---

### Task 3: Segments — staleness guard for sparse tracks

**Files:**
- Modify: `Tools/pullplanner/pullplanner/movement/segments.py`
- Test: `Tools/pullplanner/tests/test_move_segments.py` (extend)

**Interfaces:**
- Consumes: pull dicts (any source) — no fflogs-specific knowledge in this module.
- Produces (Task 4 relies on this): `successful_samples(pulls: list[dict], max_staleness: float | None = None)` — same returns; when `max_staleness` is not None, a candidate sample is DROPPED if its state has a timeline entry and `entry["exit"] - sample["t"] > max_staleness` (states absent from the timeline are exempt — no exit to judge against). `None` (default) = today's behavior, bit-for-bit.

- [ ] **Step 1: Write the failing tests** (reuse the file's existing synthetic-pull builders):

```python
def test_stale_sample_dropped_with_guard():
    # timeline state 32 exit=30.0; only track sample in state 32 at t=20.0
    # -> present with max_staleness=None, absent with max_staleness=4.0
def test_fresh_sample_kept_with_guard():
    # sample at t=27.5, exit=30.0 -> kept with max_staleness=4.0
def test_state_missing_from_timeline_exempt_from_guard():
    # samples tagged a stateId with no timeline entry -> kept either way
```

- [ ] **Step 2: Run to verify they fail**: `uv run pytest tests/test_move_segments.py -q` → FAIL (unexpected keyword / wrong results).
- [ ] **Step 3: Implement**: thread a per-pull `{stateId: exit}` map from `pull["timeline"]` into the sampling loop; apply the guard after `_last_sample_in_state`. Keep the existing stateId-0 tail cutoff untouched.
- [ ] **Step 4: Run gates** → all pass, existing segment tests untouched.
- [ ] **Step 5: Commit**:

```bash
git add pullplanner/movement/segments.py tests/test_move_segments.py
git commit -m "feat: add staleness guard for sparse position tracks"
```

---

### Task 4: CLI — report-mode ingest + `moveplan --fflogs-group`

**Files:**
- Modify: `Tools/pullplanner/pullplanner/cli.py`
- Test: `Tools/pullplanner/tests/test_fflogs_cli.py` (extend), `tests/test_moveplan_cli.py` (extend)

**Interfaces:**
- Consumes: `fetch_report_fights` (Task 1), `normalize_fight(..., group=...)` (Task 2), `successful_samples(..., max_staleness=...)` (Task 3).
- Produces (user-facing):
  - `pullplanner fflogs ... [--report CODE]... [--group LABEL]` — `--report` (repeatable) switches from rankings to report-mode: for each code, `fetch_report_fights(client, code, args.encounter_id, cache_dir)`. Group label per fight = `args.group or fight["code"]`, passed to `normalize_fight` in BOTH modes (rankings-mode pulls get their report code — each ranked report ≈ one group).
  - `pullplanner moveplan ... [--fflogs-group LABEL]` — selects the learning source (selection code is the contract):

```python
if args.fflogs_group is not None:
    source_pulls = [
        p for p in pulls
        if p["meta"]["source"] == "fflogs"
        and p["meta"].get("group") == args.fflogs_group
        and p["tracks"]
    ]
    staleness: float | None = 4.0
    if not source_pulls:
        print(
            f"no fflogs pulls with tracks for group '{args.fflogs_group}' "
            f"in '{module}' (re-ingest with --report after the tracks upgrade?)",
            file=sys.stderr,
        )
        return 1
else:
    source_pulls = [p for p in pulls if p["meta"]["source"] != "fflogs"]
    staleness = None
    if not source_pulls:
        print(f"no own-source pulls to build a movement plan for '{module}'", file=sys.stderr)
        return 1
```

    then the existing 8-man comp filter and `build_waypoints(successful_samples(standard_pulls, max_staleness=staleness))`; exit codes unchanged (1 no input, 2 nothing emitted).
- [ ] **Step 1: Write the failing tests** (reuse `wire_fflogs`/`ingest_bmr_reference` fixtures in `test_fflogs_cli.py` and the fake-ingest fixtures in `test_moveplan_cli.py`):

```python
def test_fflogs_report_mode_ingests_and_tags_group():
    # monkeypatch fetch_report_fights -> two kill fights; run
    # ["fflogs", ..., "--report", "AAA", "--group", "statics-a"]
    # -> both pull JSONs have meta["group"] == "statics-a"
def test_fflogs_rankings_mode_defaults_group_to_report_code():
    # existing rankings path -> meta["group"] == fight code
def test_moveplan_fflogs_group_selects_only_that_group():
    # store: own pulls + fflogs pulls tracks-tagged group A and group B (tracks
    # positioned to cluster differently); --fflogs-group A output contains A's
    # waypoint offsets, not B's, and pullsUsed == count(A)
def test_moveplan_fflogs_group_missing_is_exit_1():
    # --fflogs-group nosuch -> exit 1, message names the group
def test_moveplan_default_still_own_pulls_only():
    # no flag, store has fflogs pulls with tracks -> fflogs ignored (regression)
def test_moveplan_fflogs_applies_staleness():
    # fflogs pull whose only state-32 sample is 20s before state exit
    # -> that (state, role) produces no waypoint under --fflogs-group
```

- [ ] **Step 2: Run to verify they fail**: `uv run pytest tests/test_fflogs_cli.py tests/test_moveplan_cli.py -q` → FAIL.
- [ ] **Step 3: Implement**: `ff.add_argument("--report", action="append", default=None)`, `ff.add_argument("--group", default=None)`; branch `_run_fflogs` on `args.report` (report-mode skips `fetch_top_fights`; everything from `normalize_fight` on is shared); `moveplan.add_argument("--fflogs-group", default=None)`; selection block above in `_run_moveplan`.
- [ ] **Step 4: Run gates** → all pass.
- [ ] **Step 5: Commit**:

```bash
git add pullplanner/cli.py tests/test_fflogs_cli.py tests/test_moveplan_cli.py
git commit -m "feat: learn moveplans from one fflogs group's clears"
```

---

### Task 5: Docs + real-data run (USER-GATED)

**Files:**
- Modify: `Tools/pullplanner/README.md`

- [ ] **Step 1: Document the workflow** in the README's movement section — the one-group rule verbatim ("one `--fflogs-group` = one strat; never pool groups — compare by generating one moveplan per group and reading the markdown reports side by side"), the ingest/moveplan command pair below, the FFLogs caveats (sparse tracks + 4s staleness guard; no waymarks → ArenaCenter/BossFixed/Absolute frames only; cross-group H1/H2-convention differences are WHY pooling is banned), and that a group's ideal input is several kill pulls from the same static's reports:

```bash
# find the encounter id (helper from the prior-art tool):
python3 ../fflogs_positions/fetch_positions.py --list-encounters --search <fight name>
# ingest one group's clears (repeat --report for the static's other reports):
uv run pullplanner fflogs --data-dir out --module DMU --encounter-id <ID> \
    --report <CODE1> --report <CODE2> --group statics-a
# cluster that group's positioning into a moveplan:
uv run pullplanner moveplan --data-dir out --module DMU --fflogs-group statics-a \
    --out out/dmu-moveplan-statics-a.md --json-out out/dmu-moveplan-statics-a.json
# import in-game (unchanged): /bmr moveplan <abs path to the json>
```

- [ ] **Step 2: Commit**:

```bash
git add README.md
git commit -m "docs: document fflogs group movement learning"
```

- [ ] **Step 3 (USER-GATED — needs FFLogs creds, the DMU encounter id, and the user's chosen report codes): real-data run** of exactly the README command pair against one group's DMU clears; paste into the task report: ingested/skipped counts, waypoint counts per confidence bucket, the dropped-section head of the markdown report. Sparse output on early states (downtime mechanics have no combat events → no samples) is expected and informative, not a failure. STOP and ask the user for the group before running.

---

## Self-Review Notes (already applied)

- Scope: no C# task on purpose — `moveplan-1` JSON, `/bmr moveplan`, frame election, and multimodal gating are source-agnostic and land unchanged; verified against `emit/moveplan.py`, `frames.candidate_frames` (all-or-nothing anchors ⇒ Waymark frame self-excludes for fflogs pulls), and the phase-3 import contract.
- Deaths matter even for kills: `successful_samples` excludes death states; without Task 1's deaths fetch, a clear with one mid-fight death would contribute corpse-adjacent positioning as "successful".
- Arena center rides on `ReferenceAnchors` (own replays know the zone's arena; the log group's own waymarks are unknowable) — enabling the most transferable available frame for fflogs data.
- Deliberate v1 simplifications: heading 0.0 (facing frame excluded by phase-3 design); MT-by-hits-taken and angle-ordering are heuristics (the fflogs_positions README's "cross-log slot identity is inherently fuzzy" caveat — within ONE group they are stable, another reason for the one-group rule); no interpolation between sparse samples (the staleness guard drops what interpolation would have to guess); rankings-mode group defaults to report code rather than clustering rankings into strats.
- Type consistency: `_resource_pos` tuple → track `pos` vec3 `[x, 0.0, z]` (schema `vec3`); `normalize_fight(..., group=...)` keyword matches Task 4's call; `successful_samples(..., max_staleness=...)` keyword matches Task 4's call; `ReferenceAnchors.arena` default None keeps `build_reference`'s existing callers/tests valid.
- Old-data tolerance: `.get("deaths", [])`/`.get("sourceResources")` in normalize + the `_v2` cache rename mean stale cache blobs are never half-read; `meta.group` optional in schema so pre-3b pulls (and bmr pulls) stay valid.
