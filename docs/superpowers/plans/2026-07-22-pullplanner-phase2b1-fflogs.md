# Pullplanner Phase 2b-1 — FFLogs Ingestion + Solver Prior Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `pullplanner fflogs --encounter-id N --top K --data-dir out` ingests top-ranked FFLogs kills as schema-valid pulls (state-anchored against your own replays), enriching the damage profile and seeding the mitigation solver with a what-top-groups-actually-do prior.

**Architecture:** Reuse the proven stdlib FFLogs v2 client from `Tools/fflogs_positions` (copied in, provenance-noted). A fight blob (meta + DamageTaken + enemy Casts + friendly Casts) is normalized into the existing `pull.json` shape: `unmitigatedAmount` is used directly (statuses emitted empty so the profile's reversal is the identity), and state anchoring adopts stateIds from a reference profile built from your OWN pulls by matching enemy-cast `(aid, occurrence)` sequences. Anchored FFLogs pulls flow through the SAME store/profile/solver; a new prior term nudges the solver toward assignments top kills actually used. Plugin-side plan import is phase 2b-2 — NOT here.

**Tech Stack:** Python 3.13/uv in `Tools/pullplanner`; stdlib HTTP (no new runtime deps); pytest/ruff/ty as configured.

**Spec:** `docs/superpowers/specs/2026-07-19-pullplanner-design.md` §Mitigation solver item 4 (FFLogs prior) + §The pull.json contract (FFLogs normalizes into the same shape) + §Error handling (FFLogs rate-limit/cache/anchoring-confidence).

## Global Constraints

- Branch `feat/pullplanner-fflogs` (created in Task 1); ONLY `Tools/pullplanner/**` staged, ever (checkout carries unrelated user WIP in `BossMod/**`).
- No new runtime dependencies: the FFLogs client is stdlib-only (urllib/json/base64/time). Tests NEVER hit the network — mock `FFLogsClient.graphql` (the boundary).
- Creds: `FFLOGS_CLIENT_ID`/`FFLOGS_CLIENT_SECRET` from env, falling back to `Tools/pullplanner/.env` (simple KEY=VALUE lines; file is gitignored). Missing creds → clear actionable error naming both sources.
- Raw GraphQL responses cached on disk forever under `{data_dir}/fflogs-cache/` (spec: re-normalization is free, API points are not). Cache files are the fetch layer's output contract.
- Normalized FFLogs pulls are schema-valid `pull.json` (validated via `pullplanner.schema.load_pull` before storing): `meta.source = "fflogs"`, `meta.replayPath = f"fflogs://{code}/{fid}"`, `extractorSha = "fflogs"`, `damageEvents[].targets[].taken` = `unmitigatedAmount` (fallback `amount + absorbed`), `absorbed = 0`, `statuses = []` (reversal identity — the ONLY way unmit enters profile math for this source), positions/heading zeroed, `tracks = []`, `casts` = player casts only (for the prior), `deaths = []`.
- Anchoring: reference = per-`(aid, occurrence)` stateIds from own-pull enemy casts; a fight's anchor confidence = matched reference anchors / total reference anchors; fights below `0.5` confidence are SKIPPED with an explicit stderr line (spec: low-confidence logs are mitigation-only — and mitigation needs anchors, so unanchorable fights are unusable).
- Prior: per `(state_id, aid, occurrence, action_aid)` usage fraction across ingested kills; solver objective bonus `round(200 * fraction)` per matching assignment (small vs. slack cap 1500 and use-cost 50 — a tiebreaker, never overriding coverage).
- Zero warnings (pytest/ruff/format/ty). Immutability: normalizers/anchorers never mutate inputs. Commits conventional ≤72-char subject, no attribution footer.

---

### Task 1: FFLogs client + fetch layer

**Files:**
- Create: `Tools/pullplanner/pullplanner/ingest/fflogs_client.py` (copy of `Tools/fflogs_positions/fflogs_client.py`, header comment: `# Copied from Tools/fflogs_positions/fflogs_client.py (proven stdlib client); keep in sync manually.`)
- Create: `Tools/pullplanner/pullplanner/ingest/fflogs.py`
- Test: `Tools/pullplanner/tests/test_fflogs_fetch.py`

**Interfaces:**
- Consumes: `FFLogsClient(client_id, client_secret, cache_dir, verbose=False)` with `.graphql(query, variables=None) -> dict` and `.wait_for_points()` (from the copied client, unchanged).
- Produces (Tasks 3/5 use):
  - `load_credentials(env_path: Path | None = None) -> tuple[str, str]` — env vars first, then KEY=VALUE lines from `env_path` (default `Path(__file__).parents[2] / ".env"`); raises `FFLogsError` naming both sources when absent.
  - `fetch_top_fights(client: FFLogsClient, encounter_id: int, top: int, cache_dir: Path, metric: str = "speed") -> list[dict]` — top-ranked unique kill fights; each blob (cached as `{cache_dir}/{code}_{fid}.json`): `{code, fight, start, end, kill, duration, actors: [...], enemy_casts: [...], player_casts: [...], damage_taken: [...]}`. Cache hit skips ALL network calls for that fight.

- [ ] **Step 1: Branch + copy the client**

```bash
cd /Volumes/Data/Git/BossmodReborn
git checkout -b feat/pullplanner-fflogs
cp Tools/fflogs_positions/fflogs_client.py Tools/pullplanner/pullplanner/ingest/fflogs_client.py
```
Add the provenance header comment as the first line after the module docstring. Run `uv run ruff check pullplanner/ingest/fflogs_client.py` from `Tools/pullplanner` and fix any style complaints mechanically (the source repo has no ruff config; expect minor import-order/format fixes only — no logic changes).

- [ ] **Step 2: Write the failing tests**

Create `Tools/pullplanner/tests/test_fflogs_fetch.py`:

```python
import json
from pathlib import Path

import pytest

from pullplanner.ingest.fflogs import fetch_top_fights, load_credentials
from pullplanner.ingest.fflogs_client import FFLogsError


class FakeClient:
    def __init__(self, responses: list[dict]):
        self.responses = list(responses)
        self.calls: list[tuple[str, dict | None]] = []

    def graphql(self, query: str, variables: dict | None = None) -> dict:
        self.calls.append((query, variables))
        return self.responses.pop(0)

    def wait_for_points(self) -> None:  # pragma: no cover - no-op in tests
        pass


def rankings_response(entries: list[tuple[str, int]], more: bool = False) -> dict:
    return {"worldData": {"encounter": {"fightRankings": {
        "rankings": [{"report": {"code": c, "fightID": f}, "duration": 300000} for c, f in entries],
        "hasMorePages": more,
    }}}}


def fight_meta_response() -> dict:
    return {"reportData": {"report": {
        "fights": [{"id": 7, "startTime": 1000, "endTime": 301000, "kill": True,
                    "friendlyPlayers": [1, 2]}],
        "masterData": {"actors": [
            {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior", "icon": "Warrior"},
            {"id": 2, "name": "Heal One", "server": "X", "subType": "Sage", "icon": "Sage"},
        ]},
    }}}


def events_response(data: list[dict]) -> dict:
    return {"reportData": {"report": {"events": {"data": data, "nextPageTimestamp": None}}}}


def test_load_credentials_env_first(monkeypatch, tmp_path):
    monkeypatch.setenv("FFLOGS_CLIENT_ID", "id-env")
    monkeypatch.setenv("FFLOGS_CLIENT_SECRET", "sec-env")
    assert load_credentials(tmp_path / "missing.env") == ("id-env", "sec-env")


def test_load_credentials_dotenv_fallback(monkeypatch, tmp_path):
    monkeypatch.delenv("FFLOGS_CLIENT_ID", raising=False)
    monkeypatch.delenv("FFLOGS_CLIENT_SECRET", raising=False)
    env = tmp_path / ".env"
    env.write_text("FFLOGS_CLIENT_ID=id-file\nFFLOGS_CLIENT_SECRET=sec-file\n")
    assert load_credentials(env) == ("id-file", "sec-file")


def test_load_credentials_missing_raises(monkeypatch, tmp_path):
    monkeypatch.delenv("FFLOGS_CLIENT_ID", raising=False)
    monkeypatch.delenv("FFLOGS_CLIENT_SECRET", raising=False)
    with pytest.raises(FFLogsError, match="FFLOGS_CLIENT_ID"):
        load_credentials(tmp_path / "missing.env")


def test_fetch_top_fights_dedups_and_caches(tmp_path):
    client = FakeClient([
        rankings_response([("AAA", 7), ("AAA", 7), ("BBB", 3)]),
        # fight AAA/7: meta + 3 event streams
        fight_meta_response(),
        events_response([{"timestamp": 2000, "abilityGameID": 40001, "sourceID": 9}]),
        events_response([{"timestamp": 2500, "abilityGameID": 7535, "sourceID": 1}]),
        events_response([{"timestamp": 2600, "abilityGameID": 40001, "targetID": 1,
                          "amount": 90000, "absorbed": 5000, "unmitigatedAmount": 120000}]),
        # fight BBB/3
        fight_meta_response(),
        events_response([]),
        events_response([]),
        events_response([]),
    ])
    fights = fetch_top_fights(client, 99, top=2, cache_dir=tmp_path)
    assert [(f["code"], f["fight"]) for f in fights] == [("AAA", 7), ("BBB", 3)]
    assert fights[0]["enemy_casts"][0]["abilityGameID"] == 40001
    assert fights[0]["damage_taken"][0]["unmitigatedAmount"] == 120000
    assert (tmp_path / "AAA_7.json").exists()

    # second run: rankings query only, fights come from cache
    client2 = FakeClient([rankings_response([("AAA", 7), ("BBB", 3)])])
    fights2 = fetch_top_fights(client2, 99, top=2, cache_dir=tmp_path)
    assert len(client2.calls) == 1
    assert fights2[0]["damage_taken"][0]["amount"] == 90000
```

- [ ] **Step 3: Run tests to verify they fail**

Run: `cd Tools/pullplanner && uv run pytest tests/test_fflogs_fetch.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.ingest.fflogs`.

- [ ] **Step 4: Implement fflogs.py**

Create `Tools/pullplanner/pullplanner/ingest/fflogs.py`:

```python
"""Fetch top-ranked FFLogs kill fights with a forever disk cache."""

from __future__ import annotations

import json
import os
from pathlib import Path

from pullplanner.ingest.fflogs_client import FFLogsClient, FFLogsError

_EVENT_PAGE_QUERY = """
query($code: String!, $fid: Int!, $start: Float!, $end: Float!, $dataType: EventDataType!, $hostility: HostilityType) {
  reportData { report(code: $code) {
    events(fightIDs: [$fid], startTime: $start, endTime: $end, dataType: $dataType,
           hostilityType: $hostility, limit: 10000) {
      data nextPageTimestamp
    }
  } }
}
"""

_FIGHT_META_QUERY = """
query($code: String!, $fid: Int!) {
  reportData { report(code: $code) {
    fights(fightIDs: [$fid]) { id startTime endTime kill friendlyPlayers }
    masterData { actors(type: "Player") { id name server subType icon } }
  } }
}
"""


def load_credentials(env_path: Path | None = None) -> tuple[str, str]:
    """FFLogs API creds from env vars, else KEY=VALUE lines in the package .env."""
    cid = os.environ.get("FFLOGS_CLIENT_ID")
    secret = os.environ.get("FFLOGS_CLIENT_SECRET")
    if cid and secret:
        return cid, secret

    path = env_path if env_path is not None else Path(__file__).parents[2] / ".env"
    if path.is_file():
        pairs = {}
        for line in path.read_text().splitlines():
            key, sep, value = line.partition("=")
            if sep:
                pairs[key.strip()] = value.strip()
        cid = cid or pairs.get("FFLOGS_CLIENT_ID")
        secret = secret or pairs.get("FFLOGS_CLIENT_SECRET")
        if cid and secret:
            return cid, secret

    raise FFLogsError(
        "missing FFLogs credentials: set FFLOGS_CLIENT_ID/FFLOGS_CLIENT_SECRET env vars "
        f"or add them to {path}"
    )


def _fetch_events(client: FFLogsClient, code: str, fid: int, start: float, end: float,
                  data_type: str, hostility: str | None = None) -> list[dict]:
    events: list[dict] = []
    cursor: float | None = start
    while cursor is not None and cursor < end:
        data = client.graphql(_EVENT_PAGE_QUERY, {
            "code": code, "fid": fid, "start": cursor, "end": end,
            "dataType": data_type, "hostility": hostility,
        })
        page = data["reportData"]["report"]["events"]
        events.extend(page["data"] or [])
        cursor = page["nextPageTimestamp"]
    return events


def _fetch_fight(client: FFLogsClient, code: str, fid: int, duration: float | None) -> dict:
    meta = client.graphql(_FIGHT_META_QUERY, {"code": code, "fid": fid})["reportData"]["report"]
    fight = meta["fights"][0]
    start, end = fight["startTime"], fight["endTime"]
    return {
        "code": code,
        "fight": fid,
        "start": start,
        "end": end,
        "kill": fight["kill"],
        "duration": duration,
        "actors": meta["masterData"]["actors"],
        "enemy_casts": _fetch_events(client, code, fid, start, end, "Casts", "Enemies"),
        "player_casts": _fetch_events(client, code, fid, start, end, "Casts", "Friendlies"),
        "damage_taken": _fetch_events(client, code, fid, start, end, "DamageTaken"),
    }


def fetch_top_fights(client: FFLogsClient, encounter_id: int, top: int, cache_dir: Path,
                     metric: str = "speed") -> list[dict]:
    """Top-ranked unique kill fights for an encounter; each fight cached forever on disk."""
    cache_dir.mkdir(parents=True, exist_ok=True)
    rankings: list[dict] = []
    page = 1
    while len(rankings) < top and page <= 25:
        q = (f"{{ worldData {{ encounter(id: {encounter_id}) "
             f"{{ fightRankings(page: {page}, metric: {metric}) }} }} }}")
        blob = client.graphql(q)["worldData"]["encounter"]["fightRankings"]
        if isinstance(blob, str):
            blob = json.loads(blob)
        rankings.extend(
            {"code": r["report"]["code"], "fight": r["report"]["fightID"],
             "duration": r.get("duration")}
            for r in blob.get("rankings", [])
        )
        if not blob.get("hasMorePages"):
            break
        page += 1

    seen: set[tuple[str, int]] = set()
    fights: list[dict] = []
    for r in rankings:
        key = (r["code"], r["fight"])
        if key in seen or len(fights) >= top:
            continue
        seen.add(key)
        cache_file = cache_dir / f"{r['code']}_{r['fight']}.json"
        if cache_file.exists():
            fights.append(json.loads(cache_file.read_text()))
            continue
        client.wait_for_points()
        fight = _fetch_fight(client, r["code"], r["fight"], r["duration"])
        cache_file.write_text(json.dumps(fight))
        fights.append(fight)
    return fights
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_fflogs_fetch.py`
Expected: 4 passed.

- [ ] **Step 6: Full gates + commit**

```bash
cd Tools/pullplanner && uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pullplanner/ingest/fflogs_client.py pullplanner/ingest/fflogs.py tests/test_fflogs_fetch.py
git commit -m "feat: add fflogs client and cached top-kill fetcher"
```

---

### Task 2: State anchoring against own-pull reference

**Files:**
- Create: `Tools/pullplanner/pullplanner/mitigation/anchor.py`
- Test: `Tools/pullplanner/tests/test_anchor.py`

**Interfaces:**
- Consumes: own-pull dicts (pull.json shape — uses `casts` with `player: false` and `timeline`).
- Produces (Task 3 uses):
  - `ReferenceAnchors` frozen dataclass: `by_key: dict[tuple[int, int], int]` (`(aid, occurrence) -> state_id`), `state_names: dict[int, str]`, `module: str`
  - `build_reference(pulls: list[dict]) -> ReferenceAnchors` — per pull, enemy cast-bar casts ordered by start time get per-aid occurrence ordinals; `(aid, occurrence) -> stateId` adopted by majority vote across pulls (ties: lowest stateId). Only casts with `stateId != 0` contribute.
  - `AnchorResult` frozen dataclass: `state_for: dict[tuple[int, int], int]` (same key shape), `confidence: float` (matched reference keys observed in the fight / total fight enemy-cast keys), `matched: int, total: int`
  - `anchor_fight(enemy_casts: list[dict], reference: ReferenceAnchors, fight_start: float) -> AnchorResult` — fight enemy casts (FFLogs `{timestamp, abilityGameID, ...}`, `type == "cast"` rows only if a `type` field is present) get per-aid occurrence ordinals in timestamp order; each `(abilityGameID, occurrence)` found in `reference.by_key` maps to its stateId.

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_anchor.py`:

```python
import json
from pathlib import Path

from pullplanner.mitigation.anchor import anchor_fight, build_reference

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def own_pull(casts: list[tuple[int, float, int]]) -> dict:
    """casts: (aid, start, stateId) enemy cast-bar entries."""
    pull = json.loads(FIXTURE.read_text())
    pull["casts"] = [
        {"aid": aid, "sourceId": 1, "player": False, "start": t, "resolve": t + 3.0,
         "stateId": sid, "sourcePosStart": [0, 0, 0], "headingStart": 0.0,
         "sourcePosResolve": [0, 0, 0], "headingResolve": 0.0,
         "targetId": None, "targetLoc": None}
        for aid, t, sid in casts
    ]
    return pull


def test_reference_orders_occurrences_and_majority_votes():
    a = own_pull([(40001, 10.0, 16), (40001, 50.0, 32), (40002, 60.0, 32)])
    b = own_pull([(40001, 11.0, 16), (40001, 52.0, 48), (40002, 61.0, 32)])
    c = own_pull([(40001, 12.0, 16), (40001, 51.0, 48)])
    ref = build_reference([a, b, c])
    assert ref.by_key[(40001, 0)] == 16
    assert ref.by_key[(40001, 1)] == 48  # majority 2/3
    assert ref.by_key[(40002, 0)] == 32


def test_reference_ignores_unanchored_casts():
    ref = build_reference([own_pull([(40001, 10.0, 0), (40002, 20.0, 16)])])
    assert (40001, 0) not in ref.by_key
    assert ref.by_key[(40002, 0)] == 16


def test_anchor_fight_maps_and_scores():
    ref = build_reference([own_pull([(40001, 10.0, 16), (40001, 50.0, 48), (40002, 60.0, 32)])])
    fight_casts = [
        {"timestamp": 11000, "abilityGameID": 40001},
        {"timestamp": 49000, "abilityGameID": 40001},
        {"timestamp": 58000, "abilityGameID": 40002},
        {"timestamp": 70000, "abilityGameID": 99999},  # unknown to reference
    ]
    result = anchor_fight(fight_casts, ref, fight_start=1000)
    assert result.state_for[(40001, 0)] == 16
    assert result.state_for[(40001, 1)] == 48
    assert result.state_for[(40002, 0)] == 32
    assert result.matched == 3 and result.total == 4
    assert 0.74 < result.confidence < 0.76
```

- [ ] **Step 2: Run to verify failure**

Run: `cd Tools/pullplanner && uv run pytest tests/test_anchor.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.mitigation.anchor`.

- [ ] **Step 3: Implement anchor.py**

Create `Tools/pullplanner/pullplanner/mitigation/anchor.py`:

```python
"""Map FFLogs fight time onto module state ids using the user's own pulls as reference."""

from __future__ import annotations

from collections import Counter
from dataclasses import dataclass


@dataclass(frozen=True)
class ReferenceAnchors:
    by_key: dict[tuple[int, int], int]
    state_names: dict[int, str]
    module: str


@dataclass(frozen=True)
class AnchorResult:
    state_for: dict[tuple[int, int], int]
    confidence: float
    matched: int
    total: int


def _occurrence_keys(aids: list[int]) -> list[tuple[int, int]]:
    counts: Counter[int] = Counter()
    keys = []
    for aid in aids:
        keys.append((aid, counts[aid]))
        counts[aid] += 1
    return keys


def build_reference(pulls: list[dict]) -> ReferenceAnchors:
    """Majority-vote (aid, occurrence) -> stateId over own-pull enemy cast-bar casts."""
    votes: dict[tuple[int, int], Counter[int]] = {}
    for pull in pulls:
        enemy = sorted(
            (c for c in pull["casts"] if not c["player"]), key=lambda c: c["start"]
        )
        keys = _occurrence_keys([c["aid"] for c in enemy])
        for key, cast in zip(keys, enemy, strict=True):
            if cast["stateId"] != 0:
                votes.setdefault(key, Counter())[cast["stateId"]] += 1

    by_key = {
        key: min(sid for sid, n in counter.items() if n == max(counter.values()))
        for key, counter in votes.items()
    }
    names: dict[int, str] = {}
    for pull in pulls:
        for s in pull["timeline"]:
            if s["id"] not in names and (s["name"] or s["comment"]):
                names[s["id"]] = s["name"] or s["comment"]
    module = pulls[0]["meta"].get("moduleType") or "<unknown>" if pulls else "<unknown>"
    return ReferenceAnchors(by_key=by_key, state_names=names, module=module)


def anchor_fight(enemy_casts: list[dict], reference: ReferenceAnchors,
                 fight_start: float) -> AnchorResult:
    """Adopt reference stateIds for a fight's enemy casts matched by (aid, occurrence)."""
    ordered = sorted(
        (c for c in enemy_casts if c.get("type", "cast") == "cast"),
        key=lambda c: c["timestamp"],
    )
    keys = _occurrence_keys([c["abilityGameID"] for c in ordered])
    state_for = {key: reference.by_key[key] for key in keys if key in reference.by_key}
    total = len(keys)
    matched = len(state_for)
    return AnchorResult(
        state_for=state_for,
        confidence=matched / total if total else 0.0,
        matched=matched,
        total=total,
    )
```

- [ ] **Step 4: Run to verify pass, gates, commit**

```bash
cd Tools/pullplanner && uv run pytest tests/test_anchor.py
uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pullplanner/mitigation/anchor.py tests/test_anchor.py
git commit -m "feat: anchor fflogs fights to module states via own pulls"
```
Expected: 3 passed, then all green.

---

### Task 3: Normalize FFLogs fights into pull.json

**Files:**
- Create: `Tools/pullplanner/pullplanner/ingest/fflogs_norm.py`
- Test: `Tools/pullplanner/tests/test_fflogs_norm.py`

**Interfaces:**
- Consumes: fight blobs (Task 1 shape), `ReferenceAnchors`/`anchor_fight` (Task 2), `load_pull` validator semantics (Task 8 of phase 1).
- Produces (Task 5 uses):
  - `NormalizeResult` frozen dataclass: `pull: dict | None, confidence: float, skipped_reason: str | None`
  - `normalize_fight(fight: dict, reference: ReferenceAnchors, min_confidence: float = 0.5) -> NormalizeResult` — schema-valid pull dict or an explicit skip.
  - `FFLOGS_JOB_MAP: dict[str, tuple[str, str]]` — FFLogs `subType` → `(class_abbrev, role)`, covering all 21 combat jobs (e.g. `"Warrior": ("WAR", "Tank")`, `"Sage": ("SGE", "Healer")`, `"Machinist": ("MCH", "Ranged")`, `"RedMage": ("RDM", "Caster")`, `"Monk": ("MNK", "Melee")`, ...).

Normalization rules (Global Constraints restated concretely):
- `meta`: `schemaVersion "1"`, `source "fflogs"`, `replayPath f"fflogs://{code}/{fight}"`, `encounterIndex 0`, `oid 0`, `moduleType reference.module`, `zoneId 0`, `gameVersion ""` → NO: schema requires non-empty? Check: schema requires `gameVersion` string (no minLength) and `extractorSha` minLength 1 → use `gameVersion "fflogs"`, `extractorSha "fflogs"`. `duration` = `(end - start) / 1000`. `outcome` = `"kill"` if `fight["kill"]` else `"wipe"`; `wipeStateId` omitted. `countdownOnPull 0.0`. `comp` from `actors` filtered to `friendlyPlayers` ids, slots in id order, `(class, role)` via `FFLOGS_JOB_MAP` (unknown subType → skip actor with stderr note; if fewer than 4 mapped members → skip fight, reason `"comp unmappable"`). `arena` omitted, `waymarks {}`.
- `timeline`: one entry per distinct stateId adopted by the anchor, `{id, name (reference.state_names fallback f"state {id:X}"), comment "", enter = min t of that state's anchored events, exit = max t + 1.0, phase 0}`, sorted by enter. (This synthesized timeline exists to satisfy the schema and give the report state names — profile math uses damageEvents' own stateIds.)
- `damageEvents`: for each DamageTaken row with a positive amount: `t = (timestamp - start)/1000`; `stateId` from the anchor of the nearest enemy-cast key — concretely: assign each damage row the stateId of the latest anchored enemy cast at or before its timestamp (0 if none); `aid = abilityGameID`; `sourceId 0`; positions zeroed; one target per row: `id targetID`, `taken = unmitigatedAmount` if present and > 0 else `amount + absorbed`, `absorbed 0`, `curHp/maxHp`: FFLogs DamageTaken rows may carry `hitPoints`/`maxHitPoints` (percent+max) — use `maxHitPoints` when present else 0 for both, `shield 0`, `statuses []`.
- `casts`: player casts whose `abilityGameID` is ANY aid (no table filtering here — the prior filters later): `{aid, sourceId, player true, start = resolve = (timestamp-start)/1000, stateId (same latest-anchor rule), sourcePosStart/Resolve zeroed, headings 0, targetId null, targetLoc null}`.
- `tracks []`, `deaths []`.
- Confidence gate FIRST: `anchor_fight` on `enemy_casts`; below `min_confidence` → `NormalizeResult(None, confidence, "anchor confidence {c:.2f} below {min}")`.

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_fflogs_norm.py`:

```python
import json
from pathlib import Path

from pullplanner.ingest.fflogs_norm import FFLOGS_JOB_MAP, normalize_fight
from pullplanner.mitigation.anchor import build_reference
from pullplanner.schema import load_pull

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def reference():
    pull = json.loads(FIXTURE.read_text())
    pull["casts"] = [
        {"aid": 40001, "sourceId": 1, "player": False, "start": 15.0, "resolve": 20.0,
         "stateId": 32, "sourcePosStart": [0, 0, 0], "headingStart": 0.0,
         "sourcePosResolve": [0, 0, 0], "headingResolve": 0.0,
         "targetId": None, "targetLoc": None},
    ]
    return build_reference([pull])


def fight(kill: bool = True, cast_aid: int = 40001) -> dict:
    return {
        "code": "AAA", "fight": 7, "start": 1000, "end": 301000, "kill": kill,
        "duration": 300000,
        "actors": [
            {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
            {"id": 2, "name": "Heal One", "server": "X", "subType": "Sage"},
            {"id": 3, "name": "M One", "server": "X", "subType": "Monk"},
            {"id": 4, "name": "R One", "server": "X", "subType": "Machinist"},
        ],
        "enemy_casts": [{"timestamp": 15000, "abilityGameID": cast_aid}],
        "player_casts": [{"timestamp": 20000, "abilityGameID": 7535, "sourceID": 1}],
        "damage_taken": [
            {"timestamp": 21000, "abilityGameID": 40001, "targetID": 1,
             "amount": 90000, "absorbed": 5000, "unmitigatedAmount": 120000,
             "maxHitPoints": 168000},
            {"timestamp": 21000, "abilityGameID": 40001, "targetID": 2,
             "amount": 80000, "absorbed": 0},
        ],
    }


def test_normalize_produces_schema_valid_pull(tmp_path):
    result = normalize_fight(fight(), reference())
    assert result.pull is not None
    p = tmp_path / "f.json"
    p.write_text(json.dumps(result.pull))
    pull = load_pull(p)  # raises if schema-invalid
    assert pull["meta"]["source"] == "fflogs"
    assert pull["meta"]["outcome"] == "kill"
    assert pull["meta"]["replayPath"] == "fflogs://AAA/7"
    tank = pull["meta"]["comp"][0]
    assert (tank["class"], tank["role"]) == ("WAR", "Tank")


def test_normalize_uses_unmitigated_and_falls_back():
    result = normalize_fight(fight(), reference())
    targets = {t["id"]: t for ev in result.pull["damageEvents"] for t in ev["targets"]}
    assert targets[1]["taken"] == 120000       # unmitigatedAmount wins
    assert targets[1]["statuses"] == []        # reversal identity
    assert targets[2]["taken"] == 80000        # amount + absorbed fallback
    assert targets[1]["maxHp"] == 168000


def test_damage_anchored_to_latest_enemy_cast_state():
    result = normalize_fight(fight(), reference())
    assert all(ev["stateId"] == 32 for ev in result.pull["damageEvents"])
    assert result.pull["casts"][0]["stateId"] == 32  # player cast after the anchor


def test_low_confidence_fight_skipped():
    result = normalize_fight(fight(cast_aid=99999), reference())
    assert result.pull is None
    assert "confidence" in (result.skipped_reason or "")


def test_job_map_covers_tanks_healers():
    assert FFLOGS_JOB_MAP["DarkKnight"] == ("DRK", "Tank")
    assert FFLOGS_JOB_MAP["WhiteMage"] == ("WHM", "Healer")
    assert len(FFLOGS_JOB_MAP) >= 21
```

- [ ] **Step 2: Run to verify failure**

Run: `cd Tools/pullplanner && uv run pytest tests/test_fflogs_norm.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.ingest.fflogs_norm`.

- [ ] **Step 3: Implement fflogs_norm.py**

Create `Tools/pullplanner/pullplanner/ingest/fflogs_norm.py`:

```python
"""Normalize an FFLogs fight blob into the pull.json shape shared with BMR replays."""

from __future__ import annotations

import sys
from dataclasses import dataclass

from pullplanner.mitigation.anchor import ReferenceAnchors, anchor_fight

FFLOGS_JOB_MAP: dict[str, tuple[str, str]] = {
    "Paladin": ("PLD", "Tank"), "Warrior": ("WAR", "Tank"),
    "DarkKnight": ("DRK", "Tank"), "Gunbreaker": ("GNB", "Tank"),
    "WhiteMage": ("WHM", "Healer"), "Scholar": ("SCH", "Healer"),
    "Astrologian": ("AST", "Healer"), "Sage": ("SGE", "Healer"),
    "Monk": ("MNK", "Melee"), "Dragoon": ("DRG", "Melee"), "Ninja": ("NIN", "Melee"),
    "Samurai": ("SAM", "Melee"), "Reaper": ("RPR", "Melee"), "Viper": ("VPR", "Melee"),
    "Bard": ("BRD", "Ranged"), "Machinist": ("MCH", "Ranged"), "Dancer": ("DNC", "Ranged"),
    "BlackMage": ("BLM", "Caster"), "Summoner": ("SMN", "Caster"),
    "RedMage": ("RDM", "Caster"), "Pictomancer": ("PCT", "Caster"),
}

_ZERO3 = [0.0, 0.0, 0.0]


@dataclass(frozen=True)
class NormalizeResult:
    pull: dict | None
    confidence: float
    skipped_reason: str | None


def _anchored_state_at(anchored: list[tuple[float, int]], t_ms: float) -> int:
    state = 0
    for ts, sid in anchored:
        if ts > t_ms:
            break
        state = sid
    return state


def normalize_fight(fight: dict, reference: ReferenceAnchors,
                    min_confidence: float = 0.5) -> NormalizeResult:
    """Schema-valid pull dict from a fight blob, or an explicit skip with reason."""
    anchor = anchor_fight(fight["enemy_casts"], reference, fight["start"])
    if anchor.confidence < min_confidence:
        return NormalizeResult(
            None, anchor.confidence,
            f"anchor confidence {anchor.confidence:.2f} below {min_confidence}",
        )

    start = fight["start"]
    # (timestamp_ms, stateId) for anchored enemy casts, in time order
    ordered = sorted(
        (c for c in fight["enemy_casts"] if c.get("type", "cast") == "cast"),
        key=lambda c: c["timestamp"],
    )
    from collections import Counter

    counts: Counter[int] = Counter()
    anchored: list[tuple[float, int]] = []
    for c in ordered:
        key = (c["abilityGameID"], counts[c["abilityGameID"]])
        counts[c["abilityGameID"]] += 1
        if key in anchor.state_for:
            anchored.append((c["timestamp"], anchor.state_for[key]))

    comp = []
    friendly = None  # actors list is already player-typed; keep all mappable ones
    for actor in fight["actors"]:
        mapped = FFLOGS_JOB_MAP.get(actor.get("subType", ""))
        if mapped is None:
            print(f"fflogs://{fight['code']}/{fight['fight']}: unmapped job "
                  f"{actor.get('subType')!r} for {actor.get('name')}", file=sys.stderr)
            continue
        comp.append({
            "id": actor["id"], "name": actor.get("name", ""),
            "class": mapped[0], "role": mapped[1], "level": 100, "slot": len(comp),
        })
    _ = friendly
    if len(comp) < 4:
        return NormalizeResult(None, anchor.confidence, "comp unmappable")

    state_events: dict[int, list[float]] = {}
    damage_events = []
    for row in fight["damage_taken"]:
        amount = row.get("amount", 0)
        absorbed = row.get("absorbed", 0)
        unmit = row.get("unmitigatedAmount", 0)
        taken = unmit if unmit and unmit > 0 else amount + absorbed
        if taken <= 0:
            continue
        t = (row["timestamp"] - start) / 1000.0
        sid = _anchored_state_at(anchored, row["timestamp"])
        max_hp = row.get("maxHitPoints", 0) or 0
        state_events.setdefault(sid, []).append(t)
        damage_events.append({
            "t": t, "stateId": sid, "aid": row.get("abilityGameID", 0), "sourceId": 0,
            "sourcePos": _ZERO3, "sourceHeading": 0.0,
            "targets": [{
                "id": row.get("targetID", 0), "pos": _ZERO3, "heading": 0.0,
                "taken": int(taken), "absorbed": 0,
                "curHp": int(max_hp), "maxHp": int(max_hp), "shield": 0, "statuses": [],
            }],
        })

    timeline = [
        {"id": sid, "name": reference.state_names.get(sid, f"state {sid:X}"),
         "comment": "", "enter": min(ts), "exit": max(ts) + 1.0, "phase": 0}
        for sid, ts in sorted(state_events.items(), key=lambda kv: min(kv[1]))
        if sid != 0
    ]

    casts = [
        {"aid": c.get("abilityGameID", 0), "sourceId": c.get("sourceID", 0), "player": True,
         "start": (c["timestamp"] - start) / 1000.0, "resolve": (c["timestamp"] - start) / 1000.0,
         "stateId": _anchored_state_at(anchored, c["timestamp"]),
         "sourcePosStart": _ZERO3, "headingStart": 0.0,
         "sourcePosResolve": _ZERO3, "headingResolve": 0.0,
         "targetId": None, "targetLoc": None}
        for c in fight["player_casts"]
    ]

    pull = {
        "meta": {
            "schemaVersion": "1", "source": "fflogs",
            "replayPath": f"fflogs://{fight['code']}/{fight['fight']}",
            "encounterIndex": 0, "oid": 0, "moduleType": reference.module,
            "zoneId": 0, "gameVersion": "fflogs", "extractorSha": "fflogs",
            "duration": (fight["end"] - start) / 1000.0,
            "outcome": "kill" if fight["kill"] else "wipe",
            "countdownOnPull": 0.0, "comp": comp, "waymarks": {},
        },
        "timeline": timeline,
        "tracks": [],
        "casts": casts,
        "damageEvents": damage_events,
        "deaths": [],
    }
    return NormalizeResult(pull, anchor.confidence, None)
```

Note: move the `from collections import Counter` import to the top of the file (module level) — shown inline above only for narrative locality. `friendly` placeholder removal: drop the `friendly = None` / `_ = friendly` lines entirely; they exist in no contract.

- [ ] **Step 4: Run to verify pass, gates, commit**

```bash
cd Tools/pullplanner && uv run pytest tests/test_fflogs_norm.py
uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pullplanner/ingest/fflogs_norm.py tests/test_fflogs_norm.py
git commit -m "feat: normalize fflogs fights into pull.json shape"
```
Expected: 5 passed, then all green.

---

### Task 4: Solver prior from top-kill usage

**Files:**
- Create: `Tools/pullplanner/pullplanner/mitigation/prior.py`
- Modify: `Tools/pullplanner/pullplanner/mitigation/solver.py` (add `prior` parameter)
- Test: `Tools/pullplanner/tests/test_prior.py`

**Interfaces:**
- Consumes: pull dicts (fflogs + bmr), `MitTables`, `MechanicEvent`, solver internals.
- Produces (Task 5 uses):
  - `build_prior(kill_pulls: list[dict], events: list[MechanicEvent], tables: MitTables, window: float = 20.0) -> dict[tuple[int, int, int, int], float]` — key `(state_id, aid, occurrence, action_aid)`; value = fraction of kill pulls in which a player cast of `action_aid` (resolvable via `tables.action_for_aid`) lands within `[event.t - window, event.t + 5.0]` of that event, matching events by `(state_id, aid, occurrence)` identity against per-pull re-derived occurrence ordinals of the pull's own damage events grouped exactly like `profile._occurrences` (import and reuse `_occurrences`).
  - `solve(..., prior: dict[tuple[int, int, int, int], float] | None = None)` — additional objective term `+ round(200 * prior.get((e.state_id, e.aid, e.occurrence, tools[i].action.aid), 0.0)) * x[(i, j)]` in BOTH phases' objectives (added to maximize; subtracted inside the relief-phase minimize). Signature change is additive with default `None` — existing callers unaffected.

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_prior.py`:

```python
import json
from pathlib import Path

from pullplanner.mitigation.prior import build_prior
from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.solver import ToolInstance, solve
from pullplanner.mitigation.tables import MitAction, load_tables

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def raidwide(t: float = 20.0, unmit: float = 160000.0) -> MechanicEvent:
    return MechanicEvent(state_id=32, aid=40001, occurrence=0, name="RW", kind="raidwide",
                         t=t, unmit_per_target=unmit, max_hp=168000.0,
                         pulls_seen=5, high_variance=False)


def action(aid: int, name: str) -> MitAction:
    return MitAction(aid=aid, name=name, job="ALL", scope="party", mit=0.10,
                     shield_potency=0, duration=15, cooldown=60, status_id=aid + 1)


def tool(aid: int, name: str, slot: int) -> ToolInstance:
    return ToolInstance(owner_slot=slot, owner_name=f"P{slot}", owner_job="WAR",
                        action=action(aid, name))


def kill_pull(cast_aid: int, cast_t: float) -> dict:
    pull = json.loads(FIXTURE.read_text())
    ev = {"t": 20.0, "stateId": 32, "aid": 40001, "sourceId": 0,
          "sourcePos": [0, 0, 0], "sourceHeading": 0.0,
          "targets": [{"id": 1, "pos": [0, 0, 0], "heading": 0.0, "taken": 150000,
                       "absorbed": 0, "curHp": 168000, "maxHp": 168000, "shield": 0,
                       "statuses": []}]}
    cast = {"aid": cast_aid, "sourceId": 1, "player": True, "start": cast_t,
            "resolve": cast_t, "stateId": 32, "sourcePosStart": [0, 0, 0],
            "headingStart": 0.0, "sourcePosResolve": [0, 0, 0], "headingResolve": 0.0,
            "targetId": None, "targetLoc": None}
    return {**pull, "damageEvents": [ev], "casts": [cast],
            "meta": {**pull["meta"], "outcome": "kill"}}


def test_build_prior_counts_fraction_of_kills():
    tables = load_tables()
    pulls = [kill_pull(7535, 18.0), kill_pull(7535, 15.0), kill_pull(7549, 18.0)]
    prior = build_prior(pulls, [raidwide()], tables)
    assert abs(prior[(32, 40001, 0, 7535)] - 2 / 3) < 1e-6
    assert abs(prior[(32, 40001, 0, 7549)] - 1 / 3) < 1e-6


def test_prior_ignores_untabled_and_far_casts():
    tables = load_tables()
    pulls = [kill_pull(99999, 18.0), kill_pull(7535, 100.0)]
    prior = build_prior(pulls, [raidwide()], tables)
    assert (32, 40001, 0, 99999) not in prior
    assert (32, 40001, 0, 7535) not in prior


def test_prior_steers_tie_between_equal_tools():
    # event needs ~16%: either of two identical 10% tools plus the other suffices? No —
    # one 10% is not enough, both are needed. Use a smaller hit needing ~7%: one tool.
    ev = raidwide(unmit=145000.0)  # needs ~7.6% at 0.8*168k
    a, b = tool(1001, "A", 0), tool(1002, "B", 1)
    with_prior = solve([ev], [a, b], prior={(32, 40001, 0, 1002): 1.0})
    assert [t.action.name for t in with_prior.assignments[0].tools] == ["B"]
```

- [ ] **Step 2: Run to verify failure**

Run: `cd Tools/pullplanner && uv run pytest tests/test_prior.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.mitigation.prior` (and after creating it, the solver test fails on the unknown `prior` kwarg — that is the second RED).

- [ ] **Step 3: Implement prior.py + solver hook**

Create `Tools/pullplanner/pullplanner/mitigation/prior.py`:

```python
"""Seed the solver with what top kills actually assigned near each mechanic."""

from __future__ import annotations

from pullplanner.mitigation.profile import MechanicEvent, _occurrences
from pullplanner.mitigation.tables import MitTables

_BEFORE = 20.0
_AFTER = 5.0


def build_prior(kill_pulls: list[dict], events: list[MechanicEvent], tables: MitTables,
                window: float = _BEFORE) -> dict[tuple[int, int, int, int], float]:
    """Fraction of kill pulls using each table action near each mechanic event."""
    counts: dict[tuple[int, int, int, int], int] = {}
    for pull in kill_pulls:
        own_occurrences = _occurrences(pull)
        # per-pull event time per (stateId, aid, occurrence)
        times = {key: min(e["t"] for e in evs) for key, evs in own_occurrences.items()}
        used: set[tuple[int, int, int, int]] = set()
        for cast in pull["casts"]:
            if not cast["player"] or tables.action_for_aid(cast["aid"]) is None:
                continue
            for (state_id, aid, occurrence), t in times.items():
                if t - window <= cast["start"] <= t + _AFTER:
                    used.add((state_id, aid, occurrence, cast["aid"]))
        for key in used:
            counts[key] = counts.get(key, 0) + 1

    n = len(kill_pulls)
    if n == 0:
        return {}
    event_keys = {(e.state_id, e.aid, e.occurrence) for e in events}
    return {
        key: count / n
        for key, count in counts.items()
        if (key[0], key[1], key[2]) in event_keys
    }
```

In `solver.py`: add `prior: dict[tuple[int, int, int, int], float] | None = None` as the last parameter of `solve`; inside `build`, when constructing objectives, compute for every `(i, j)` in `x` a bonus coefficient `round(200 * prior.get((e.state_id, e.aid, e.occurrence, tools[i].action.aid), 0.0))` (where `e = dangerous[j]`), collect `bonus_terms = [coeff * x[(i, j)] ...]` for coefficients > 0, and add `+ sum(bonus_terms)` to the maximize objective / `- sum(bonus_terms)` inside the relief-phase minimize. Treat `prior=None` as `{}`. Keep `_occurrences` importable from `profile.py` (it already is; if ruff flags the private-name cross-module import, add it to `profile.py`'s `__all__` or rename is FORBIDDEN — use a `# noqa` with justification instead; record which).

- [ ] **Step 4: Run to verify pass, gates, commit**

```bash
cd Tools/pullplanner && uv run pytest tests/test_prior.py
uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
git add pullplanner/mitigation/prior.py pullplanner/mitigation/solver.py tests/test_prior.py
git commit -m "feat: bias solver toward top-kill mitigation usage"
```
Expected: 3 passed, then all green (existing solver tests unaffected — prior defaults to None).

---

### Task 5: CLI wiring + real E2E + README

**Files:**
- Modify: `Tools/pullplanner/pullplanner/cli.py`
- Modify: `Tools/pullplanner/README.md`
- Test: `Tools/pullplanner/tests/test_fflogs_cli.py`

**Interfaces:**
- Produces:
  - `pullplanner fflogs --data-dir DIR --module SUBSTRING --encounter-id N [--top 20] [--min-confidence 0.5]` — builds the reference from the module's existing BMR pulls (must exist: exit 1 with message if none), fetches top fights, normalizes, validates via `load_pull`, writes `{data_dir}/pulls/fflogs_{code}_{fid}.json`, records in store with `pull_key(f"fflogs://{code}/{fid}", module, 0)`; prints `ingested N kills, skipped M (low confidence/unmappable)`; exit 0 if any ingested, 1 if none.
  - `mitplan` gains `--prior/--no-prior` (default `--prior`): when FFLogs-source pulls exist for the module, build the prior from them (kills only) and pass to `solve`; markdown header gains a line `**Prior:** N top kills` when active.
  - Dependency injection for tests: the fflogs branch calls module-level `fflogs.fetch_top_fights` and constructs the client via a module-level `_make_client(data_dir) -> FFLogsClient` — tests monkeypatch both.

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_fflogs_cli.py`:

```python
import json
from pathlib import Path

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def ingest_bmr_reference(tmp_path, monkeypatch) -> Path:
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        pull = json.loads(FIXTURE.read_text())
        pull["meta"]["replayPath"] = str(log)
        pull["casts"] = [
            {"aid": 40001, "sourceId": 1, "player": False, "start": 15.0, "resolve": 20.0,
             "stateId": 32, "sourcePosStart": [0, 0, 0], "headingStart": 0.0,
             "sourcePosResolve": [0, 0, 0], "headingResolve": 0.0,
             "targetId": None, "targetLoc": None},
        ]
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(json.dumps(pull))
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    return data


def fflogs_fight() -> dict:
    return {
        "code": "AAA", "fight": 7, "start": 1000, "end": 301000, "kill": True,
        "duration": 300000,
        "actors": [
            {"id": 1, "name": "T", "server": "X", "subType": "Warrior"},
            {"id": 2, "name": "H", "server": "X", "subType": "Sage"},
            {"id": 3, "name": "M", "server": "X", "subType": "Monk"},
            {"id": 4, "name": "R", "server": "X", "subType": "Machinist"},
        ],
        "enemy_casts": [{"timestamp": 15000, "abilityGameID": 40001}],
        "player_casts": [{"timestamp": 18000, "abilityGameID": 7535, "sourceID": 1}],
        "damage_taken": [{"timestamp": 21000, "abilityGameID": 40001, "targetID": 1,
                          "amount": 90000, "absorbed": 0, "unmitigatedAmount": 100000,
                          "maxHitPoints": 168000}],
    }


def wire_fflogs(monkeypatch, fights):
    monkeypatch.setattr("pullplanner.cli._make_client", lambda data_dir: object())
    monkeypatch.setattr(
        "pullplanner.ingest.fflogs.fetch_top_fights",
        lambda client, encounter_id, top, cache_dir, metric="speed": fights,
    )


def test_fflogs_ingest_records_kills(tmp_path, capsys, monkeypatch):
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    wire_fflogs(monkeypatch, [fflogs_fight()])
    code = main(["fflogs", "--data-dir", str(data), "--module", "M09S",
                 "--encounter-id", "99"])
    assert code == 0
    out = capsys.readouterr().out
    assert "ingested 1" in out
    assert (data / "pulls" / "fflogs_AAA_7.json").exists()


def test_fflogs_requires_reference_pulls(tmp_path, capsys, monkeypatch):
    data = tmp_path / "empty"
    wire_fflogs(monkeypatch, [fflogs_fight()])
    assert main(["fflogs", "--data-dir", str(data), "--module", "M09S",
                 "--encounter-id", "99"]) == 1
    assert "no pulls" in capsys.readouterr().err


def test_mitplan_reports_prior(tmp_path, capsys, monkeypatch):
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    wire_fflogs(monkeypatch, [fflogs_fight()])
    assert main(["fflogs", "--data-dir", str(data), "--module", "M09S",
                 "--encounter-id", "99"]) == 0
    out_md = tmp_path / "plan.md"
    main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(out_md)])
    assert "**Prior:** 1 top kills" in out_md.read_text()
    # --no-prior suppresses it
    main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(out_md),
          "--no-prior"])
    assert "Prior:" not in out_md.read_text()
