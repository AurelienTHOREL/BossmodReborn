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


def test_load_pull_rejects_invalid_json(tmp_path):
    p = tmp_path / "broken.json"
    p.write_text("{not json")
    with pytest.raises(PullValidationError, match="broken.json"):
        load_pull(p)
