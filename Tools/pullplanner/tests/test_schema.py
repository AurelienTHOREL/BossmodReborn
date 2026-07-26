import json
from pathlib import Path

import pytest

from pullplanner.schema import PullValidationError, load_pull

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def test_load_pull_valid_fixture():
    pull = load_pull(FIXTURE)
    assert pull["meta"]["outcome"] == "wipe"
    assert len(pull["timeline"]) == 2
    assert pull["damageEvents"][0]["targets"][0]["taken"] == 85000


def test_load_pull_rejects_missing_section(tmp_path):
    broken = json.loads(FIXTURE.read_text())
    del broken["damageEvents"]
    p = tmp_path / "broken.json"
    p.write_text(json.dumps(broken))
    with pytest.raises(PullValidationError, match="damageEvents"):
        load_pull(p)


def test_load_pull_rejects_bad_outcome(tmp_path):
    broken = json.loads(FIXTURE.read_text())
    broken["meta"]["outcome"] = "victory"
    p = tmp_path / "broken.json"
    p.write_text(json.dumps(broken))
    with pytest.raises(PullValidationError, match="outcome"):
        load_pull(p)


def test_load_pull_round_trips_icons(tmp_path):
    pull = load_pull(FIXTURE)
    (icon,) = pull["icons"]
    assert icon == {
        "t": 22.0,
        "stateId": 32,
        "iconId": 716,
        "sourceId": 268435457,
        "targetId": 268435457,
    }


def test_load_pull_rejects_schema_v2_payload(tmp_path):
    """Icons drive shape-dependent mechanics; a stale v2 pull must fail loudly, not mine zero."""
    stale = json.loads(FIXTURE.read_text())
    stale["meta"]["schemaVersion"] = "2"
    del stale["icons"]
    p = tmp_path / "stale.json"
    p.write_text(json.dumps(stale))
    with pytest.raises(PullValidationError):
        load_pull(p)


def test_load_pull_rejects_missing_icons(tmp_path):
    broken = json.loads(FIXTURE.read_text())
    del broken["icons"]
    p = tmp_path / "broken.json"
    p.write_text(json.dumps(broken))
    with pytest.raises(PullValidationError, match="icons"):
        load_pull(p)


def test_load_pull_rejects_invalid_json(tmp_path):
    p = tmp_path / "broken.json"
    p.write_text("{not json")
    with pytest.raises(PullValidationError, match="broken.json"):
        load_pull(p)