```

- [ ] **Step 2: Run to verify failure**

Run: `cd Tools/pullplanner && uv run pytest tests/test_fflogs_cli.py`
Expected: FAIL — argparse `invalid choice: 'fflogs'`.

- [ ] **Step 3: Implement the CLI branch**

In `cli.py`: imports `from pullplanner.ingest import fflogs` plus `from pullplanner.ingest.fflogs_client import FFLogsClient, FFLogsError`, `from pullplanner.ingest.fflogs_norm import normalize_fight`, `from pullplanner.mitigation.anchor import build_reference`, `from pullplanner.mitigation.prior import build_prior`.

```python
def _make_client(data_dir: Path) -> FFLogsClient:
    cid, secret = fflogs.load_credentials()
    return FFLogsClient(cid, secret, data_dir / "fflogs-cache")
```

Parser:

```python
    ff = sub.add_parser("fflogs", help="ingest top-ranked fflogs kills for a module")
    ff.add_argument("--data-dir", type=Path, required=True)
    ff.add_argument("--module", required=True)
    ff.add_argument("--encounter-id", type=int, required=True)
    ff.add_argument("--top", type=int, default=20)
    ff.add_argument("--min-confidence", type=float, default=0.5)
```

Handler (inside the `with PullStore(...)` block):

```python
        if args.command == "fflogs":
            module = _resolve_module(store, args.module, args.data_dir)
            if module is None:
                return 1
            bmr_pulls = [
                load_pull(p) for p in store.pulls_for_module(module)
                if not p.name.startswith("fflogs_")
            ]
            if not bmr_pulls:
                print(f"no pulls to build a reference for '{module}'", file=sys.stderr)
                return 1
            reference = build_reference(bmr_pulls)
            try:
                client = _make_client(args.data_dir)
                fights = fflogs.fetch_top_fights(
                    client, args.encounter_id, args.top, args.data_dir / "fflogs-cache"
                )
            except FFLogsError as e:
                print(str(e), file=sys.stderr)
                return 1

            pulls_dir = args.data_dir / "pulls"
            pulls_dir.mkdir(exist_ok=True)
            ingested = skipped = 0
            for fight in fights:
                result = normalize_fight(fight, reference, args.min_confidence)
                if result.pull is None:
                    print(f"skip fflogs://{fight['code']}/{fight['fight']}: "
                          f"{result.skipped_reason}", file=sys.stderr)
                    skipped += 1
                    continue
                dst = pulls_dir / f"fflogs_{fight['code']}_{fight['fight']}.json"
                dst.write_text(json.dumps(result.pull))
                pull = load_pull(dst)
                store.record_ok(
                    pull_key(pull["meta"]["replayPath"], module, 0), dst, pull["meta"]
                )
                ingested += 1
            print(f"ingested {ingested} kills, skipped {skipped}")
            return 0 if ingested else 1
