# pullplanner

Offline plan-generation pipeline (spec: `docs/superpowers/specs/2026-07-19-pullplanner-design.md`).
Phase 1: ingest BMR replays via `Tools/ReplayDump` into a duckdb-indexed pull database and
report per-state damage timelines.

    uv sync
    uv run pullplanner ingest --replay-dir <bmr replay folder> --data-dir out
    uv run pullplanner report --data-dir out --module M09SVampFatale

- `out/pulls.duckdb` — index (idempotent: unchanged logs are skipped on re-run; delete the
  db to force full re-ingestion). `out/pulls/*.json` — extracted pulls.
- Contract: `pullplanner/schema/pull.schema.json`; every pull is validated on load.
- `REPLAYDUMP_CMD` overrides the extractor invocation (default: `dotnet run --project ../ReplayDump -c Release --`).
- Dev: `uv run pytest`, `uv run ruff check .`, `uv run ty check`.

Next phases (not yet implemented): FFLogs ingestion (builds on `Tools/fflogs_positions`),
mitigation CP-SAT solver, movement clustering, `ReplayDump validate`.
