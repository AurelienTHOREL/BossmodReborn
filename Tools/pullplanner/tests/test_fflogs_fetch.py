import json

import pytest

from pullplanner.ingest import fflogs
from pullplanner.ingest.fflogs import fetch_top_fights, load_credentials
from pullplanner.ingest.fflogs_client import FFLogsError


class FakeClient:
    def __init__(self, responses: list[dict]):
        self.responses = list(responses)
        self.calls: list[tuple[str, dict | None]] = []

    def graphql(self, query: str, variables: dict | None = None) -> dict:
        self.calls.append((query, variables))
        return self.responses.pop(0)

    def wait_for_points(self) -> None:  # pragma: no cover - no-op in tests
        pass


def rankings_response(entries: list[tuple[str, int]], more: bool = False) -> dict:
    return {
        "worldData": {
            "encounter": {
                "fightRankings": {
                    "rankings": [
                        {"report": {"code": c, "fightID": f}, "duration": 300000}
                        for c, f in entries
                    ],
                    "hasMorePages": more,
                }
            }
        }
    }


def fight_meta_response() -> dict:
    return {
        "reportData": {
            "report": {
                "fights": [
                    {
                        "id": 7,
                        "startTime": 1000,
                        "endTime": 301000,
                        "kill": True,
                        "friendlyPlayers": [1, 2],
                    }
                ],
                "masterData": {
                    "actors": [
                        {
                            "id": 1,
                            "name": "Tank One",
                            "server": "X",
                            "subType": "Warrior",
                            "icon": "Warrior",
                        },
                        {
                            "id": 2,
                            "name": "Heal One",
                            "server": "X",
                            "subType": "Sage",
                            "icon": "Sage",
                        },
                    ]
                },
            }
        }
    }


def events_response(data: list[dict]) -> dict:
    return {"reportData": {"report": {"events": {"data": data, "nextPageTimestamp": None}}}}


def test_load_credentials_env_first(monkeypatch, tmp_path):
    monkeypatch.setenv("FFLOGS_CLIENT_ID", "id-env")
    monkeypatch.setenv("FFLOGS_CLIENT_SECRET", "sec-env")
    assert load_credentials(tmp_path / "missing.env") == ("id-env", "sec-env")


def test_load_credentials_dotenv_fallback(monkeypatch, tmp_path):
    monkeypatch.delenv("FFLOGS_CLIENT_ID", raising=False)
    monkeypatch.delenv("FFLOGS_CLIENT_SECRET", raising=False)
    env = tmp_path / ".env"
    env.write_text("FFLOGS_CLIENT_ID=id-file\nFFLOGS_CLIENT_SECRET=sec-file\n")
    assert load_credentials(env) == ("id-file", "sec-file")


def test_load_credentials_missing_raises(monkeypatch, tmp_path):
    monkeypatch.delenv("FFLOGS_CLIENT_ID", raising=False)
    monkeypatch.delenv("FFLOGS_CLIENT_SECRET", raising=False)
    with pytest.raises(FFLogsError, match="FFLOGS_CLIENT_ID"):
        load_credentials(tmp_path / "missing.env")


def test_fetch_top_fights_dedups_and_caches(tmp_path):
    client = FakeClient(
        [
            rankings_response([("AAA", 7), ("AAA", 7), ("BBB", 3)]),
            # fight AAA/7: meta + 4 event streams
            fight_meta_response(),
            events_response([{"timestamp": 2000, "abilityGameID": 40001, "sourceID": 9}]),
            events_response([{"timestamp": 2500, "abilityGameID": 7535, "sourceID": 1}]),
            events_response(
                [
                    {
                        "timestamp": 2600,
                        "abilityGameID": 40001,
                        "targetID": 1,
                        "amount": 90000,
                        "absorbed": 5000,
                        "unmitigatedAmount": 120000,
                    }
                ]
            ),
            events_response([]),
            # fight BBB/3
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([]),
        ]
    )
    fights = fetch_top_fights(client, 99, top=2, cache_dir=tmp_path)
    assert [(f["code"], f["fight"]) for f in fights] == [("AAA", 7), ("BBB", 3)]
    assert fights[0]["enemy_casts"][0]["abilityGameID"] == 40001
    assert fights[0]["damage_taken"][0]["unmitigatedAmount"] == 120000
    assert (tmp_path / "AAA_7_v3.json").exists()

    # second run: rankings query only, fights come from cache
    client2 = FakeClient([rankings_response([("AAA", 7), ("BBB", 3)])])
    fights2 = fetch_top_fights(client2, 99, top=2, cache_dir=tmp_path)
    assert len(client2.calls) == 1
    assert fights2[0]["damage_taken"][0]["amount"] == 90000


