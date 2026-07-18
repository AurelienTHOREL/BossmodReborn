# Log-Driven Cooldown Planning (raalm.com) — Design

Date: 2026-07-17
Status: approved (brainstorm), pending implementation plan
Branch: feat/coordination-planner-c (or successor)

## Goal

From the multibox main client: pick a fight, pick a top-parse kill matched to the
actual party composition, and generate a native autorotation `Plan` per party
member — mitigation, potions, scripted healing CDs, and detected offensive CD
holds — then push all plans to the alts with one button. Plans are reviewable in
the existing timeline editor before pushing and are executed automatically by
`PlanExecution` during the pull.

Data source for v1 is raalm.com only (pre-digested FFLogs top-100 kills, public
JSON, no auth). Direct FFLogs report import is out of scope; the existing
`Assignments/FFLogs` stub remains the future seam for it.

## Source data facts (verified 2026-07-17)

- URL pattern: `https://raalm.com/m-spec/data/spec_ranking_{spec_slug}_{boss_slug}.json`
  (e.g. `spec_ranking_bard-bard_dancing-mad.json`, ~3.4 MB).
- Each file: top ~100 kill reports for that spec on that boss. Per fight:
  duration, phase transition timestamps + names, 8-job composition, all 8
  players (name, class, damage, deaths), and a **full cast timeline only for the
  ranked spec's player** (`spell_id`, `ts` ms-from-pull, count).
- Potions appear in cast lists as item-use IDs (> `0x2000000`).
- Spec slugs follow `{class}-{class}` (e.g. `darkknight-darkknight`).
- Consequence: a whole-party plan requires one file per job in the comp (8
  fetches, cacheable); the same `report_id + fight_id` frequently appears across
  several spec files, enabling coherent single-kill joins.

## Architecture

New directory `BossMod/LogPlanner/`, five units:

### RaalmClient
- `HttpClient` fetch with disk cache under the plugin config dir, keyed by
  `spec_slug + boss_slug`, TTL 7 days, manual refresh in the UI.
- Static job → spec-slug table and encounter (module type / OID) → boss-slug
  table covering the current savage tier and ultimates; extendable by editing
  the table.

### RaalmModels
- DTOs mirroring the JSON: ranking file → reports → fights → players
  (ranked-player casts, phases, composition, deaths). `System.Text.Json`,
  tolerant of unknown fields.

### LogCandidateSelector
- Input: the multibox party's 8 jobs (auto-read from multibox party state).
- Loads the 8 spec files, joins fights across files by `report_id + fight_id`.
- Scores each candidate: jobs covered by joined cast data × composition match
  (exact job > same role) × ranked-player-death-free × kill time.
- Output: ranked candidate list. For jobs the chosen candidate does not cover,
  per-job fill-in: best comp-matching, death-free fight from that job's own
  file. Fill-ins are flagged in the UI.
- Known risk: cross-file join rate may be low (eight independent top-100 lists).
  Measure it on real data early in implementation; if joins are sparse, fill-in
  becomes the common case (accepted trade-off). The v1.1 upgrade path is
  fetching the selected report's full party events from FFLogs directly, which
  restores whole-party coherence, adds boss-event landmarks for anchoring, and
  provides mitigation target data.

### LogPlanGenerator
Per job, in four steps:

1. **Classify** casts:
   - Mitigation / healing CDs: action found in the job's utility module
     associated-actions index.
   - Potions: item-use IDs (> `0x2000000`) → the standard module's potion track.
   - Offensive holds: for each offensive CD, recharge `C` is taken from the
     matching track option's cooldown metadata in the module definition. A use
     whose gap from the previous use exceeds `C` + 10 s (single configurable
     threshold, also applied to a first use later than pull + 10 s + opener
     slack) emits a plan entry pinning the delayed time. On-CD usage emits
     nothing (autorotation already does that).
   - Everything else ignored.
2. **Map** via a reverse index built from the job's `RotationModuleDefinition`s
   (utility + standard). Note `AssociatedActions` is *track*-level
   (`StrategyConfigTrack.AssociatedActions`), so the index yields
   ActionID → (module, track); the *option* within the track is then resolved by
   level bounds and, where several options remain valid, by matching the
   option's action semantics (target type, cooldown) with a deterministic
   default. When the same action is claimed by multiple modules, defensive
   actions prefer the utility module. Ambiguous or unresolvable casts go to a
   "couldn't map / ambiguous" list surfaced in review — never silently dropped.
   (If heuristics prove insufficient in practice, per-option binding metadata on
   module definitions is the follow-up, not a v1 requirement.)
3. **Anchor** ms-from-pull → `(StateID, TimeSinceActivation)`:
   - Match raalm phase markers to module phases by order.
   - Cast offset is computed from its phase start in the log, then located in
     that phase's state chain by cumulative expected state durations.
   - No cross-log time scaling in v1; per-phase re-basing absorbs kill-speed
     drift. Entries past the expected phase length clamp to the last state and
     are flagged.
   - Branching state machines: the walk follows the default/most-likely branch;
     entries anchored inside non-default branches are flagged in review.
     Finer-grained anchoring to boss mechanic landmarks requires boss events,
     which raalm does not carry — that lands with the FFLogs v1.1 path.
