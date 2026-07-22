# Pullplanner Phase 2a — Mitigation Solver Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Turn the pull store's damage events into a solved cooldown assignment: `pullplanner mitplan --module DMU` emits a per-mechanic mitigation plan (markdown + JSON) that covers every observed hit to a survivability threshold, using CP-SAT over a hand-maintained mitigation action table.

**Architecture:** Three pure stages over existing `pull.json` data: (1) `profile.py` aggregates damage events across pulls into mechanic instances with estimated unmitigated damage (reversing the observed status-mitigation product); (2) `solver.py` formulates cover-the-hits as a CP-SAT problem in log-basis-point space (products become integer sums); (3) `emit/mitplan.py` renders assignments or an explicit infeasibility report. Data tables (`actions.yaml`) are user-editable; `--audit` lists observed-but-untabled mitigation casts so the table grows from the user's own replays. FFLogs ingestion and plugin-format plan emission are phase 2b — NOT in this plan.

**Tech Stack:** Python 3.13/uv in `Tools/pullplanner`; new deps `ortools` (CP-SAT) + `pyyaml`, pinned `==`; pytest/ruff/ty as configured.

**Spec:** `docs/superpowers/specs/2026-07-19-pullplanner-design.md` §Mitigation solver (this plan implements the damage-profile, static-table, and solve steps; the FFLogs prior is 2b).

## Global Constraints

- All work on branch `feat/pullplanner-mitsolver` (created in Task 1) — main checkout carries unrelated user WIP in `BossMod/**`; this plan touches ONLY `Tools/pullplanner/**` and the plan doc, so no worktree is required, but NEVER stage anything outside `Tools/pullplanner/`.
- Python: 3.13, uv; run everything via `uv run` from `Tools/pullplanner`. Zero warnings: `uv run pytest -q`, `uv run ruff check .`, `uv run ruff format --check .`, `uv run ty check` all clean before every commit.
- New runtime deps limited to `ortools` and `pyyaml`, pinned `==` to the versions `uv add` resolves.
- Damage model (from spec): coverage model, calibrated from logs. Unmitigated per target = `taken / Π(1 - mit_s)` over active statuses found in the table. Survivability: post-mit damage ≤ `threshold × maxHp`, threshold configurable, default **0.80**.
- Solver math: log basis points. `bp(x) = round(-10000 * ln(1 - x))`; per-event requirement `req_bp = max(0, round(10000 * ln(unmit / (threshold * maxHp))))`; assignment constraint `Σ assigned bp ≥ req_bp`. Shields fold in as `bp_equiv = round(-10000 * ln(max(0.05, 1 - absorb/unmit)))`, `absorb = shieldPotency × shield_hp_per_potency` (config, default **60.0** HP/potency, marked calibratable).
- Conservative single `mit` value per action (the lower of phys/mag where they differ, e.g. Feint 0.05) — damage type is not in pull.json v1.
- All times float seconds from pull start (as in pull.json). Mechanic identity: `(stateId, aid, occurrence)` where occurrence is the 0-based ordinal of that (stateId, aid) group within a pull.
- Immutability: stages never mutate input pull dicts; outputs are new frozen dataclasses/dicts.
- Commits: conventional (`feat:`/`fix:`/`test:`), ≤72-char subject, no attribution footer; stage only files each task names.
- The mitigation tables are DATA, not code truth: tests validate schema/consistency, never specific percentages. Real values get verified by the user via `--audit` + in-game knowledge.

---

### Task 1: Dependencies + mitigation tables module

**Files:**
- Modify: `Tools/pullplanner/pyproject.toml` (via `uv add`, then pin)
- Create: `Tools/pullplanner/pullplanner/mitigation/__init__.py` (empty)
- Create: `Tools/pullplanner/pullplanner/mitigation/actions.yaml`
- Create: `Tools/pullplanner/pullplanner/mitigation/tables.py`
- Test: `Tools/pullplanner/tests/test_mit_tables.py`

**Interfaces:**
- Produces (used by Tasks 2–5):
  - `MitAction` frozen dataclass: `aid: int, name: str, job: str, scope: str` ("party"|"self"|"target"), `mit: float` (0..1), `shield_potency: int, duration: float, cooldown: float, status_id: int`
  - `MitTables` frozen dataclass: `actions: tuple[MitAction, ...]`; properties `by_aid: dict[int, MitAction]`, `by_status: dict[int, MitAction]` (cached via `functools.cached_property` is fine on a frozen dataclass with `eq=False`? No — use plain methods `action_for_aid(aid) -> MitAction | None`, `action_for_status(sid) -> MitAction | None` backed by dicts built in `load_tables`)
  - `load_tables(path: Path | None = None) -> MitTables` — default path = packaged `actions.yaml`; raises `TableValidationError` (ValueError subclass) with row context on malformed entries.

- [ ] **Step 1: Branch + add dependencies**

```bash
cd /Volumes/Data/Git/BossmodReborn
git checkout -b feat/pullplanner-mitsolver
cd Tools/pullplanner
uv add ortools pyyaml
```
Then edit `pyproject.toml`: pin both new deps to the exact resolved versions (`uv tree -d 0` shows them), keeping the existing `==` style. Commit nothing yet.

- [ ] **Step 2: Write the failing tests**

Create `Tools/pullplanner/tests/test_mit_tables.py`:

```python
from pathlib import Path

import pytest

from pullplanner.mitigation.tables import MitAction, TableValidationError, load_tables


def test_default_table_loads_and_indexes():
    tables = load_tables()
    reprisal = tables.action_for_aid(7535)
    assert reprisal is not None
    assert reprisal.name == "Reprisal"
    assert reprisal.scope == "party"
    assert 0.0 < reprisal.mit < 1.0
    assert tables.action_for_status(1193) is reprisal
    assert tables.action_for_aid(999999999) is None


def test_all_entries_have_positive_cooldown_and_valid_scope():
    tables = load_tables()
    assert len(tables.actions) >= 8
    for a in tables.actions:
        assert a.cooldown > 0, a.name
        assert a.duration > 0, a.name
        assert a.scope in ("party", "self", "target"), a.name
        assert 0.0 <= a.mit < 1.0, a.name
        assert a.shield_potency >= 0, a.name
        assert a.mit > 0 or a.shield_potency > 0, a.name  # entry must do something


def test_malformed_table_raises_with_context(tmp_path: Path):
    bad = tmp_path / "bad.yaml"
    bad.write_text("actions:\n  - aid: 1\n    name: NoJob\n")
    with pytest.raises(TableValidationError, match="NoJob"):
        load_tables(bad)


def test_duplicate_aid_rejected(tmp_path: Path):
    row = (
        "  - {aid: 7535, name: A, job: ALL, scope: party, mit: 0.1,"
        " shield_potency: 0, duration: 10, cooldown: 60, status_id: 1193}\n"
    )
    dup = tmp_path / "dup.yaml"
    dup.write_text("actions:\n" + row + row)
    with pytest.raises(TableValidationError, match="duplicate"):
        load_tables(dup)
```

