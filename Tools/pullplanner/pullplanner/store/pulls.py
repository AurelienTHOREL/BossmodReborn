"""Duckdb-backed index of extracted pulls; pull payloads stay as pull.json files on disk."""

from __future__ import annotations

from datetime import UTC, datetime
from pathlib import Path
from types import TracebackType

import duckdb

_SCHEMA = """
CREATE TABLE IF NOT EXISTS pulls (
    key TEXT PRIMARY KEY,
    replay_path TEXT NOT NULL,
    module TEXT,
    status TEXT NOT NULL,
    error TEXT,
    json_path TEXT,
    outcome TEXT,
    duration REAL,
    extractor_sha TEXT,
    ingested_at TIMESTAMP NOT NULL
);
CREATE TABLE IF NOT EXISTS logs (
    path TEXT PRIMARY KEY,
    mtime DOUBLE NOT NULL,
    processed_at TIMESTAMP NOT NULL
);
"""


def pull_key(replay_path: str, module_type: str | None, encounter_index: int) -> str:
    """Unique pull identity: path|module|encounterIndex.

    Extends the plugin's LearningBackfill path|EncounterTypeFullName convention with the
    encounter index — one log holds many pulls of the same fight.
    """
    return f"{replay_path}|{module_type or '<none>'}|e{encounter_index}"


class PullStore:
    def __init__(self, db_path: Path) -> None:
        self._con = duckdb.connect(str(db_path))
        self._con.execute(_SCHEMA)

    def __enter__(self) -> PullStore:
        return self

    def __exit__(
        self,
        exc_type: type[BaseException] | None,
        exc: BaseException | None,
        tb: TracebackType | None,
    ) -> None:
        self.close()

    def close(self) -> None:
        self._con.close()

    def log_needs_processing(self, path: Path) -> bool:
        row = self._con.execute("SELECT mtime FROM logs WHERE path = ?", [str(path)]).fetchone()
        return row is None or row[0] != path.stat().st_mtime

    def mark_log_processed(self, path: Path) -> None:
        self._con.execute(
            "INSERT OR REPLACE INTO logs VALUES (?, ?, ?)",
            [str(path), path.stat().st_mtime, datetime.now(UTC)],
        )

    def record_ok(self, key: str, json_path: Path, meta: dict) -> None:
        sql = "INSERT OR REPLACE INTO pulls VALUES (?, ?, ?, 'ok', NULL, ?, ?, ?, ?, ?)"
        self._con.execute(
            sql,
            [
                key,
                meta["replayPath"],
                meta.get("moduleType"),
                str(json_path),
                meta["outcome"],
                meta["duration"],
                meta["extractorSha"],
                datetime.now(UTC),
            ],
        )

    def record_failed(self, key: str, replay_path: str, error: str) -> None:
        sql = (
            "INSERT OR REPLACE INTO pulls "
            "VALUES (?, ?, NULL, 'failed', ?, NULL, NULL, NULL, NULL, ?)"
        )
        self._con.execute(
            sql,
            [key, replay_path, error, datetime.now(UTC)],
        )

    def clear_failures_for_log(self, replay_path: str) -> None:
        """Remove failed rows for a replay log whose latest run superseded them."""
        self._con.execute(
            "DELETE FROM pulls WHERE status = 'failed' AND replay_path = ?", [replay_path]
        )

    def modules_matching(self, substring: str) -> list[str]:
        sql = (
            "SELECT DISTINCT module FROM pulls WHERE status = 'ok' "
            "AND module LIKE ? ORDER BY module"
        )
        rows = self._con.execute(
            sql,
            [f"%{substring}%"],
        ).fetchall()
        return [r[0] for r in rows]

    def pulls_for_module(self, module: str) -> list[Path]:
        sql = (
            "SELECT json_path FROM pulls WHERE status = 'ok' AND module = ? "
            "ORDER BY ingested_at, key"
        )
        rows = self._con.execute(sql, [module]).fetchall()
        return [Path(r[0]) for r in rows]

    def counts(self) -> dict[str, int]:
        rows = self._con.execute("SELECT status, COUNT(*) FROM pulls GROUP BY status").fetchall()
        result = {"ok": 0, "failed": 0}
        for status, n in rows:
            result[status] = n
        return result
