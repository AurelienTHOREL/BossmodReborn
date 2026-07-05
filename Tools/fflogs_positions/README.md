# FFLogs mechanic-position averager (M9S)

Pulls the top-ranked FFLogs kills for an encounter (default: M9S — Vamp Fatale),
samples where every player was standing at each mechanic snapshot, and averages
those positions across logs. The result is a per-mechanic, per-role table of
"where good groups actually stand", ready to be plugged into the BossModReborn
coordination planner as `GoTo` waypoints — so clients can move to fixed spots
instead of relying on live pathfinding.

Python 3.10+, stdlib only (no pip installs).

## Setup

1. Create a free FFLogs v2 API client at <https://www.fflogs.com/api/clients>
   (any name/redirect URL works — only the client credentials flow is used).
2. Export the credentials:

   ```sh
   export FFLOGS_CLIENT_ID=xxxx
   export FFLOGS_CLIENT_SECRET=xxxx
   ```

## Usage

```sh
# find the encounter id (M9S auto-discovery searches for "vamp")
python3 fetch_positions.py --list-encounters --search vamp

# fetch + process top 100 speed-ranked kills
python3 fetch_positions.py --top 100

# or pin the encounter / restrict region
python3 fetch_positions.py --encounter-id 1234 --top 100 --region EU

# render the results as one arena map per mechanic
python3 visualize.py out/m9s_positions.json
```

Everything fetched is cached in `cache/` (one JSON per report fight), so
re-runs and aggregation tweaks don't re-hit the API. Delete the folder to
force a refresh. The client watches the hourly points budget and sleeps
until reset if it's about to run out — a full 100-log run is a few hundred
requests, so expect it to take a while on the first pass.

Sanity-check the pipeline without API access: `python3 test_offline.py`.

## Outputs (`out/`)

- **`m9s_positions.json`** — per mechanic occurrence (`VampStomp#1`,
  `HalfMoon#3`, ...): median time into the fight, boss position, and per role
  (MT/OT/H1/H2/M1/M2/R1/R2) the mean/median position, spread (`std`, in yalms),
  sample count, and 2-means clusters when the data is multimodal.
- **`m9s_positions.csv`** — the same, flat, for spreadsheets. `offset_x/offset_z`
  are relative to the arena center for direct use with the `ArenaCenter`
  reference frame.
- **`m9s_positions.html`** (from `visualize.py`) — one 40×40 arena map per
  mechanic with role-colored dots; dot halo radius = spread across logs.

## Feeding the coordination planner

Coordinates are FFXIV world coordinates, identical to BossMod's `WPos` frame
(x east+, z south+). M9S arena center is `(100, 100)`. In a coordination plan
entry (`CoordinationValue`):

- `Ref: Absolute` → `Offset1 = median_x`, `Offset2 = median_z`
- `Ref: ArenaCenter` → `Offset1 = offset_x`, `Offset2 = offset_z` (CSV columns)

Anchor timings map onto the state machine in
`BossMod/Modules/Dawntrail/Savage/M09SVampFatale/M09SVampFataleStates.cs` —
`t_median` plus the mechanic name tells you which state/window each waypoint
belongs to when placing entries in the plan editor.

## Reading the numbers (important caveats)

- **`multimodal = 1` means "do not use the mean".** Two strat clusters were
  found (e.g. mirrored east/west resolutions, uptime vs safety strats). Pick
  the cluster with the larger `n` (the majority strat), or eyeball it in the
  HTML view. The naive mean of two mirrored spots is the middle of the arena.
- **High `std` with `multimodal = 0`** means the spot genuinely varies
  (chasing puddle baits, rot mechanics) — treat it as a soft region, not an
  exact waypoint.
- **Role-slot identity across logs is heuristic.** Jobs map cleanly onto
  tank/healer/melee/pranged/caster, but *which* tank is MT (etc.) can't be
  read from a log reliably. Default ordering is by FFLogs actor id;
  `--pair-order angle` orders pairs by their average angle around the arena
  center instead, which usually matches the "left/right" convention within a
  strat and makes cross-log slots more consistent. If MT/OT (or M1/M2) look
  swapped for some mechanics, this is why — check the cluster split.
- **Missing samples** (dead players, out-of-tolerance gaps in the event
  stream) are dropped, so `n` can be below the number of logs.
- Occurrence indices (`#1`, `#2`, ...) count occurrences of the *ability*
  chronologically per log. Wave-based mechanics (BlastBeat, HalfMoon) can emit
  a different number of groups in rare logs, which shifts later indices for
  that log only — outliers like that show up as a small stray cluster.

## Adapting to another encounter

Copy `encounter_m9s.py`, swap the ability IDs (take them from the boss
module's `*Enums.cs`), and adjust the import in `fetch_positions.py` /
`visualize.py`. Anchors support three trigger types: `cast` (cast-bar finish =
AOE snapshot), `begincast`, and `damage` (first hit, for no-cast abilities).
