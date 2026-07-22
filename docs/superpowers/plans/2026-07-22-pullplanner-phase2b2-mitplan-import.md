# Pullplanner Phase 2b-2 — In-Plugin Mitplan Import Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `/bmr mitplan <path>` loads a pullplanner `mitplan-1` JSON in-game, converts each party job's assigned cooldowns into native autorotation Plans (state-anchored via `Plan.Entry.StateID`), stores them in the plan database, and pushes them to alts over the existing CdPlanBatch channel.

**Architecture:** Reuse the merged LogPlanner machinery: `LogActionMapper.Resolve(ActionID)` maps a mitigation action id onto the right rotation-module track/option; `Plan.Entry` gets `StateID` directly from the mitplan event (no time-anchoring heuristics — our events are already state-anchored), with `TimeSinceActivation = (t - stateEnter) - LeadSeconds` from a new `stateEnter` field the Python emitter adds. Storage + multibox push mirror the existing `/vbm`-side LogPlanner flow (`PlanDatabase` + `LogPlanBatchSync`). Headless tests use the same injected-module-dictionary seam as the existing LogPlanner tests (`BossMod.Tests/LogPlanner/SyntheticModules.cs`) — `RotationModuleRegistry` needs Lumina and must never be touched in tests.

**Tech Stack:** C# in `BossMod/LogPlanner/` + one small Python emission addition in `Tools/pullplanner`; xunit (BossMod.Tests), pytest.

**Spec:** `docs/superpowers/specs/2026-07-19-pullplanner-design.md` (consumption path: "emit plugin-format JSON … you review and import"; this closes the import half). Phase 2b-1's solver prior (parked Tasks 4-5) is independent — NOT here.

## Global Constraints

- Work in a WORKTREE: `git worktree add .claude/worktrees/mitplan-import -b feat/mitplan-import` from repo root — the main checkout carries live user WIP in `BossMod/**` (DMU modules, Timeline). ALL C# work happens in the worktree. The Python task also runs there (same branch).
- The mitplan JSON contract is `mitplan-1` as emitted by `Tools/pullplanner/pullplanner/emit/mitplan.py` (fields: schemaVersion/module/threshold/pullsUsed/feasible/events[]/deficits[]; event: stateId/aid/occurrence/name/t/kind/unmitPerTarget/maxHp/highVariance/tools[{slot,owner,job,aid,name}]/projectedFraction). Task 1 ADDS optional `stateEnter` per event (float, absolute seconds, the profile timeline's enter for that event's state; omitted when unknown). C# must tolerate its absence (fallback below) and ignore unknown fields.
- Anchoring math: `TimeSinceActivation = max(0, t - stateEnter - LogPlanGenerator.LeadSeconds)`, `WindowLength = LogPlanGenerator.WindowSeconds`. When `stateEnter` is absent: `TimeSinceActivation = 0` (fire on state entry) + a warning per affected entry.
- Headless-test rule (hard): tests NEVER touch `RotationModuleRegistry.Modules` — always the injected `IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>` seam, with `BossMod.Tests/LogPlanner/SyntheticModules.cs` fixtures.
- In-game behavior (command, plan DB writes, push) cannot be tested headless — it ships behind a user smoke checklist (Task 5). Unit-test everything up to that boundary.
- Zero warnings; TDD for all new logic; conventional commits ≤72-char subject, no attribution; each task stages only its named files.

---

### Task 1: Python — add `stateEnter` to mitplan events

