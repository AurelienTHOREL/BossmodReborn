# Coordination Planner Phase A Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Per-encounter coordination plans authored on the cooldown-planner timeline: 8 role-addressed movement lanes whose `GoTo` directives drive the AI to resolved positions via the existing `AssignmentHintBridge`.

**Architecture:** A new `BossMod.Coordination` namespace mirrors the cooldown-plan trio (`Plan`/`PlanDatabase`/`PlanExecution`) with a class-agnostic plan keyed by encounter type, reusing `Plan.Entry` for state-anchored windows, `PlanExecution` for the timeline mapping, `ColumnPlannerTrack` for the editor columns, and `PlayerPlan`→`AssignmentHintBridge` for movement. Spec: `docs/superpowers/specs/2026-07-02-coordination-planner-design.md` (§11 Phase A).

**Tech Stack:** C# / .NET 10 (`net10.0-windows10.0.26100.0`), Dalamud plugin, ImGui (`Dalamud.Bindings.ImGui`), System.Text.Json.

## Global Constraints

- Implementation branch: `feat/coordination-planner`, created from the current `feat/m12s2-rep1-ai-assignment` HEAD (the `BossMod.Assignments` layer this builds on exists only on that branch, not on `main`).
- Build verification for every task: `dotnet build BossMod/BossModReborn.csproj -c Debug` from the repo root; expected result contains `0 errors, 0 warnings`. Zero-warnings policy — fix any warning your change introduces.
- There is **no unit-test infrastructure** in this repo (established precedent: `docs/superpowers/specs/2026-05-14-multibox-positional-tp-design.md` "Testing"). Verification is per-task compile + the Manual In-Game Verification section at the end. Do not add a test project.
- All new runtime behavior is gated behind `CoordinationConfig.Enabled` (default `false`). With the toggle off, the only runtime change is a no-op call in `Plugin.Update`.
- Never modify AOE forbidden zones. Positioning is emitted exclusively through `Assignments.AssignmentHintBridge.Apply` (soft goal or inverted-circle forbidden zone).
- Position resolution must stay a pure function of (world state, plan, `PartyRolesConfig`) — no randomness, no per-client state — so all 8 clients compute identical results.
- Serialization: track/option identifiers as **names**, never indices; `StateID` as `0x%08X` hex string; only non-default value fields written (conventions from `BossMod/Autorotation/Plan.cs:55,256-276`).
- File naming/style: match repo conventions (file-scoped namespaces, `[]` collection literals, `Service.Log` for errors, no XML doc comments).
- Commit messages: `<type>(coordination): <description>`, imperative, ≤72 chars, no attribution trailers.
- **`BossMod/Framework/Plugin.cs` and `BossMod/Debug/DebugAddon.cs` carry uncommitted user WIP** (diagnostic code marked "Remove before merge"). Tasks touching `Plugin.cs` must make append-only insertions and MUST NOT commit the pre-existing WIP hunks — see Task 0 and the commit steps of Tasks 7 and 9.

---

### Task 0: Preflight — branch and working-tree safety

**Files:**
- No file changes.

**Interfaces:**
- Consumes: nothing.
- Produces: branch `feat/coordination-planner`; a decision on how to handle dirty `Plugin.cs`.

- [ ] **Step 1: Check working tree state**

Run: `git status --short`
Expected: `M BossMod/Debug/DebugAddon.cs` and `M BossMod/Framework/Plugin.cs` (user WIP), nothing else.

- [ ] **Step 2: Stash the user WIP so task commits stay clean**

```bash
git stash push -m "user WIP: Plugin.cs diagnostics + DebugAddon" BossMod/Framework/Plugin.cs BossMod/Debug/DebugAddon.cs
```

Note for the finishing session: restore with `git stash pop` after the last task. If the stash pop conflicts with Task 7/9 insertions, resolve by keeping both (the insertions are append-only single lines/blocks).

- [ ] **Step 3: Create the implementation branch**

```bash
git checkout -b feat/coordination-planner
```

- [ ] **Step 4: Verify baseline build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

---

### Task 1: Relax `ColumnPlannerTrack.GetDefaultValue` to the `StrategyValue` base

The timeline track base class hardcodes `StrategyValueTrack` as the element default; coordination tracks carry a different `StrategyValue` subclass. C# covariant returns keep both existing overrides source-compatible.

**Files:**
- Modify: `BossMod/Timeline/ColumnPlannerTrack.cs:211`

**Interfaces:**
- Consumes: `StrategyValue` (base, `BossMod/Autorotation/Strategy.cs:232`), `StrategyValueTrack` (`Strategy.cs:244`).
- Produces: `protected abstract StrategyValue GetDefaultValue();` — Task 8's track subclass overrides this returning a `CoordinationValue`.

- [ ] **Step 1: Change the abstract signature**

In `BossMod/Timeline/ColumnPlannerTrack.cs` line 211, change:

```csharp
    protected abstract StrategyValueTrack GetDefaultValue();
```

to:

```csharp
    protected abstract StrategyValue GetDefaultValue();
```

No other edits: the single call site (`ColumnPlannerTrack.cs:65`) passes the result to `AddElement(..., StrategyValue value)`, and the two existing overrides (`ColumnPlannerTrackTarget.cs:8`, `ColumnPlannerTrackStrategy.cs:12`) keep returning `StrategyValueTrack` via covariant returns.

- [ ] **Step 2: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Timeline/ColumnPlannerTrack.cs
git commit -m "refactor(coordination): relax planner track default value to StrategyValue"
```

---

### Task 2: `CoordinationValue` — the directive payload

**Files:**
- Create: `BossMod/Coordination/CoordinationValue.cs`

**Interfaces:**
- Consumes: `StrategyValue` abstract record (`Comment`, `ExpireIn`, `IsDefault()`, `DeserializeFields(JsonElement)`, `SerializeFields(Utf8JsonWriter)` — `BossMod/Autorotation/Strategy.cs:232-241`).
- Produces: `enum CoordinationDirective { Disabled, GoTo }`, `enum PositionRef { Absolute, ArenaCenter, Waymark, Boss }`, `sealed record class CoordinationValue : StrategyValue` with public fields `Option`, `Ref`, `RefParam`, `Offset1`, `Offset2`, `Radius` (=2f), `Hard`, `Weight` (=2f), `RangeMin`, `RangeMax`, `SectorDir`, `SectorWidth`, `FacingDeg` (=NaN). Used by every later task.

- [ ] **Step 1: Write the file**

```csharp
using System.Text.Json;
using BossMod.Autorotation;

namespace BossMod.Coordination;

// directive types for the per-role movement lane; serialized by name - append only, never reorder
public enum CoordinationDirective
{
    Disabled, // no opinion
    GoTo,     // move to the resolved position; window end = arrival deadline
}

// reference frame for resolving a directive's position from live world state each frame
public enum PositionRef
{
    Absolute,    // world coordinates in Offset1/Offset2
    ArenaCenter, // module arena center + world-frame offset
    Waymark,     // waymark RefParam (A..4) + world-frame offset; inert while unplaced
    Boss,        // primary actor, offsets in its facing frame (Offset1 = right, Offset2 = forward)
}

// payload of one coordination plan entry; plays the role StrategyValueTrack plays for
// cooldown plans (spec 2026-07-02-coordination-planner-design.md par.4). Fields past Weight are
// reserved for phase B (constraints/facing) - serialized now so later phases need no converter.
public sealed record class CoordinationValue : StrategyValue
{
    public CoordinationDirective Option;
    public PositionRef Ref;
    public int RefParam;      // waymark index for PositionRef.Waymark
    public float Offset1;     // x (world frame) or right (boss frame)
    public float Offset2;     // z (world frame) or forward (boss frame)
    public float Radius = 2f; // acceptance radius for hard directives
    public bool Hard;         // true = inverted forbidden zone (must reach), false = soft attraction
    public float Weight = 2f; // soft-goal weight (AssignmentHintBridge.DefaultSoftWeight)
    public float RangeMin;
    public float RangeMax;
    public float SectorDir;
    public float SectorWidth;
    public float FacingDeg = float.NaN;

