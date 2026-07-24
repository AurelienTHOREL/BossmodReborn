"""Map FFLogs fight time onto module state ids using the user's own pulls as reference."""

from __future__ import annotations

from collections import Counter
from dataclasses import dataclass


@dataclass(frozen=True)
class ReferenceAnchors:
    by_key: dict[tuple[int, int], int]
    state_names: dict[int, str]
    module: str
    arena: dict | None = None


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
        enemy = sorted((c for c in pull["casts"] if not c["player"]), key=lambda c: c["start"])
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
    arena = next((a for p in pulls if (a := p["meta"].get("arena")) is not None), None)
    return ReferenceAnchors(by_key=by_key, state_names=names, module=module, arena=arena)


def anchor_fight(enemy_casts: list[dict], reference: ReferenceAnchors) -> AnchorResult:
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
