import json
from pathlib import Path

from pullplanner.ingest.fflogs_norm import FFLOGS_JOB_MAP, normalize_fight
from pullplanner.mitigation.anchor import build_reference
from pullplanner.schema import load_pull

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def reference():
    pull = json.loads(FIXTURE.read_text())
    pull["casts"] = [
        {
            "aid": 40001,
            "sourceId": 1,
            "player": False,
            "start": 15.0,
            "resolve": 20.0,
            "stateId": 32,
            "sourcePosStart": [0, 0, 0],
            "headingStart": 0.0,
            "sourcePosResolve": [0, 0, 0],
            "headingResolve": 0.0,
            "targetId": None,
            "targetLoc": None,
        },
    ]
    return build_reference([pull])


def fight(kill: bool = True, cast_aid: int = 40001) -> dict:
    return {
        "code": "AAA",
        "fight": 7,
        "start": 1000,
        "end": 301000,
        "kill": kill,
        "duration": 300000,
        "actors": [
            {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
            {"id": 2, "name": "Heal One", "server": "X", "subType": "Sage"},
            {"id": 3, "name": "M One", "server": "X", "subType": "Monk"},
            {"id": 4, "name": "R One", "server": "X", "subType": "Machinist"},
        ],
        "enemy_casts": [{"timestamp": 15000, "abilityGameID": cast_aid}],
        "player_casts": [{"timestamp": 20000, "abilityGameID": 7535, "sourceID": 1}],
        "damage_taken": [
            {
                "timestamp": 21000,
                "abilityGameID": 40001,
                "targetID": 1,
                "amount": 90000,
                "absorbed": 5000,
                "unmitigatedAmount": 120000,
                "maxHitPoints": 168000,
            },
            {
                "timestamp": 21000,
                "abilityGameID": 40001,
                "targetID": 2,
                "amount": 80000,
                "absorbed": 0,
            },
        ],
    }


def test_normalize_produces_schema_valid_pull(tmp_path):
    result = normalize_fight(fight(), reference())
    assert result.pull is not None
    p = tmp_path / "f.json"
    p.write_text(json.dumps(result.pull))
    pull = load_pull(p)  # raises if schema-invalid
    assert pull["meta"]["source"] == "fflogs"
    assert pull["meta"]["outcome"] == "kill"
    assert pull["meta"]["replayPath"] == "fflogs://AAA/7"
    tank = pull["meta"]["comp"][0]
    assert (tank["class"], tank["role"]) == ("WAR", "Tank")


def test_normalize_uses_unmitigated_and_falls_back():
    result = normalize_fight(fight(), reference())
    assert result.pull is not None
    targets = {t["id"]: t for ev in result.pull["damageEvents"] for t in ev["targets"]}
    assert targets[1]["taken"] == 120000  # unmitigatedAmount wins
    assert targets[1]["statuses"] == []  # reversal identity
    assert targets[2]["taken"] == 80000  # amount + absorbed fallback
    assert targets[1]["maxHp"] == 168000


def test_damage_anchored_to_latest_enemy_cast_state():
    result = normalize_fight(fight(), reference())
    assert result.pull is not None
    assert all(ev["stateId"] == 32 for ev in result.pull["damageEvents"])
    assert result.pull["casts"][0]["stateId"] == 32  # player cast after the anchor


def test_low_confidence_fight_skipped():
    result = normalize_fight(fight(cast_aid=99999), reference())
    assert result.pull is None
    assert "confidence" in (result.skipped_reason or "")


def test_job_map_covers_tanks_healers():
    assert FFLOGS_JOB_MAP["DarkKnight"] == ("DRK", "Tank")
    assert FFLOGS_JOB_MAP["WhiteMage"] == ("WHM", "Healer")
    assert len(FFLOGS_JOB_MAP) >= 21
