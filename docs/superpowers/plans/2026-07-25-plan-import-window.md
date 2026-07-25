# Plan import window Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add an in-game window, opened by `/bmr mitplan` or `/bmr moveplan` with no argument, that imports a pasted pullplanner mitplan/moveplan JSON.

**Architecture:** The two plan loaders gain a string-parsing entry point, the two command classes gain an overload that takes an already-parsed file, and a new single-file ImGui window ties a paste box to them. Plan type is detected from the payload's `schemaVersion` by a small standalone prober, so the window never has to guess from which command opened it. No import logic moves or changes — the window reuses `MitPlanCommand`/`MovePlanCommand` exactly as the path form does.

**Tech Stack:** C# / .NET 10 (`net10.0-windows10.0.26100.0`), Dalamud plugin APIs, `Dalamud.Bindings.ImGui`, `Dalamud.Interface.Utility.Raii` (`ImRaii`), xUnit.

Spec: `docs/superpowers/specs/2026-07-25-plan-import-window-design.md`

## Global Constraints

- Target framework is `net10.0-windows10.0.26100.0`; the plugin builds on macOS against the Dalamud assemblies under `~/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/` (resolved by `BossMod/BossModReborn.csproj:59-61`). Do not add package references.
- Build: `dotnet build BossModReborn.sln -c Debug`. Tests: `dotnet test BossMod.Tests/BossMod.Tests.csproj`.
- Existing behavior of `/bmr mitplan <path>` and `/bmr moveplan <path>` must not change, including the exact text of error messages. The existing `MitPlanFileTests` and `MovePlanImportTests` must pass **unmodified** except for tests added by this plan.
- `ImGui.GetClipboardText()` returns `string`. `ImGui.InputTextMultiline` overload to use is `(ImU8String label, ref string input, int maxLength, Vector2 size)` — a plain string literal converts to `ImU8String` implicitly, as in `BossMod/Debug/DebugCollision.cs:1001`.
- Repo style: file-scoped namespaces, `[]` collection expressions, explicit `using System...` lines matching the neighboring file, comments explain *why* not *what*.
- Commit after each task. Conventional commit subjects, imperative mood, ≤72 chars.

---

### Task 1: String parsing for both plan files

**Files:**
- Modify: `BossMod/LogPlanner/MitPlanFile.cs:19-70`
- Modify: `BossMod/Coordination/MovePlanFile.cs:20-71`
- Test: `BossMod.Tests/LogPlanner/MitPlanFileTests.cs`
- Test: `BossMod.Tests/Coordination/MovePlanImportTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces:
  - `static MitPlanFile? MitPlanFile.Parse(string text, string source, out string? error)`
  - `static MovePlanFile? MovePlanFile.Parse(string text, string source, out string? error)`

  `source` is the label that prefixes every error message: the path when called from `Load`, `"pasted text"` when called from the window.

- [ ] **Step 1: Write the failing tests for `MitPlanFile.Parse`**

Add to `BossMod.Tests/LogPlanner/MitPlanFileTests.cs`, after the existing `EmptyEventsFails` test. `ValidDoc` is the existing const at the top of that class — reuse it, do not redefine it.

```csharp
    [Fact]
    public void ParsesFromStringWithSourceLabel()
    {
        var plan = MitPlanFile.Parse(ValidDoc, "pasted text", out var error);

        Assert.Null(error);
        Assert.NotNull(plan);
        Assert.Equal("TestModule", plan!.Module);
        Assert.Equal(2, plan.Events.Count);
        Assert.Equal(1, plan.DeficitCount);
    }

    [Fact]
    public void ParseLabelsSchemaMismatchWithSource()
    {
        var doc = ValidDoc.Replace("mitplan-1", "mitplan-9", StringComparison.Ordinal);

        var plan = MitPlanFile.Parse(doc, "pasted text", out var error);

        Assert.Null(plan);
        Assert.Equal(
            "pasted text: unsupported schemaVersion 'mitplan-9', expected 'mitplan-1'", error);
    }

    [Fact]
    public void ParseLabelsMalformedJsonWithSource()
    {
        var plan = MitPlanFile.Parse("{ not valid json", "pasted text", out var error);

        Assert.Null(plan);
        Assert.NotNull(error);
        Assert.StartsWith("pasted text: failed to parse mitplan json:", error);
    }