    public override bool IsDefault() => Option == CoordinationDirective.Disabled;

    public override void DeserializeFields(JsonElement js)
    {
        if (js.TryGetProperty(nameof(Ref), out var jref))
            Ref = Enum.Parse<PositionRef>(jref.GetString() ?? "");
        if (js.TryGetProperty(nameof(RefParam), out var jrp))
            RefParam = jrp.GetInt32();
        if (js.TryGetProperty(nameof(Offset1), out var joff1))
            Offset1 = joff1.GetSingle();
        if (js.TryGetProperty(nameof(Offset2), out var joff2))
            Offset2 = joff2.GetSingle();
        if (js.TryGetProperty(nameof(Radius), out var jrad))
            Radius = jrad.GetSingle();
        if (js.TryGetProperty(nameof(Hard), out var jhard))
            Hard = jhard.GetBoolean();
        if (js.TryGetProperty(nameof(Weight), out var jweight))
            Weight = jweight.GetSingle();
        if (js.TryGetProperty(nameof(RangeMin), out var jrmin))
            RangeMin = jrmin.GetSingle();
        if (js.TryGetProperty(nameof(RangeMax), out var jrmax))
            RangeMax = jrmax.GetSingle();
        if (js.TryGetProperty(nameof(SectorDir), out var jsdir))
            SectorDir = jsdir.GetSingle();
        if (js.TryGetProperty(nameof(SectorWidth), out var jswidth))
            SectorWidth = jswidth.GetSingle();
        if (js.TryGetProperty(nameof(FacingDeg), out var jfacing))
            FacingDeg = jfacing.GetSingle();
        if (js.TryGetProperty(nameof(Comment), out var jcomment))
            Comment = jcomment.GetString() ?? "";
    }

    public override void SerializeFields(Utf8JsonWriter writer)
    {
        if (Ref != PositionRef.Absolute)
            writer.WriteString(nameof(Ref), Ref.ToString());
        if (RefParam != 0)
            writer.WriteNumber(nameof(RefParam), RefParam);
        if (Offset1 != 0)
            writer.WriteNumber(nameof(Offset1), Offset1);
        if (Offset2 != 0)
            writer.WriteNumber(nameof(Offset2), Offset2);
        if (Radius != 2f)
            writer.WriteNumber(nameof(Radius), Radius);
        if (Hard)
            writer.WriteBoolean(nameof(Hard), Hard);
        if (Weight != 2f)
            writer.WriteNumber(nameof(Weight), Weight);
        if (RangeMin != 0)
            writer.WriteNumber(nameof(RangeMin), RangeMin);
        if (RangeMax != 0)
            writer.WriteNumber(nameof(RangeMax), RangeMax);
        if (SectorDir != 0)
            writer.WriteNumber(nameof(SectorDir), SectorDir);
        if (SectorWidth != 0)
            writer.WriteNumber(nameof(SectorWidth), SectorWidth);
        if (!float.IsNaN(FacingDeg))
            writer.WriteNumber(nameof(FacingDeg), FacingDeg);
        if (Comment.Length > 0)
            writer.WriteString(nameof(Comment), Comment);
    }
}
```

Note: `Option` is intentionally NOT serialized here — the plan converter (Task 3) writes it by name at the entry level, mirroring how `JsonPlanConverter` handles option names (`Plan.cs:144,215`).

- [ ] **Step 2: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationValue.cs
git commit -m "feat(coordination): directive value payload with name-keyed serialization"
```

---

### Task 3: `CoordinationPlan` record + JSON converter

**Files:**
- Create: `BossMod/Coordination/CoordinationPlan.cs`

**Interfaces:**
- Consumes: `Plan.Entry` (`BossMod/Autorotation/Plan.cs:10-17` — `StateID`, `TimeSinceActivation`, `WindowLength`, `Disabled`, `Value`), `CoordinationValue`/`CoordinationDirective` (Task 2), `PartyRolesConfig.Assignment` (MT..R2 = 0..7), `BossModuleRegistry.FindByType`, `Service.Log`.
- Produces: `sealed record class CoordinationPlan(string Name, Type Encounter)` with `string Guid`, `List<float> PhaseDurations`, `List<Plan.Entry>[] Movement` (8 lanes, indexed by `(int)PartyRolesConfig.Assignment`), `const int NumRoles = 8`, `CoordinationPlan MakeClone()`. JSON shape: `{ Name, Encounter, PhaseDurations, Lanes: { "<role>": { "Movement": [entry...] } } }`.

- [ ] **Step 1: Write the file**

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;
using BossMod.Autorotation;

namespace BossMod.Coordination;

// per-encounter, class-agnostic positioning plan: one shared file drives all 8 clients
// (spec 2026-07-02-coordination-planner-design.md par.4); reuses Plan.Entry for state-anchored windows
[JsonConverter(typeof(JsonCoordinationPlanConverter))]
public sealed record class CoordinationPlan(string Name, Type Encounter)
{
    public const int NumRoles = 8; // PartyRolesConfig.Assignment MT..R2

    public string Guid = "";
    public string Name = Name;
    public Type Encounter = Encounter;
    public List<float> PhaseDurations = [];
    public List<Plan.Entry>[] Movement = MakeLanes(); // indexed by (int)PartyRolesConfig.Assignment

    private static List<Plan.Entry>[] MakeLanes()
    {
        var lanes = new List<Plan.Entry>[NumRoles];
        for (var i = 0; i < NumRoles; ++i)
            lanes[i] = [];
        return lanes;
    }

    public CoordinationPlan MakeClone() => this with
    {
        PhaseDurations = [.. PhaseDurations],
        Movement = [.. Movement.Select(l => new List<Plan.Entry>([.. l]))]
    };
}

// mirrors JsonPlanConverter: encounter/options by name, StateID as hex, non-default fields only
public class JsonCoordinationPlanConverter : JsonConverter<CoordinationPlan>
{
    public override CoordinationPlan? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var jdoc = JsonDocument.ParseValue(ref reader);
        var name = jdoc.RootElement.GetProperty(nameof(CoordinationPlan.Name)).GetString() ?? "";
        var encName = jdoc.RootElement.GetProperty(nameof(CoordinationPlan.Encounter)).GetString() ?? "";
        var encType = Type.GetType(encName);
        var encInfo = encType != null ? BossModuleRegistry.FindByType(encType) : null;
        if (encInfo == null)
        {
            Service.Log($"Error while deserializing coordination plan {name}: failed to find encounter {encName}");
            return null;
        }

        var res = new CoordinationPlan(name, encType!);
        foreach (var jd in jdoc.RootElement.GetProperty(nameof(CoordinationPlan.PhaseDurations)).EnumerateArray())
        {
            res.PhaseDurations.Add(jd.GetSingle());
        }

