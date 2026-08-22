# ReplayDump

Headless CLI over BossmodReborn's own replay parser. Turns `.log` replays into
mechanic-anchored `pull.json` files consumed by `Tools/pullplanner`.

    dotnet run --project Tools/ReplayDump -c Release -- info <replay.log>
    dotnet run --project Tools/ReplayDump -c Release -- extract <replay.log|dir> -o <outdir>
    dotnet run --project Tools/ReplayDump -c Release -- learn <replay.log|dir> --store <dir> [--plans <dir>] [--apply]

- Game data is opened read-only from the game's `sqpack` directory when one is found
  (`FFXIV_GAME_DATA` overrides the search; XIV on Mac and XIVLauncher defaults are probed).
  Without it action/status names are blank and, more importantly, `learn` has no cast-shape
  data - every candidate mechanic then falls back to hit/miss geometry and is usually parked
  as "observing". All IDs and timings are exact either way. On this Mac, Dalamud dlls resolve
  from `~/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/` (override: `DALAMUD_HOME`).
- WIP-maturity modules are loaded (`MinMaturity = WIP`), so in-progress fights produce
  encounters too.
- Output naming: `{logStem}-{pathHash8}.e{encounterIndex}.{ModuleTypeName}.json`; whitespace in
  the log stem is replaced with `_` so the filename is always a single whitespace-free token
  (the stdout `OK` line is parsed by splitting on whitespace). Encounters without a registered
  module are skipped. Exit 0 only when every module-matched encounter extracted cleanly; stdout
  `OK <filename> ...` lines are the machine-readable output list.
- Contract schema: `Tools/pullplanner/pullplanner/schema/pull.schema.json`. All times are
  seconds relative to pull start; every entity carries the state-machine `stateId` it
  falls into.

## learn

Folds replays into the coordination-learning store and appends a markdown changelog per module,
both under `--store <dir>`:

- `<Module.FullName>.json` - the observation store; a log already folded in is skipped, so
  re-running over a folder is cheap and idempotent.
- `<Module.FullName>.changelog.md` - one entry per ingested log: deaths seen, what was learned or
  refined, and for everything it declined to patch, which gate stopped it.

Without `--apply` nothing touches a plan - the changelog shows what learning *would* do. `--apply`
requires `--plans <dir>` (a coordination plan directory) and patches that directory's selected plan
for each module. In-game the same pipeline runs as `/bmr learn [path] [apply]`, which defaults to the configured
replay folder and has game data available. It only ever learns for the **active boss module** and
refuses to run when none is active: a replay folder holds every fight ever recorded, and folding all
of them in from one command would rewrite plans for encounters you are not working on. Because the
module is known up front there, an already-processed log is skipped without being parsed at all.
The CLI has no active module, so it processes every module it finds unless you point it at a single
log.

Replays are parsed on worker threads (`--jobs <n>`; default is half the cores, capped at 4) and then
analysed one at a time in log order. Only parsing runs wide: the analysis stage mutates a store whose
contents decide every later verdict, so running it in parallel would both race the store and make the
learned plan depend on thread scheduling. Chunks are also capped by cumulative log size, since a
parsed replay is roughly 11x its log on disk. `--jobs 1` disables parallelism.