- [ ] **Step 3: Run tests to verify they fail**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mit_tables.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.mitigation.tables`.

- [ ] **Step 4: Write the starter actions.yaml**

Create `Tools/pullplanner/pullplanner/mitigation/actions.yaml`. Core entries below have action/status IDs verified against this repo's `BossMod/ActionQueue/ClassShared.cs` (Reprisal 7535/1193, Feint 7549/1195, Addle .../1203, Rampart 7531) or per-job enum files. Percentages are DATA the user maintains — starter values are the widely-known 7.x ones with a conservative single `mit`. `job: ALL_TANKS` etc. expand in Task 3.

```yaml
# Mitigation action table — hand-maintained DATA, not code truth.
# mit is a fraction (0.10 = 10%); for split phys/mag values use the LOWER (conservative).
# Grow this table from your own replays: `uv run pullplanner mitplan --module X --audit`
# lists observed party mitigation casts that are missing here.
actions:
  # role-shared
  - {aid: 7535, name: Reprisal, job: ALL_TANKS, scope: party, mit: 0.10, shield_potency: 0, duration: 15, cooldown: 60, status_id: 1193}
  - {aid: 7549, name: Feint, job: ALL_MELEE, scope: party, mit: 0.05, shield_potency: 0, duration: 15, cooldown: 90, status_id: 1195}
  - {aid: 7560, name: Addle, job: ALL_CASTERS, scope: party, mit: 0.05, shield_potency: 0, duration: 15, cooldown: 90, status_id: 1203}
  - {aid: 7531, name: Rampart, job: ALL_TANKS, scope: self, mit: 0.20, shield_potency: 0, duration: 20, cooldown: 90, status_id: 1191}
  # tank party mits
  - {aid: 3540, name: DivineVeil, job: PLD, scope: party, mit: 0.0, shield_potency: 400, duration: 30, cooldown: 90, status_id: 727}
  - {aid: 7388, name: ShakeItOff, job: WAR, scope: party, mit: 0.0, shield_potency: 500, duration: 30, cooldown: 90, status_id: 1457}
  - {aid: 16471, name: DarkMissionary, job: DRK, scope: party, mit: 0.10, shield_potency: 0, duration: 15, cooldown: 90, status_id: 1894}
  - {aid: 16160, name: HeartOfLight, job: GNB, scope: party, mit: 0.10, shield_potency: 0, duration: 15, cooldown: 90, status_id: 1839}
  # healer party mits
  - {aid: 16536, name: Temperance, job: WHM, scope: party, mit: 0.10, shield_potency: 0, duration: 20, cooldown: 120, status_id: 1872}
  - {aid: 188, name: SacredSoil, job: SCH, scope: party, mit: 0.10, shield_potency: 100, duration: 15, cooldown: 30, status_id: 299}
  - {aid: 24298, name: Kerachole, job: SGE, scope: party, mit: 0.10, shield_potency: 100, duration: 15, cooldown: 30, status_id: 2618}
  - {aid: 24311, name: Holos, job: SGE, scope: party, mit: 0.10, shield_potency: 300, duration: 20, cooldown: 120, status_id: 3003}
  - {aid: 24305, name: Panhaima, job: SGE, scope: party, mit: 0.0, shield_potency: 200, duration: 15, cooldown: 120, status_id: 2613}
  - {aid: 16552, name: FeyIllumination, job: SCH, scope: party, mit: 0.05, shield_potency: 0, duration: 20, cooldown: 120, status_id: 317}
  # ranged party mits
  - {aid: 16889, name: Tactician, job: MCH, scope: party, mit: 0.10, shield_potency: 0, duration: 15, cooldown: 90, status_id: 1951}
  - {aid: 8892, name: Troubadour, job: BRD, scope: party, mit: 0.10, shield_potency: 0, duration: 15, cooldown: 90, status_id: 1934}
  - {aid: 16012, name: ShieldSamba, job: DNC, scope: party, mit: 0.10, shield_potency: 0, duration: 15, cooldown: 90, status_id: 1826}
  - {aid: 25857, name: MagickBarrier, job: RDM, scope: party, mit: 0.10, shield_potency: 0, duration: 10, cooldown: 120, status_id: 2707}
```

- [ ] **Step 5: Implement tables.py**

Create `Tools/pullplanner/pullplanner/mitigation/tables.py`:

```python
"""Mitigation action table: user-maintained YAML describing each cooldown's effect."""

from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path

import yaml

_DEFAULT_PATH = Path(__file__).parent / "actions.yaml"
_REQUIRED_KEYS = frozenset(
    {"aid", "name", "job", "scope", "mit", "shield_potency", "duration", "cooldown", "status_id"}
)
_SCOPES = frozenset({"party", "self", "target"})


class TableValidationError(ValueError):
    """actions.yaml failed validation."""


@dataclass(frozen=True)
class MitAction:
    aid: int
    name: str
    job: str
    scope: str
    mit: float
    shield_potency: int
    duration: float
    cooldown: float
    status_id: int


@dataclass(frozen=True)
class MitTables:
    actions: tuple[MitAction, ...]
    _by_aid: dict[int, MitAction] = field(repr=False)
    _by_status: dict[int, MitAction] = field(repr=False)

    def action_for_aid(self, aid: int) -> MitAction | None:
        return self._by_aid.get(aid)

    def action_for_status(self, status_id: int) -> MitAction | None:
        return self._by_status.get(status_id)


def load_tables(path: Path | None = None) -> MitTables:
    """Load and validate the mitigation table; raises TableValidationError with row context."""
    src = path or _DEFAULT_PATH
    raw = yaml.safe_load(src.read_text())
    rows = raw.get("actions") if isinstance(raw, dict) else None
    if not isinstance(rows, list) or not rows:
        raise TableValidationError(f"{src.name}: expected a non-empty 'actions' list")

    actions: list[MitAction] = []
    for row in rows:
        label = str(row.get("name", row))
        missing = _REQUIRED_KEYS - row.keys()
        if missing:
            raise TableValidationError(f"{src.name}: entry '{label}' missing {sorted(missing)}")
        action = MitAction(
            aid=int(row["aid"]),
            name=str(row["name"]),
            job=str(row["job"]),
            scope=str(row["scope"]),
            mit=float(row["mit"]),
            shield_potency=int(row["shield_potency"]),
            duration=float(row["duration"]),
            cooldown=float(row["cooldown"]),
            status_id=int(row["status_id"]),
        )
        if action.scope not in _SCOPES:
            raise TableValidationError(f"{src.name}: '{label}' has invalid scope '{action.scope}'")
        if not 0.0 <= action.mit < 1.0:
            raise TableValidationError(f"{src.name}: '{label}' mit out of range: {action.mit}")
        if action.cooldown <= 0 or action.duration <= 0:
            raise TableValidationError(f"{src.name}: '{label}' needs positive duration/cooldown")
        if action.mit == 0.0 and action.shield_potency == 0:
            raise TableValidationError(f"{src.name}: '{label}' mitigates nothing")
        actions.append(action)

    by_aid: dict[int, MitAction] = {}
    by_status: dict[int, MitAction] = {}
    for a in actions:
        if a.aid in by_aid:
            raise TableValidationError(f"{src.name}: duplicate aid {a.aid} ('{a.name}')")
        if a.status_id in by_status:
            raise TableValidationError(f"{src.name}: duplicate status_id {a.status_id} ('{a.name}')")
        by_aid[a.aid] = a
        by_status[a.status_id] = a

    return MitTables(actions=tuple(actions), _by_aid=by_aid, _by_status=by_status)
```

Note: `dataclass(frozen=True)` with dict fields — the dicts are private plumbing set at construction; if `ty` complains about missing defaults ordering, give `_by_aid`/`_by_status` `field(default_factory=dict, repr=False)` and keep construction keyword-only. Adjust mechanically, record in report.

- [ ] **Step 6: Run tests to verify they pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mit_tables.py`
Expected: 4 passed.

- [ ] **Step 7: Lint, typecheck, full suite, commit**

```bash
cd Tools/pullplanner && uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pyproject.toml uv.lock pullplanner/mitigation/__init__.py pullplanner/mitigation/actions.yaml pullplanner/mitigation/tables.py tests/test_mit_tables.py
git commit -m "feat: add mitigation action table with schema validation"
```

