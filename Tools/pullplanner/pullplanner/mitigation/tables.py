"""Mitigation action table: user-maintained YAML describing each cooldown's effect."""

from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path

import yaml

_DEFAULT_PATH = Path(__file__).parent / "actions.yaml"
_REQUIRED_KEYS = frozenset(
    {
        "aid",
        "name",
        "job",
        "scope",
        "mit_phys",
        "mit_mag",
        "duration",
        "cooldown",
        "status_id",
    }
)
# Effects most rows do not have; absent means zero, which keeps the common row short.
_OPTIONAL_KEYS = frozenset(
    {"shield_max_hp_pct", "shield_potency", "max_hp_buff_pct", "non_stacking_group"}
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
    mit_phys: float
    mit_mag: float
    duration: float
    cooldown: float
    status_id: int
    # Barrier as a fraction of the target's max HP (The Blackest Night, Manaward, Shake It Off).
    shield_max_hp_pct: float = 0.0
    # Barrier derived from cure potency instead (Divine Benison, Haima, Guardian). A genuinely
    # different game mechanic from the above, not an alternate spelling of it — a few tools have
    # neither, and none have both.
    shield_potency: int = 0
    # Fraction by which the tool raises max HP (Thrill of Battle, Protraction, Great Nebula).
    # Not mitigation in game, but exactly equivalent here because survivability is measured
    # against threshold * max_hp; see solver._pair_bp and profile._base_max_hp.
    max_hp_buff_pct: float = 0.0
    # Tools the game forbids from stacking with each other (Reprisal from two tanks,
    # Troubadour/Tactician/Shield Samba, Kerachole/Taurochole). The solver picks at most
    # one member of a group per event; None means the tool stacks with everything.
    non_stacking_group: str | None = None

    def mit_for(self, dmg_type: str) -> float:
        """Mitigation fraction against a damage type; unknown/mixed ('special') takes the
        conservative minimum, matching how special (unaspected) damage ignores typed mits."""
        if dmg_type == "phys":
            return self.mit_phys
        if dmg_type == "mag":
            return self.mit_mag
        return min(self.mit_phys, self.mit_mag)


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
        if not isinstance(row, dict):
            raise TableValidationError(f"{src.name}: entry {row!r} is not a mapping")
        label = str(row.get("name", row))
        missing = _REQUIRED_KEYS - row.keys()
        if missing:
            raise TableValidationError(f"{src.name}: entry '{label}' missing {sorted(missing)}")
        unknown = row.keys() - _REQUIRED_KEYS - _OPTIONAL_KEYS
        if unknown:
            raise TableValidationError(f"{src.name}: entry '{label}' has unknown {sorted(unknown)}")
        group = row.get("non_stacking_group")
        action = MitAction(
            aid=int(row["aid"]),
            name=str(row["name"]),
            job=str(row["job"]),
            scope=str(row["scope"]),
            mit_phys=float(row["mit_phys"]),
            mit_mag=float(row["mit_mag"]),
            duration=float(row["duration"]),
            cooldown=float(row["cooldown"]),
            status_id=int(row["status_id"]),
            shield_max_hp_pct=float(row.get("shield_max_hp_pct", 0.0)),
            shield_potency=int(row.get("shield_potency", 0)),
            max_hp_buff_pct=float(row.get("max_hp_buff_pct", 0.0)),
            non_stacking_group=None if group is None else str(group),
        )
        if action.scope not in _SCOPES:
            raise TableValidationError(f"{src.name}: '{label}' has invalid scope '{action.scope}'")
        ranged = (
            ("mit_phys", action.mit_phys),
            ("mit_mag", action.mit_mag),
            ("shield_max_hp_pct", action.shield_max_hp_pct),
            ("max_hp_buff_pct", action.max_hp_buff_pct),
        )
        for field_name, value in ranged:
            if not 0.0 <= value < 1.0:
                raise TableValidationError(
                    f"{src.name}: '{label}' {field_name} out of range: {value}"
                )
        if action.cooldown <= 0 or action.duration <= 0:
            raise TableValidationError(f"{src.name}: '{label}' needs positive duration/cooldown")
        if action.shield_potency < 0:
            raise TableValidationError(f"{src.name}: '{label}' negative shield_potency")
        if action.shield_max_hp_pct > 0.0 and action.shield_potency > 0:
            raise TableValidationError(
                f"{src.name}: '{label}' declares both barrier kinds; pick the one the game uses"
            )
        if not any(
            (
                action.mit_phys,
                action.mit_mag,
                action.shield_max_hp_pct,
                action.shield_potency,
                action.max_hp_buff_pct,
            )
        ):
            raise TableValidationError(f"{src.name}: '{label}' mitigates nothing")
        actions.append(action)

    by_aid: dict[int, MitAction] = {}
    by_status: dict[int, MitAction] = {}
    for a in actions:
        if a.aid in by_aid:
            raise TableValidationError(f"{src.name}: duplicate aid {a.aid} ('{a.name}')")
        if a.status_id in by_status:
            raise TableValidationError(
                f"{src.name}: duplicate status_id {a.status_id} ('{a.name}')"
            )
        by_aid[a.aid] = a
        by_status[a.status_id] = a

    return MitTables(actions=tuple(actions), _by_aid=by_aid, _by_status=by_status)
