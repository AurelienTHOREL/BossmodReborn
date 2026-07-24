# LogPlanner

Generates per-job native autorotation `Plan`s from a top-parse FFLogs kill (via raalm.com) and
pushes them to the whole multibox party in one batch. Entry point: `/bmr logplan` (main client
only).

Spec: `docs/superpowers/specs/2026-07-17-log-driven-cooldown-planning-design.md`

## What it does

From the main client, `UILogPlannerWindow` lets the user pick an encounter, fetch raalm.com
spec-ranking data for every job in the current party, choose a candidate kill (ranked by job
coverage, composition match, and duration), and generate one `Plan` per job from that kill's cast
timeline. Each generated plan is anchored to the boss module's `StateMachineTree` so its entries
fire relative to boss states rather than wall-clock time. The reviewed batch of plans is pushed to
all connected alts over the multibox transport in a single message; each alt upserts the plan
matching its own class into its local `PlanDatabase` and selects it.

## Data source and slugs

Data comes from `https://raalm.com/m-spec/data/spec_ranking_{specSlug}_{bossSlug}.json` — one file
per job spec per boss, containing up to ~100 top parses. Only the ranked player in each fight
carries a full cast timeline; the other party members are summary-only (composition, deaths).

- `RaalmSlugs.SpecSlug(Class)` maps each combat job to its `{job}-{job}` slug (e.g.
  `bard-bard`, `darkknight-darkknight`); `ClassBySpecSlug` is the reverse lookup used by
  composition matching.
- `RaalmSlugs.BossSlug(Type)` looks up a curated `Type.FullName -> slug` table for encounters with
  known raalm coverage. Encounters without a table entry return `null`; the UI then requires the
  user to type the slug free-text into the "raalm boss slug" field before fetching.
- `RaalmModels.cs` holds the DTOs (`RaalmSpecRanking`, `RaalmReport`, `RaalmFight`, `RaalmPlayer`,
  `RaalmPhase`, `RaalmCast`) and the parser. `RaalmCast` decodes item casts: fflogs encodes potion
  use as `spell_id >= 0x2000000`, with `itemId = spell_id - 0x2000000`.
- `RaalmClient` fetches and disk-caches each file (`CacheTTL` = 7 days, `FetchOverride` is the
  test seam replacing the real `HttpClient` call); a fetch failure falls back to a stale cache
  file if one exists and surfaces the error alongside the data.

## Generation pipeline (classify -> map -> anchor -> emit)

`LogPlanGenerator.Generate` runs one ranked player's cast timeline through four steps, driven by
`LogCandidateSelector` picking the input fight and `LogActionMapper` resolving actions:

1. **Classify** — `LogHoldDetector.DetectHolds` looks at repeated casts of the same cooldown and
   decides which uses were meaningfully delayed past their recharge (a "hold") versus used on
   cooldown; only held uses (plus every utility/item cast) become plan entries.
2. **Map** — `LogActionMapper` resolves each cast's `ActionID` to a `(module, track, option)`
   triple by scanning `RotationModuleRegistry.Modules` for the job's utility and standard rotation
   modules, matching the action against each `StrategyConfigTrack.AssociatedActions`, and picking
   the level-appropriate `StrategyOption`. It also carries a dedicated potion-track resolution
   (`ResolvePotion`) since item casts aren't keyed by spell ID.
3. **Anchor** — `LogTimeAnchor` converts each cast's raw log timestamp (ms since pull) into a
   `(StateID, delay)` pair against the boss module's `StateMachineTree`. When the log's phase
   markers line up with the module's phase count, casts are re-based per-phase (absorbing
   kill-speed drift across phases) and the log's own phase durations become the plan's
   `PhaseDurations`; otherwise it falls back to whole-fight offsets and records a warning.
4. **Emit** — the resolved (module, track, option, StateID, delay) tuples become `Plan.Entry`
   rows in a new `Plan`, one per job. `LogPlanValidator.Validate` then runs static feasibility
   checks (unknown states, level-gated options, recharge violations) over the result before it's
   shown for review.

## Multibox batch channel (0x03)

Plans are pushed as a single batched message rather than one message per job, because the
existing plan/command sync channels are latest-wins mailboxes where per-job messages would drop
all but the last. `LogPlanBatchSync.Serialize` writes one JSON envelope containing a `batchId`,
the target encounter, and every generated plan (class + guid + serialized `Plan`); `Apply` upserts
by guid into the receiving alt's `PlanDatabase` and selects it, but only for the entry matching
that alt's own class (other entries are ignored, not applied cross-class).

