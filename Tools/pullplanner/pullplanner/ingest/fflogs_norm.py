"""Normalize an FFLogs fight blob into the pull.json shape shared with BMR replays."""

from __future__ import annotations

import math
import sys
from collections import Counter
from dataclasses import dataclass

from pullplanner.mitigation.anchor import ReferenceAnchors, anchor_fight

FFLOGS_JOB_MAP: dict[str, tuple[str, str]] = {
    "Paladin": ("PLD", "Tank"),
    "Warrior": ("WAR", "Tank"),
    "DarkKnight": ("DRK", "Tank"),
    "Gunbreaker": ("GNB", "Tank"),
    "WhiteMage": ("WHM", "Healer"),
    "Scholar": ("SCH", "Healer"),
    "Astrologian": ("AST", "Healer"),
    "Sage": ("SGE", "Healer"),
    "Monk": ("MNK", "Melee"),
    "Dragoon": ("DRG", "Melee"),
    "Ninja": ("NIN", "Melee"),
    "Samurai": ("SAM", "Melee"),
    "Reaper": ("RPR", "Melee"),
    "Viper": ("VPR", "Melee"),
    "Bard": ("BRD", "Ranged"),
    "Machinist": ("MCH", "Ranged"),
    "Dancer": ("DNC", "Ranged"),
    "BlackMage": ("BLM", "Caster"),
    "Summoner": ("SMN", "Caster"),
    "RedMage": ("RDM", "Caster"),
    "Pictomancer": ("PCT", "Caster"),
}

_ZERO3 = [0.0, 0.0, 0.0]

# FFLogs pseudo-actors that show up inside friendlyPlayers but aren't real jobs; skip them
# silently instead of warning like a genuinely unmapped job would.
_KNOWN_NON_PLAYERS = {"LimitBreak"}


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


def _resource_pos(res: dict | None) -> tuple[float, float] | None:
    """FFLogs resources carry x/y as game coords * 100; y maps to world Z."""
    if not res:
        return None
    x, y = res.get("x"), res.get("y")
    if x is None or y is None or (x == 0 and y == 0):
        return None
    return (x / 100.0, y / 100.0)


def _decode_stream_samples(
    rows: list[dict],
    id_key: str,
    res_key: str,
    start: float,
    anchored: list[tuple[float, int]],
) -> dict[int, list[dict]]:
    """actor id -> decoded position samples ({t, stateId, pos, heading}) from one event stream."""
    samples: dict[int, list[dict]] = {}
    for row in rows:
        pos = _resource_pos(row.get(res_key))
        if pos is None:
            continue
        actor_id = row.get(id_key)
        if actor_id is None:
            continue
        x, z = pos
        samples.setdefault(actor_id, []).append(
            {
                "t": (row["timestamp"] - start) / 1000.0,
                "stateId": _anchored_state_at(anchored, row["timestamp"]),
                "pos": [x, 0.0, z],
                "heading": 0.0,
            }
        )
    return samples


def _merge_sample_streams(*streams: dict[int, list[dict]]) -> dict[int, list[dict]]:
    merged: dict[int, list[dict]] = {}
    for stream in streams:
        for actor_id, rows in stream.items():
            merged.setdefault(actor_id, []).extend(rows)
    return merged


def _group_members(comp: list[dict]) -> dict[str, list[dict]]:
    """Role-group buckets for canonical ordering; Ranged lists phys-ranged before casters."""
    members: dict[str, list[dict]] = {"Tank": [], "Healer": [], "Melee": [], "Ranged": []}
    casters: list[dict] = []
    for entry in comp:
        if entry["role"] == "Caster":
            casters.append(entry)
        else:
            members[entry["role"]].append(entry)
    members["Ranged"].extend(casters)
    return members