```

`mitplan` additions: `mitplan.add_argument("--prior", action=argparse.BooleanOptionalAction, default=True)`. In `_run_mitplan` (or the mitplan branch): partition loaded pulls into `fflogs_kills = [p for p in pulls if p["meta"]["source"] == "fflogs" and p["meta"]["outcome"] == "kill"]`; when `args.prior and fflogs_kills`: `prior = build_prior(fflogs_kills, events, tables)`, pass to `solve(..., prior=prior)`, and prepend a markdown line — implement by extending `render_markdown` with an optional `prior_kills: int = 0` parameter that inserts `f"**Prior:** {prior_kills} top kills  "` after the Source line when > 0 (update `emit/mitplan.py` and its test file accordingly — add the assertion to an existing render test rather than a new file). Profile still builds from ALL pulls (bmr + fflogs) — that is the point of ingestion.

Necessary import additions to cli.py: `json`, `pull_key` (already imported? verify), `argparse.BooleanOptionalAction` usage.

- [ ] **Step 4: Run to verify pass, full gates**

```bash
cd Tools/pullplanner && uv run pytest tests/test_fflogs_cli.py
uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check
```
Expected: 3 passed, then all green.

- [ ] **Step 5: Real E2E against the live API**

The DMU encounter id is unknown at plan time. Discover it with a one-off probe (uses ~2 API points):

```bash
cd Tools/pullplanner
uv run python -c "
from pathlib import Path
from pullplanner.ingest.fflogs import load_credentials
from pullplanner.ingest.fflogs_client import FFLogsClient
cid, sec = load_credentials()
c = FFLogsClient(cid, sec, Path('out/fflogs-cache'))
data = c.graphql('{ worldData { zones { id name encounters { id name } } } }')
for z in data['worldData']['zones']:
    for e in z['encounters'] or []:
        if 'mad' in e['name'].lower() or 'dancing' in e['name'].lower():
            print(z['name'], e)
