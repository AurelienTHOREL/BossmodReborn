"""Fetch top-ranked FFLogs kill fights with a forever disk cache."""

from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Protocol

from pullplanner.ingest.fflogs_client import FFLogsError


class GraphQLClient(Protocol):
    """Structural interface satisfied by FFLogsClient (and test fakes)."""

    def graphql(self, query: str, variables: dict | None = None) -> dict: ...
    def wait_for_points(self) -> None: ...


_EVENT_PAGE_QUERY = """
query($code: String!, $fid: Int!, $start: Float!, $end: Float!,
      $dataType: EventDataType!, $hostility: HostilityType) {
  reportData { report(code: $code) {
    events(fightIDs: [$fid], startTime: $start, endTime: $end, dataType: $dataType,
           hostilityType: $hostility, includeResources: true, limit: 10000) {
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

_REPORT_FIGHTS_QUERY = """
query($code: String!) {
  reportData { report(code: $code) {
    fights { id startTime endTime kill encounterID }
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


def _fetch_events(
    client: GraphQLClient,
    code: str,
    fid: int,
    start: float,
    end: float,
    data_type: str,
    hostility: str | None = None,
) -> list[dict]:
    events: list[dict] = []
    cursor: float | None = start
    while cursor is not None and cursor < end:
        data = client.graphql(
            _EVENT_PAGE_QUERY,
            {
                "code": code,
                "fid": fid,
                "start": cursor,
                "end": end,
                "dataType": data_type,
                "hostility": hostility,
            },
        )
        page = data["reportData"]["report"]["events"]
        events.extend(page["data"] or [])
        cursor = page["nextPageTimestamp"]
    return events


def _fetch_fight(client: GraphQLClient, code: str, fid: int, duration: float | None) -> dict:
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
        "friendly_players": fight.get("friendlyPlayers") or [],
        "actors": meta["masterData"]["actors"],
        "enemy_casts": _fetch_events(client, code, fid, start, end, "Casts", "Enemies"),
        "player_casts": _fetch_events(client, code, fid, start, end, "Casts", "Friendlies"),
        "damage_taken": _fetch_events(client, code, fid, start, end, "DamageTaken"),
        "deaths": _fetch_events(client, code, fid, start, end, "Deaths", "Friendlies"),
    }


def fetch_top_fights(
    client: GraphQLClient,
    encounter_id: int,
    top: int,
    cache_dir: Path,
    metric: str = "speed",
) -> list[dict]:
    """Top-ranked unique kill fights for an encounter; each fight cached forever on disk."""
    cache_dir.mkdir(parents=True, exist_ok=True)
    seen: set[tuple[str, int]] = set()
    rankings: list[dict] = []
    page = 1
    while len(rankings) < top and page <= 25:
        q = (
            f"{{ worldData {{ encounter(id: {encounter_id}) "
            f"{{ fightRankings(page: {page}, metric: {metric}) }} }} }}"
        )
        blob = client.graphql(q)["worldData"]["encounter"]["fightRankings"]
        if isinstance(blob, str):
            blob = json.loads(blob)
        for r in blob.get("rankings", []):
            key = (r["report"]["code"], r["report"]["fightID"])
            if key in seen:
                continue
            seen.add(key)
            rankings.append({"code": key[0], "fight": key[1], "duration": r.get("duration")})
        if not blob.get("hasMorePages"):
            break
        page += 1

    fights: list[dict] = []
    for r in rankings[:top]:
        cache_file = cache_dir / f"{r['code']}_{r['fight']}_v3.json"
        cached = _read_cache(cache_file)
        if cached is not None:
            fights.append(cached)
            continue
        client.wait_for_points()
        fight = _fetch_fight(client, r["code"], r["fight"], r["duration"])
        _write_cache(cache_file, fight)
        fights.append(fight)
    return fights


def fetch_report_fights(
    client: GraphQLClient, code: str, encounter_id: int, cache_dir: Path
) -> list[dict]:
    """Every KILL fight of one report matching encounter_id; each fight cached forever."""
    cache_dir.mkdir(parents=True, exist_ok=True)
    report = client.graphql(_REPORT_FIGHTS_QUERY, {"code": code})["reportData"]["report"]
    matching = [f for f in report["fights"] if f["kill"] and f["encounterID"] == encounter_id]

    fights: list[dict] = []
    for f in matching:
        cache_file = cache_dir / f"{code}_{f['id']}_v3.json"
        cached = _read_cache(cache_file)
        if cached is not None:
            fights.append(cached)
            continue
        client.wait_for_points()
        fight = _fetch_fight(client, code, f["id"], None)
        _write_cache(cache_file, fight)
        fights.append(fight)
    return fights


def _read_cache(cache_file: Path) -> dict | None:
    """Read a cached fight blob; treat corrupt or unreadable files as a cache miss."""
    if not cache_file.exists():
        return None
    try:
        return json.loads(cache_file.read_text())
    except (json.JSONDecodeError, OSError):
        return None


def _write_cache(cache_file: Path, fight: dict) -> None:
    """Write a fight blob atomically so a crash mid-write can't corrupt the cache."""
    tmp = cache_file.with_suffix(".tmp")
    tmp.write_text(json.dumps(fight))
    tmp.replace(cache_file)
