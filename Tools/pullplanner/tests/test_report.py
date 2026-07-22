import json
from pathlib import Path

from pullplanner.emit.report import damage_report

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def load_fixture() -> dict:
    return json.loads(FIXTURE.read_text())


def test_report_lists_states_in_order_with_damage():
    report = damage_report([load_fixture(), load_fixture()])
    assert "# Damage report" in report
    assert "M09SVampFatale" in report
    assert "2 pulls" in report

    intro = report.index("Intro")
    stomp = report.index("VampStomp")
    assert intro < stomp  # timeline order preserved

    assert "40001" in report  # damaging aid appears
    assert "85,000" in report  # median per-target damage formatted
    assert "deaths: 2" in report  # 1 death per pull x 2 pulls, VampStomp state


def test_report_flags_events_absent_from_some_pulls():
    short = load_fixture()
    short["timeline"] = short["timeline"][:1]
    short["damageEvents"] = []
    short["deaths"] = []
    report = damage_report([load_fixture(), short])
    assert "1/2" in report  # VampStomp only reached in one pull


def test_report_does_not_mutate_input():
    pull = load_fixture()
    snapshot = json.dumps(pull, sort_keys=True)
    damage_report([pull])
    assert json.dumps(pull, sort_keys=True) == snapshot


def test_report_warns_on_mixed_extractor_versions():
    a = load_fixture()
    b = load_fixture()
    b["meta"] = {**b["meta"], "extractorSha": "def5678"}
    report = damage_report([a, b])
    assert "extractor versions" in report  # spec: warn when pulls span module versions


def test_report_single_version_has_no_warning():
    assert "extractor versions" not in damage_report([load_fixture()])


def test_report_empty_pull_list():
    assert "no pulls" in damage_report([])