```

- [ ] **Step 2: Write the failing tests for `MovePlanFile.Parse`**

Add to `BossMod.Tests/Coordination/MovePlanImportTests.cs`, after the existing `EmptyRolesFails` test and before the `// --- Importer ---` divider. `ValidDoc` is the existing const at the top of that class.

```csharp
    [Fact]
    public void ParsesFromStringWithSourceLabel()
    {
        var file = MovePlanFile.Parse(ValidDoc, "pasted text", out var error);

        Assert.Null(error);
        Assert.NotNull(file);
        Assert.NotEmpty(file!.Roles);
    }

    [Fact]
    public void ParseLabelsSchemaMismatchWithSource()
    {
        var doc = ValidDoc.Replace("moveplan-1", "moveplan-9", StringComparison.Ordinal);

        var file = MovePlanFile.Parse(doc, "pasted text", out var error);

        Assert.Null(file);
        Assert.Equal(
            "pasted text: unsupported schemaVersion 'moveplan-9', expected 'moveplan-1'", error);
    }

    [Fact]
    public void ParseLabelsMalformedJsonWithSource()
    {
        var file = MovePlanFile.Parse("{ not valid json", "pasted text", out var error);

        Assert.Null(file);
        Assert.NotNull(error);
        Assert.StartsWith("pasted text: failed to parse moveplan json:", error);
    }
```

- [ ] **Step 3: Run the tests to verify they fail**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter "FullyQualifiedName~MitPlanFileTests|FullyQualifiedName~MovePlanImportTests"`

Expected: build failure, `error CS0117: 'MitPlanFile' does not contain a definition for 'Parse'` (and the same for `MovePlanFile`).

- [ ] **Step 4: Split `MitPlanFile.Load`**

In `BossMod/LogPlanner/MitPlanFile.cs`, replace the whole `Load` method (lines 19-70) with:

```csharp
    public static MitPlanFile? Load(string path, out string? error)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            error = $"{path}: failed to read mitplan file: {ex.Message}";
            return null;
        }

        return Parse(text, path, out error);
    }

    // `source` names the payload in error messages: the file path for Load, "pasted text" for the
    // import window, which has no path to report.
    public static MitPlanFile? Parse(string text, string source, out string? error)
    {
        try
        {
            using var jdoc = JsonDocument.Parse(text);
            var root = jdoc.RootElement;

            var schemaVersion = root.GetProperty("schemaVersion").GetString();
            if (schemaVersion != SchemaVersion)
            {
                error = $"{source}: unsupported schemaVersion '{schemaVersion}', " +
                    $"expected '{SchemaVersion}'";
                return null;
            }

            var events = new List<MitPlanEvent>();
            foreach (var je in root.GetProperty("events").EnumerateArray())
                events.Add(ParseEvent(je));

            if (events.Count == 0)
            {
                error = $"{source}: mitplan has no events";
                return null;
            }

            var deficitCount = root.GetProperty("deficits").GetArrayLength();

            error = null;
            return new MitPlanFile(
                root.GetProperty("module").GetString() ?? "",
                root.GetProperty("threshold").GetSingle(),
                root.GetProperty("pullsUsed").GetInt32(),
                root.GetProperty("feasible").GetBoolean(),
                events,
                deficitCount);
        }
        catch (Exception ex)
        {
            error = $"{source}: failed to parse mitplan json: {ex.Message}";
            return null;
        }
    }