---

### Task 2: Damage profile builder

**Files:**
- Create: `Tools/pullplanner/pullplanner/mitigation/profile.py`
- Test: `Tools/pullplanner/tests/test_mit_profile.py`

**Interfaces:**
- Consumes: pull dicts (`schema.load_pull` shape), `MitTables` (Task 1).
- Produces (used by Tasks 3–5):
  - `MechanicEvent` frozen dataclass: `state_id: int, aid: int, occurrence: int, name: str` (state name from timeline, or `f"state {state_id:X}"` — display-only, consumers must not parse it), `kind: str` ("raidwide"|"tankbuster"|"other"), `t: float` (median), `unmit_per_target: float` (median), `max_hp: float` (median), `pulls_seen: int, high_variance: bool` (max/median unmit > 2.0)
  - `build_profile(pulls: list[dict], tables: MitTables) -> list[MechanicEvent]` — sorted by `t`; pure.

Grouping semantics (the heart of it): within one pull, damage events sharing `(stateId, aid)` are ordered by `t`; hits within **1.0s** of the previous hit in the group belong to the same occurrence (multi-target snapshot resolving over ticks), a gap > 1.0s starts occurrence+1. Across pulls, occurrences with the same `(stateId, aid, occurrence)` merge: `t` = median of per-pull first-hit times, `unmit_per_target` = median over ALL per-target unmit values across pulls, `max_hp` = median of target maxHp. Kind: median distinct-target count per pull ≥ 6 → "raidwide"; ≤ 2 AND >50% of observed target ids map to comp entries with `role == "Tank"` → "tankbuster"; else "other". Unmit per target = `taken / Π(1 - a.mit)` over statuses whose id resolves via `tables.action_for_status` (statuses not in the table contribute nothing — that is the calibration loop, not an error).

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_mit_profile.py`:

```python
import json
from pathlib import Path

from pullplanner.mitigation.profile import build_profile
from pullplanner.mitigation.tables import load_tables

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def load_fixture() -> dict:
    return json.loads(FIXTURE.read_text())


def target(tid: int, taken: int, statuses: list[dict], role_hp: int = 168000) -> dict:
    return {
        "id": tid, "pos": [100.0, 0.0, 96.0], "heading": 0.0,
        "taken": taken, "absorbed": 0, "curHp": role_hp, "maxHp": role_hp, "shield": 0,
        "statuses": statuses,
    }


def event(t: float, state: int, aid: int, targets: list[dict]) -> dict:
    return {
        "t": t, "stateId": state, "aid": aid, "sourceId": 1,
        "sourcePos": [100.0, 0.0, 100.0], "sourceHeading": 0.0, "targets": targets,
    }


def synthetic_pull(events: list[dict]) -> dict:
    pull = load_fixture()
    return {**pull, "damageEvents": events}


def eight_targets(taken: int) -> list[dict]:
    return [target(100 + i, taken, []) for i in range(8)]


def comp_with_eight(pull: dict) -> dict:
    comp = [
        {"id": 100 + i, "name": f"P{i}", "class": "WAR" if i < 2 else "SCH",
         "role": "Tank" if i < 2 else "Healer", "level": 100, "slot": i}
        for i in range(8)
    ]
    return {**pull, "meta": {**pull["meta"], "comp": comp}}


def test_raidwide_classified_and_unmit_reversed():
    reprisal = [{"id": 1193, "sourceId": 100, "extra": 0}]
    pull = comp_with_eight(synthetic_pull([
        event(20.0, 32, 40001, [target(100 + i, 90000, reprisal) for i in range(8)]),
    ]))
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40001)
    assert ev.kind == "raidwide"
    assert ev.occurrence == 0
    # 90000 observed under 10% reprisal -> 100000 unmitigated
    assert abs(ev.unmit_per_target - 100000.0) < 1.0


def test_tankbuster_classified_by_role():
    pull = comp_with_eight(synthetic_pull([
        event(30.0, 32, 40002, [target(100, 250000, [])]),
    ]))
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40002)
    assert ev.kind == "tankbuster"


def test_occurrence_split_on_time_gap():
    pull = comp_with_eight(synthetic_pull([
        event(20.0, 32, 40001, eight_targets(50000)),
        event(20.5, 32, 40001, eight_targets(50000)),   # same occurrence (0.5s gap)
        event(45.0, 32, 40001, eight_targets(80000)),   # new occurrence (24.5s gap)
    ]))
    events = build_profile([pull], load_tables())
    occ = sorted((e.occurrence for e in events if e.aid == 40001))
    assert occ == [0, 1]


def test_median_across_pulls_and_variance_flag():
    def pull_with(taken: int) -> dict:
        return comp_with_eight(synthetic_pull([event(20.0, 32, 40001, eight_targets(taken))]))

    events = build_profile([pull_with(100000), pull_with(100000), pull_with(300000)], load_tables())
    ev = next(e for e in events if e.aid == 40001)
    assert ev.pulls_seen == 3
    assert abs(ev.unmit_per_target - 100000.0) < 1.0  # median, not mean
    assert ev.high_variance  # 300000 / 100000 > 2.0


def test_profile_sorted_and_pure():
    pull = comp_with_eight(synthetic_pull([
        event(50.0, 32, 40009, eight_targets(10000)),
        event(20.0, 32, 40001, eight_targets(10000)),
    ]))
    snapshot = json.dumps(pull, sort_keys=True)
    events = build_profile([pull], load_tables())
    assert [e.aid for e in events if e.aid in (40001, 40009)] == [40001, 40009]
    assert json.dumps(pull, sort_keys=True) == snapshot
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mit_profile.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.mitigation.profile`.

- [ ] **Step 3: Implement profile.py**

Create `Tools/pullplanner/pullplanner/mitigation/profile.py`:

```python
"""Aggregate damage events across pulls into per-mechanic damage estimates."""

from __future__ import annotations

from dataclasses import dataclass
from statistics import median

from pullplanner.mitigation.tables import MitTables

_OCCURRENCE_GAP = 1.0
_VARIANCE_RATIO = 2.0


@dataclass(frozen=True)
class MechanicEvent:
    state_id: int
    aid: int
    occurrence: int
    name: str
    kind: str
    t: float
    unmit_per_target: float
    max_hp: float
    pulls_seen: int
    high_variance: bool


def _unmit(target: dict, tables: MitTables) -> float:
    factor = 1.0
    for s in target["statuses"]:
        action = tables.action_for_status(s["id"])
        if action is not None and action.mit > 0.0:
            factor *= 1.0 - action.mit
    return target["taken"] / factor


def _occurrences(pull: dict) -> dict[tuple[int, int, int], list[dict]]:
    """Split one pull's damage events into (stateId, aid, occurrence) -> events."""
    groups: dict[tuple[int, int], list[dict]] = {}
    for ev in sorted(pull["damageEvents"], key=lambda e: e["t"]):
        groups.setdefault((ev["stateId"], ev["aid"]), []).append(ev)

    result: dict[tuple[int, int, int], list[dict]] = {}
    for (state_id, aid), events in groups.items():
        occurrence = 0
        prev_t = None
        for ev in events:
            if prev_t is not None and ev["t"] - prev_t > _OCCURRENCE_GAP:
                occurrence += 1
            prev_t = ev["t"]
            result.setdefault((state_id, aid, occurrence), []).append(ev)
    return result


def _state_names(pulls: list[dict]) -> dict[int, str]:
    names: dict[int, str] = {}
    for pull in pulls:
        for s in pull["timeline"]:
            if s["id"] not in names and (s["name"] or s["comment"]):
                names[s["id"]] = s["name"] or s["comment"]
    return names