        if (jdoc.RootElement.TryGetProperty("Lanes", out var jlanes))
        {
            foreach (var jrole in jlanes.EnumerateObject())
            {
                if (!Enum.TryParse<PartyRolesConfig.Assignment>(jrole.Name, out var role) || role >= PartyRolesConfig.Assignment.Unassigned)
                {
                    Service.Log($"Error while deserializing coordination plan {name}: unknown role {jrole.Name}");
                    continue;
                }

                if (jrole.Value.TryGetProperty("Movement", out var jmovement))
                {
                    foreach (var js in jmovement.EnumerateArray())
                    {
                        var optName = js.GetProperty(nameof(CoordinationValue.Option)).GetString() ?? "";
                        if (!Enum.TryParse<CoordinationDirective>(optName, out var opt))
                        {
                            Service.Log($"Error while deserializing coordination plan {name}: unknown directive {optName} for {jrole.Name}");
                            continue;
                        }

                        var e = new Plan.Entry(new CoordinationValue() { Option = opt });
                        ReadEntryFields(ref e, js);
                        res.Movement[(int)role].Add(e);
                    }
                }
            }
        }
        return res;
    }

    public override void Write(Utf8JsonWriter writer, CoordinationPlan value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString(nameof(CoordinationPlan.Name), value.Name);
        writer.WriteString(nameof(CoordinationPlan.Encounter), value.Encounter.FullName);
        writer.WriteStartArray(nameof(CoordinationPlan.PhaseDurations));
        foreach (var d in value.PhaseDurations)
            writer.WriteNumberValue(d);
        writer.WriteEndArray();
        writer.WriteStartObject("Lanes");
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var lane = value.Movement[i];
            if (lane.Count == 0)
                continue;

            writer.WriteStartObject(((PartyRolesConfig.Assignment)i).ToString());
            writer.WriteStartArray("Movement");
            foreach (var e in lane)
            {
                writer.WriteStartObject();
                writer.WriteString(nameof(CoordinationValue.Option), ((CoordinationValue)e.Value).Option.ToString());
                WriteEntryFields(writer, e);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    // mirror of JsonPlanConverter.ReadEntryFields/WriteEntryFields (private there, so duplicated)
    private static void ReadEntryFields(ref Plan.Entry entry, in JsonElement jelem)
    {
        entry.StateID = uint.Parse((jelem.GetProperty(nameof(Plan.Entry.StateID)).GetString() ?? "")[2..], System.Globalization.NumberStyles.HexNumber);
        entry.TimeSinceActivation = jelem.GetProperty(nameof(Plan.Entry.TimeSinceActivation)).GetSingle();
        entry.WindowLength = jelem.GetProperty(nameof(Plan.Entry.WindowLength)).GetSingle();
        if (jelem.TryGetProperty(nameof(Plan.Entry.Disabled), out var jdisabled))
            entry.Disabled = jdisabled.GetBoolean();

        entry.Value.DeserializeFields(jelem);
    }

    private static void WriteEntryFields(Utf8JsonWriter writer, in Plan.Entry entry)
    {
        writer.WriteString(nameof(Plan.Entry.StateID), $"0x{entry.StateID:X8}");
        writer.WriteNumber(nameof(Plan.Entry.TimeSinceActivation), entry.TimeSinceActivation);
        writer.WriteNumber(nameof(Plan.Entry.WindowLength), entry.WindowLength);
        if (entry.Disabled)
            writer.WriteBoolean(nameof(Plan.Entry.Disabled), entry.Disabled);

        entry.Value.SerializeFields(writer);
    }
}
```

- [ ] **Step 2: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationPlan.cs
git commit -m "feat(coordination): per-encounter plan record with role-keyed lanes"
```

---

### Task 4: `CoordinationPlanDatabase` — storage, manifest, selection

**Files:**
- Create: `BossMod/Coordination/CoordinationPlanDatabase.cs`

**Interfaces:**
- Consumes: `CoordinationPlan` (Task 3), `VersionedJSONSchema` (`BossMod/Util/VersionedJSONSchema.cs` — `Load(FileInfo)` → `(document, payload)`, `Save(FileInfo, Action<Utf8JsonWriter>)`), `Serialization.BuildSerializationOptions/ReadJson/WriteJson`, `Utils.GetOrAdd` (`BossMod/Framework/Utils.cs:167`), `Event<T1>`/`Event<T1,T2>`.
- Produces: `sealed class CoordinationPlanDatabase` with nested `record class PlanList { int SelectedIndex = -1; List<CoordinationPlan> Plans; }`, ctor `(string rootPath)`, `PlanList GetPlans(Type module)`, `void ModifyManifest(Type encounter)`, `void ModifyPlan(CoordinationPlan? existing, CoordinationPlan? modified)`, events `ListModified`/`PlanModified`. Disk layout: `{rootPath}/{guid}.json` + `{rootPath}.manifest.json` (version 0).

- [ ] **Step 1: Write the file**

```csharp
using System.IO;
using System.Text.Json;

namespace BossMod.Coordination;

// on-disk store for coordination plans; mirrors Autorotation.PlanDatabase minus the class
// dimension (coordination plans are shared by the whole raid, so keyed by encounter only).
// plans in the database are treated as immutable; ModifyPlan replaces instances.
public sealed class CoordinationPlanDatabase
{
    public record class PlanList
    {
        public int SelectedIndex = -1;
        public List<CoordinationPlan> Plans = [];
    }

    public static readonly VersionedJSONSchema Schema = new(); // v0, no converters yet

    public readonly Dictionary<Type, PlanList> Plans = [];
    public Event<Type> ListModified = new();
    public Event<CoordinationPlan?, CoordinationPlan?> PlanModified = new(); // (old, new)

    private readonly FileInfo _manifestPath;
    private readonly DirectoryInfo _planStore;

    public CoordinationPlanDatabase(string rootPath)
    {
        _manifestPath = new(rootPath + ".manifest.json");
        _planStore = new(rootPath);
        if (!_planStore.Exists)
            _planStore.Create();

        Dictionary<string, CoordinationPlan> foundPlans = [];
        var serOptions = Serialization.BuildSerializationOptions();
        foreach (var f in _planStore.EnumerateFiles("*.json"))
        {
            try
            {
                var data = Schema.Load(f);
                using var json = data.document;
                var plan = data.payload.Deserialize<CoordinationPlan>(serOptions);
                if (plan != null)
                {
                    plan.Guid = f.Name[..^5];
                    foundPlans[plan.Guid] = plan;
                }
            }
            catch (Exception ex)
            {
                Service.Log($"Failed to parse coordination plan '{f.FullName}': {ex}");
            }
        }

        if (_manifestPath.Exists)
        {
            try
            {
                using var json = Serialization.ReadJson(_manifestPath.FullName);
                _ = json.RootElement.GetProperty("version").GetInt32();
                var payload = json.RootElement.GetProperty("payload");
                foreach (var enc in payload.EnumerateObject())
                {
                    var encType = Type.GetType(enc.Name);
                    var encInfo = encType != null ? BossModuleRegistry.FindByType(encType) : null;
                    if (encInfo == null)
                    {
                        Service.Log($"Error while deserializing coordination plan database: failed to find encounter {enc.Name}");
                        continue;
                    }

                    var planList = Plans[encType!] = new();
                    planList.SelectedIndex = enc.Value.GetProperty(nameof(PlanList.SelectedIndex)).GetInt32();
                    foreach (var planRef in enc.Value.GetProperty(nameof(PlanList.Plans)).EnumerateArray())
                    {
                        var planGuid = planRef.GetString() ?? "";
                        if (!foundPlans.Remove(planGuid, out var plan) || plan.Encounter != encType)
                        {
                            Service.Log($"Error while deserializing coordination plan database: bad reference '{planGuid}' for {enc.Name}");
                            if (plan != null)
                                foundPlans[planGuid] = plan; // wrong bucket - re-add so it lands in the right one below
                            if (planList.SelectedIndex == planList.Plans.Count)
                                planList.SelectedIndex = -1;
                            else if (planList.SelectedIndex > planList.Plans.Count)
                                --planList.SelectedIndex;
                        }
                        else
                        {
                            planList.Plans.Add(plan);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Service.Log($"Failed to parse coordination plan database '{_manifestPath}': {ex}");
            }
        }

        foreach (var plan in foundPlans.Values)
        {
            Service.Log($"Found coordination plan unreferenced by database: '{plan.Guid}' for {plan.Encounter.FullName}");
            GetPlans(plan.Encounter).Plans.Add(plan);
        }
    }

    public PlanList GetPlans(Type module) => Plans.GetOrAdd(module);

    public void ModifyManifest(Type encounter)
    {
        ListModified.Fire(encounter);
        try
        {
            using var fstream = new FileStream(_manifestPath.FullName, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var jwriter = Serialization.WriteJson(fstream);
            jwriter.WriteStartObject();
            jwriter.WriteNumber("version", 0);
            jwriter.WriteStartObject("payload");
            foreach (var (enc, planList) in Plans)
            {
                if (planList.Plans.Count == 0)
                    continue;

                jwriter.WriteStartObject(enc.FullName!);
                jwriter.WriteNumber(nameof(PlanList.SelectedIndex), planList.SelectedIndex);
                jwriter.WriteStartArray(nameof(PlanList.Plans));
                foreach (var p in planList.Plans)
                    jwriter.WriteStringValue(p.Guid);
                jwriter.WriteEndArray();
                jwriter.WriteEndObject();
            }
            jwriter.WriteEndObject();
            jwriter.WriteEndObject();
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to write coordination manifest to '{_manifestPath.FullName}': {ex}");
        }
    }

    // either existing or modified must be non-null
    public void ModifyPlan(CoordinationPlan? existing, CoordinationPlan? modified)
    {
        if (existing == null)
        {
            SavePlan(modified!);
            GetPlans(modified!.Encounter).Plans.Add(modified);
            ModifyManifest(modified.Encounter);
        }
        else if (modified == null)
        {
            DeletePlan(existing);
            var plans = Plans[existing.Encounter];
            var index = plans.Plans.IndexOf(existing);
            plans.Plans.RemoveAt(index);
            if (plans.SelectedIndex == index)
                plans.SelectedIndex = -1;
            else if (plans.SelectedIndex > index)
                --plans.SelectedIndex;
            ModifyManifest(existing.Encounter);
        }
        else if (existing.Guid == modified.Guid && existing.Encounter == modified.Encounter)
        {
            SavePlan(modified);
            var plans = Plans[existing.Encounter].Plans;
            var index = plans.IndexOf(existing);
            plans[index] = modified;
        }
        else
        {
            Service.Log("Trying to change guid/encounter of a coordination plan, which is not supported");
            return;
        }

        PlanModified.Fire(existing, modified);
    }

    private void SavePlan(CoordinationPlan plan)
    {
        var filename = $"{_planStore.FullName}/{plan.Guid}.json";
        try
        {
            Schema.Save(new(filename), jwriter => JsonSerializer.Serialize(jwriter, plan, Serialization.BuildSerializationOptions()));
            Service.Log($"Coordination plan saved successfully to '{filename}'");
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to write coordination plan to '{filename}': {ex}");
        }
    }

    private void DeletePlan(CoordinationPlan plan)
    {
        var filename = $"{_planStore.FullName}/{plan.Guid}.json";
        try
        {
            new FileInfo(filename).Delete();
            Service.Log($"Coordination plan '{filename}' deleted successfully");
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to delete coordination plan '{filename}': {ex}");
        }
    }
}
```

- [ ] **Step 2: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationPlanDatabase.cs
git commit -m "feat(coordination): plan database with manifest and selection"
```

---

### Task 5: Timeline mapping — `PlanExecution` accessors + `CoordinationPlanExecution`

**Files:**
- Modify: `BossMod/Autorotation/PlanExecution.cs:35,156,179`
- Create: `BossMod/Coordination/CoordinationPlanExecution.cs`

**Interfaces:**
- Consumes: `PlanExecution` (`FindCurrentStateData()`, `GetVirtualTime(StateData)`, nested `StateData`/`EntryData` — already public), `CoordinationPlan`, `CoordinationValue`, `PartyRolesConfig.Assignment`.
- Produces: `PlanExecution` ctor gains optional `List<float>? phaseDurations = null`; `BuildEntries` and `GetEntryAt` become public. New `sealed class CoordinationPlanExecution` with ctor `(BossModule module, CoordinationPlan? plan)`, fields `Module`/`Plan`, and `(CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role)`. Task 7 consumes `ActiveMovement`.

- [ ] **Step 1: Extend `PlanExecution`**

In `BossMod/Autorotation/PlanExecution.cs`, change the constructor signature (line 35) from:

```csharp
    public PlanExecution(BossModule module, Plan? plan)
```

to:

```csharp
    public PlanExecution(BossModule module, Plan? plan, List<float>? phaseDurations = null)
```

and the timings line inside it (line 42) from:

```csharp
        tree.ApplyTimings(plan?.PhaseDurations);
```

to:

```csharp
        tree.ApplyTimings(phaseDurations ?? plan?.PhaseDurations);
```

Change the two access modifiers (lines 156 and 179) from:

```csharp
    private List<EntryData> BuildEntries(List<Plan.Entry> entries)
```
```csharp
    private EntryData? GetEntryAt(List<EntryData> entries, float t, StateData s) => entries.Where(e => e.IsActive(t, s)).MaxBy(s => s.WindowStart);
```

to:

```csharp
    public List<EntryData> BuildEntries(List<Plan.Entry> entries)
```
```csharp
    public EntryData? GetEntryAt(List<EntryData> entries, float t, StateData s) => entries.Where(e => e.IsActive(t, s)).MaxBy(s => s.WindowStart);
```

- [ ] **Step 2: Write `CoordinationPlanExecution`**

```csharp
using BossMod.Autorotation;

namespace BossMod.Coordination;

// maps a coordination plan's state-anchored entries onto the live encounter timeline;
// reuses PlanExecution's state-machine window mapping (instantiated with a null rotation plan,
// timings driven by the coordination plan's own phase durations)
public sealed class CoordinationPlanExecution
{
    public readonly BossModule Module;
    public readonly CoordinationPlan? Plan;
    private readonly PlanExecution _timeline;
    private readonly List<PlanExecution.EntryData>[] _movement = new List<PlanExecution.EntryData>[CoordinationPlan.NumRoles];

    public CoordinationPlanExecution(BossModule module, CoordinationPlan? plan)
    {
        Module = module;
        Plan = plan;
        _timeline = new(module, null, plan?.PhaseDurations);
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
            _movement[i] = plan != null ? _timeline.BuildEntries(plan.Movement[i]) : [];
    }

    // active movement directive for a role, plus seconds until its window ends (= arrival deadline);
    // overlapping entries resolve latest-start-wins, same as cooldown plan tracks
    public (CoordinationValue Value, float ExpireIn)? ActiveMovement(PartyRolesConfig.Assignment role)
    {
        if (role >= PartyRolesConfig.Assignment.Unassigned)
            return null;

        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        var entry = _timeline.GetEntryAt(_movement[(int)role], t, s);
        return entry?.Value is CoordinationValue v && v.Option != CoordinationDirective.Disabled
            ? (v, entry.WindowEnd - t)
            : null;
    }
}
```

- [ ] **Step 3: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 4: Commit**

```bash
git add BossMod/Autorotation/PlanExecution.cs BossMod/Coordination/CoordinationPlanExecution.cs
git commit -m "feat(coordination): timeline mapping via reusable PlanExecution"
```

---

### Task 6: `CoordinationResolve` — reference frame → world position

**Files:**
- Create: `BossMod/Coordination/CoordinationResolve.cs`

**Interfaces:**
- Consumes: `CoordinationValue`/`PositionRef` (Task 2), `BossModule` (`Center`, `PrimaryActor`, `WorldState`), `WaymarkState` indexer (`WorldState.Waymarks[Waymark]` → `Vector3?`, `BossMod/Data/WaymarkState.cs:63`), `WPos`/`WDir`/`Angle.ToDirection()`/`WDir.OrthoR()`.
- Produces: `static class CoordinationResolve` with `WPos? ResolvePosition(CoordinationValue v, BossModule module)`. Null = anchor unavailable → directive inert this frame (never a guessed fallback). Task 7 consumes this.

- [ ] **Step 1: Write the file**

```csharp
namespace BossMod.Coordination;

// resolves a directive's reference frame to a world position from live state, every frame;
// pure function of (world state, value) - this is what keeps all 8 clients consistent.
// null = anchor unavailable (waymark unplaced, boss despawned) -> directive is inert this frame.
public static class CoordinationResolve
{
    public static WPos? ResolvePosition(CoordinationValue v, BossModule module) => v.Ref switch
    {
        PositionRef.Absolute => new WPos(v.Offset1, v.Offset2),
        PositionRef.ArenaCenter => module.Center + new WDir(v.Offset1, v.Offset2),
        PositionRef.Waymark => ResolveWaymark(v, module),
        PositionRef.Boss => ResolveBossRelative(v, module),
        _ => null
    };

    private static WPos? ResolveWaymark(CoordinationValue v, BossModule module)
    {
        if (v.RefParam is < 0 or >= (int)Waymark.Count)
            return null;
        return module.WorldState.Waymarks[(Waymark)v.RefParam] is { } wp
            ? new WPos(wp.X, wp.Z) + new WDir(v.Offset1, v.Offset2)
            : null;
    }

    private static WPos? ResolveBossRelative(CoordinationValue v, BossModule module)
    {
        var boss = module.PrimaryActor;
        if (boss.IsDeadOrDestroyed)
            return null;
        var forward = boss.Rotation.ToDirection();
        return boss.Position + forward.OrthoR() * v.Offset1 + forward * v.Offset2;
    }
}
```

- [ ] **Step 2: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Coordination/CoordinationResolve.cs
git commit -m "feat(coordination): reference-frame position resolution"
```

---

### Task 7: Runtime — `CoordinationConfig`, `CoordinationManager`, `Plugin` wiring

**Files:**
- Create: `BossMod/Coordination/CoordinationConfig.cs`
- Create: `BossMod/Coordination/CoordinationManager.cs`
- Modify: `BossMod/Framework/Plugin.cs` (two single-line insertions: after line 137 `Assignments.AssignmentManager.Initialize(...)`; after line 356 `_hintsBuilder.Update(_hints, PartyState.PlayerSlot, moveImminent);`)

**Interfaces:**
- Consumes: `CoordinationPlanDatabase` (Task 4), `CoordinationPlanExecution.ActiveMovement` (Task 5), `CoordinationResolve.ResolvePosition` (Task 6), `Assignments.PlayerPlan` ctor `(WPos? targetPos, float radius, DateTime activation, Angle? facing, bool hard, float? weight)` (`BossMod/Assignments/IMechanicResolver.cs:24`), `Assignments.AssignmentHintBridge.Apply(in PlayerPlan, AIHints)`, `PartyRolesConfig.AssignmentsPerSlot(PartyState)`, `PartyState.PlayerSlot`, `ConfigNode`/`ConfigDisplay`/`PropertyDisplay`, `Service.Config.Get<T>()`.
- Produces: `sealed class CoordinationConfig : ConfigNode` with `bool Enabled = false`; `static class CoordinationManager` with `CoordinationPlanDatabase? Database`, `Initialize(string rootPath)`, `CoordinationPlan? SelectedPlan(Type encounter)`, `Apply(BossModule? module, AIHints hints)`. Task 9's command handler consumes `Database`/`SelectedPlan`.

- [ ] **Step 1: Write `CoordinationConfig.cs`**

```csharp
namespace BossMod.Coordination;

[ConfigDisplay(Name = "Coordination planner (experimental)", Order = 10)]
public sealed class CoordinationConfig : ConfigNode
{
    [PropertyDisplay("Enable coordination planner", tooltip: "Drives AI movement from the selected coordination plan for this encounter. Requires party role assignments; author plans via /bmr coord while a boss module is active.")]
    public bool Enabled = false;
}
```

(Order 10 is currently unused; existing top-level configs use 1-9.)

- [ ] **Step 2: Write `CoordinationManager.cs`**

```csharp
using BossMod.Assignments;

namespace BossMod.Coordination;

// central runtime: owns the plan database and applies the local player's active directive
// to AIHints each frame. Applied for the LOCAL slot only - every client runs the same shared
// plan and picks its own role's lane, so no client-to-client coordination is needed.
public static class CoordinationManager
{
    public static CoordinationPlanDatabase? Database { get; private set; }
    private static CoordinationPlanExecution? _exec;

    public static void Initialize(string rootPath)
    {
        try
        {
            Database = new CoordinationPlanDatabase(rootPath);
        }
        catch (Exception e)
        {
            Service.Log($"[Coordination] failed to initialize plan database at '{rootPath}': {e}");
        }
    }

    public static CoordinationPlan? SelectedPlan(Type encounter)
    {
        var list = Database?.GetPlans(encounter);
        return list != null && list.SelectedIndex >= 0 && list.SelectedIndex < list.Plans.Count ? list.Plans[list.SelectedIndex] : null;
    }

    // called once per frame after boss module components have populated hints
    public static void Apply(BossModule? module, AIHints hints)
    {
        if (module == null || !Service.Config.Get<CoordinationConfig>().Enabled)
        {
            _exec = null;
            return;
        }

        var plan = SelectedPlan(module.GetType());
        if (plan == null)
        {
            _exec = null;
            return;
        }

        if (_exec == null || _exec.Module != module || _exec.Plan != plan)
            _exec = new(module, plan);

        var roles = Service.Config.Get<PartyRolesConfig>().AssignmentsPerSlot(module.Raid);
        if (roles.Length == 0)
            return; // roles unassigned/duplicated; AssignmentStatusHint surfaces this pre-pull

        if (_exec.ActiveMovement(roles[PartyState.PlayerSlot]) is not { } active)
            return;

        if (CoordinationResolve.ResolvePosition(active.Value, module) is not { } pos)
            return;

        var plan1 = new PlayerPlan(
            targetPos: pos,
            radius: active.Value.Radius,
            activation: module.WorldState.CurrentTime.AddSeconds(active.ExpireIn),
            hard: active.Value.Hard,
            weight: active.Value.Weight);
        AssignmentHintBridge.Apply(plan1, hints);
    }
}
```

- [ ] **Step 3: Wire into `Plugin.cs`**

In `BossMod/Framework/Plugin.cs`, directly after the line

```csharp
        Assignments.AssignmentManager.Initialize(_dalamud.ConfigDirectory.FullName + "/assignments");
```

insert:

```csharp
        Coordination.CoordinationManager.Initialize(_dalamud.ConfigDirectory.FullName + "/coordination");
```

Directly after the line

```csharp
        _hintsBuilder.Update(_hints, PartyState.PlayerSlot, moveImminent);
```

insert:

```csharp
        Coordination.CoordinationManager.Apply(_bossmod.ActiveModule, _hints);
```

(Placement matters: after module components populate `_hints`, before `_rotation.Update(...)` and `_ai.Update()` consume them.)

- [ ] **Step 4: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 5: Commit (verify no stray Plugin.cs hunks first)**

Run `git diff BossMod/Framework/Plugin.cs` — the diff must contain ONLY the two inserted lines from Step 3. If any user-WIP hunks appear, Task 0 Step 2 was skipped; stash them before committing.

```bash
git add BossMod/Coordination/CoordinationConfig.cs BossMod/Coordination/CoordinationManager.cs BossMod/Framework/Plugin.cs
git commit -m "feat(coordination): runtime manager, config gate, plugin wiring"
```

---

### Task 8: Editor building blocks — `UICoordinationValue` + `ColumnPlannerTrackCoordination`

**Files:**
- Create: `BossMod/Coordination/UICoordinationValue.cs`
- Create: `BossMod/Timeline/ColumnPlannerTrackCoordination.cs`

**Interfaces:**
- Consumes: `CoordinationValue` (Task 2), relaxed `GetDefaultValue` (Task 1), `ColumnPlannerTrack` (`Element`, `EditElementWindow`, abstract `RefreshElement`/`EditElement`/`DescribeElement`), `UICombo.Enum<T>(string, ref T)` (`BossMod/Util/UICombo.cs:16`), `Timeline.Colors.PlannerWindow/PlannerFallback`, ImGui.
- Produces: `static class UICoordinationValue` with `bool DrawEditor(CoordinationValue v)` and `List<string> Preview(CoordinationValue v)`; `sealed class ColumnPlannerTrackCoordination : ColumnPlannerTrack` with ctor `(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name)`. Task 9 consumes both.

- [ ] **Step 1: Write `UICoordinationValue.cs`**

```csharp
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod.Coordination;

// entry properties popup + tooltip preview for coordination directives
public static class UICoordinationValue
{
    public static List<string> Preview(CoordinationValue v) => [
        $"Directive: {v.Option}",
        $"Position: {DescribeRef(v)}",
        $"Mode: {(v.Hard ? $"hard, radius {v.Radius:f1}" : $"soft, weight {v.Weight:f1}")}",
        $"Comment: {v.Comment}"
    ];

    public static string DescribeRef(CoordinationValue v) => v.Ref switch
    {
        PositionRef.Absolute => $"absolute ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.ArenaCenter => $"arena center + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.Waymark => $"waymark {(Waymark)v.RefParam} + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.Boss => $"boss + (right {v.Offset1:f1}, forward {v.Offset2:f1})",
        _ => "?"
    };

    public static bool DrawEditor(CoordinationValue v)
    {
        var modified = UICombo.Enum("Directive", ref v.Option);
        if (v.Option == CoordinationDirective.Disabled)
            return modified;

        modified |= UICombo.Enum("Position reference", ref v.Ref);
        using (ImRaii.PushIndent())
        {
            if (v.Ref == PositionRef.Waymark)
            {
                var wm = (Waymark)v.RefParam;
                if (UICombo.Enum("Waymark", ref wm, filter: w => w != Waymark.Count))
                {
                    v.RefParam = (int)wm;
                    modified = true;
                }
            }

            switch (v.Ref)
            {
                case PositionRef.Absolute:
                    modified |= ImGui.InputFloat("X", ref v.Offset1);
                    modified |= ImGui.InputFloat("Z", ref v.Offset2);
                    break;
                case PositionRef.Boss:
                    modified |= ImGui.DragFloat("Right offset", ref v.Offset1, 0.1f, -30, 30);
                    modified |= ImGui.DragFloat("Forward offset", ref v.Offset2, 0.1f, -30, 30);
                    break;
                default:
                    modified |= ImGui.DragFloat("X offset", ref v.Offset1, 0.1f, -30, 30);
                    modified |= ImGui.DragFloat("Z offset", ref v.Offset2, 0.1f, -30, 30);
                    break;
            }
        }

        modified |= ImGui.Checkbox("Hard (must reach, costs uptime)", ref v.Hard);
        if (v.Hard)
            modified |= ImGui.DragFloat("Acceptance radius", ref v.Radius, 0.1f, 0.5f, 10f);
        else
            modified |= ImGui.DragFloat("Attraction weight", ref v.Weight, 0.1f, 0.1f, 20f);

        modified |= ImGui.InputText("Comment", ref v.Comment, 256);
        return modified;
    }
}
```

- [ ] **Step 2: Write `ColumnPlannerTrackCoordination.cs`**

```csharp
using BossMod.Autorotation;
using BossMod.Coordination;

namespace BossMod;

// one timeline column = one role's movement lane in a coordination plan
public sealed class ColumnPlannerTrackCoordination(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name)
    : ColumnPlannerTrack(timeline, tree, phaseBranches, name)
{
    protected override StrategyValue GetDefaultValue() => new CoordinationValue() { Option = CoordinationDirective.GoTo };

    protected override void RefreshElement(Element e)
    {
        if (e.Value is CoordinationValue v)
        {
            e.Window.Color = v.Option != CoordinationDirective.Disabled ? Timeline.Colors.PlannerWindow[0] : Timeline.Colors.PlannerFallback;
            e.EffectLength = 0;
            e.CooldownLength = 0;
        }
    }

    protected override List<string> DescribeElement(Element e) => e.Value is CoordinationValue v ? UICoordinationValue.Preview(v) : [];

    protected override bool EditElement(Element e) => (e.Value is CoordinationValue v && UICoordinationValue.DrawEditor(v)) | EditElementWindow(e);
}
```

- [ ] **Step 3: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`. (`UICombo.Enum`'s `filter` named argument is verified against `BossMod/Util/UICombo.cs:16`: `Func<T, bool>? filter = null`.)

- [ ] **Step 4: Commit**

```bash
git add BossMod/Coordination/UICoordinationValue.cs BossMod/Timeline/ColumnPlannerTrackCoordination.cs
git commit -m "feat(coordination): directive editor popup and timeline track column"
```

---

### Task 9: Editor — `CoordinationPlannerColumns`, editor window, `/bmr coord` command

**Files:**
- Create: `BossMod/Timeline/CoordinationPlannerColumns.cs`
- Create: `BossMod/Coordination/UICoordinationPlanEditorWindow.cs`
- Modify: `BossMod/Framework/Plugin.cs` (one new `case` in `OnCommand` at line ~239, one new private method)

**Interfaces:**
- Consumes: `ColumnPlannerTrackCoordination` (Task 8), `CoordinationPlan.MakeClone/NumRoles/Movement` (Task 3), `CoordinationPlanDatabase.ModifyPlan/GetPlans/ModifyManifest` (Task 4), `CoordinationManager.Database` (Task 7), `Timeline`/`ColumnStateMachineBranch`/`StateMachineTree` (as used by `UIPlanEditorWindow`, `BossMod/Autorotation/UIPlanEditorWindow.cs:14-26`), `UIWindow` base, `UIMisc.Button`, `Plan.Entry`.
- Produces: `sealed class CoordinationPlannerColumns : Timeline.ColumnGroup` (ctor `(CoordinationPlan plan, Timeline timeline, StateMachineTree tree, List<int> phaseBranches)`, members `Modified`, `Plan`, `DrawCommonControls()`, `int DrawPhaseControls(int)`); `sealed class UICoordinationPlanEditorWindow : UIWindow` (ctor `(CoordinationPlanDatabase db, CoordinationPlan plan, StateMachine sm)`); chat command `/bmr coord`.

- [ ] **Step 1: Write `CoordinationPlannerColumns.cs`**

```csharp
using BossMod.Autorotation;
using BossMod.Coordination;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Text.Json;

namespace BossMod;

// column group for one coordination plan: 8 role movement lanes; works on a private copy
// and reports modifications to the owning window, mirroring CooldownPlannerColumns
public sealed class CoordinationPlannerColumns : Timeline.ColumnGroup
{
    public bool Modified;
    public CoordinationPlan Plan; // private copy of the database plan
    private readonly StateMachineTree _tree;
    private readonly List<int> _phaseBranches;
    private readonly ColumnPlannerTrackCoordination[] _colsMovement = new ColumnPlannerTrackCoordination[CoordinationPlan.NumRoles];
    private readonly float _trackWidth = 50f * ImGuiHelpers.GlobalScale;

    public CoordinationPlannerColumns(CoordinationPlan plan, Timeline timeline, StateMachineTree tree, List<int> phaseBranches) : base(timeline)
    {
        Plan = plan;
        _tree = tree;
        _phaseBranches = phaseBranches;
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            var col = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, role.ToString()));
            col.Width = _trackWidth;
            var lane = i;
            col.NotifyModified = () => OnModified(lane);
            _colsMovement[i] = col;
        }
        SyncCreateImport();
    }

    public void DrawCommonControls()
    {
        if (ImGui.Button("Export to clipboard"))
            ExportToClipboard();
        ImGui.SameLine();
        if (ImGui.Button("Import from clipboard"))
            ImportFromClipboard();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        Modified |= ImGui.InputText("Name", ref Plan.Name, 255);
    }

    public int DrawPhaseControls(int selectedPhase)
    {
        if (ImGui.Button("<##Phase") && selectedPhase > 0)
            --selectedPhase;
        ImGui.SameLine();
        ImGui.TextUnformatted($"Current phase: {selectedPhase + 1}/{_tree.Phases.Count}");
        ImGui.SameLine();
        if (ImGui.Button(">##Phase") && selectedPhase < _tree.Phases.Count - 1)
            ++selectedPhase;

        var selPhase = _tree.Phases[selectedPhase];
        ImGui.SameLine();
        if (ImGui.SliderFloat("###phase-duration", ref selPhase.Duration, 0, selPhase.MaxTime, $"{selPhase.Name.Replace("%", "%%", StringComparison.Ordinal)}: %.1f"))
        {
            Plan.PhaseDurations[selectedPhase] = selPhase.Duration;
            _tree.ApplyTimings(Plan.PhaseDurations);
            foreach (var col in _colsMovement)
                col.UpdateAllElements();
            Modified = true;
        }

        ImGui.SameLine();
        if (ImGui.Button("<##Branch") && _phaseBranches[selectedPhase] > 0)
            --_phaseBranches[selectedPhase];
        ImGui.SameLine();
        ImGui.TextUnformatted($"Current branch: {_phaseBranches[selectedPhase] + 1}/{selPhase.StartingNode.NumBranches}");
        ImGui.SameLine();
        if (ImGui.Button(">##Branch") && _phaseBranches[selectedPhase] < selPhase.StartingNode.NumBranches - 1)
            ++_phaseBranches[selectedPhase];

        return selectedPhase;
    }

    public void ExportToClipboard() => ImGui.SetClipboardText(JsonSerializer.Serialize(Plan, Serialization.BuildSerializationOptions()));

    public void ImportFromClipboard()
    {
        try
        {
            var plan = JsonSerializer.Deserialize<CoordinationPlan>(ImGui.GetClipboardText(), Serialization.BuildSerializationOptions())!;
            if (plan.Encounter != Plan.Encounter)
            {
                Service.Log($"Failed to import: coordination plan belongs to {plan.Encounter} instead of {Plan.Encounter}");
                return;
            }
            plan.Guid = Plan.Guid;
            Modified = true;
            Plan = plan;
            SyncCreateImport();
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to import: {ex}");
        }
    }

    private void SyncCreateImport()
    {
        for (var i = Plan.PhaseDurations.Count; i < _tree.Phases.Count; ++i)
            Plan.PhaseDurations.Add(_tree.Phases[i].Duration);
        _tree.ApplyTimings(Plan.PhaseDurations);

        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            // snapshot first: RemoveElement fires NotifyModified, which rewrites the lane from
            // the shrinking element list and would otherwise clear the freshly imported entries
            var entries = new List<Plan.Entry>(Plan.Movement[i]);
            var col = _colsMovement[i];
            while (col.Elements.Count > 0)
                col.RemoveElement(0);
            Plan.Movement[i].Clear();
            Plan.Movement[i].AddRange(entries);
            foreach (var e in entries)
            {
                var state = _tree.Nodes.GetValueOrDefault(e.StateID);
                if (state != null)
                    col.AddElement(state, e.TimeSinceActivation, e.WindowLength, e.Disabled, e.Value);
            }
        }
    }

    private void OnModified(int lane)
    {
        Modified = true;
        var entries = Plan.Movement[lane];
        entries.Clear();
        foreach (var e in _colsMovement[lane].Elements)
            entries.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }
}
```

- [ ] **Step 2: Write `UICoordinationPlanEditorWindow.cs`**

```csharp
using Dalamud.Bindings.ImGui;

