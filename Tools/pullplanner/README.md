# pullplanner

Offline plan-generation pipeline (spec: `docs/superpowers/specs/2026-07-19-pullplanner-design.md`).
Phase 1: ingest BMR replays via `Tools/ReplayDump` into a duckdb-indexed pull database and
report per-state damage timelines.

    uv sync
    uv run pullplanner ingest --replay-dir <bmr replay folder> --data-dir out
    uv run pullplanner report --data-dir out --module M09SVampFatale
    uv run pullplanner mitplan --data-dir out --module DMU --json-out out/dmu-mitplan.json
    uv run pullplanner mitplan --data-dir out --module DMU --audit   # grow actions.yaml from your replays
    /bmr mitplan out/dmu-mitplan.json  # import in-game with /bmr mitplan <path to json>
    uv run pullplanner fflogs --data-dir out --module DMU --encounter-id <fflogs id> --top 20

- `out/pulls.duckdb` — index (idempotent: unchanged logs are skipped on re-run; delete the
  db to force full re-ingestion). `out/pulls/*.json` — extracted pulls.
- Contract: `pullplanner/schema/pull.schema.json`; every pull is validated on load.
- `REPLAYDUMP_CMD` overrides the extractor invocation (default: `dotnet run --project ../ReplayDump -c Release --`).
- `mitplan` solves cooldown coverage per mechanic (CP-SAT; exit 2 = honest "toolkit can't cover
  these hits" with per-hit deficits). `pullplanner/mitigation/actions.yaml` is user-maintained
  data — verify percentages in-game; `--audit` shows observed casts the table lacks. Known
  limitation: tool durations aren't modeled — one cast covering multiple clustered hits is
  counted once per hit, so UNSATISFIABLE may overstate deficits for hits closer together than
  a tool's duration (phase-2b item, alongside the audit casts/minute discriminator).
- `fflogs` ingests top-ranked kills as pulls (state-anchored against your own replays; fights
  that can't be anchored with ≥0.5 confidence are skipped with a reason). `mitplan` then blends
  them into the damage profile and, unless `--no-prior`, biases assignments toward what top
  kills actually used. Raw API responses cache forever under `out/fflogs-cache/`. A mechanic
  seen with different damage types across BMR and fflogs sources degrades to `special` typing
  (conservative min(phys, mag) mitigation coverage; may slightly underestimate unmit on hits
  covered by a typed status).
- Dev: `uv run pytest`, `uv run ruff check .`, `uv run ty check`.

Next phases (not yet implemented): movement clustering, `ReplayDump validate`.