4. **Emit** one `Plan` per job named `raalm: {boss} {report_id}`, entries placed
   ~1 s before the log time with a default 10 s window, saved to `PlanDatabase`
   alongside hand-made plans, editable in the existing timeline editor.
   - Targeted actions (tank externals, Nascent Flash, ...): raalm cast data has
     no target field, so targets default per track semantics (self, or
     current-MT for party-targeted defensives) and are editable in review.
   - Static feasibility validation before push: recharge/charge-count
     violations, level-gating errors, and overlapping same-raidwide party mits
     are flagged in the review UI. (Damage-event-driven validation is not
     possible from raalm data; the human review gate is the v1 backstop —
     raalm itself warns against blindly copying timings.)

### Execution model (critical constraint)

`RotationModuleManager` gives an active manual `Preset` strict precedence over
plan execution (`RotationModuleManager.cs` `Update()`: modules are rebuilt from
`Preset.Modules` when a preset is active, and `Preset.ActiveStrategyOverrides`
short-circuits `Planner`). Multibox alts typically run with an active preset,
under which a selected plan would never execute. Therefore:

- A generated plan carries a **complete module stack**: the job's utility
  module plus a standard rotation module chosen per job in the planner UI
  (defaulting to the job's configured/known standard module) with default
  strategy values, so rotation quality is preserved while planned entries fire.
- On encounter start with a log-generated plan selected, alts must have no
  active manual preset; the sync-apply path clears/suspends the preset for that
  encounter and restores it afterwards. Exact mechanism (config toggle vs
  AIBehaviour integration) is resolved in the implementation plan.

### UILogPlannerWindow (main only)
Encounter picker → auto-detected party comp → fetch (with cache-age badge) →
candidate table (comp, kill time, coverage, fill-ins) → Generate → per-job
review (link into `UIPlanEditorWindow`) → **Push to party**.

## Multibox distribution

- New sync message type (next free ID after 0x01 plans / 0x02 commands) on the
  existing TCP + MMF transports. The existing mailboxes are latest-wins, so
  eight sequential per-job messages would drop all but the last: instead send
  **one batched payload** containing every generated plan
  (`{batchId, encounter, plans: [{class, level, guid, plan-json}]}` via
  `JsonPlanConverter`), chunked if it exceeds the transport frame size.
- Each alt applies the batch entry matching its current class (duplicate jobs
  share the same class plan — accepted for v1); main applies its own locally.
- Acks carry `batchId` (the existing alt report only exposes a plan name —
  extend it), so the UI shows per-alt applied/failed for *this* push, not a
  stale one.
- Alt apply mirrors `CoordinationPlanSync.Apply`: upsert into `PlanDatabase` by
  guid (re-push overwrites), then select as the active plan for the encounter so
  `PlanExecution` runs it on pull.
- Reuse the 512-byte padding guard (legacy state-frame collision) and the
  no-replay-to-late-joiners semantics; per-alt ack/failure reported back via
  `MultiboxAltReportMMF` (extended with `batchId`) and shown inline so a downed
  client can be re-pushed.
- Class mismatch on an alt (job changed since generation): apply nothing,
  report mismatch to main.

## Error handling

- raalm unreachable / unknown boss slug / 404: shown with the failing URL;
  stale cache used with a "cached N days ago" badge instead of hard-failing.
- Malformed or schema-drifted JSON: per-file parse error listed; generation
  proceeds with jobs that parsed.
- Phase-count mismatch between log and module: candidate marked
  non-generatable with the reason, still visible.
- Zero or partial mappable casts: plan created with what mapped; unmapped
  actions listed by name.
- Per-alt push failures shown inline.

## Testing

- Fixture-based unit tests (offline): trimmed raalm JSON in test data →
  selector join/scoring, hold detection, potion extraction, anchoring against a
  synthetic state machine with known durations.
- Anchoring edges: cast in downtime state; cast past expected phase end
  (clamp + flag); phase-count mismatch.
- Sync round-trip: serialize → apply → identical plan in DB and selected.
- Mutation-check the hold-detection threshold logic (most bug-prone unit).

## Out of scope (v1)

- Direct FFLogs report import (stub retained as the seam).
- Cross-job "role-slot" mitigation translation.
- Statistical consensus across logs (single-report + fill-in only).
- Cross-log time scaling within phases.

## Errata (post-implementation)

- Phase-count mismatch between log and module does NOT mark the candidate non-generatable as
  originally described above; it falls back to whole-fight offsets and records a warning, and
  generation proceeds normally.
- The 0x03 cd-plan batch channel DOES deliver to late-joining/reloaded alts (unlike the 0x02
  one-shot text-command channel, which deliberately never replays to late joiners) — see
  `MultiboxCdPlanSyncMMFReader`/`TcpSyncServer`'s per-client `SentCdPlanVersion`.
- Oversize batches (over the transport's frame limit) are rejected with a visible error shown in
  the push UI, not chunked across multiple messages.