namespace BossMod.Coordination;

public sealed class UICoordinationPlanEditorWindow : UIWindow
{
    private readonly CoordinationPlanDatabase _db;
    private CoordinationPlan _original;
    private readonly Timeline _timeline = new();
    private readonly ColumnStateMachineBranch _colStates;
    private readonly CoordinationPlannerColumns _planner;
    private int _selectedPhase;

    public UICoordinationPlanEditorWindow(CoordinationPlanDatabase db, CoordinationPlan plan, StateMachine sm)
        : base($"Coordination planner: {plan.Guid}", true, new(1200, 900))
    {
        _db = db;
        _original = plan;

        var tree = new StateMachineTree(sm);
        var phaseBranches = Enumerable.Repeat(0, tree.Phases.Count).ToList();
        _colStates = _timeline.Columns.Add(new ColumnStateMachineBranch(_timeline, tree, phaseBranches));
        _planner = _timeline.Columns.Add(new CoordinationPlannerColumns(plan.MakeClone(), _timeline, tree, phaseBranches));

        _timeline.MinTime = -30;
        _timeline.MaxTime = tree.TotalMaxTime;
    }

    public override void PreOpenCheck() => RespectCloseHotkey = !_planner.Modified;

    public override void Draw()
    {
        if (UIMisc.Button("Save", !_planner.Modified, "No changes"))
            Save();
        ImGui.SameLine();
        if (UIMisc.Button("Delete", !ImGui.GetIO().KeyShift, "Hold shift to delete"))
            Delete();
        ImGui.SameLine();
        _planner.DrawCommonControls();

        _selectedPhase = _planner.DrawPhaseControls(_selectedPhase);

        _timeline.MaxTime = _colStates.Tree.TotalMaxTime;
        _timeline.Draw();
    }