```

- [ ] **Step 5: Split `MovePlanFile.Load`**

In `BossMod/Coordination/MovePlanFile.cs`, replace the whole `Load` method (lines 20-71) with:

```csharp
    public static MovePlanFile? Load(string path, out string? error)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            error = $"{path}: failed to read moveplan file: {ex.Message}";
            return null;
        }

        return Parse(text, path, out error);
    }

    // `source` names the payload in error messages: the file path for Load, "pasted text" for the
    // import window, which has no path to report.
    public static MovePlanFile? Parse(string text, string source, out string? error)
    {
        try
        {
            using var jdoc = JsonDocument.Parse(text);
            var root = jdoc.RootElement;

            var schemaVersion = root.GetProperty("schemaVersion").GetString();
            if (schemaVersion != SchemaVersion)
            {
                error = $"{source}: unsupported schemaVersion '{schemaVersion}', " +
                    $"expected '{SchemaVersion}'";
                return null;
            }

            var roles = new Dictionary<string, List<MovePlanEntry>>();
            foreach (var jrole in root.GetProperty("roles").EnumerateObject())
            {
                var entries = new List<MovePlanEntry>();
                foreach (var je in jrole.Value.EnumerateArray())
                    entries.Add(ParseEntry(je));
                roles[jrole.Name] = entries;
            }

            if (roles.Count == 0)
            {
                error = $"{source}: moveplan has no roles";
                return null;
            }

            error = null;
            return new MovePlanFile(
                root.GetProperty("module").GetString() ?? "",
                root.GetProperty("pullsUsed").GetInt32(),
                roles);
        }
        catch (Exception ex)
        {
            error = $"{source}: failed to parse moveplan json: {ex.Message}";
            return null;
        }
    }
```

- [ ] **Step 6: Run the tests to verify they pass**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter "FullyQualifiedName~MitPlanFileTests|FullyQualifiedName~MovePlanImportTests"`

Expected: PASS, with 6 more tests than before and zero failures. The pre-existing `MalformedJsonFails` and `MissingFileFails` tests must still pass — they assert the path appears in the error, which is what proves `source` substitution preserved the old messages.

- [ ] **Step 7: Commit**

```bash
git add BossMod/LogPlanner/MitPlanFile.cs BossMod/Coordination/MovePlanFile.cs \
        BossMod.Tests/LogPlanner/MitPlanFileTests.cs BossMod.Tests/Coordination/MovePlanImportTests.cs
git commit -m "refactor: parse mitplan/moveplan json from a string"
```

---

### Task 2: Plan type detection

**Files:**
- Create: `BossMod/PlanImport/PlanImportDetector.cs`
- Test: `BossMod.Tests/PlanImport/PlanImportDetectorTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces:
  - `enum BossMod.PlanImport.PlanImportKind { None, MitPlan, MovePlan }`
  - `readonly record struct BossMod.PlanImport.PlanImportProbe(PlanImportKind Kind, string Module, string Summary, string? Error)`
  - `static PlanImportProbe PlanImportDetector.Probe(string text)`

  `Summary` is display text like `mitplan-1 / M10STheXtremes (22 pulls, 225 events)`. `Error` is non-null exactly when `Kind == PlanImportKind.None`.

- [ ] **Step 1: Write the failing tests**

Create `BossMod.Tests/PlanImport/PlanImportDetectorTests.cs`:

```csharp
using BossMod.PlanImport;
using Xunit;

namespace BossMod.Tests.PlanImport;

public class PlanImportDetectorTests
{
    private const string MitDoc = """
    {
      "schemaVersion": "mitplan-1",
      "module": "BossMod.Dawntrail.Savage.M10STheXtremes.M10STheXtremes",
      "threshold": 0.8,
      "pullsUsed": 22,
      "feasible": false,
      "events": [ { "aid": 1 }, { "aid": 2 }, { "aid": 3 } ],
      "deficits": []
    }
    """;

    private const string MoveDoc = """
    {
      "schemaVersion": "moveplan-1",
      "module": "BossMod.Dawntrail.Ultimate.DMU.DMU",
      "pullsUsed": 71,
      "roles": { "MT": [ { "stateId": 1 } ], "H1": [] }
    }
    """;