Transport: `MultiboxCdPlanSyncMMF` is a dedicated 512 KB MMF channel
(`IMultiboxCdPlanSyncWriter`/`Reader`), and `IMultiboxSyncTransport.CdPlanBatch = 0x03` is the
corresponding TCP message type in `TcpSyncServer`/`TcpSyncClient`. Unlike the command channel, a
late-joining or reloaded alt reader does *not* skip pre-existing content — it still picks up
whatever batch is currently published, so a client that connects after the push still gets the
plan. Each alt reports back which batch it last processed via `MultiboxAltReportSlot.CdPlanBatchId`
and `CdPlanStatus` (`CdPlanNone`/`CdPlanApplied`/`CdPlanClassMismatch`/`CdPlanError`), which the
main window's push/ack table reads to confirm the whole party applied the same `batchId`.

## AI preset gate

While an alt's AI would normally force its configured rotation preset, a pushed plan needs its own
modules to run instead. `MultiboxConfig.PreferPlanOverPreset` (default `true`) and
`RotationModuleManager.PlannerPlanActive` (true whenever `PlanExecution.Plan != null`) combine in
`AIBehaviour` to suspend the preset — `autorot.Preset` is only set when `!planWins` — so the
plan's own modules execute unimpeded whenever a plan is active and the gate is enabled.

## Headless-test seam

`RotationModuleRegistry.Modules` requires live game data (Lumina) to build, which isn't available
in `BossMod.Tests`. `LogActionMapper` and `LogPlanGenerator` both accept an optional
`IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>? modules` parameter (defaulting to the
real registry) so tests can inject a synthetic one instead —
`BossMod.Tests/LogPlanner/SyntheticModules.cs` builds a small fake utility/standard module pair
whose track shapes mirror `ClassWARUtility`, including tracks deliberately shaped to exercise the
option-resolution fallback path (`AssociatedActions.Count != Options.Count - 1`).

## Mitplan import

Alternatively to FFLogs, mitigation cooldown plans can be generated offline via the
`pullplanner mitplan` tool and imported in-game. Files are generated by
`uv run pullplanner mitplan --data-dir out --module <module> --json-out <path.json>` in
`Tools/pullplanner`, then imported to the main client via `/bmr mitplan <path.json>`. Each
import creates a per-job `Plan` named `mitplan <module>` in the plan database, and pushes a
single batch to all connected alts via the same multibox 0x03 channel used by logplan.

## Moveplan import

Movement positioning plans can be generated offline via the `pullplanner moveplan` tool and
imported in-game. Files are generated by `uv run pullplanner moveplan --data-dir out --module
<module> --json-out <path.json>` in `Tools/pullplanner` from learned wipe data, then imported to
the main client via `/bmr moveplan <path.json>`. Each import creates soft GoTo entries in the
coordination plan's Movement lane with `LearnedId` provenance `moveplan ...` and saves via
`CoordinationPlanDatabase.TryModifyPlan` — the same persist-then-swap path any other coordination
plan edit uses, so it syncs to connected alts through the existing coordination plan-sync channel
(`PlanModified` firing the multibox auto-push, gated by `MultiboxConfig.SyncCoordinationPlans`),
not the logplan/mitplan 0x03 batch channel. Re-importing after regenerating the moveplan replaces
existing entries (not duplicates). Coordinate with `ReplayDump learn` to persist wipe-learning
data; enable via `CoordinationConfig.EnableLearning` to see learned zones in the coordination
editor.

## v1.1 upgrade path

The current pipeline only has access to one ranked player's cast timeline per job (raalm's
spec-ranking files are per-spec summaries, not full reports), so different jobs' plans in a batch
can come from *different* kills/reports when no single log covers the whole party
(`LogCandidateSelector.FillIns`). Planned upgrades, not yet implemented:

- **FFLogs full-report fetch** — pull the complete report for the chosen kill directly from the
  FFLogs API so every job's plan is generated from the *same* pull, giving whole-party coherence
  instead of per-job fill-ins from unrelated kills.
- **Boss-event landmark anchoring** — anchor on boss-side mechanic/cast events from the full
  report instead of (or in addition to) phase-marker timestamps, for tighter alignment when kill
  speed varies within a phase.
- **Mitigation target data** — the full report's damage-taken events would let the generator
  infer which specific mitigation target/ability pairing was used, rather than treating all
  defensive casts as untargeted utility-track presses.

## Known limitations (v1)

- `LogTimeAnchor` walks the default/most-likely branch of a branching state machine; entries
  anchored inside a non-default branch are NOT flagged as such in the review UI (only
  phase-count mismatches and past-phase-end clamps are surfaced today).
- `RaalmSlugs`' boss-slug table ships empty — no encounter has a curated entry yet. Every
  encounter currently requires the user to type the raalm boss slug free-text into the UI; see
  the format documented next to `_bossByEncounter` for how to add one.
- `GeneratedPlan.UnmappedActions` lists unmapped casts by raw spell/item id (`spellId=12345`),
  not by human-readable action name — resolving names is a v1.1 follow-up.
