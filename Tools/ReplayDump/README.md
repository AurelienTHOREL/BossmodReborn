# ReplayDump

Headless CLI over BossmodReborn's own replay parser. Turns `.log` replays into
mechanic-anchored `pull.json` files consumed by `Tools/pullplanner`.

    dotnet run --project Tools/ReplayDump -c Release -- info <replay.log>
    dotnet run --project Tools/ReplayDump -c Release -- extract <replay.log|dir> -o <outdir>

- Runs without game data (`Service.LuminaGameData` null): action/status names are
  blank, all IDs and timings exact. On this Mac, Dalamud dlls resolve from
  `~/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/` (override: `DALAMUD_HOME`).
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