def test_fetch_top_fights_pages_until_enough_unique_fights(tmp_path):
    client = FakeClient(
        [
            rankings_response([("AAA", 7), ("AAA", 7)], more=True),
            rankings_response([("BBB", 3)]),
            # fight AAA/7
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([]),
            # fight BBB/3
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([]),
        ]
    )
    fights = fetch_top_fights(client, 99, top=2, cache_dir=tmp_path)
    assert [(f["code"], f["fight"]) for f in fights] == [("AAA", 7), ("BBB", 3)]
    rankings_calls = [c for c in client.calls if "fightRankings" in c[0]]
    assert len(rankings_calls) == 2


def test_fetch_top_fights_recovers_from_corrupt_cache(tmp_path):
    cache_file = tmp_path / "AAA_7_v3.json"
    cache_file.write_text("{not valid json")
    client = FakeClient(
        [
            rankings_response([("AAA", 7)]),
            fight_meta_response(),
            events_response([{"timestamp": 2000, "abilityGameID": 40001, "sourceID": 9}]),
            events_response([]),
            events_response([]),
            events_response([]),
        ]
    )
    fights = fetch_top_fights(client, 99, top=1, cache_dir=tmp_path)
    assert fights[0]["enemy_casts"][0]["abilityGameID"] == 40001
    assert len(client.calls) == 6
    assert json.loads(cache_file.read_text())["code"] == "AAA"


def test_fetch_fight_blob_has_friendly_players():
    client = FakeClient(
        [
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([]),
        ]
    )
    fight = fflogs._fetch_fight(client, "AAA", 7, None)
    assert fight["friendly_players"] == [1, 2]


def test_event_query_requests_resources_and_deaths():
    client = FakeClient(
        [
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([]),
        ]
    )
    fflogs._fetch_fight(client, "AAA", 7, None)
    event_queries = [q for q, _ in client.calls if "events(" in q]
    assert event_queries
    assert all("includeResources: true" in q for q in event_queries)
    death_calls = [v for _, v in client.calls if v is not None and v.get("dataType") == "Deaths"]
    assert death_calls and death_calls[0]["hostility"] == "Friendlies"


def test_fetch_fight_blob_has_deaths_key():
    client = FakeClient(
        [
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([{"targetID": 1, "timestamp": 2000, "killingAbilityGameID": 40001}]),
        ]
    )
    fight = fflogs._fetch_fight(client, "AAA", 7, None)
    assert "deaths" in fight
    assert fight["deaths"][0]["killingAbilityGameID"] == 40001


def report_fights_response(entries: list[tuple[int, bool, int]]) -> dict:
    return {
        "reportData": {
            "report": {
                "fights": [
                    {"id": fid, "startTime": 0, "endTime": 1000, "kill": kill, "encounterID": enc}
                    for fid, kill, enc in entries
                ]
            }
        }
    }


def test_fetch_report_fights_filters_encounter_and_kills(tmp_path):
    client = FakeClient(
        [
            report_fights_response([(1, True, 99), (2, False, 99), (3, True, 42)]),
            # only fight 1 matches kill=True and encounterID=99
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([]),
        ]
    )
    fights = fflogs.fetch_report_fights(client, "AAA", 99, tmp_path)
    assert [f["fight"] for f in fights] == [1]
    assert (tmp_path / "AAA_1_v3.json").exists()


def test_top_fights_cache_uses_v3_suffix(tmp_path):
    client = FakeClient(
        [
            rankings_response([("AAA", 7)]),
            fight_meta_response(),
            events_response([]),
            events_response([]),
            events_response([]),
            events_response([]),
        ]
    )
    fflogs.fetch_top_fights(client, 99, 1, tmp_path)
    assert list(tmp_path.glob("*_v3.json"))