    private void Save()
    {
        var newPlan = _planner.Plan.MakeClone();
        _db.ModifyPlan(_original, newPlan);
        _original = newPlan;
        _planner.Modified = false;
    }

    private void Delete()
    {
        _db.ModifyPlan(_original, null);
        IsOpen = false;
    }
}
```

- [ ] **Step 3: Add the `/bmr coord` command to `Plugin.cs`**

In `BossMod/Framework/Plugin.cs`, inside the `OnCommand` switch (after the `case "MBOX":` block, line ~273), add:

```csharp
            case "COORD":
                HandleCoordinationCommand();
                break;
```

Then add this private method after `HandleReplayCommand` (line ~299):

```csharp
    private void HandleCoordinationCommand()
    {
        var module = _bossmod.ActiveModule;
        if (module == null)
        {
            Service.ChatGui.Print("[BMR] Coordination planner: enter the encounter first (no active boss module).");
            return;
        }
        var db = Coordination.CoordinationManager.Database;
        if (db == null)
        {
            Service.ChatGui.Print("[BMR] Coordination planner: database not initialized.");
            return;
        }
        var list = db.GetPlans(module.GetType());
        var plan = list.SelectedIndex >= 0 && list.SelectedIndex < list.Plans.Count ? list.Plans[list.SelectedIndex] : null;
        if (plan == null)
        {
            plan = new Coordination.CoordinationPlan("New coordination plan", module.GetType()) { Guid = System.Guid.NewGuid().ToString() };
            db.ModifyPlan(null, plan);
            list.SelectedIndex = list.Plans.Count - 1;
            db.ModifyManifest(module.GetType());
        }
        _ = new Coordination.UICoordinationPlanEditorWindow(db, plan, module.StateMachine);
    }