    [Fact]
    public void DetectsMitPlan()
    {
        var probe = PlanImportDetector.Probe(MitDoc);

        Assert.Equal(PlanImportKind.MitPlan, probe.Kind);
        Assert.Null(probe.Error);
        Assert.Equal("BossMod.Dawntrail.Savage.M10STheXtremes.M10STheXtremes", probe.Module);
        Assert.Equal("mitplan-1 / M10STheXtremes (22 pulls, 3 events)", probe.Summary);
    }

    [Fact]
    public void DetectsMovePlan()
    {
        var probe = PlanImportDetector.Probe(MoveDoc);

        Assert.Equal(PlanImportKind.MovePlan, probe.Kind);
        Assert.Null(probe.Error);
        Assert.Equal("moveplan-1 / DMU (71 pulls, 2 roles)", probe.Summary);
    }

    [Fact]
    public void EmptyTextIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("   ");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("nothing to import - paste a plan first", probe.Error);
    }

    [Fact]
    public void GarbageTextIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("hello world");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.NotNull(probe.Error);
        Assert.StartsWith("failed to parse json:", probe.Error);
    }

    [Fact]
    public void TruncatedJsonIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe(MitDoc[..40]);

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.NotNull(probe.Error);
        Assert.StartsWith("failed to parse json:", probe.Error);
    }

    [Fact]
    public void JsonWithoutSchemaVersionIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("""{ "module": "X" }""");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("not a plan document (no schemaVersion)", probe.Error);
    }

    [Fact]
    public void UnsupportedSchemaVersionIsReportedVerbatim()
    {
        var probe = PlanImportDetector.Probe("""{ "schemaVersion": "mitplan-9" }""");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("unsupported schemaVersion 'mitplan-9'", probe.Error);
    }

    [Fact]
    public void JsonArrayIsNotAPlan()
    {
        var probe = PlanImportDetector.Probe("[1, 2, 3]");

        Assert.Equal(PlanImportKind.None, probe.Kind);
        Assert.Equal("not a plan document (expected a json object)", probe.Error);
    }
}
```

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter "FullyQualifiedName~PlanImportDetectorTests"`

Expected: build failure, `error CS0246: The type or namespace name 'PlanImport' does not exist in the namespace 'BossMod'`.

- [ ] **Step 3: Write the implementation**

Create `BossMod/PlanImport/PlanImportDetector.cs`:

```csharp
using System.Text.Json;

namespace BossMod.PlanImport;

public enum PlanImportKind { None, MitPlan, MovePlan }

// Kind == None <=> Error != null.
public readonly record struct PlanImportProbe(PlanImportKind Kind, string Module, string Summary,
    string? Error);

// Reads just the envelope (schemaVersion/module/counts) of a pasted plan so the import window can
// show what it is holding and enable the right importer, without paying for a full parse on every
// keystroke or having to try both parsers to find out.
public static class PlanImportDetector
{
    public static PlanImportProbe Probe(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Failure("nothing to import - paste a plan first");

        try
        {
            using var jdoc = JsonDocument.Parse(text);
            var root = jdoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Failure("not a plan document (expected a json object)");

            var schema = StringProp(root, "schemaVersion");
            var module = StringProp(root, "module") ?? "";
            var pulls = root.TryGetProperty("pullsUsed", out var jp)
                && jp.ValueKind == JsonValueKind.Number && jp.TryGetInt32(out var n)
                ? n : 0;

            return schema switch
            {
                "mitplan-1" => new(PlanImportKind.MitPlan, module,
                    $"mitplan-1 / {ShortModule(module)} ({pulls} pulls, " +
                    $"{ArrayLength(root, "events")} events)",
                    null),
                "moveplan-1" => new(PlanImportKind.MovePlan, module,
                    $"moveplan-1 / {ShortModule(module)} ({pulls} pulls, " +
                    $"{ObjectCount(root, "roles")} roles)",
                    null),
                null => Failure("not a plan document (no schemaVersion)"),
                _ => Failure($"unsupported schemaVersion '{schema}'"),
            };
        }
        catch (JsonException ex)
        {
            return Failure($"failed to parse json: {ex.Message}");
        }
    }

    private static PlanImportProbe Failure(string error) => new(PlanImportKind.None, "", "", error);

    private static string? StringProp(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int ArrayLength(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array
            ? prop.GetArrayLength()
            : 0;

    private static int ObjectCount(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Object)
            return 0;
        var count = 0;
        foreach (var _ in prop.EnumerateObject())
            ++count;
        return count;
    }

    // full module type names are long ("BossMod.Dawntrail.Savage.M10STheXtremes.M10STheXtremes");
    // the last segment is what the user recognizes
    private static string ShortModule(string module)
    {
        var dot = module.LastIndexOf('.');
        return dot >= 0 && dot < module.Length - 1 ? module[(dot + 1)..] : module;
    }
}
```

