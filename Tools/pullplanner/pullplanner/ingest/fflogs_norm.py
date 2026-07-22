"""Normalize an FFLogs fight blob into the pull.json shape shared with BMR replays."""

from __future__ import annotations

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


def normalize_fight(
    fight: dict, reference: ReferenceAnchors, min_confidence: float = 0.5
) -> NormalizeResult:
    """Schema-valid pull dict from a fight blob, or an explicit skip with reason."""
    anchor = anchor_fight(fight["enemy_casts"], reference, fight["start"])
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

    comp = []
    for actor in fight["actors"]:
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
                "slot": len(comp),
            }
        )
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
                        "curHp": int(max_hp),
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

    pull = {
        "meta": {
            "schemaVersion": "2",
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
            "waymarks": {},
        },
        "timeline": timeline,
        "tracks": [],
        "casts": casts,
        "damageEvents": damage_events,
        "deaths": [],
    }
    return NormalizeResult(pull, anchor.confidence, None)