```

- [ ] **Step 4: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 5: Commit (verify no stray Plugin.cs hunks first)**

Run `git diff BossMod/Framework/Plugin.cs` — only the `case "COORD":` block and `HandleCoordinationCommand` method may appear beyond Task 7's lines.

```bash
git add BossMod/Timeline/CoordinationPlannerColumns.cs BossMod/Coordination/UICoordinationPlanEditorWindow.cs BossMod/Framework/Plugin.cs
git commit -m "feat(coordination): timeline editor window and /bmr coord command"
```

---

### Task 10: `CoordinationValidator` + editor warnings

**Files:**
- Create: `BossMod/Coordination/CoordinationValidator.cs`
- Modify: `BossMod/Coordination/UICoordinationPlanEditorWindow.cs` (ctor + `Draw`)
- Modify: `BossMod/Framework/Plugin.cs` (`HandleCoordinationCommand` — pass `module.WorldState`)

**Interfaces:**
- Consumes: `CoordinationPlan`/`CoordinationValue` (Tasks 2-3), `WorldState.Waymarks`, `Waymark`.
- Produces: `static class CoordinationValidator` with `List<string> Validate(CoordinationPlan plan, WorldState? ws)`; editor window ctor becomes `(CoordinationPlanDatabase db, CoordinationPlan plan, StateMachine sm, WorldState? ws = null)`.

- [ ] **Step 1: Write `CoordinationValidator.cs`**

```csharp
namespace BossMod.Coordination;