def _classify(kind_samples: list[tuple[int, int, int]]) -> str:
    """kind_samples: per-pull (distinct_targets, tank_targets, total_targets)."""
    med_targets = median(s[0] for s in kind_samples)
    if med_targets >= 6:
        return "raidwide"
    tank_hits = sum(s[1] for s in kind_samples)
    total_hits = sum(s[2] for s in kind_samples)
    if med_targets <= 2 and total_hits > 0 and tank_hits / total_hits > 0.5:
        return "tankbuster"
    return "other"


def build_profile(pulls: list[dict], tables: MitTables) -> list[MechanicEvent]:
    """Median-aggregate damage across pulls into mechanic events, sorted by time."""
    names = _state_names(pulls)
    merged: dict[tuple[int, int, int], dict] = {}

    for pull in pulls:
        tank_ids = {c["id"] for c in pull["meta"]["comp"] if c["role"] == "Tank"}
        for key, events in _occurrences(pull).items():
            slot = merged.setdefault(key, {"times": [], "unmits": [], "hps": [], "kinds": []})
            slot["times"].append(min(e["t"] for e in events))
            targets = [t for e in events for t in e["targets"]]
            slot["unmits"].extend(_unmit(t, tables) for t in targets)
            slot["hps"].extend(t["maxHp"] for t in targets)
            distinct = {t["id"] for t in targets}
            slot["kinds"].append(
                (len(distinct), sum(1 for t in targets if t["id"] in tank_ids), len(targets))
            )

    result: list[MechanicEvent] = []
    for (state_id, aid, occurrence), slot in merged.items():
        unmit_med = median(slot["unmits"])
        result.append(
            MechanicEvent(
                state_id=state_id,
                aid=aid,
                occurrence=occurrence,
                name=names.get(state_id, f"state {state_id:X}"),
                kind=_classify(slot["kinds"]),
                t=median(slot["times"]),
                unmit_per_target=unmit_med,
                max_hp=median(slot["hps"]),
                pulls_seen=len(slot["times"]),
                high_variance=unmit_med > 0 and max(slot["unmits"]) / unmit_med > _VARIANCE_RATIO,
            )
        )
    result.sort(key=lambda e: (e.t, e.state_id, e.aid))
    return result
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mit_profile.py`
Expected: 5 passed.

- [ ] **Step 5: Lint, typecheck, full suite, commit**

```bash
cd Tools/pullplanner && uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pullplanner/mitigation/profile.py tests/test_mit_profile.py
git commit -m "feat: build per-mechanic damage profile from pull store"
```

---

### Task 3: CP-SAT cooldown assignment solver

**Files:**
- Create: `Tools/pullplanner/pullplanner/mitigation/solver.py`
- Test: `Tools/pullplanner/tests/test_mit_solver.py`

**Interfaces:**
- Consumes: `MechanicEvent` (Task 2), `MitTables`/`MitAction` (Task 1).
- Produces (used by Tasks 4–5):
  - `ToolInstance` frozen dataclass: `owner_slot: int, owner_name: str, owner_job: str, action: MitAction` — one assignable cooldown owned by one party member.
  - `Assignment` frozen dataclass: `event: MechanicEvent, tools: tuple[ToolInstance, ...], projected_fraction: float` (post-mit damage / (threshold × maxHp); ≤ 1.0 when covered)
  - `Deficit` frozen dataclass: `event: MechanicEvent, missing_fraction: float` (extra multiplicative mitigation still needed, e.g. 0.15 = needs 15% more)
  - `SolveResult` frozen dataclass: `assignments: tuple[Assignment, ...], deficits: tuple[Deficit, ...], feasible: bool`
  - `expand_comp(comp: list[dict], tables: MitTables) -> list[ToolInstance]` — job matching: `a.job == c["class"]`, or `ALL_TANKS`/`ALL_MELEE`/`ALL_CASTERS`/`ALL_RANGED` matched via role+class map, or `ALL`.
  - `solve(events: list[MechanicEvent], tools: list[ToolInstance], threshold: float = 0.8, shield_hp_per_potency: float = 60.0, time_budget_s: float = 10.0) -> SolveResult`

Formulation (log basis points, integer-linear):
- Only events with `kind in ("raidwide", "tankbuster")` and `unmit_per_target > threshold*max_hp` generate cover constraints; other events can still receive tools only via the objective? No — YAGNI: non-required events are excluded from assignment entirely in v1.
- `bp(action, event)`: `mit_bp = round(-10000*ln(1 - a.mit))` plus, if `a.shield_potency > 0`, `shield_bp = round(-10000*ln(max(0.05, 1 - (a.shield_potency*shield_hp_per_potency)/event.unmit_per_target)))`; total per pair.
- Raidwides accept `scope == "party"` tools; tankbusters accept `party` and (`self`/`target` tools owned by a Tank slot).
- Var `x[tool_i, event_j] ∈ {0,1}` for allowed pairs. Cover: `Σ_i x[i,j]*bp(i,j) ≥ req_bp(j)` where `req_bp(j) = round(10000*ln(unmit/(threshold*max_hp)))`.
- Cooldown: for the same ToolInstance and events j1<j2 with `t2 - t1 < action.cooldown`: `x[i,j1] + x[i,j2] ≤ 1`.
- Objective: `maximize Σ_j s_j − 50*Σ x[i,j]` with aux `s_j ≤ Σ x*bp − req_bp`, `0 ≤ s_j ≤ 1500` (reward up to +15% slack per event; the usage cost discourages gratuitous stacking).
- Infeasibility: solve once; if INFEASIBLE, re-solve with per-event relief vars `d_j ≥ 0` added to the cover constraint (`Σ x*bp + d_j ≥ req_bp`) minimizing `Σ d_j` (primary; multiply by 1000) then the same objective — deficits are events with `d_j > 0`, `missing_fraction = 1 - exp(-d_j/10000)`.
- `projected_fraction(j) = exp(ln(unmit/(threshold*hp)) - Σ assigned bp/10000)`.

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_mit_solver.py`:

