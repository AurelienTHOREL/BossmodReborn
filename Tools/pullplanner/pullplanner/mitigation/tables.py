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
        "shield_potency",
        "duration",
        "cooldown",
        "status_id",
    }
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
    shield_potency: int
    duration: float
    cooldown: float
    status_id: int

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
        action = MitAction(
            aid=int(row["aid"]),
            name=str(row["name"]),
            job=str(row["job"]),
            scope=str(row["scope"]),
            mit_phys=float(row["mit_phys"]),
            mit_mag=float(row["mit_mag"]),
            shield_potency=int(row["shield_potency"]),
            duration=float(row["duration"]),
            cooldown=float(row["cooldown"]),
            status_id=int(row["status_id"]),
        )
        if action.scope not in _SCOPES:
            raise TableValidationError(f"{src.name}: '{label}' has invalid scope '{action.scope}'")
        for field_name, mit in (("mit_phys", action.mit_phys), ("mit_mag", action.mit_mag)):
            if not 0.0 <= mit < 1.0:
                raise TableValidationError(
                    f"{src.name}: '{label}' {field_name} out of range: {mit}"
                )
        if action.cooldown <= 0 or action.duration <= 0:
            raise TableValidationError(f"{src.name}: '{label}' needs positive duration/cooldown")
        if action.shield_potency < 0:
            raise TableValidationError(f"{src.name}: '{label}' negative shield_potency")
        if action.mit_phys == 0.0 and action.mit_mag == 0.0 and action.shield_potency == 0:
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
