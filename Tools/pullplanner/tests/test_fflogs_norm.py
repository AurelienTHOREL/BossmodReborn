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


def fight(
    kill: bool = True,
    cast_aid: int = 40001,
    actors: list[dict] | None = None,
    enemy_casts: list[dict] | None = None,
    player_casts: list[dict] | None = None,
    damage_taken: list[dict] | None = None,
    deaths: list[dict] | None = None,
    friendly_players: list[int] | None = None,
) -> dict:
    blob = {
        "code": "AAA",
        "fight": 7,
        "start": 1000,
        "end": 301000,
        "kill": kill,
        "duration": 300000,
        "actors": actors
        if actors is not None
        else [
            {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
            {"id": 2, "name": "Heal One", "server": "X", "subType": "Sage"},
            {"id": 3, "name": "M One", "server": "X", "subType": "Monk"},
            {"id": 4, "name": "R One", "server": "X", "subType": "Machinist"},
        ],
        "enemy_casts": enemy_casts
        if enemy_casts is not None
        else [{"timestamp": 15000, "abilityGameID": cast_aid}],
        "player_casts": player_casts
        if player_casts is not None
        else [{"timestamp": 20000, "abilityGameID": 7535, "sourceID": 1}],
        "damage_taken": damage_taken
        if damage_taken is not None
        else [
            {
                "timestamp": 21000,
                "abilityGameID": 40001,
                "targetID": 1,
                "amount": 90000,
                "absorbed": 5000,
                "unmitigatedAmount": 120000,
                "targetResources": {"hitPoints": 150000, "maxHitPoints": 168000},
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
    if deaths is not None:
        blob["deaths"] = deaths
    if friendly_players is not None:
        blob["friendly_players"] = friendly_players
    return blob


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
    assert targets[1]["maxHp"] == 168000  # from targetResources, where the API puts it
    assert targets[1]["curHp"] == 150000
    assert targets[2]["maxHp"] == 0  # no resources on the row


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


def test_tracks_decoded_from_resources():
    f = fight(
        player_casts=[
            {
                "timestamp": 6000,  # start(1000) + 5000ms -> t=5.0s
                "abilityGameID": 7535,
                "sourceID": 1,
                "sourceResources": {"x": 10300, "y": 9400},
            }
        ],
    )
    result = normalize_fight(f, reference())
    assert result.pull is not None
    player_tracks = [t for t in result.pull["tracks"] if t["player"]]
    assert len(player_tracks) == 1
    track = player_tracks[0]
    assert track["id"] == 1
    assert track["oid"] == 0
    assert len(track["samples"]) == 1
    sample = track["samples"][0]
    assert sample["t"] == 5.0
    assert sample["pos"] == [103.0, 0.0, 94.0]
    assert sample["heading"] == 0.0
    assert sample["stateId"] == 0  # t=5s precedes the 14s (15000ms) anchor


def test_zero_zero_resource_rejected():
    f = fight(
        player_casts=[
            {
                "timestamp": 6000,
                "abilityGameID": 7535,
                "sourceID": 1,
                "sourceResources": {"x": 0, "y": 0},
            }
        ],
    )
    result = normalize_fight(f, reference())
    assert result.pull is not None
    assert result.pull["tracks"] == []


def test_boss_track_from_enemy_cast_resources():
    f = fight(
        enemy_casts=[
            {
                "timestamp": 15000,
                "abilityGameID": 40001,
                "sourceID": 100,
                "sourceResources": {"x": 10000, "y": 10000},
            }
        ],
    )
    result = normalize_fight(f, reference())
    assert result.pull is not None
    boss_tracks = [t for t in result.pull["tracks"] if not t["player"]]
    assert len(boss_tracks) == 1
    track = boss_tracks[0]
    assert track["id"] == 100
    assert track["oid"] == 0
    assert track["player"] is False
    assert track["samples"][0]["pos"] == [100.0, 0.0, 100.0]


def test_deaths_mapped_with_state():
    f = fight(deaths=[{"targetID": 2, "timestamp": 20000, "killingAbilityGameID": 90001}])
    result = normalize_fight(f, reference())
    assert result.pull is not None
    assert result.pull["deaths"] == [
        {"id": 2, "t": 19.0, "stateId": 32, "pos": [0.0, 0.0, 0.0], "killingAid": 90001}
    ]


def test_death_killing_aid_falls_back_when_present_but_null():
    f = fight(
        deaths=[
            {
                "targetID": 2,
                "timestamp": 20000,
                "killingAbilityGameID": None,
                "abilityGameID": 555,
            }
        ]
    )
    result = normalize_fight(f, reference())
    assert result.pull is not None
    assert result.pull["deaths"][0]["killingAid"] == 555


def test_death_killing_aid_none_when_both_keys_missing():
    f = fight(deaths=[{"targetID": 2, "timestamp": 20000}])
    result = normalize_fight(f, reference())
    assert result.pull is not None
    assert result.pull["deaths"][0]["killingAid"] is None


def test_mt_is_tank_with_more_hits_taken():
    actors = [
        {"id": 2, "name": "Tank Two", "server": "X", "subType": "Warrior"},
        {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
        {"id": 3, "name": "Heal One", "server": "X", "subType": "Sage"},
        {"id": 5, "name": "M One", "server": "X", "subType": "Monk"},
    ]
    damage_taken = [
        {"timestamp": 21000, "targetID": 1, "abilityGameID": 40001, "amount": 1000}
        for _ in range(30)
    ] + [
        {"timestamp": 21000, "targetID": 2, "abilityGameID": 40001, "amount": 1000}
        for _ in range(4)
    ]
    f = fight(actors=actors, damage_taken=damage_taken)
    result = normalize_fight(f, reference())
    assert result.pull is not None
    comp = result.pull["meta"]["comp"]
    mt = next(m for m in comp if m["slot"] == 0)
    assert mt["id"] == 1


def test_pairs_ordered_by_angle():
    # arena center from the fixture is [100.0, 100.0]; west (x=90) sorts before east (x=110)
    actors = [
        {"id": 21, "name": "Heal East", "server": "X", "subType": "Sage"},
        {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
        {"id": 20, "name": "Heal West", "server": "X", "subType": "Sage"},
        {"id": 3, "name": "M One", "server": "X", "subType": "Monk"},
    ]
    player_casts = [
        {
            "timestamp": 6000,
            "abilityGameID": 1,
            "sourceID": 20,
            "sourceResources": {"x": 9000, "y": 10000},
        },
        {
            "timestamp": 6000,
            "abilityGameID": 1,
            "sourceID": 21,
            "sourceResources": {"x": 11000, "y": 10000},
        },
    ]
    f = fight(actors=actors, player_casts=player_casts, damage_taken=[])
    result = normalize_fight(f, reference())
    assert result.pull is not None
    comp = result.pull["meta"]["comp"]
    west_slot = next(m["slot"] for m in comp if m["id"] == 20)
    east_slot = next(m["slot"] for m in comp if m["id"] == 21)
    assert west_slot < east_slot


def test_arena_and_group_propagated(tmp_path):
    ref = reference()
    result = normalize_fight(fight(), ref, group="statics-a")
    assert result.pull is not None
    assert result.pull["meta"]["arena"] == ref.arena
    assert result.pull["meta"]["group"] == "statics-a"
    p = tmp_path / "f.json"
    p.write_text(json.dumps(result.pull))
    load_pull(p)  # raises if schema-invalid


def test_friendly_players_scopes_comp_and_suppresses_unmapped_warnings(capsys):
    actors = [
        {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
        {"id": 2, "name": "Tank Two", "server": "X", "subType": "Paladin"},
        {"id": 3, "name": "Heal One", "server": "X", "subType": "Sage"},
        {"id": 4, "name": "Heal Two", "server": "X", "subType": "Scholar"},
        {"id": 5, "name": "M One", "server": "X", "subType": "Monk"},
        {"id": 6, "name": "M Two", "server": "X", "subType": "Dragoon"},
        {"id": 7, "name": "R One", "server": "X", "subType": "Machinist"},
        {"id": 8, "name": "R Two", "server": "X", "subType": "Bard"},
        {"id": 9, "name": "Report Extra One", "server": "X", "subType": "UnknownJob"},
        {"id": 10, "name": "Report Extra Two", "server": "X", "subType": "AnotherUnknownJob"},
    ]
    f = fight(actors=actors, friendly_players=[1, 2, 3, 4, 5, 6, 7, 8])
    result = normalize_fight(f, reference())
    assert result.pull is not None
    comp_ids = {m["id"] for m in result.pull["meta"]["comp"]}
    assert comp_ids == {1, 2, 3, 4, 5, 6, 7, 8}
    assert capsys.readouterr().err == ""


def test_no_friendly_players_key_uses_all_mappable_actors(capsys):
    actors = [
        {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
        {"id": 2, "name": "Heal One", "server": "X", "subType": "Sage"},
        {"id": 3, "name": "M One", "server": "X", "subType": "Monk"},
        {"id": 4, "name": "R One", "server": "X", "subType": "Machinist"},
        {"id": 5, "name": "Report Extra", "server": "X", "subType": "UnknownJob"},
    ]
    f = fight(actors=actors)
    result = normalize_fight(f, reference())
    assert result.pull is not None
    comp_ids = {m["id"] for m in result.pull["meta"]["comp"]}
    assert comp_ids == {1, 2, 3, 4}
    assert "UnknownJob" in capsys.readouterr().err


def test_limit_break_actor_skipped_silently(capsys):
    actors = [
        {"id": 1, "name": "Tank One", "server": "X", "subType": "Warrior"},
        {"id": 2, "name": "Heal One", "server": "X", "subType": "Sage"},
        {"id": 3, "name": "M One", "server": "X", "subType": "Monk"},
        {"id": 4, "name": "R One", "server": "X", "subType": "Machinist"},
        {"id": 99, "name": "Limit Break", "server": "X", "subType": "LimitBreak"},
        {"id": 5, "name": "Report Extra", "server": "X", "subType": "UnknownJob"},
    ]
    f = fight(actors=actors, friendly_players=[1, 2, 3, 4, 99, 5])
    result = normalize_fight(f, reference())
    assert result.pull is not None
    comp_ids = {m["id"] for m in result.pull["meta"]["comp"]}
    assert 99 not in comp_ids
    err = capsys.readouterr().err
    assert "LimitBreak" not in err
    assert "UnknownJob" in err


def test_old_fixture_without_resources_still_normalizes(tmp_path):
    result = normalize_fight(fight(), reference())
    assert result.pull is not None
    assert result.pull["tracks"] == []
    assert result.pull["deaths"] == []
    p = tmp_path / "f.json"
    p.write_text(json.dumps(result.pull))
    load_pull(p)  # raises if schema-invalid
