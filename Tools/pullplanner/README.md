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

- `out/pulls.duckdb` — index (idempotent: unchanged logs are skipped on re-run; `ingest --force`
  re-extracts them anyway). `out/pulls/*.json` — extracted pulls. Prefer `--force` over deleting
  the db after an extractor or schema change: a change to `PullExtractor` doesn't touch log
  mtimes, and deleting the db also drops fflogs-sourced pulls, whose json files `ingest` never
  re-indexes (re-run the `fflogs` command to get those back).
- Contract: `pullplanner/schema/pull.schema.json`; every pull is validated on load.
- `REPLAYDUMP_CMD` overrides the extractor invocation (default: `dotnet run --project ../ReplayDump -c Release --`).
- `mitplan` solves cooldown coverage per mechanic (CP-SAT; exit 2 = honest "toolkit can't cover
  these hits" with per-hit deficits). `pullplanner/mitigation/actions.yaml` is hand-maintained
  data at level-100 values, cross-checked against the game's Action/Status sheets; `--audit`
  shows observed casts the table lacks. A tool can reduce damage (`mit_phys`/`mit_mag`), raise
  max HP (`max_hp_buff_pct`), or put up a barrier — sized either as a fraction of max HP
  (`shield_max_hp_pct`, e.g. The Blackest Night) or from cure potency (`shield_potency`, e.g.
  Divine Benison). The two barrier kinds are alternatives and a row may set only one.
  Known limitations:
  - Tool durations aren't modeled — one cast covering multiple clustered hits is counted once
    per hit, so UNSATISFIABLE may overstate deficits for hits closer together than a tool's
    duration (phase-2b item, alongside the audit casts/minute discriminator).
  - Debuff tools (Reprisal/Feint/Addle/Dismantle) apply their status to the boss, not to the
    party, so `profile.py` can't see them when un-mitigating observed damage and will
    under-report unmit on hits they covered.
  - Potency barriers convert at a fixed 60 HP per potency (`solver._HP_PER_POTENCY`). Real
    absorption scales with the healer's gear, so those rows are the least trustworthy in the
    table; the max-HP-fraction barriers need no such constant.
  - GCD shields (Adloquium, Succor, Eukrasian Prognosis, Accession) are absent — they belong to
    the healing plan rather than the set of cooldowns the solver schedules.
  - Charges (Oblation, Radiant Aegis) and shared recasts (Bloodwhetting/Nascent Flash) are
    modeled as a single plain cooldown.
  - Self-scope cooldowns are credited only to the jobs a mechanic is observed to land on, and
    only one player's are counted per hit, because `unmitPerTarget` is per victim and two
    players' personals never pool. On a buster that hits both tanks this plans for one of them
    and under-reports the other — deliberately the safe direction. Fixing it properly needs
    per-target requirements rather than one per mechanic.
- `fflogs` ingests top-ranked kills as pulls (state-anchored against your own replays; fights
  that can't be anchored with ≥0.5 confidence are skipped with a reason). `mitplan` then blends
  them into the damage profile and, unless `--no-prior`, biases assignments toward what top
  kills actually used. Raw API responses cache forever under `out/fflogs-cache/`. A mechanic
  seen with different damage types across BMR and fflogs sources degrades to `special` typing
  (conservative min(phys, mag) mitigation coverage; may slightly underestimate unmit on hits
  covered by a typed status).
- `moveplan` clusters successful positioning per state and role into frame-relative waypoints,
  electing waymark/arena/boss-fixed frames by tightness. Low-confidence and multimodal
  candidates are listed in the markdown for hand-authoring and never auto-emitted to JSON.
  `uv run pullplanner moveplan --data-dir out --module DMU --out out/moveplan.md
  --json-out out/moveplan.json`, then import in-game with `/bmr moveplan <path>` on the main
  client. Each import creates soft GoTo entries in the coordination plan's Movement lane with
  `LearnedId` provenance `moveplan ...`, pushing one batch to all alts via the plan-sync channel.
  Re-import after regenerating replaces entries (not duplicates).

  Lanes are assigned from each player's median comp slot across the corpus, not the slot in one
  pull — BMR party order shuffles between pulls, and per-pull ordering blends two players into
  one lane. A substitute at the replaced player's usual slot inherits their lane. A role group's
  third+ member fills an unfilled lane of its pool (supports MT/OT/H1/H2, DPS M1/M2/R1/R2)
  before falling back to `T3`/`R3`/…, so a 3rd caster alongside one melee takes `M2` rather than
  being dropped as an overflow role.

  `--exclude-replay SUBSTR` (repeatable) drops pulls whose replay path contains the substring —
  use it to keep another group's shared replays out of your own plan. `--exclude-state ID`
  (repeatable) drops waypoints for a state a module strategy already owns; fixed waypoints can't
  express a mechanic whose positions depend on per-pull role assignment. For DMU, P2 Forsaken is
  handled by the `P2 Forsaken strategy` dropdown, so its eight tower-set states are excluded:

  ```bash
  uv run pullplanner moveplan --data-dir out --module DMU \
      --exclude-replay DancingMadUltimate_DNC100_Pl_2_2026_07_06 \
      --exclude-replay DancingMadUltimate_DNC100_Ay_Ta_2026_07_24 \
      --exclude-state 16777264 --exclude-state 16777280 --exclude-state 16777312 \
      --exclude-state 16777328 --exclude-state 16777360 --exclude-state 16777472 \
      --exclude-state 16777504 --exclude-state 16777520 \
      --out out/dmu-moveplan.md --json-out out/dmu-moveplan.json
  ```
- `fflogs --group LABEL` / `moveplan --fflogs-group LABEL` learn movement from FFLogs report
  data instead of your own replays: ingest tags every pull with a group (rankings mode defaults
  the group to the report code), and `moveplan --fflogs-group` clusters exactly one group's kills
  into a moveplan. One `--fflogs-group` = one strat; never pool groups — compare by generating
  one moveplan per group and reading the markdown reports side by side. A group's ideal input is
  several kill pulls from the same static's reports.

  ```bash
  # find the encounter id (helper from the prior-art tool):
  python3 ../fflogs_positions/fetch_positions.py --list-encounters --search <fight name>
  # ingest one group's clears (repeat --report for the static's other reports):
  uv run pullplanner fflogs --data-dir out --module DMU --encounter-id <ID> \
      --report <CODE1> --report <CODE2> --group statics-a
  # cluster that group's positioning into a moveplan:
  uv run pullplanner moveplan --data-dir out --module DMU --fflogs-group statics-a \
      --out out/dmu-moveplan-statics-a.md --json-out out/dmu-moveplan-statics-a.json
  # import in-game (unchanged): /bmr moveplan <abs path to the json>
  ```

  FFLogs caveats: position tracks are sparse (only combat events carry positions), so a 4s
  staleness guard drops stale samples rather than interpolating across gaps. FFLogs has no
  waymark data, so only `ArenaCenter`/`BossFixed`/`Absolute` frames are ever candidates for
  fflogs-sourced pulls (the Waymark frame self-excludes). Cross-group H1/H2-convention
  differences are exactly why pooling is banned — slot identity is only stable within one
  group's own logs.
- `ReplayDump learn` runs the in-plugin wipe-learning pipeline over a replay folder and persists
  records to a `LearningStore` file. There is no `CoordinationConfig` storage-path setting: the
  live plugin always reads/writes `<Dalamud config dir>/coordination/learning/<ModuleFullName>.json`
  (hardcoded in `PullObserver.StorePathFor`), so `ReplayDump learn --store <dir>` must point at
  that same `coordination/learning` directory for its output to feed the live system. `learn`
  only populates wipe statistics in that store; gate with `EnableLearning` to see the effect —
  plan entries appear via the live wipe-analysis patching (`PullObserver`/`PlanPatcher`) reading
  the store during play, not directly from the backfill run itself.
- Dev: `uv run pytest`, `uv run ruff check .`, `uv run ty check`.

Next phases (not yet implemented): `ReplayDump validate`.