// authoring/pre-pull sanity checks (spec par.9 basics); pass ws == null to skip live-state checks
public static class CoordinationValidator
{
    public static List<string> Validate(CoordinationPlan plan, WorldState? ws)
    {
        List<string> res = [];
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            foreach (var e in plan.Movement[i])
            {
                if (e.Disabled || e.Value is not CoordinationValue v || v.Option == CoordinationDirective.Disabled)
                    continue;

                if (v.Ref == PositionRef.Waymark)
                {
                    if (v.RefParam is < 0 or >= (int)Waymark.Count)
                        res.Add($"{role}: entry references invalid waymark index {v.RefParam}");
                    else if (ws != null && ws.Waymarks[(Waymark)v.RefParam] == null)
                        res.Add($"{role}: waymark {(Waymark)v.RefParam} is not placed");
                }

                if (v.Hard && v.Radius <= 0)
                    res.Add($"{role}: hard entry with non-positive acceptance radius");
            }
        }
        return res;
    }
}
```

- [ ] **Step 2: Surface warnings in the editor window**

In `BossMod/Coordination/UICoordinationPlanEditorWindow.cs`:

Change the constructor signature to accept the world state and store it:

```csharp
    private readonly WorldState? _ws;

    public UICoordinationPlanEditorWindow(CoordinationPlanDatabase db, CoordinationPlan plan, StateMachine sm, WorldState? ws = null)
        : base($"Coordination planner: {plan.Guid}", true, new(1200, 900))
    {
        _db = db;
        _original = plan;
        _ws = ws;
```

(rest of the ctor unchanged). In `Draw()`, insert between `_selectedPhase = _planner.DrawPhaseControls(_selectedPhase);` and `_timeline.MaxTime = ...`:

```csharp
        foreach (var warning in CoordinationValidator.Validate(_planner.Plan, _ws))
            ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), warning);