def _canonical_actor_order(
    members: dict[str, list[dict]],  # role group -> comp entries (insertion order)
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


def normalize_fight(
    fight: dict,
    reference: ReferenceAnchors,
    min_confidence: float = 0.5,
    group: str | None = None,
) -> NormalizeResult:
    """Schema-valid pull dict from a fight blob, or an explicit skip with reason."""
    anchor = anchor_fight(fight["enemy_casts"], reference)
    if anchor.confidence < min_confidence:
        return NormalizeResult(
            None,
            anchor.confidence,
            f"anchor confidence {anchor.confidence:.2f} below {min_confidence}",
        )

    start = fight["start"]
    # (timestamp_ms, stateId) for anchored enemy casts, in time order
    ordered = sorted(
        (c for c in fight["enemy_casts"] if c.get("type", "cast") == "cast"),
        key=lambda c: c["timestamp"],
    )

    counts: Counter[int] = Counter()
    anchored: list[tuple[float, int]] = []
    for c in ordered:
        key = (c["abilityGameID"], counts[c["abilityGameID"]])
        counts[c["abilityGameID"]] += 1
        if key in anchor.state_for:
            anchored.append((c["timestamp"], anchor.state_for[key]))

    friendly_players = set(fight.get("friendly_players") or [])
    comp = []
    for actor in fight["actors"]:
        if friendly_players and actor["id"] not in friendly_players:
            continue
        if actor.get("subType") in _KNOWN_NON_PLAYERS:
            continue
        mapped = FFLOGS_JOB_MAP.get(actor.get("subType", ""))
        if mapped is None:
            print(
                f"fflogs://{fight['code']}/{fight['fight']}: unmapped job "
                f"{actor.get('subType')!r} for {actor.get('name')}",
                file=sys.stderr,
            )
            continue
        comp.append(
            {
                "id": actor["id"],
                "name": actor.get("name", ""),
                "class": mapped[0],
                "role": mapped[1],
                "level": 100,
            }
        )
    if len(comp) < 4:
        return NormalizeResult(None, anchor.confidence, "comp unmappable")

    player_samples = _merge_sample_streams(
        _decode_stream_samples(
            fight["player_casts"], "sourceID", "sourceResources", start, anchored
        ),
        _decode_stream_samples(
            fight["damage_taken"], "targetID", "targetResources", start, anchored
        ),
    )
    for samples in player_samples.values():
        samples.sort(key=lambda s: s["t"])

    hits_taken: Counter[int] = Counter()
    for row in fight["damage_taken"]:
        target = row.get("targetID")
        if target is not None:
            hits_taken[target] += 1

    samples_for_order = {
        actor_id: [(s["t"], s["pos"][0], s["pos"][2]) for s in samples]
        for actor_id, samples in player_samples.items()
    }
    if reference.arena is not None:
        center = (reference.arena["center"][0], reference.arena["center"][1])
    else:
        all_xz = [(x, z) for samples in samples_for_order.values() for _, x, z in samples]
        center = (
            (sum(p[0] for p in all_xz) / len(all_xz), sum(p[1] for p in all_xz) / len(all_xz))
            if all_xz
            else (0.0, 0.0)
        )

    actor_order = _canonical_actor_order(
        _group_members(comp), samples_for_order, hits_taken, center
    )
    comp_by_id = {entry["id"]: entry for entry in comp}
    comp = [{**comp_by_id[actor_id], "slot": index} for index, actor_id in enumerate(actor_order)]

    tracks = []
    for actor_id in actor_order:
        samples = player_samples.get(actor_id)
        if samples:
            tracks.append({"id": actor_id, "oid": 0, "player": True, "samples": samples})

    enemy_samples = _decode_stream_samples(
        fight["enemy_casts"], "sourceID", "sourceResources", start, anchored
    )
    for actor_id, samples in enemy_samples.items():
        samples.sort(key=lambda s: s["t"])
        tracks.append({"id": actor_id, "oid": 0, "player": False, "samples": samples})

    deaths = [
        {
            "id": d["targetID"],
            "t": (d["timestamp"] - start) / 1000.0,
            "stateId": _anchored_state_at(anchored, d["timestamp"]),
            "pos": _ZERO3,
            "killingAid": d.get("killingAbilityGameID") or d.get("abilityGameID"),
        }
        for d in fight.get("deaths", [])
    ]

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
        # includeResources puts the victim's HP under targetResources, never at the row's top level
        resources = row.get("targetResources") or {}
        max_hp = resources.get("maxHitPoints", 0) or 0
        cur_hp = resources.get("hitPoints", max_hp) or max_hp
        state_events.setdefault(sid, []).append(t)
        damage_events.append(
            {
                "t": t,
                "stateId": sid,
                "aid": row.get("abilityGameID", 0),
                "sourceId": 0,
                "sourcePos": _ZERO3,
                "sourceHeading": 0.0,
                # FFLogs event rows don't carry the damage school; "special" makes downstream
                # consumers apply the conservative min(phys, mag) mitigation
                "dmgType": "special",
                "targets": [
                    {
                        "id": row.get("targetID", 0),
                        "pos": _ZERO3,
                        "heading": 0.0,
                        "taken": int(taken),
                        "absorbed": 0,
                        "curHp": int(cur_hp),
                        "maxHp": int(max_hp),
                        "shield": 0,
                        "statuses": [],
                    }
                ],
            }
        )

    timeline = [
        {
            "id": sid,
            "name": reference.state_names.get(sid, f"state {sid:X}"),
            "comment": "",
            "enter": min(ts),
            "exit": max(ts) + 1.0,
            "phase": 0,
        }
        for sid, ts in sorted(state_events.items(), key=lambda kv: min(kv[1]))
        if sid != 0
    ]

    casts = [
        {
            "aid": c.get("abilityGameID", 0),
            "sourceId": c.get("sourceID", 0),
            "player": True,
            "start": (c["timestamp"] - start) / 1000.0,
            "resolve": (c["timestamp"] - start) / 1000.0,
            "stateId": _anchored_state_at(anchored, c["timestamp"]),
            "sourcePosStart": _ZERO3,
            "headingStart": 0.0,
            "sourcePosResolve": _ZERO3,
            "headingResolve": 0.0,
            "targetId": None,
            "targetLoc": None,
        }
        for c in fight["player_casts"]
    ]

    meta = {
        "schemaVersion": "3",
        "source": "fflogs",
        "replayPath": f"fflogs://{fight['code']}/{fight['fight']}",
        "encounterIndex": 0,
        "oid": 0,
        "moduleType": reference.module,
        "zoneId": 0,
        "gameVersion": "fflogs",
        "extractorSha": "fflogs",
        "duration": (fight["end"] - start) / 1000.0,
        "outcome": "kill" if fight["kill"] else "wipe",
        "countdownOnPull": 0.0,
        "comp": comp,
        "arena": reference.arena,
        "waymarks": {},
    }
    if group is not None:
        meta["group"] = group

    pull = {
        "meta": meta,
        "timeline": timeline,
        "tracks": tracks,
        "casts": casts,
        "damageEvents": damage_events,
        "deaths": deaths,
        "icons": [],  # the fflogs event stream carries no head-marker events
    }
    return NormalizeResult(pull, anchor.confidence, None)