- [ ] **Step 4: Run the tests to verify they pass**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter "FullyQualifiedName~PlanImportDetectorTests"`

Expected: PASS, 8 tests.

- [ ] **Step 5: Commit**

```bash
git add BossMod/PlanImport/PlanImportDetector.cs BossMod.Tests/PlanImport/PlanImportDetectorTests.cs
git commit -m "feat: detect plan type from a pasted json payload"
```

---

### Task 3: Command overloads taking a parsed plan

**Files:**
- Modify: `BossMod/LogPlanner/MitPlanCommand.cs:12-20`
- Modify: `BossMod/Coordination/MovePlanCommand.cs:12-20`

**Interfaces:**
- Consumes: `MitPlanFile`, `MovePlanFile` (Task 1).
- Produces:
  - `static bool MitPlanCommand.Execute(MitPlanFile file, PlanDatabase planDB, WorldState ws, IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print)`
  - `static bool MovePlanCommand.Execute(MovePlanFile file, CoordinationPlanDatabase? planDB, Action<string> print)`

No new tests: this is a pure extraction with no new behavior, and the existing `MitPlanFileTests`/`MovePlanImportTests` plus a clean build are the check. The window in Task 4 is the first caller.

- [ ] **Step 1: Add the `MitPlanCommand` overload**

In `BossMod/LogPlanner/MitPlanCommand.cs`, replace lines 12-20 (the `Execute` signature through the `if (file == null) { … }` block) with:

```csharp
    public static void Execute(string path, PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print)
    {
        var file = MitPlanFile.Load(path, out var error);
        if (file == null)
        {
            print($"[BMR] mitplan: {error}");
            return;
        }

        Execute(file, planDB, ws, pushWriter, print);
    }

    // same import path for an already-parsed plan: the import window parses pasted text itself and
    // has already reported its own parse errors. Returns whether any plan was actually stored, so
    // callers (the import window) can distinguish a real import from a reported failure.
    public static bool Execute(MitPlanFile file, PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print)
    {
```

The rest of the original method body — starting at `var moduleType = Type.GetType(file.Module);` — stays exactly as it is and now belongs to the new overload.

- [ ] **Step 2: Add the `MovePlanCommand` overload**

In `BossMod/Coordination/MovePlanCommand.cs`, replace lines 12-20 (the `Execute` signature through the `if (file == null) { … }` block) with:

```csharp
    public static void Execute(string path, CoordinationPlanDatabase? planDB, Action<string> print)
    {
        var file = MovePlanFile.Load(path, out var error);
        if (file == null)
        {
            print($"[BMR] moveplan: {error}");
            return;
        }

        Execute(file, planDB, print);
    }

    // same import path for an already-parsed plan: the import window parses pasted text itself and
    // has already reported its own parse errors. Returns whether the stored plan actually changed,
    // so callers (the import window) can distinguish a real import from a reported failure.
    public static bool Execute(MovePlanFile file, CoordinationPlanDatabase? planDB,
        Action<string> print)
    {
```

The rest of the original method body — starting at `if (planDB == null)` — stays exactly as it is and now belongs to the new overload.

- [ ] **Step 3: Build and run the full test suite**

Run: `dotnet build BossModReborn.sln -c Debug`
Expected: `Build succeeded`, zero warnings.

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj`
Expected: PASS, zero failures.

- [ ] **Step 4: Commit**

```bash
git add BossMod/LogPlanner/MitPlanCommand.cs BossMod/Coordination/MovePlanCommand.cs
git commit -m "refactor: accept a parsed plan in mitplan/moveplan commands"
```

---

### Task 4: The import window

**Files:**
- Create: `BossMod/PlanImport/UIPlanImportWindow.cs`

**Interfaces:**
- Consumes: `PlanImportDetector.Probe` (Task 2), `MitPlanFile.Parse`/`MovePlanFile.Parse` (Task 1), the parsed-file `Execute` overloads (Task 3).
- Produces: `UIPlanImportWindow(PlanDatabase planDB, WorldState ws, IMultiboxCdPlanSyncWriter? pushWriter, Func<CoordinationPlanDatabase?> coordDB)` — a detached `UIWindow` named `"Plan import"`.

There is no unit test: this file is ImGui drawing, which no window in this repo unit-tests. Its verification is a clean build plus the in-game smoke run in Task 5.

- [ ] **Step 1: Write the window**

Create `BossMod/PlanImport/UIPlanImportWindow.cs`:

```csharp
using BossMod.Autorotation;
using BossMod.Coordination;
using BossMod.LogPlanner;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod.PlanImport;

// Paste target for pullplanner output: `/bmr mitplan` or `/bmr moveplan` with no path opens this
// window, the plan json goes into the box (pasted by hand or pulled from the clipboard), and Import
// runs the same MitPlanCommand/MovePlanCommand path the `<path>` form uses. Exists because
// pullplanner runs on a workstation while the game often runs on another machine, where the plan
// file is not reachable by path.
public sealed class UIPlanImportWindow : UIWindow
{
    // ImGui's text editor walks the whole buffer every frame and real mitplans run 100-200 KB,
    // which stutters the game visibly. Past this size the editor becomes a read-only summary; the
    // payload still imports.
    private const int LargeTextThreshold = 64 * 1024;
    // Dalamud's ref-string InputTextMultiline overload rents a buffer of this size on every draw;
    // the editor is never drawn above LargeTextThreshold, so the cap only needs to cover that.
    private const int MaxTextLength = LargeTextThreshold + 1;
    private const int MaxLogLines = 200;

    private static readonly Vector4 ColorRed = new(1f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 ColorGreen = new(0.4f, 1f, 0.4f, 1f);
    private static readonly Vector4 ColorGray = new(0.7f, 0.7f, 0.7f, 1f);

    private readonly PlanDatabase _planDB;
    private readonly WorldState _ws;
    private readonly IMultiboxCdPlanSyncWriter? _pushWriter;
    // resolved per import, never captured: CoordinationManager.Database is a static assigned during
    // initialization, so a window opened before that would hold a null forever
    private readonly Func<CoordinationPlanDatabase?> _coordDB;

    private string _text = "";
    private PlanImportProbe _probe;
    private readonly List<string> _log = [];

    public UIPlanImportWindow(PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Func<CoordinationPlanDatabase?> coordDB)
        : base("Plan import", true, new(700f, 500f))
    {
        _planDB = planDB;
        _ws = ws;
        _pushWriter = pushWriter;
        _coordDB = coordDB;
        _probe = PlanImportDetector.Probe("");
    }

    public override void Draw()
    {
        DrawToolbar();
        DrawEditor();
        DrawDetection();
        DrawImportButton();
        DrawLog();
    }

    private void DrawToolbar()
    {
        if (ImGui.Button("Paste from clipboard"))
        {
            var clip = ImGui.GetClipboardText() ?? "";
            if (clip.Length == 0)
                AddLog("[BMR] plan import: clipboard is empty");
            else
                SetText(clip);
        }
        ImGui.SameLine();
        if (ImGui.Button("Clear"))
            SetText("");
        ImGui.SameLine();
        ImGui.TextColored(ColorGray, $"{_text.Length / 1024} KB");
    }

    private void DrawEditor()
    {
        if (_text.Length > LargeTextThreshold)
        {
            ImGui.TextColored(ColorGray,
                "too large to edit in-game - press Clear to replace it");
            return;
        }

        var edited = _text;
        var size = new Vector2(-1f, ImGui.GetTextLineHeight() * 12f);
        if (ImGui.InputTextMultiline("##json", ref edited, MaxTextLength, size))
            SetText(edited);
    }

    private void DrawDetection()
    {
        if (_text.Length == 0)
            ImGui.TextColored(ColorGray, "paste a pullplanner mitplan or moveplan json");
        else if (_probe.Error != null)
            ImGui.TextColored(ColorRed, _probe.Error);
        else
            ImGui.TextColored(ColorGreen, $"detected: {_probe.Summary}");
    }

    private void DrawImportButton()
    {
        using (ImRaii.Disabled(_probe.Kind == PlanImportKind.None))
        {
            if (ImGui.Button("Import"))
                Import();
        }
    }

    private void DrawLog()
    {
        if (_log.Count == 0)
            return;

        using var child = ImRaii.Child("ImportLog", new Vector2(0f, 0f), true);
        if (!child)
            return;
        for (var i = 0; i < _log.Count; ++i)
            ImGui.TextUnformatted(_log[i]);
    }

    // probing is done here rather than in Draw so a 200 KB payload is parsed once per change
    // instead of once per frame
    private void SetText(string text)
    {
        _text = text;
        _probe = PlanImportDetector.Probe(text);
    }

    private void Import()
    {
        switch (_probe.Kind)
        {
            case PlanImportKind.MitPlan:
                var mit = MitPlanFile.Parse(_text, "pasted text", out var mitError);
                if (mit == null)
                    AddLog($"[BMR] mitplan: {mitError}");
                else
                    _imported = MitPlanCommand.Execute(mit, _planDB, _ws, _pushWriter, AddLog);
                break;
            case PlanImportKind.MovePlan:
                var move = MovePlanFile.Parse(_text, "pasted text", out var moveError);
                if (move == null)
                    AddLog($"[BMR] moveplan: {moveError}");
                else
                    _imported = MovePlanCommand.Execute(move, _coordDB(), AddLog);
                break;
        }
    }

    // mirrors what the `<path>` command form does (chat output) while also keeping the lines in the
    // window, where the user is looking
    private void AddLog(string line)
    {
        _log.Add(line);
        if (_log.Count > MaxLogLines)
            _log.RemoveRange(0, _log.Count - MaxLogLines);
        Service.ChatGui.Print(line);
    }
}
```

- [ ] **Step 2: Build**

Run: `dotnet build BossModReborn.sln -c Debug`
Expected: `Build succeeded`, zero warnings. If `Vector2`/`Vector4` or `List<>` need a `using`, check `BossMod/BossModReborn.csproj:20-42` for the project's implicit `Using` items before adding one.

- [ ] **Step 3: Commit**

```bash
git add BossMod/PlanImport/UIPlanImportWindow.cs
git commit -m "feat: add plan import window with a paste box"
```

---

### Task 5: Wire the window to the commands

**Files:**
- Modify: `BossMod/Framework/Plugin.cs:427-447`

**Interfaces:**
- Consumes: `UIPlanImportWindow` (Task 4).
- Produces: `/bmr mitplan` and `/bmr moveplan` with no argument open the window.

- [ ] **Step 1: Replace the two usage-line branches**

In `BossMod/Framework/Plugin.cs`, replace `HandleMitPlanCommand` and `HandleMovePlanCommand` (lines 427-447) with:

```csharp
    private void HandleMitPlanCommand(string[] messageData)
    {
        if (messageData.Length < 2)
        {
            OpenPlanImportWindow();
            return;
        }
        LogPlanner.MitPlanCommand.Execute(string.Join(" ", messageData[1..]), _rotationDB.Plans, _ws,
            _mboxCdPlanWriter, msg => Service.ChatGui.Print(msg));
    }

    private void HandleMovePlanCommand(string[] messageData)
    {
        if (messageData.Length < 2)
        {
            OpenPlanImportWindow();
            return;
        }
        Coordination.MovePlanCommand.Execute(string.Join(" ", messageData[1..]),
            Coordination.CoordinationManager.Database, msg => Service.ChatGui.Print(msg));
    }

    // detached window: UIWindow's ctor focuses an already-open "Plan import" instead of opening a
    // second one, so repeating the command is harmless
    private void OpenPlanImportWindow()
        => _ = new PlanImport.UIPlanImportWindow(_rotationDB.Plans, _ws, _mboxCdPlanWriter,
            static () => Coordination.CoordinationManager.Database);
```

- [ ] **Step 2: Build and run the full test suite**

Run: `dotnet build BossModReborn.sln -c Debug`
Expected: `Build succeeded`, zero warnings.

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj`
Expected: PASS, zero failures.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Framework/Plugin.cs
git commit -m "feat: open the import window on bare mitplan/moveplan"
```

- [ ] **Step 4: In-game smoke run (user, on the game machine)**

Write this checklist to `.superpowers/sdd/plan-import-window-smoke.md` and commit it, following the existing `.superpowers/sdd/mitplan-import-smoke.md` convention:

1. `/bmr mitplan` with no argument opens a window titled "Plan import". Running it again focuses that window instead of opening a second one; `/bmr moveplan` focuses the same window.
2. Copy a small mitplan JSON (e.g. `Tools/pullplanner/out/m10s-mitplan.json`) and press **Paste from clipboard**. The detection line reads `detected: mitplan-1 / M10STheXtremes (22 pulls, 225 events)`; the KB counter matches the file size.
3. Press **Import**. Per-job `imported plan for <JOB> (n entries)` lines appear in the window log and in chat, and the plans show up in the autorotation plan list for that encounter.
4. Press **Clear**, then paste a moveplan JSON. Detection reads `moveplan-1 / …`. With no coordination plan selected, **Import** reports `open /bmr coord and select or create one first` and changes nothing. After `/bmr coord` creates/selects one, **Import** reports per-role counts and the Movement lane gains `moveplan …` entries.
5. Paste a 100 KB+ mitplan: the editor is replaced by `too large to edit in-game - press Clear to replace it`, the game does not stutter, and **Import** still works.
6. Type garbage into the box: the detection line turns red, **Import** is greyed out.
7. `/bmr mitplan <path>` and `/bmr moveplan <path>` still behave exactly as before.

Report any step that fails before the branch is considered done.

---

## Self-Review

**Spec coverage:**

| Spec section | Task |
|---|---|
| 1. Entry point | Task 5 |
| 2. Parsing from a string | Task 1 |
| 3. Import glue | Task 3 |
| 4. Type detection | Task 2 |
| 5. The window | Task 4 |
| 6. Errors | Task 2 (probe messages), Task 4 (empty clipboard, red detection line, disabled Import), Task 3 (existing command messages pass through unchanged) |
| Testing | Tasks 1-2 (unit), Tasks 4-5 (build + smoke) |
| Not included | Nothing to implement |

**Type consistency:** `PlanImportKind`, `PlanImportProbe(Kind, Module, Summary, Error)`, `PlanImportDetector.Probe`, `MitPlanFile.Parse(text, source, out error)`, `MovePlanFile.Parse(text, source, out error)`, and both `Execute` overloads are used with the same names and signatures in every task that references them. The summary strings asserted in Task 2's tests match the format strings in Task 2's implementation (`mitplan-1 / M10STheXtremes (22 pulls, 3 events)`).
