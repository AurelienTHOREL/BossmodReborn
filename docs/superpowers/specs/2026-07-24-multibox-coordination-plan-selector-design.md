# Multibox coordination plan selector

Date: 2026-07-24

## Problem

Only the first coordination plan created for an encounter is ever pushed to alts.

Coordination plan sync pushes `CoordinationManager.SelectedPlan(encounter)`
(`BossMod/Framework/Plugin.cs:1099`). The only code that ever assigns
`PlanList.SelectedIndex` outside deserialization is `ModuleViewer.cs:465`, and it is guarded
by `if (list.SelectedIndex < 0)` — it fires only when the encounter has no selection yet, i.e.
for the first plan created. No UI anywhere changes the selection afterward.

Consequences:

- Plans #2, #3… are editable through the config-UI module popup but never selected, so they are
  never pushed and never executed.
- `PlanModified` is subscribed unconditionally (`Plugin.cs:1086`), so saving plan #2 pushes the
  *selected* plan — plan #1 — to the alts. Editing a non-selected plan silently re-broadcasts a
  different one.
- Main has no feedback on which coordination plan an alt actually applied. The dashboard's `Plan`
  column shows the rotation cooldown plan (`_rotation.Planner?.Plan?.Name`), not the coordination
  plan.

## Design

### 1. Plan selection

`CoordinationPlanDatabase` gains:

```csharp
public bool SelectPlan(Type encounter, int index)
```

Sets `PlanList.SelectedIndex` to `index` (accepting `-1` to deselect, rejecting out-of-range
values), then calls `ModifyManifest(encounter)` so the choice persists and `ListModified` fires.
Returns false and writes nothing when the index is out of range or already selected. One entry
point, so no caller hand-rolls the `SelectedIndex = …; ModifyManifest(…)` pair — the pattern
currently duplicated in `ModuleViewer`, `Plugin.HandleCoordinationCommand`, and
`CoordinationPlanSync.Apply`.

Existing duplicated sites are converted to call it.

### 2. Push gating

`Plugin`'s `PlanModified` subscription pushes only when the modified plan is the selected plan for
its encounter:

```csharp
_mboxPlanModifiedSub = coordDB.PlanModified.Subscribe((_, modified) =>
{
    if (modified != null && coordDB.IsSelected(modified))
        SendCoordinationPlanToAlts(modified.Encounter);
});
```

`IsSelected` compares by reference rather than `==`: `CoordinationPlan` is a record, so `==` is
structural and a shallow copy would compare equal. The database stores plan instances and
`ModifyPlan` swaps the exact instance into the list, so reference identity is the correct test.

The `ListModified` subscription is unchanged — selection changes and list edits still push the
current selection.

### 3. Dropdown in the multibox UI

`MultiboxPositionEditor.DrawDashboard` renders a coordination plan combo above the sync button row:

- Lists `CoordinationManager.Database.GetPlans(activeModule.GetType()).Plans` by name.
- No `(none)` entry. Deselecting cannot be pushed — `SendCoordinationPlanToAlts` returns early
  when there is no selected plan — so alts would keep executing the old plan while Main stopped,
  which is worse than having no control. `CoordinationConfig.Enabled` remains the off switch.
- Selecting an entry calls `SelectPlan`. The existing `ListModified` → `SendCoordinationPlanToAlts`
  subscription performs the push; there is no separate push button. Late joiners are already
  covered — the MMF retains the last payload and a fresh reader starts at sequence 0, and the TCP
  server replays the current plan message to newly connected clients
  (`TcpSyncServer.AcceptLoop`).
- With no active boss module, renders `Coordination: no active encounter` as disabled text.
- When the role is not Main, or `SyncCoordinationPlans` is off, the combo still selects locally but
  a greyed note states that the selection will not be pushed.

The editor reads `CoordinationManager.Database` statically rather than taking another constructor
parameter; the class already reads `Service.Config.Get<…>()` inside `Draw`, and its constructor
takes eight parameters already.

### 4. `Coord` column

`MultiboxAltReportSlot` gains `fixed byte CoordPlanName[NameMaxBytes]` with
`SetCoordPlanName`/`GetCoordPlanName` accessors mirroring the existing fixed-string fields. Slot
size grows 123 → 155 bytes, so `MultiboxAltReport.TotalSize` goes 1024 → 2048.

Alts track the name returned by `CoordinationPlanSync.Apply` in `_mboxLastCoordPlanName` and write
it into their report slot each frame alongside the preset/plan/build fields.

The dashboard adds a `Coord` column between `Plan` and `Update`:

- green when the reported name equals main's selected coordination plan name for the active module
- orange otherwise (alt is on a different or stale plan)
- `-` when the alt has not reported

### Version skew

The report struct layout changes, so main and alts must run the same build. An old-build client
holding the 1024-byte mapping makes `MemoryMappedFile.CreateOrOpen` fail on the new size; that
throw is already caught in `MultiboxAltReportReader`/`Writer`, so the report channel simply does
not connect and the dashboard shows `-`. Coordination plan sync itself is unaffected — that
channel carries JSON and is independent of the report struct. The dashboard's existing `Build`
column surfaces the mismatch.

### 5. Fixed-string truncation

`MultiboxAltReportSlot.WriteFixedString` uses `Encoding.UTF8.GetBytes(ReadOnlySpan, Span)`, which
*throws* when the destination is too small rather than truncating. Every fixed-string field in the
report holds a free-form user-typed name, so any preset, plan, or coordination plan name of 32+
UTF-8 bytes throws out of the alt's per-frame report write. Replaced with `Encoder.Convert`, which
fills what fits and stops without splitting a multi-byte sequence.

This is a pre-existing defect, not one introduced here, but the new coordination plan name field
makes it considerably easier to hit.

## Testing

- `LogPlanner/TransportTests.TransportAltReportFitsBudget` already guards the report size budget,
  but against a hardcoded `1024`. Changed to reference `MultiboxAltReport.TotalSize` and
  `MaxSlots` so the next slot growth reports the real numbers.
- `MultiboxSyncStateTests`: round-trip a coordination plan name through
  `SetCoordPlanName`/`GetCoordPlanName`; truncation of an over-long ASCII name; truncation of a
  multi-byte name on a code point boundary; independence from the other three fixed strings.
- New `CoordinationPlanSelectionTests`: `SelectPlan` accepts a valid index, accepts `-1`, rejects
  out-of-range values, no-ops on an already-current index, fires `ListModified` exactly once per
  accepted change, and persists `SelectedIndex` to the manifest. `IsSelected` distinguishes the
  selected instance from a record-equal shallow copy.

The push gate itself is not directly unit tested — it lives in `Plugin`, which needs Dalamud. Its
one non-obvious predicate, `IsSelected`, is tested on the database instead; the gate is a single
call to it.

## Out of scope

- Selecting coordination plans for an encounter other than the active one. The config-UI module
  popup remains the place to create and edit plans for arbitrary encounters.
- Changing `ModuleViewer`'s `if (list.SelectedIndex < 0)` guard on plan creation. Creating a plan
  mid-fight should not hijack the live selection; the new dropdown is the way to switch.
- Propagating a *deselection* to alts. It needs a new message shape on the plan channel — the
  current envelope derives the encounter from the plan payload, so a clear message would have to
  carry the encounter type itself, and older alts would log it as a failed apply. `SelectPlan(-1)`
  still exists and is still used by the deserializer's repair path; only the UI omits it.
- Propagating plan *deletion* to alts. `ModifyPlan(existing, null)` already left alts holding the
  deleted plan before this change; unchanged here.