```python
from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.solver import Deficit, ToolInstance, expand_comp, solve
from pullplanner.mitigation.tables import MitAction, load_tables


def action(name: str, mit: float, cooldown: float, scope: str = "party", job: str = "ALL") -> MitAction:
    return MitAction(
        aid=hash(name) % 100000, name=name, job=job, scope=scope, mit=mit,
        shield_potency=0, duration=15, cooldown=cooldown, status_id=hash(name) % 90000,
    )


def tool(name: str, mit: float, cooldown: float, slot: int = 0, scope: str = "party") -> ToolInstance:
    return ToolInstance(owner_slot=slot, owner_name=f"P{slot}", owner_job="WAR",
                        action=action(name, mit, cooldown, scope))


def raidwide(t: float, unmit: float, occurrence: int = 0) -> MechanicEvent:
    return MechanicEvent(state_id=32, aid=40001, occurrence=occurrence, name="RW",
                         kind="raidwide", t=t, unmit_per_target=unmit, max_hp=168000.0,
                         pulls_seen=5, high_variance=False)


def test_single_raidwide_gets_covered():
    # unmit 160k vs threshold 0.8*168k=134.4k -> needs ~16% mitigation
    events = [raidwide(20.0, 160000.0)]
    tools = [tool("Big", 0.20, 120.0)]
    result = solve(events, tools)
    assert result.feasible
    (a,) = result.assignments
    assert [t.action.name for t in a.tools] == ["Big"]
    assert a.projected_fraction <= 1.0


def test_cooldown_forces_second_tool():
    # two heavy hits 30s apart; Big has 120s cd -> second hit needs the pair of smalls
    events = [raidwide(20.0, 160000.0), raidwide(50.0, 160000.0, occurrence=1)]
    tools = [tool("Big", 0.20, 120.0), tool("SmallA", 0.10, 60.0, slot=1), tool("SmallB", 0.10, 60.0, slot=2)]
    result = solve(events, tools)
    assert result.feasible
    by_t = {a.event.t: {t.action.name for t in a.tools} for a in result.assignments}
    assert len(by_t[20.0] & by_t[50.0]) == 0 or all(
        t not in by_t[50.0] for t in by_t[20.0] if t == "Big"
    )
    # every tool respects its own cooldown
    assert not ({"Big"} <= by_t[20.0] and {"Big"} <= by_t[50.0])


def test_survivable_event_needs_no_tools():
    events = [raidwide(20.0, 100000.0)]  # under 134.4k threshold
    result = solve(events, [tool("Big", 0.20, 120.0)])
    assert result.feasible
    assert result.assignments[0].tools == ()


def test_infeasible_reports_deficit():
    events = [raidwide(20.0, 400000.0)]  # needs ~66% mitigation
    tools = [tool("Small", 0.10, 60.0)]
    result = solve(events, tools)
    assert not result.feasible
    (d,) = result.deficits
    assert isinstance(d, Deficit)
    assert 0.4 < d.missing_fraction < 0.7


def test_tankbuster_accepts_tank_personal():
    tb = MechanicEvent(state_id=5, aid=40002, occurrence=0, name="TB", kind="tankbuster",
                       t=15.0, unmit_per_target=230000.0, max_hp=220000.0,
                       # (amended: 300000 was infeasible with the given tools — 5333bp
                       # required vs 3285bp available)
                       pulls_seen=5, high_variance=False)
    personal = ToolInstance(owner_slot=0, owner_name="MT", owner_job="WAR",
                            action=action("Rampart", 0.20, 90.0, scope="self", job="ALL_TANKS"))
    party = tool("Reprisal", 0.10, 60.0, slot=1)
    result = solve([tb], [personal, party])
    assert result.feasible
    names = {t.action.name for t in result.assignments[0].tools}
    assert "Rampart" in names


def test_expand_comp_matches_jobs_and_roles():
    comp = [
        {"id": 1, "name": "MT", "class": "WAR", "role": "Tank", "level": 100, "slot": 0},
        {"id": 2, "name": "H1", "class": "SGE", "role": "Healer", "level": 100, "slot": 1},
        {"id": 3, "name": "R1", "class": "MCH", "role": "Ranged", "level": 100, "slot": 2},
    ]
    tools = expand_comp(comp, load_tables())
    names = {(t.owner_job, t.action.name) for t in tools}
    assert ("WAR", "Reprisal") in names          # ALL_TANKS
    assert ("WAR", "ShakeItOff") in names        # exact job
    assert ("SGE", "Kerachole") in names
    assert ("MCH", "Tactician") in names
    assert ("MCH", "Reprisal") not in names      # role fencing
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mit_solver.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.mitigation.solver`.

- [ ] **Step 3: Implement solver.py**

Create `Tools/pullplanner/pullplanner/mitigation/solver.py`:

```python
"""CP-SAT cooldown assignment: cover every dangerous hit to a survivability threshold."""

from __future__ import annotations

import math
from dataclasses import dataclass

from ortools.sat.python import cp_model

from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.tables import MitAction, MitTables

_SLACK_CAP_BP = 1500
_USE_COST = 50
_SHIELD_FLOOR = 0.05

_ROLE_GROUPS: dict[str, tuple[str, ...]] = {
    "ALL_TANKS": ("PLD", "WAR", "DRK", "GNB"),
    "ALL_MELEE": ("MNK", "DRG", "NIN", "SAM", "RPR", "VPR"),
    "ALL_CASTERS": ("BLM", "SMN", "RDM", "PCT"),
    "ALL_RANGED": ("BRD", "MCH", "DNC"),
}


@dataclass(frozen=True)
class ToolInstance:
    owner_slot: int
    owner_name: str
    owner_job: str
    action: MitAction


@dataclass(frozen=True)
class Assignment:
    event: MechanicEvent
    tools: tuple[ToolInstance, ...]
    projected_fraction: float


@dataclass(frozen=True)
class Deficit:
    event: MechanicEvent
    missing_fraction: float


@dataclass(frozen=True)
class SolveResult:
    assignments: tuple[Assignment, ...]
    deficits: tuple[Deficit, ...]
    feasible: bool


def expand_comp(comp: list[dict], tables: MitTables) -> list[ToolInstance]:
    """One ToolInstance per (party member, matching table action)."""
    result: list[ToolInstance] = []
    for member in comp:
        for a in tables.actions:
            group = _ROLE_GROUPS.get(a.job)
            matches = (
                a.job == member["class"]
                or a.job == "ALL"
                or (group is not None and member["class"] in group)
            )
            if matches:
                result.append(
                    ToolInstance(
                        owner_slot=member["slot"], owner_name=member["name"],
                        owner_job=member["class"], action=a,
                    )
                )
    return result


def _bp(fraction: float) -> int:
    return round(-10000.0 * math.log(1.0 - fraction))


def _pair_bp(tool: ToolInstance, event: MechanicEvent, shield_hp_per_potency: float) -> int:
    total = _bp(tool.action.mit) if tool.action.mit > 0.0 else 0
    if tool.action.shield_potency > 0 and event.unmit_per_target > 0:
        absorb = tool.action.shield_potency * shield_hp_per_potency
        covered = min(1.0 - _SHIELD_FLOOR, absorb / event.unmit_per_target)
        total += _bp(covered)
    return total


def _allowed(tool: ToolInstance, event: MechanicEvent, tank_slots: set[int]) -> bool:
    if event.kind == "raidwide":
        return tool.action.scope == "party"
    if event.kind == "tankbuster":
        return tool.action.scope == "party" or tool.owner_slot in tank_slots
    return False


def _req_bp(event: MechanicEvent, threshold: float) -> int:
    limit = threshold * event.max_hp
    if event.unmit_per_target <= limit or limit <= 0:
        return 0
    return round(10000.0 * math.log(event.unmit_per_target / limit))


def solve(
    events: list[MechanicEvent],
    tools: list[ToolInstance],
    threshold: float = 0.8,
    shield_hp_per_potency: float = 60.0,
    time_budget_s: float = 10.0,
) -> SolveResult:
    """Assign cooldowns to dangerous events; on infeasibility, report per-event deficits."""
    dangerous = [e for e in events if e.kind in ("raidwide", "tankbuster")]
    required = {id(e): _req_bp(e, threshold) for e in dangerous}
    tank_slots = {t.owner_slot for t in tools if t.action.job == "ALL_TANKS" or t.action.scope in ("self", "target")}

    def build(with_relief: bool) -> tuple[cp_model.CpModel, dict, dict]:
        model = cp_model.CpModel()
        x: dict[tuple[int, int], cp_model.IntVar] = {}
        relief: dict[int, cp_model.IntVar] = {}
        for j, e in enumerate(dangerous):
            if required[id(e)] == 0:
                continue
            terms = []
            for i, t in enumerate(tools):
                if not _allowed(t, e, tank_slots):
                    continue
                bp = _pair_bp(t, e, shield_hp_per_potency)
                if bp <= 0:
                    continue
                x[(i, j)] = model.NewBoolVar(f"x_{i}_{j}")
                terms.append(x[(i, j)] * bp)
            cover = sum(terms) if terms else 0
            if with_relief:
                relief[j] = model.NewIntVar(0, 30000, f"d_{j}")
                model.Add(cover + relief[j] >= required[id(e)])
            else:
                model.Add(cover >= required[id(e)])

        for i, t in enumerate(tools):
            uses = [(j, e) for j, e in enumerate(dangerous) if (i, j) in x]
            for a in range(len(uses)):
                for b in range(a + 1, len(uses)):
                    j1, e1 = uses[a]
                    j2, e2 = uses[b]
                    if abs(e2.t - e1.t) < t.action.cooldown:
                        model.Add(x[(i, j1)] + x[(i, j2)] <= 1)

        slack_terms = []
        for j, e in enumerate(dangerous):
            if required[id(e)] == 0:
                continue
            s = model.NewIntVar(0, _SLACK_CAP_BP, f"s_{j}")
            cover = sum(
                x[(i, j)] * _pair_bp(tools[i], e, shield_hp_per_potency)
                for i in range(len(tools)) if (i, j) in x
            )
            base = relief[j] if j in relief else 0
            model.Add(s <= cover + base - required[id(e)])
            slack_terms.append(s)

        use_cost = _USE_COST * sum(x.values()) if x else 0
        if with_relief and relief:
            model.Minimize(1000 * sum(relief.values()) + use_cost - sum(slack_terms))
        else:
            model.Maximize(sum(slack_terms) - use_cost)
        return model, x, relief

    def run(with_relief: bool):
        model, x, relief = build(with_relief)
        solver = cp_model.CpSolver()
        solver.parameters.max_time_in_seconds = time_budget_s
        status = solver.Solve(model)
        return status, solver, x, relief

    status, solver, x, relief = run(with_relief=False)
    feasible = status in (cp_model.OPTIMAL, cp_model.FEASIBLE)
    if not feasible:
        status, solver, x, relief = run(with_relief=True)
        if status not in (cp_model.OPTIMAL, cp_model.FEASIBLE):
            raise RuntimeError(f"CP-SAT could not solve even the relaxed model: status {status}")

    assignments: list[Assignment] = []
    deficits: list[Deficit] = []
    for j, e in enumerate(dangerous):
        chosen = tuple(
            tools[i] for i in range(len(tools)) if (i, j) in x and solver.Value(x[(i, j)]) == 1
        )
        got_bp = sum(_pair_bp(t, e, shield_hp_per_potency) for t in chosen)
        projected = math.exp(required[id(e)] / 10000.0 - got_bp / 10000.0) if required[id(e)] else 0.0
        assignments.append(Assignment(event=e, tools=chosen, projected_fraction=projected))
        if j in relief:
            d = solver.Value(relief[j])
            if d > 0:
                deficits.append(Deficit(event=e, missing_fraction=1.0 - math.exp(-d / 10000.0)))

    return SolveResult(
        assignments=tuple(assignments), deficits=tuple(deficits), feasible=not deficits
    )
```