"
```

Then: `uv run pullplanner fflogs --data-dir out --module DMU --encounter-id <ID> --top 10` followed by `uv run pullplanner mitplan --data-dir out --module DMU --out out/dmu-mitplan.md --json-out out/dmu-mitplan.json`. Acceptable real-world outcomes, each recorded verbatim in the report: (a) kills ingested + prior line appears, deficits shift; (b) zero ranked kills yet for a new ultimate → `ingested 0`, exit 1, mitplan unchanged; (c) fights skipped for low confidence (module state coverage still WIP) → recorded skip reasons. Any crash is NOT acceptable — fix it.

- [ ] **Step 6: README + commit**

Add to `Tools/pullplanner/README.md` usage block:

```markdown
    uv run pullplanner fflogs --data-dir out --module DMU --encounter-id <fflogs id> --top 20
```

and a bullet:

```markdown
- `fflogs` ingests top-ranked kills as pulls (state-anchored against your own replays; fights
  that can't be anchored with ≥0.5 confidence are skipped with a reason). `mitplan` then blends
  them into the damage profile and, unless `--no-prior`, biases assignments toward what top
  kills actually used. Raw API responses cache forever under `out/fflogs-cache/`.
```

```bash
git add pullplanner/cli.py pullplanner/emit/mitplan.py tests/test_fflogs_cli.py tests/test_mitplan_emit.py README.md
git commit -m "feat: add fflogs CLI ingestion and solver prior wiring"
```

---

## Self-Review Notes (already applied)

- Spec coverage (2b-1 slice): FFLogs ingestion normalizing into the same pull.json shape (§contract — Tasks 1/3); rate-limit backoff + forever disk cache (§error handling — Task 1, via the copied client + fight cache); state-anchoring by boss-cast matching with a confidence score and explicit skip below threshold (§error handling — Tasks 2/3); solver prior seeded from top-kill assignments (§Mitigation solver item 4 — Task 4). Plugin-format emission is 2b-2; "flag where the solver diverges from observed practice" is deferred to 2b-2's reporting alongside import (recorded deviation, not silent).
- Deliberate simplifications: FFLogs `unmitigatedAmount` used directly via the statuses-empty identity trick (no double reversal); one damage target per FFLogs row (their event model); synthesized timeline is schema-filler (profile math uses per-event stateIds); `level` hardcoded 100 (rankings are current-tier); occurrence alignment assumes fixed-order scripted timelines (true for ultimates/savage — the confidence gate catches the rest); prior window `[-20s, +5s]` is data (constants at module top).
- Type consistency: `ReferenceAnchors`/`AnchorResult` (Task 2) ↔ `normalize_fight` (Task 3); prior key `(state_id, aid, occurrence, action_aid)` consistent between `build_prior` (Task 4) and the solver hook; CLI monkeypatch seams (`_make_client`, `fflogs.fetch_top_fights`) named identically in Task 5's tests and implementation.
- No placeholders; every step carries complete code. The Task 3 inline-import note instructs the implementer to hoist `Counter` to module level and drop the `friendly` placeholder lines — deliberate, explicit cleanup instructions, not TBDs.