```

(Literal `Vector4` is the repo's pattern for colored text — see `BossMod/Multibox/MultiboxPositionEditor.cs:52`. `Vector4` resolves via the repo's global usings, same as in that file.)

- [ ] **Step 3: Pass world state from the command**

In `Plugin.cs` `HandleCoordinationCommand`, change the last line to:

```csharp
        _ = new Coordination.UICoordinationPlanEditorWindow(db, plan, module.StateMachine, _ws);
```

- [ ] **Step 4: Verify build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/CoordinationValidator.cs BossMod/Coordination/UICoordinationPlanEditorWindow.cs BossMod/Framework/Plugin.cs
git commit -m "feat(coordination): plan validation warnings in editor"
```

---

### Task 11: Restore stashed user WIP

**Files:**
- Modify: working tree only (no commit).

- [ ] **Step 1: Restore the stash from Task 0**

```bash
git stash pop
```

If `Plugin.cs` conflicts: the stash carries the user's diagnostic WIP; the branch carries this plan's insertions (two lines from Task 7, command block from Task 9/10). Resolve by keeping BOTH sides, then `git checkout --theirs` is NOT appropriate — merge by hand and leave the result uncommitted (it is the user's WIP).

- [ ] **Step 2: Final build check with WIP restored**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `0 errors, 0 warnings`.

---

## Manual In-Game Verification

No test harness exists; these steps require a live game client and are for the user (or a supervised session) after the build ships. Log lines go to `/xllog`.

| # | Setup | Action | Expected |
|---|---|---|---|
| 1 | Config UI → "Coordination planner (experimental)" | Toggle exists, default off | With it off, zero behavior change anywhere |
| 2 | Any fight with a boss module, party roles assigned | `/bmr coord` | Editor window opens: 8 role columns + state machine column; a new plan is created and selected |
| 3 | Editor | Drag on a role column at ~10s, double-click the entry | Entry created; popup shows Directive/Position reference/Hard/Weight/Comment fields |
| 4 | Editor, entry = GoTo ArenaCenter offset (5, 5), soft | Save, reopen via `/bmr coord` | Entry persists (file under `<dalamud-config>/coordination/`) |
| 5 | Editor | Export to clipboard → import in a fresh plan (same encounter) | Round-trips losslessly; import into a different encounter's plan is rejected with a log line |
| 6 | Enable toggle + AI on, roles assigned, pull the boss | Reach the authored window | The AI player assigned that role walks to the spot; leaves when the window ends |
| 7 | Same entry, Hard + radius 2, deadline mid-mechanic | Pull | AI holds uptime, then moves so it is inside the circle by window end (inverted-forbidden-zone timing) |
| 8 | Entry with Waymark A ref, waymark NOT placed | Pull + editor | AI ignores the directive (inert); editor shows "waymark A is not placed" warning |
| 9 | Entry with Boss ref (right 0, forward -5) | Pull, boss turns | Resolved spot rotates with the boss facing |
| 10 | Roles unassigned | Pull with plan selected | No movement from planner; existing AssignmentStatusHint warns about roles |
| 11 | AOE overlaps the authored spot | Pull | AI never stands in the AOE — module forbidden zones win over the plan |
| 12 | Two clients, same plan file imported, different roles | Pull | Each walks to its own role's spot; no collisions |

## Deferred (explicitly NOT in this plan)

Per spec §11: constraint lanes (`KeepIn`/`KeepOut`), `Drop`/`KnockbackSpot` options, `PartyRole`/`EnemyByOID`/`BossFixed` refs, multi-role stamping + `GroupAssignment` templates, preview-at-time overlay, human-player arena overlay drawing (Phase B); boss lane `HoldAt` (Phase C); knockback solver, IPC plan-hash verification, FFLogs import (Phase D).