Note for the implementer: `tank_slots` derivation above is an approximation from tool ownership; if `expand_comp` callers can pass roles, prefer deriving tank slots in the CLI (Task 5) and threading them through — but do NOT change the `solve` signature; instead treat "owns a self/target-scope tool" as the tank marker, which holds for the starter table (only tanks own self-scope entries). Record this assumption in your report.

- [ ] **Step 4: Run tests to verify they pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mit_solver.py`
Expected: 6 passed. (CP-SAT is deterministic for these tiny models; if `test_cooldown_forces_second_tool` is flaky on tool choice, tighten the assertion to the invariant — "Big" not assigned to both — rather than exact sets.)

- [ ] **Step 5: Lint, typecheck, full suite, commit**

```bash
cd Tools/pullplanner && uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pullplanner/mitigation/solver.py tests/test_mit_solver.py
git commit -m "feat: add CP-SAT cooldown assignment solver"
```

---

### Task 4: Mit-plan emission (markdown + JSON)

**Files:**
- Create: `Tools/pullplanner/pullplanner/emit/mitplan.py`
- Test: `Tools/pullplanner/tests/test_mitplan_emit.py`

**Interfaces:**
- Consumes: `SolveResult`/`Assignment`/`Deficit` (Task 3), `MechanicEvent` (Task 2).
- Produces (used by Task 5):
  - `render_markdown(result: SolveResult, module: str, threshold: float, pulls_used: int) -> str`
  - `render_json(result: SolveResult, module: str, threshold: float, pulls_used: int) -> str` — schemaVersion "mitplan-1"; per event: stateId, aid, occurrence, name, t, kind, unmitPerTarget, maxHp, highVariance, tools `[{slot, owner, job, aid, name}]`, projectedFraction; deficits `[{stateId, aid, occurrence, t, missingFraction}]`.
  - Both pure.

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_mitplan_emit.py`:

```python
import json

from pullplanner.emit.mitplan import render_json, render_markdown
from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.solver import Assignment, Deficit, SolveResult, ToolInstance
from pullplanner.mitigation.tables import MitAction


def make_result(feasible: bool = True) -> SolveResult:
    ev = MechanicEvent(state_id=32, aid=40001, occurrence=0, name="VampStomp", kind="raidwide",
                       t=125.4, unmit_per_target=160000.0, max_hp=168000.0,
                       pulls_seen=12, high_variance=True)
    reprisal = MitAction(aid=7535, name="Reprisal", job="ALL_TANKS", scope="party", mit=0.10,
                         shield_potency=0, duration=15, cooldown=60, status_id=1193)
    tool = ToolInstance(owner_slot=0, owner_name="Tank One", owner_job="WAR", action=reprisal)
    a = Assignment(event=ev, tools=(tool,), projected_fraction=0.94)
    deficits = () if feasible else (Deficit(event=ev, missing_fraction=0.15),)
    return SolveResult(assignments=(a,), deficits=deficits, feasible=feasible)


def test_markdown_contains_event_row_and_owner():
    md = render_markdown(make_result(), "DMU", 0.8, pulls_used=12)
    assert "# Mitigation plan" in md
    assert "DMU" in md and "12 pulls" in md
    assert "2:05" in md  # 125.4s formatted m:ss
    assert "VampStomp" in md
    assert "Reprisal (Tank One)" in md
    assert "high variance" in md.lower()


def test_markdown_infeasible_lists_options():
    md = render_markdown(make_result(feasible=False), "DMU", 0.8, pulls_used=12)
    assert "UNSATISFIABLE" in md
    assert "15%" in md  # missing_fraction rendered as percentage
    assert "options" in md.lower()  # pot earlier / accept a death / re-time guidance


def test_json_round_trips_and_carries_identity():
    payload = json.loads(render_json(make_result(), "DMU", 0.8, pulls_used=12))
    assert payload["schemaVersion"] == "mitplan-1"
    assert payload["module"] == "DMU"
    ev = payload["events"][0]
    assert (ev["stateId"], ev["aid"], ev["occurrence"]) == (32, 40001, 0)
    assert ev["tools"][0]["name"] == "Reprisal"
    assert payload["deficits"] == []
```

- [ ] **Step 2: Run to verify failure**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mitplan_emit.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.emit.mitplan`.

- [ ] **Step 3: Implement mitplan.py**

Create `Tools/pullplanner/pullplanner/emit/mitplan.py`:

```python
"""Render a solved mitigation plan as markdown (human review) and JSON (machine consumers)."""

from __future__ import annotations

import json

from pullplanner.mitigation.solver import SolveResult


def _mmss(t: float) -> str:
    m, s = divmod(round(t), 60)
    return f"{m}:{s:02d}"


