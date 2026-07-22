from pathlib import Path

import pytest

from pullplanner.mitigation.tables import MitAction, TableValidationError, load_tables


def test_default_table_loads_and_indexes():
    tables = load_tables()
    reprisal = tables.action_for_aid(7535)
    assert reprisal is not None
    assert isinstance(reprisal, MitAction)
    assert reprisal.name == "Reprisal"
    assert reprisal.scope == "party"
    assert 0.0 < reprisal.mit_phys < 1.0
    assert tables.action_for_status(1193) is reprisal
    assert tables.action_for_aid(999999999) is None


def test_all_entries_have_positive_cooldown_and_valid_scope():
    tables = load_tables()
    assert len(tables.actions) >= 8
    for a in tables.actions:
        assert a.cooldown > 0, a.name
        assert a.duration > 0, a.name
        assert a.scope in ("party", "self", "target"), a.name
        assert 0.0 <= a.mit_phys < 1.0, a.name
        assert 0.0 <= a.mit_mag < 1.0, a.name
        assert a.shield_potency >= 0, a.name
        # entry must do something
        assert a.mit_phys > 0 or a.mit_mag > 0 or a.shield_potency > 0, a.name


def test_mit_for_selects_by_damage_type():
    tables = load_tables()
    feint = tables.action_for_aid(7549)
    assert feint is not None
    assert feint.mit_for("phys") == feint.mit_phys > feint.mit_mag
    assert feint.mit_for("mag") == feint.mit_mag
    assert feint.mit_for("special") == min(feint.mit_phys, feint.mit_mag)
    magick_barrier = tables.action_for_aid(25857)
    assert magick_barrier is not None
    assert magick_barrier.mit_for("phys") == 0.0  # magic-only tool is worthless on phys hits
    assert magick_barrier.mit_for("special") == 0.0


def test_malformed_table_raises_with_context(tmp_path: Path):
    bad = tmp_path / "bad.yaml"
    bad.write_text("actions:\n  - aid: 1\n    name: NoJob\n")
    with pytest.raises(TableValidationError, match="NoJob"):
        load_tables(bad)


def test_duplicate_aid_rejected(tmp_path: Path):
    row = (
        "  - {aid: 7535, name: A, job: ALL, scope: party, mit_phys: 0.1, mit_mag: 0.1,"
        " shield_potency: 0, duration: 10, cooldown: 60, status_id: 1193}\n"
    )
    dup = tmp_path / "dup.yaml"
    dup.write_text("actions:\n" + row + row)
    with pytest.raises(TableValidationError, match="duplicate"):
        load_tables(dup)


def test_non_mapping_row_rejected(tmp_path: Path):
    bad = tmp_path / "bad_row.yaml"
    bad.write_text("actions:\n  - just a string\n")
    with pytest.raises(TableValidationError, match="not a mapping"):
        load_tables(bad)


def test_negative_shield_potency_rejected(tmp_path: Path):
    row = (
        "  - {aid: 1, name: Neg, job: ALL, scope: party, mit_phys: 0.1, mit_mag: 0.1,"
        " shield_potency: -5, duration: 10, cooldown: 60, status_id: 2}\n"
    )
    bad = tmp_path / "neg_shield.yaml"
    bad.write_text("actions:\n" + row)
    with pytest.raises(TableValidationError, match="negative"):
        load_tables(bad)
