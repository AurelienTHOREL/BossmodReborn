# Plan import window

Date: 2026-07-25

## Problem

`/bmr mitplan <path>` and `/bmr moveplan <path>` are the only way to get a pullplanner plan into
the game, and they take a filesystem path only (`Plugin.cs:427-447`). That works when the plan
JSON sits on the same machine as the game client, which is not the common case: pullplanner runs
on a workstation and the game frequently runs elsewhere (a VM, a second box, a different OS).
Getting a plan across today means finding a shared folder, copying the file, and typing an
absolute path into the chat box with no completion and no feedback until the command runs.

Pasting the JSON is the natural transport — it survives any clipboard bridge between machines —
but there is nowhere in the plugin to paste it.

## Design

### 1. Entry point

`Plugin.HandleMitPlanCommand` and `Plugin.HandleMovePlanCommand` currently print a usage line when
invoked with no argument. Both instead open the import window:

```
/bmr mitplan             -> opens the import window
/bmr mitplan <path>      -> unchanged: imports the file, reports to chat
/bmr moveplan            -> opens the same window
/bmr moveplan <path>     -> unchanged
```

The window is detached (`UIWindow(name, detached: true, …)`), so `UIWindow`'s base constructor
focuses an already-open instance rather than creating a second one, and closing it disposes it.
This matches `HandleCoordinationCommand` and `HandleLogPlanCommand`, which already open detached
windows with `_ = new SomeWindow(…)`.

One window serves both plan types; the type is detected from the pasted payload rather than from
which command opened it, so a mitplan pasted after `/bmr moveplan` still imports correctly.

### 2. Parsing from a string

`MitPlanFile.Load(string path, out string? error)` (`MitPlanFile.cs:19`) and
`MovePlanFile.Load(string path, out string? error)` (`MovePlanFile.cs:20`) each read a file and
then parse its text. The parse half becomes public:

```csharp
public static MitPlanFile? Parse(string text, string source, out string? error)
public static MovePlanFile? Parse(string text, string source, out string? error)
```

`source` is the label that prefixes error messages — the path for `Load`, `"pasted text"` for the
window. `Load` keeps its signature and becomes read-file-then-`Parse`, so every existing error
string, caller, and test is unaffected.

### 3. Import glue

`MitPlanCommand.Execute(string path, …)` and `MovePlanCommand.Execute(string path, …)` load the
file and then act on it. Each gains an overload taking the already-parsed file:

```csharp
public static void Execute(MitPlanFile file, PlanDatabase planDB, WorldState ws,
    IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print)
public static void Execute(MovePlanFile file, CoordinationPlanDatabase? planDB, Action<string> print)
```

The path overloads become thin wrappers that load, report a load failure, and delegate. Everything
downstream — module resolution, `MitPlanImporter`/`MovePlanImporter`, the `planDB` writes, the
multibox batch push, the `ReportUnimportableFile` and empty-import guards — is untouched and stays
covered by its existing tests.

### 4. Type detection

A standalone `PlanImportDetector` reads the payload's envelope without committing to a full parse:

```csharp
public enum PlanImportKind { None, MitPlan, MovePlan }
public readonly record struct PlanImportProbe(PlanImportKind Kind, string Module, string Summary,
    string? Error);

public static PlanImportProbe Probe(string text)
```

`Probe` parses the JSON once, reads `schemaVersion`, and maps `"mitplan-1"` to
`PlanImportKind.MitPlan` and `"moveplan-1"` to `PlanImportKind.MovePlan`. It also reads `module`
and the type's headline count (`pullsUsed` plus event or role counts) into `Summary` for display.
Anything else — malformed JSON, a missing or unrecognized `schemaVersion` — comes back as
`Kind.None` with a human-readable `Error`.

Keeping this separate from the window makes detection testable without ImGui, and keeps the
window from having to attempt both `Parse` calls to find out what it is holding.

### 5. The window

`BossMod/PlanImport/UIPlanImportWindow.cs`, a single file of roughly 150 lines:

- **Paste from clipboard** button (`ImGui.GetClipboardText`) and **Clear**.
- **Editor**: `ImGui.InputTextMultiline` while the payload is below `LargeTextThreshold`
  (64 KB). Above that the editor is replaced by a summary line and the text becomes read-only —
  real mitplans run 100-200 KB, and ImGui's text editor walks the whole buffer every frame at
  that size. Once collapsed, replacing the payload means **Clear** then paste again. Import
  behaves identically in both states.
- **Detection line**: `detected: mitplan-1 / M10STheXtremes (22 pulls, 225 events)`, or the probe
  error in red. `Probe` runs only when the text changes, never per frame.
- **Import** button, enabled only when `Kind != None`, dispatching to the matching
  `Execute` overload.
- **Result log**: both commands already take an `Action<string> print`. The window passes a
  collector that appends to a bounded (200-line) scrolling list drawn below the button and also
  echoes each line to chat, preserving today's chat-visible record.

The window needs `PlanDatabase`, `WorldState`, and the `IMultiboxCdPlanSyncWriter?` — the same
dependencies `HandleMitPlanCommand` already resolves — passed in from `Plugin.cs`. The
coordination database is **not** captured: `CoordinationManager.Database` is a static assigned
during initialization (`CoordinationManager.cs:10,25`), so a window opened before that point would
hold a null forever. The window takes `Func<CoordinationPlanDatabase?>` and resolves it at import
time, which is also what `HandleMovePlanCommand` effectively does by reading the static per
command.

### 6. Errors

All of these are reported in the window's result log, in red, and never throw out of `Draw`:

| Condition | Message |
|---|---|
| Import pressed with an empty box | `nothing to import - paste a plan first` |
| Clipboard empty or unavailable | `clipboard is empty` |
| Malformed JSON / unknown `schemaVersion` | probe error, e.g. `unsupported schemaVersion 'mitplan-2'` |
| Module not registered | existing `unknown or unregistered module '…'` from the commands |
| No coordination plan selected (moveplan) | existing `open /bmr coord and select or create one first` |
| Batch too large for multibox transport | existing `push failed - batch too large for the transport` |

The last three already exist in the command layer and surface unchanged through `print`.

## Testing

- `MitPlanFile.Parse` / `MovePlanFile.Parse`: valid fixture, wrong `schemaVersion`, malformed
  JSON, empty events/roles, and the `source` label appearing in each error message. Added
  alongside the existing `MitPlanFileTests` and `MovePlanImportTests`.
- `PlanImportDetector.Probe`: both plan types, garbage text, empty string, truncated JSON, valid
  JSON with no `schemaVersion`, and a summary built from a real fixture.
- `Load` continues to be covered by the existing file-based tests, which must pass unmodified —
  that is the check that the refactor preserved behavior.

ImGui drawing is not unit-tested, consistent with every other window in the repo.

## Not included

- No file picker or drag-and-drop; `/bmr mitplan <path>` already covers files on the game machine.
- No path field inside the window, for the same reason.
- No editing affordances beyond a paste target — this is a transport, not an editor. Plan editing
  lives in the coordination plan editor and the log planner window.