def render_markdown(result: SolveResult, module: str, threshold: float, pulls_used: int) -> str:
    lines = [
        "# Mitigation plan",
        "",
        f"**Module:** {module}  ",
        f"**Source:** {pulls_used} pulls, survivability threshold {threshold:.0%} of max HP",
        "",
    ]
    if not result.feasible:
        lines += [
            "> **UNSATISFIABLE** — the comp's toolkit cannot cover every hit below.",
            "> Options: use a potion/HP food earlier, accept a planned death, re-time nearby",
            "> cooldowns by hand, or verify the table values for missing tools (`--audit`).",
            "",
        ]
        for d in result.deficits:
            lines.append(
                f"> - `{_mmss(d.event.t)}` {d.event.name} (aid {d.event.aid}): needs "
                f"{d.missing_fraction:.0%} more mitigation"
            )
        lines.append("")

    lines += [
        "| time | mechanic | kind | unmit/target | assigned | projected |",
        "|---|---|---|---|---|---|",
    ]
    for a in result.assignments:
        e = a.event
        tools = ", ".join(f"{t.action.name} ({t.owner_name})" for t in a.tools) or "—"
        variance = " ⚠ high variance" if e.high_variance else ""
        projected = f"{a.projected_fraction:.2f}× limit" if a.tools else "safe unmitigated"
        lines.append(
            f"| {_mmss(e.t)} | {e.name} (aid {e.aid}#{e.occurrence}){variance} | {e.kind} "
            f"| {e.unmit_per_target:,.0f} | {tools} | {projected} |"
        )
    lines.append("")
    return "\n".join(lines)


def render_json(result: SolveResult, module: str, threshold: float, pulls_used: int) -> str:
    payload = {
        "schemaVersion": "mitplan-1",
        "module": module,
        "threshold": threshold,
        "pullsUsed": pulls_used,
        "feasible": result.feasible,
        "events": [
            {
                "stateId": a.event.state_id,
                "aid": a.event.aid,
                "occurrence": a.event.occurrence,
                "name": a.event.name,
                "t": a.event.t,
                "kind": a.event.kind,
                "unmitPerTarget": a.event.unmit_per_target,
                "maxHp": a.event.max_hp,
                "highVariance": a.event.high_variance,
                "tools": [
                    {"slot": t.owner_slot, "owner": t.owner_name, "job": t.owner_job,
                     "aid": t.action.aid, "name": t.action.name}
                    for t in a.tools
                ],
                "projectedFraction": a.projected_fraction,
            }
            for a in result.assignments
        ],
        "deficits": [
            {"stateId": d.event.state_id, "aid": d.event.aid, "occurrence": d.event.occurrence,
             "t": d.event.t, "missingFraction": d.missing_fraction}
            for d in result.deficits
        ],
    }
    return json.dumps(payload, indent=2)
```

- [ ] **Step 4: Run to verify pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mitplan_emit.py`
Expected: 3 passed.

- [ ] **Step 5: Lint, typecheck, full suite, commit**

```bash
cd Tools/pullplanner && uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pullplanner/emit/mitplan.py tests/test_mitplan_emit.py
git commit -m "feat: render mitigation plans as markdown and json"
```

---

### Task 5: `mitplan` CLI subcommand + `--audit` + real-data E2E

**Files:**
- Modify: `Tools/pullplanner/pullplanner/cli.py`
- Modify: `Tools/pullplanner/README.md`
- Test: `Tools/pullplanner/tests/test_mitplan_cli.py`

**Interfaces:**
- Consumes: everything from Tasks 1–4 plus existing `PullStore`, `load_pull`, `damage_report` plumbing.
- Produces: `pullplanner mitplan --data-dir DIR --module SUBSTRING [--threshold 0.8] [--out FILE] [--json-out FILE] [--audit]`.
  - Module resolution identical to `report` (exact via `modules_matching`, ambiguous/none → exit 1).
  - Comp: taken from the LAST ok pull's `meta.comp` (latest ingested — the current roster).
  - `--audit`: instead of solving, list every `player: true` cast aid observed in the pulls (with cast count and owner jobs) that has no `actions.yaml` entry, appears ≥ `pulls/2` times, AND averages ≤ 5 casts per pull (`count / len(pulls) <= 5`); sorted by count desc; exit 0. This is the table-growth loop. (Amended after real-data E2E: cooldown-class actions fire ~1-10×/pull while GCDs fire dozens-to-hundreds×/pull — without the upper bound the list drowns in combo spam.)
  - Default: solve; write markdown to `--out` (default stdout); optional `--json-out`; exit 0 when feasible, 2 when unsatisfiable (distinct from 1 = usage/resolution errors).

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_mitplan_cli.py`:

```python
import json
from pathlib import Path

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def ingest_fixture_pull(tmp_path, monkeypatch, mutate=None) -> Path:
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        pull = json.loads(FIXTURE.read_text())
        pull["meta"]["replayPath"] = str(log)
        if mutate is not None:
            pull = mutate(pull)
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(json.dumps(pull))
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    return data


def big_raidwide(pull: dict) -> dict:
    # 8 targets, needs ~16% mit at threshold 0.8 (160k vs 134.4k) -> Reprisal+Feint class tools
    comp = [
        {"id": 200 + i, "name": f"P{i}", "class": c, "role": r, "level": 100, "slot": i}
        for i, (c, r) in enumerate(
            [("WAR", "Tank"), ("PLD", "Tank"), ("SCH", "Healer"), ("SGE", "Healer"),
             ("MNK", "Melee"), ("VPR", "Melee"), ("MCH", "Ranged"), ("RDM", "Caster")]
        )
    ]
    targets = [
        {"id": 200 + i, "pos": [100.0, 0.0, 96.0], "heading": 0.0, "taken": 160000,
         "absorbed": 0, "curHp": 168000, "maxHp": 168000, "shield": 0, "statuses": []}
        for i in range(8)
    ]
    ev = {"t": 20.0, "stateId": 32, "aid": 40001, "sourceId": 1,
          "sourcePos": [100.0, 0.0, 100.0], "sourceHeading": 0.0, "targets": targets}
    return {**pull, "meta": {**pull["meta"], "comp": comp}, "damageEvents": [ev]}


def test_mitplan_solves_and_writes_markdown(tmp_path, capsys, monkeypatch):
    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=big_raidwide)
    out = tmp_path / "plan.md"
    code = main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(out)])
    assert code == 0
    md = out.read_text()
    assert "# Mitigation plan" in md
    assert "aid 40001" in md


def test_mitplan_json_out(tmp_path, capsys, monkeypatch):
    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=big_raidwide)
    jout = tmp_path / "plan.json"
    assert main(["mitplan", "--data-dir", str(data), "--module", "M09S",
                 "--out", str(tmp_path / "p.md"), "--json-out", str(jout)]) == 0
    payload = json.loads(jout.read_text())
    assert payload["schemaVersion"] == "mitplan-1"
    assert payload["feasible"] is True


def test_mitplan_unsatisfiable_exits_2(tmp_path, capsys, monkeypatch):
    def impossible(pull: dict) -> dict:
        pull = big_raidwide(pull)
        for t in pull["damageEvents"][0]["targets"]:
            t["taken"] = 1000000  # ~87% mitigation required: toolkit cannot reach it
        return pull

    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=impossible)
    code = main(["mitplan", "--data-dir", str(data), "--module", "M09S",
                 "--out", str(tmp_path / "p.md")])
    assert code == 2
    assert "UNSATISFIABLE" in (tmp_path / "p.md").read_text()