**Files:**
- Modify: `Tools/pullplanner/pullplanner/emit/mitplan.py`
- Modify: `Tools/pullplanner/pullplanner/mitigation/profile.py` (MechanicEvent gains `state_enter: float | None = None`; `build_profile` fills it from the median enter of the event's state across pulls — reuse the per-pull timeline: median over pulls of the `enter` of the timeline entry whose `id == state_id`, None when the state is absent from every timeline)
- Test: `Tools/pullplanner/tests/test_mitplan_emit.py`, `Tools/pullplanner/tests/test_mit_profile.py` (extend both)

**Interfaces:**
- Produces: `render_json` events gain `"stateEnter": <float>` when `event.state_enter is not None` (omitted otherwise). Existing consumers unaffected (additive).

- [ ] **Step 1: Failing tests** — in `test_mit_profile.py` add: a synthetic pull whose timeline contains state 32 with `enter: 10.0` → `build_profile` events in state 32 have `state_enter == 10.0`; an event whose stateId is 0 (not in timeline) → `state_enter is None`. In `test_mitplan_emit.py` extend the JSON test: build the `MechanicEvent` with `state_enter=10.0` → payload event has `"stateEnter" == 10.0`; a second event with `state_enter=None` → key absent.
- [ ] **Step 2: Run to verify failures** — `uv run pytest tests/test_mit_profile.py tests/test_mitplan_emit.py` → new tests fail (unexpected kwarg / missing key).
- [ ] **Step 3: Implement** — add the field with default `None` (keeps all existing constructions valid), fill in `build_profile` (per-pull `{s["id"]: s["enter"] for s in pull["timeline"]}` collected alongside times; median over pulls that had the state), emit conditionally in `render_json`.
- [ ] **Step 4: Gates** — `uv run pytest -q && uv run ruff check . && uv run ruff format --check . && uv run ty check` all green.
- [ ] **Step 5: Commit** — `git add` the 4 files; `feat: carry state enter times into mitplan json`.

---

### Task 2: C# — MitPlanFile DTOs + parser

**Files:**
- Create: `BossMod/LogPlanner/MitPlanFile.cs`
- Test: `BossMod.Tests/LogPlanner/MitPlanFileTests.cs`

**Interfaces:**
- Produces (Tasks 3-4 use):
  - `MitPlanTool(int Slot, string Owner, string Job, uint Aid, string Name)`
  - `MitPlanEvent(uint StateId, uint Aid, int Occurrence, string Name, float T, float? StateEnter, List<MitPlanTool> Tools)`
  - `MitPlanFile(string Module, float Threshold, int PullsUsed, bool Feasible, List<MitPlanEvent> Events, int DeficitCount)`
  - `static MitPlanFile? MitPlanFile.Load(string path, out string? error)` — null + populated error on: unreadable file, invalid JSON, `schemaVersion != "mitplan-1"`, empty events. Unknown JSON fields ignored; `stateEnter` optional → null; events with empty `tools` arrays are kept (they carry no plan entries but inform warnings).

- [ ] **Step 1: Failing tests** — `MitPlanFileTests` (headless-safe, pure JSON): parse a representative mitplan-1 document (embed as a string constant: 2 events, one with stateEnter+2 tools, one without stateEnter/empty tools, 1 deficit) → assert all fields incl. `StateEnter == null` on the second event and `DeficitCount == 1`; wrong `schemaVersion` → null with error containing "mitplan-1"; malformed JSON → null with error containing the path; missing file → null + error.
- [ ] **Step 2: RED** — `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter MitPlanFileTests -v minimal` fails to compile.
- [ ] **Step 3: Implement** — `System.Text.Json` document parsing in the style of `JsonPlanConverter` (explicit `GetProperty`/`TryGetProperty`, no reflection serializer): camelCase property names exactly as the Python emitter writes (`stateId`, `aid`, `occurrence`, `name`, `t`, `stateEnter`, `tools` → `slot/owner/job/aid/name`, root `deficits` array length → `DeficitCount`). Wrap in try/catch returning null + error string with path context.
- [ ] **Step 4: GREEN + full C# suite** — filter passes, then `dotnet test BossMod.Tests/BossMod.Tests.csproj -v minimal` all green, plugin builds 0 warnings.
- [ ] **Step 5: Commit** — `feat: parse pullplanner mitplan json in plugin`.

---

### Task 3: C# — MitPlanImporter (mitplan → per-job Plans)

**Files:**
- Create: `BossMod/LogPlanner/MitPlanImporter.cs`
- Test: `BossMod.Tests/LogPlanner/MitPlanImporterTests.cs`

**Interfaces:**
- Consumes: `MitPlanFile` (Task 2), `LogActionMapper` (existing: ctor `(Class cls, int planLevel, Type standardModuleType, IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>? modules)`, `MappedAction? Resolve(ActionID)` — read LogActionMapper.cs before use; mirror `LogPlanGenerator`'s exact usage of `MappedAction` fields when building entries), `Plan`/`Plan.Entry`, `BossModuleRegistry.FindByType/FindByOID` for encounter/planLevel.
- Produces (Task 4 uses):
  - `ImportedMitPlan(Class Cls, Plan Plan, List<string> Warnings, List<string> Unmapped)`
  - `static List<ImportedMitPlan> MitPlanImporter.Import(MitPlanFile file, Type encounter, int planLevel, IReadOnlyDictionary<Class, Type> standardModules, IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>? modules = null)` — groups every event-tool by `Job` (parsed via `Enum.Parse<Class>`; unknown job string → warning, tool skipped); one Plan per job (`Name = $"mitplan {file.Module}"`, fresh Guid, `Class`, `Level = planLevel`, PhaseDurations empty); per tool: `Resolve(new ActionID(ActionType.Spell, tool.Aid))` — null → recorded in `Unmapped` once per aid; resolved → `Plan.Entry` on the mapped track with `StateID = ev.StateId`, `TimeSinceActivation = ev.StateEnter is float se ? MathF.Max(0, ev.T - se - LogPlanGenerator.LeadSeconds) : 0f` (absent stateEnter also appends a warning naming the event), `WindowLength = LogPlanGenerator.WindowSeconds`. Events with `StateId == 0` are skipped with a warning (unanchored tail). `file.Feasible == false` prepends a warning `"plan was UNSATISFIABLE ({DeficitCount} deficits) — imported entries cover only what the solver could"`.

- [ ] **Step 1: Failing tests** — mirror the existing LogPlanner test style (find the sibling tests under `BossMod.Tests/LogPlanner/` and reuse `SyntheticModules` fixtures/classes exactly as `LogPlanGenerator`'s tests do — read one of those test files first and follow its construction pattern). Cases: (a) two tools for one job on a stateEnter-carrying event → one Plan, entries carry expected StateID/TimeSinceActivation/Window; (b) event without stateEnter → entry with TimeSinceActivation 0 + warning; (c) unknown aid → in Unmapped, no entry; (d) unknown job string → warning, no plan for it; (e) StateId 0 event skipped with warning; (f) infeasible file → leading warning mentions deficits.
- [ ] **Step 2: RED** — filter `MitPlanImporterTests` fails to compile.
- [ ] **Step 3: Implement** per the interface block. If `MappedAction`'s real shape differs from what `LogPlanGenerator.Generate`'s entry-building uses, mirror `LogPlanGenerator` exactly (it is the canonical consumer) and record the difference in your report.
- [ ] **Step 4: GREEN + full suite + build** — all green, 0 warnings.
- [ ] **Step 5: Commit** — `feat: convert mitplan json into native per-job plans`.

---

### Task 4: C# — `/bmr mitplan` command: store + push

**Files:**
- Create: `BossMod/LogPlanner/MitPlanCommand.cs`
- Modify: `BossMod/Framework/Plugin.cs` (command switch — locate the existing `logplan`-adjacent subcommand dispatch and add `mitplan` beside it, following its exact wiring/DI pattern)
- Test: none headless-testable beyond what Tasks 2-3 cover — this task is thin glue; correctness is covered by the Task 5 smoke checklist.

**Interfaces:**
- Consumes: Tasks 2-3; `PlanDatabase` (existing — read how `UILogPlannerWindow` writes generated plans into `_planDB` around its editor/push flow and follow the same API for adding a plan + selecting it); `LogPlanBatchSync` (existing — read `UILogPlannerWindow.DrawPushControls`'s usage and reuse the same batch-push entry point for pushing all imported plans in one batch).
- Produces: `/bmr mitplan <path>` → chat feedback lines: per-job "imported plan for {Class} ({n} entries)"; all warnings and unmapped aids echoed (prefixed `mitplan:`); errors (load failure, module-type not found via `Type.GetType`/`BossModuleRegistry`, zero importable plans) reported without throwing. Encounter resolution: `file.Module` → `Type.GetType(file.Module)`; null or unregistered → error message listing the module string. `planLevel` from the registry info's `PlanLevel`. Push happens only when at least one plan imported and multibox main-mode is active (mirror the existing push preconditions; otherwise say "not pushed (multibox inactive)").

- [ ] **Step 1: Read the three integration sites** (`Plugin.cs` command dispatch, `UILogPlannerWindow` planDB write path, `LogPlanBatchSync` push entry) and write `MitPlanCommand.Execute(string path, PlanDatabase db, ... )` with the discovered signatures — a static class mirroring how the logplan window calls them. If any of the three sites has no reusable seam (e.g. push is inseparable from the UI window), STOP and report NEEDS_CONTEXT with the exact code you found rather than duplicating UI logic.
- [ ] **Step 2: Implement + wire the command**; build plugin 0 warnings; run full BossMod.Tests suite (no regressions).
- [ ] **Step 3: Commit** — `feat: add /bmr mitplan import command with batch push`.

---

### Task 5: Docs + gates + user smoke checklist

**Files:**
- Modify: `Tools/pullplanner/README.md` (mitplan bullet gains: "import in-game with `/bmr mitplan <path to json>`")
- Modify: `BossMod/LogPlanner/README.md` (short section: mitplan import — source of files, command, what gets pushed)
- Create: `.superpowers/sdd/mitplan-import-smoke.md` (NOT committed — it's in the gitignored sdd dir): the in-game checklist below.

Checklist content (verbatim):
```
# /bmr mitplan smoke checklist (in-game, main + 1 alt)
1. Generate a fresh plan: uv run pullplanner mitplan --data-dir out --module DMU --json-out out/dmu-mitplan.json
2. /bmr mitplan /Volumes/Data/Git/BossmodReborn/Tools/pullplanner/out/dmu-mitplan.json
   - chat shows one "imported plan for <job>" line per party job with tools
   - warnings/unmapped lines look sane (unmapped = actions missing from rotation modules)
3. Open the plan editor: plans named "mitplan BossMod.Dawntrail.Ultimate.DMU.DMU" exist per job,
   entries sit in the right states with ~correct offsets, Utility-lane tracks
4. Enter the instance, pull: entries fire at the planned states (watch 1-2 raidwides)
5. Alt check: batch ack visible (logplan ack table), alt executes its plan when preset yields
6. Re-import same file: plans replaced/duplicated? (expected: new Guid each import — delete old
   ones via editor; note if this is annoying enough to want upsert-by-name in a follow-up)
```

- [ ] **Step 1:** README edits + checklist file.
- [ ] **Step 2:** Final gates in worktree: plugin build 0W/0E, full BossMod.Tests, full pullplanner pytest/ruff/ty.
- [ ] **Step 3:** Commit READMEs — `docs: document mitplan import command`.

---

## Self-Review Notes (already applied)

- Spec coverage: closes the spec's consumption path (emit → review → import) using native `Plan.Entry.StateID` anchoring (better than the spec's minimum); multibox distribution via the existing 0x03 batch channel; honest handling of UNSATISFIABLE plans (warning, partial import).
- Deliberate scope cuts: no upsert-by-name on re-import (checklist item 6 gathers evidence first); no UI window for import (command + existing editor suffice — YAGNI); solver prior (2b-1 Tasks 4-5) untouched.
- Known discovery seams (explicit, not placeholders): Task 3 mirrors `LogPlanGenerator`'s `MappedAction` usage; Task 4 mirrors the logplan window's planDB/push calls with a hard STOP-if-no-seam rule. Both name the canonical file to copy from and forbid silent improvisation.
- Type consistency: `MitPlanFile/Event/Tool` fields (Task 2) match Task 1's emitted JSON incl. optional `stateEnter`; `ImportedMitPlan` consumed by Task 4's chat feedback; `LeadSeconds`/`WindowSeconds` reused from `LogPlanGenerator`, not re-declared.