def test_mitplan_audit_lists_untabled_casts(tmp_path, capsys, monkeypatch):
    def with_unknown_cast(pull: dict) -> dict:
        pull = big_raidwide(pull)
        casts = [
            {"aid": 99123, "sourceId": 200, "player": True, "start": 10.0, "resolve": 10.0,
             "stateId": 32, "sourcePosStart": [0, 0, 0], "headingStart": 0.0,
             "sourcePosResolve": [0, 0, 0], "headingResolve": 0.0,
             "targetId": None, "targetLoc": None},
            {"aid": 7535, "sourceId": 200, "player": True, "start": 12.0, "resolve": 12.0,
             "stateId": 32, "sourcePosStart": [0, 0, 0], "headingStart": 0.0,
             "sourcePosResolve": [0, 0, 0], "headingResolve": 0.0,
             "targetId": None, "targetLoc": None},
        ]
        return {**pull, "casts": casts}

    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=with_unknown_cast)
    assert main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--audit"]) == 0
    out = capsys.readouterr().out
    assert "99123" in out       # unknown cast listed
    assert "7535" not in out    # Reprisal is already in the table
```

- [ ] **Step 2: Run to verify failure**

Run: `cd Tools/pullplanner && uv run pytest tests/test_mitplan_cli.py`
Expected: FAIL — argparse: `invalid choice: 'mitplan'`.

- [ ] **Step 3: Implement the subcommand**

In `Tools/pullplanner/pullplanner/cli.py`, add imports:

```python
from pullplanner.emit.mitplan import render_json, render_markdown
from pullplanner.mitigation.profile import build_profile
from pullplanner.mitigation.solver import expand_comp, solve
from pullplanner.mitigation.tables import load_tables
```

Add the parser after the `report` parser in `main`:

```python
    mitplan = sub.add_parser("mitplan", help="solve cooldown assignments for a module's hits")
    mitplan.add_argument("--data-dir", type=Path, required=True)
    mitplan.add_argument("--module", required=True)
    mitplan.add_argument("--threshold", type=float, default=0.8)
    mitplan.add_argument("--out", type=Path, default=None, help="markdown output (default stdout)")
    mitplan.add_argument("--json-out", type=Path, default=None)
    mitplan.add_argument("--audit", action="store_true",
                         help="list observed player casts missing from actions.yaml, then exit")
```

Add the handler branch (after the `report` branch, before the final return; reuse the existing module-resolution block by extracting it into a small helper `_resolve_module(store, substring) -> str | None` used by both `report` and `mitplan` — refactor `report` to call it too):

```python
def _resolve_module(store: PullStore, substring: str, data_dir: Path) -> str | None:
    modules = store.modules_matching(substring)
    if not modules:
        print(f"no pulls for module '{substring}' in {data_dir}", file=sys.stderr)
        return None
    if len(modules) > 1:
        print(f"module '{substring}' is ambiguous, matches: {', '.join(modules)}", file=sys.stderr)
        return None
    return modules[0]
```

```python
        if args.command == "mitplan":
            module = _resolve_module(store, args.module, args.data_dir)
            if module is None:
                return 1
            pulls = [load_pull(p) for p in store.pulls_for_module(module)]
            tables = load_tables()

            if args.audit:
                threshold_count = max(1, len(pulls) // 2)
                counts: dict[int, int] = {}
                jobs: dict[int, set[str]] = {}
                for pull in pulls:
                    comp_jobs = {c["id"]: c["class"] for c in pull["meta"]["comp"]}
                    for c in pull["casts"]:
                        if c["player"] and tables.action_for_aid(c["aid"]) is None:
                            counts[c["aid"]] = counts.get(c["aid"], 0) + 1
                            jobs.setdefault(c["aid"], set()).add(comp_jobs.get(c["sourceId"], "?"))
                print("observed player casts missing from actions.yaml (candidates to add):")
                for aid, n in sorted(counts.items(), key=lambda kv: -kv[1]):
                    if n >= threshold_count:
                        print(f"  aid {aid}: {n} casts by {', '.join(sorted(jobs[aid]))}")
                return 0

            events = build_profile(pulls, tables)
            comp = pulls[-1]["meta"]["comp"]
            result = solve(events, expand_comp(comp, tables), threshold=args.threshold)
            md = render_markdown(result, module, args.threshold, pulls_used=len(pulls))
            if args.out is not None:
                args.out.write_text(md)
            else:
                print(md)
            if args.json_out is not None:
                args.json_out.write_text(render_json(result, module, args.threshold, len(pulls)))
            return 0 if result.feasible else 2
```

- [ ] **Step 4: Run to verify pass, then full gates**

```bash
cd Tools/pullplanner && uv run pytest tests/test_mitplan_cli.py
uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
```
Expected: 5 passed, then everything green.

- [ ] **Step 5: Real-data E2E on the DMU pulls**

```bash
cd Tools/pullplanner
uv run pullplanner mitplan --data-dir out --module DMU --audit
uv run pullplanner mitplan --data-dir out --module DMU --out out/dmu-mitplan.md --json-out out/dmu-mitplan.json
```
Expected: audit lists the party's actual mit casts not yet in the starter table (grow the table if obvious entries appear — each addition needs the real aid/status/cooldown from the repo's per-job enum files, verified, and stays in the same commit); the solve emits a plan or an honest UNSATISFIABLE with deficits. Exit 2 is an acceptable E2E outcome (52 wipes of prog data may genuinely exceed the starter toolkit) — what matters is the report being explicit. Paste the first 30 lines of the plan into your task report.

- [ ] **Step 6: Update README + commit**

Add to `Tools/pullplanner/README.md` under the usage block:

```markdown
    uv run pullplanner mitplan --data-dir out --module DMU --out out/mitplan.md
    uv run pullplanner mitplan --data-dir out --module DMU --audit   # grow actions.yaml from your replays
```

and to the bullet list:

```markdown
- `mitplan` solves cooldown coverage per mechanic (CP-SAT; exit 2 = honest "toolkit can't cover
  these hits" with per-hit deficits). `pullplanner/mitigation/actions.yaml` is user-maintained
  data — verify percentages in-game; `--audit` shows observed casts the table lacks.
```

```bash
git add pullplanner/cli.py tests/test_mitplan_cli.py README.md pullplanner/mitigation/actions.yaml
git commit -m "feat: add mitplan CLI with solver, audit mode and E2E"
```
(Include `actions.yaml` only if Step 5 grew it; otherwise drop it from the add.)

---

## Self-Review Notes (already applied)

- Spec coverage (phase-2a slice): damage profile with status-product reversal + median/variance (Task 2 — spec §Mitigation solver items 1); static action table as in-repo YAML (Task 1 — item 2); CP-SAT with survivability threshold, cooldown windows across observed kill time, slack objective (Task 3 — item 3); explicit comp-mismatch infeasibility report with options text (Tasks 3–5 — spec §Error handling "Comp mismatch"). FFLogs prior (item 4) and plugin-format emission are phase 2b by design.
- Deliberate simplifications (documented): single conservative `mit` per action (no phys/mag split — damage type absent from pull.json v1); shields as multiplicative bp equivalents with a calibratable HP-per-potency constant; non-dangerous events receive no tools; comp = latest pull's roster; starter table percentages are user-verifiable data with the `--audit` growth loop, tests never pin percentages.
- Type consistency: `MitAction`/`MitTables` (Task 1) ↔ `profile.py` usage (Task 2) ↔ `ToolInstance`/`solve` (Task 3) ↔ emission fields (Task 4) ↔ CLI wiring (Task 5) cross-checked; `_resolve_module` helper refactor keeps `report` behavior identical (same messages, same exit codes).
- No placeholders: every step carries complete code; the yaml starter values are data (explicitly flagged as user-verified), not placeholders.
