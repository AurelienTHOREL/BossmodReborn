# Coordination Learning Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replay-driven learning layer for the coordination planner: after every encounter end the main client analyzes the pull, infers positional death causes, and auto-patches the active coordination plan (learned, soft, relative entries) so the group doesn't die twice to the same mistake.

**Architecture:** Pure analysis core (`BossMod/Coordination/Learning/`) operating on the existing `Replay` data model, fed in-game by a buffered-op observer and offline by `ReplayParserLog`. A statistical store (JSON sidecar per encounter) refines positions/timing across pulls. A patcher applies adjustments with deep replacement, gap-fill on both lanes, a blocking validation gate, and persist-before-swap/sync. Spec: `docs/superpowers/specs/2026-07-17-coordination-learning-design.md`.

**Tech Stack:** C# / .NET 10 (`net10.0-windows10.0.26100.0`, `EnableWindowsTargeting`), xunit for the new test project, System.Text.Json, existing BossMod infrastructure (`Replay`, `ReplayBuilder`, `ReplayParserLog`, `CoordinationPlan*`, `BossModuleManager`).

## Global Constraints

- Learned entries NEVER modify, disable, or shadow hand-authored entries (gap-fill on BOTH Movement and Constraint lanes — the constraint lane selects a single active entry per role).
- Learned movement is always `Hard = false`; weight stays at the `CoordinationValue` default (2f).
- Emitted frames: `PositionRef.Boss` and `PositionRef.ArenaCenter` only. Never `Absolute`, never `EnemyByOID`.
- Deep replacement only: a patched plan shares no `CoordinationValue` instance with its source (`Plan.Entry` is a record struct holding a class reference; `MakeClone()` shares values).
- Patch pipeline order: validate → persist → swap → sync; any failure aborts the remaining steps.
- Learned KeepOut area ≤ 30% of arena area.
- Initial constants (from spec): attribution window 6s, HP fraction threshold 40%, reaction margin 1.5s, ineffective-refinement limit 2.
- Analysis runs on every encounter end (wipe or clear); corrective entries come only from deaths, observations from everything.
- Main client only (`CoordinationConfig.EnableLearning`); alts never analyze.
- Immutability: analyzer/patcher functions return new objects; no mutation of inputs.
- Files ≤ 400 lines each; one responsibility per file.
- Commit style: `<type>: <description>` (feat/fix/test/refactor/docs), no attribution footer.

## File Structure

```
BossMod.Tests/BossMod.Tests.csproj              (new test project)
BossMod.Tests/Coordination/Learning/*.cs        (unit tests, one file per unit under test)
BossMod.Tests/TestInfra/ReplayTestBuilder.cs    (synthetic Replay factory for tests)
BossMod/Coordination/Learning/MechanicFingerprint.cs
BossMod/Coordination/Learning/LearningStore.cs
BossMod/Coordination/Learning/StateAnchor.cs
BossMod/Coordination/Learning/DeathAnalysis.cs
BossMod/Coordination/Learning/CastExtraction.cs
BossMod/Coordination/Learning/FrameElection.cs
BossMod/Coordination/Learning/ShapeInference.cs
BossMod/Coordination/Learning/WipeAnalyzer.cs
BossMod/Coordination/Learning/PlanPatcher.cs
BossMod/Coordination/Learning/PullObserver.cs
BossMod/Coordination/Learning/HintCoverageAnalyzer.cs
BossMod/Coordination/Learning/LearningBackfill.cs
BossMod/Coordination/CoordinationValue.cs       (modify: LearnedId)
BossMod/Coordination/CoordinationPlanDatabase.cs (modify: TryModifyPlan)
BossMod/Coordination/CoordinationConfig.cs      (modify: EnableLearning)
BossMod/Coordination/UICoordinationValue.cs     (modify: learned tag/promote)
BossMod/Framework/Plugin.cs                     (modify: observer wiring + sync push)
```

---

# Phase A — pure core (offline-testable)

### Task 1: Test project scaffold

**Files:**
- Create: `BossMod.Tests/BossMod.Tests.csproj`
- Create: `BossMod.Tests/SmokeTest.cs`

**Interfaces:**
- Consumes: `BossModReborn.csproj` (project reference).
- Produces: a `dotnet test BossMod.Tests` target every later task uses.

- [ ] **Step 1: Create the test project file**

```xml
<?xml version="1.0" encoding="utf-8"?>
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows10.0.26100.0</TargetFramework>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
    <Platforms>x64</Platforms>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
    <LangVersion>latest</LangVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.13.0" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.0.2" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="../BossMod/BossModReborn.csproj" />
  </ItemGroup>
</Project>
```

Before committing, look up the current stable versions of the three packages (`dotnet package search xunit --take 1` etc.) and use those instead of the ones above if newer.

- [ ] **Step 2: Write a smoke test that touches plugin types**

`BossMod.Tests/SmokeTest.cs`:

```csharp
using BossMod;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests;

public class SmokeTest
{
    [Fact]
    public void CoordinationValueRoundTripsDefaults()
    {
        var v = new CoordinationValue() { Option = CoordinationDirective.KeepOut };
        Assert.False(v.IsDefault());
        Assert.Equal(0.01f, v.Radius);
    }
}
```

- [ ] **Step 3: Run the test**

Run: `dotnet test BossMod.Tests -v q`
Expected: 1 passed. If the project reference fails to resolve (Dalamud packaging targets), the fallback is compiling sources directly: replace the `ProjectReference` with `<Compile Include="../BossMod/**/*.cs" Exclude="..."/>` — but try the reference first and only fall back if it genuinely can't build; report which one was used.

- [ ] **Step 4: Commit**

```bash
git add BossMod.Tests
git commit -m "test: add BossMod.Tests project with smoke test"
```

### Task 2: `LearnedId` provenance field on `CoordinationValue`

**Files:**
- Modify: `BossMod/Coordination/CoordinationValue.cs` (add field + serialize/deserialize)
- Test: `BossMod.Tests/Coordination/Learning/LearnedIdTests.cs`

**Interfaces:**
- Produces: `CoordinationValue.LearnedId` (string, `""` = hand-authored) and `CoordinationValue.IsLearned` (`LearnedId.Length > 0`). Every later task uses these two members.

- [ ] **Step 1: Write the failing test**

```csharp
using System.Text.Json;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class LearnedIdTests
{
    private static CoordinationValue RoundTrip(CoordinationValue v)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            v.SerializeFields(writer);
            writer.WriteEndObject();
        }
        using var jdoc = JsonDocument.Parse(stream.ToArray());
        var res = new CoordinationValue() { Option = v.Option };
        res.DeserializeFields(jdoc.RootElement);
        return res;
    }

    [Fact]
    public void LearnedIdSerializesOnlyWhenSet()
    {
        var learned = new CoordinationValue() { Option = CoordinationDirective.KeepOut, LearnedId = "abc-123" };
        Assert.True(learned.IsLearned);
        Assert.Equal("abc-123", RoundTrip(learned).LearnedId);

        var handAuthored = new CoordinationValue() { Option = CoordinationDirective.KeepOut };
        Assert.False(handAuthored.IsLearned);
        Assert.Equal("", RoundTrip(handAuthored).LearnedId);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter LearnedIdTests -v q`
Expected: FAIL — `LearnedId`/`IsLearned` not defined.

- [ ] **Step 3: Implement**

In `CoordinationValue` (after `CondInvert`):

```csharp
    public string LearnedId = ""; // non-empty = machine-generated (spec 2026-07-17-coordination-learning-design.md par.3); links to the LearningStore record

    public bool IsLearned => LearnedId.Length > 0;
```

In `DeserializeFields` (before the `Comment` read):

```csharp
        if (js.TryGetProperty(nameof(LearnedId), out var jlid))
            LearnedId = jlid.GetString() ?? "";
```

In `SerializeFields` (before the `Comment` write):

```csharp
        if (LearnedId.Length > 0)
            writer.WriteString(nameof(LearnedId), LearnedId);
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter LearnedIdTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/CoordinationValue.cs BossMod.Tests/Coordination/Learning/LearnedIdTests.cs
git commit -m "feat: add LearnedId provenance field to CoordinationValue"
```

### Task 3: Mechanic fingerprint + occurrence clustering

**Files:**
- Create: `BossMod/Coordination/Learning/MechanicFingerprint.cs`
- Test: `BossMod.Tests/Coordination/Learning/MechanicFingerprintTests.cs`

**Interfaces:**
- Produces:
  - `readonly record struct MechanicFingerprint(uint StateID, uint SourceOID, uint ActionID, int Occurrence)` with `ToString()` → `"{StateID:X8}/{SourceOID:X}/{ActionID}/{Occurrence}"` and `static bool TryParse(string, out MechanicFingerprint)`.
  - `static int MechanicFingerprints.OccurrenceIndex(IReadOnlyList<float> earlierCastStateTimes)` — occurrence = count of earlier casts of the same (state, source OID, action) in the same pull; callers pass the state-times of those earlier casts.

- [ ] **Step 1: Write the failing test**

```csharp
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class MechanicFingerprintTests
{
    [Fact]
    public void RoundTripsThroughString()
    {
        var fp = new MechanicFingerprint(0x00010002u, 0x4501u, 12345u, 3);
        Assert.True(MechanicFingerprint.TryParse(fp.ToString(), out var parsed));
        Assert.Equal(fp, parsed);
    }

    [Fact]
    public void ParseRejectsGarbage()
    {
        Assert.False(MechanicFingerprint.TryParse("", out _));
        Assert.False(MechanicFingerprint.TryParse("a/b", out _));
        Assert.False(MechanicFingerprint.TryParse("00010002/4501/12345/x", out _));
    }

    [Fact]
    public void OccurrenceIsCountOfEarlierCasts()
    {
        Assert.Equal(0, MechanicFingerprints.OccurrenceIndex([]));
        Assert.Equal(2, MechanicFingerprints.OccurrenceIndex([1.5f, 4.0f]));
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter MechanicFingerprintTests -v q`
Expected: FAIL — types not defined.

- [ ] **Step 3: Implement**

`BossMod/Coordination/Learning/MechanicFingerprint.cs`:

```csharp
using System.Globalization;

namespace BossMod.Coordination.Learning;

// identity of one mechanic occurrence: repeated casts of the same action within one state get
// distinct occurrence indices, so learning records never smear across instances (spec par.2.2)
public readonly record struct MechanicFingerprint(uint StateID, uint SourceOID, uint ActionID, int Occurrence)
{
    public override string ToString() => $"{StateID:X8}/{SourceOID:X}/{ActionID}/{Occurrence}";

    public static bool TryParse(string s, out MechanicFingerprint fp)
    {
        fp = default;
        var parts = s.Split('/');
        if (parts.Length != 4
            || !uint.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var state)
            || !uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var oid)
            || !uint.TryParse(parts[2], out var action)
            || !int.TryParse(parts[3], out var occ))
            return false;
        fp = new(state, oid, action, occ);
        return true;
    }
}

public static class MechanicFingerprints
{
    // occurrence index = number of earlier casts of the same (state, source OID, action) this pull
    public static int OccurrenceIndex(IReadOnlyList<float> earlierCastStateTimes) => earlierCastStateTimes.Count;
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter MechanicFingerprintTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/MechanicFingerprint.cs BossMod.Tests/Coordination/Learning/MechanicFingerprintTests.cs
git commit -m "feat: mechanic fingerprint with occurrence separation"
```

### Task 4: LearningStore — data model, tolerant load, atomic save

**Files:**
- Create: `BossMod/Coordination/Learning/LearningStore.cs`
- Test: `BossMod.Tests/Coordination/Learning/LearningStoreTests.cs`

**Interfaces:**
- Produces (all used by Tasks 8–11, 14):

```csharp
public sealed record class RoleSample(int Role, float BossX, float BossZ, float ArenaX, float ArenaZ, bool Hit, bool Died);
public sealed record class PullSample(float CastStateTime, float ResolveStateTime,
    float BossFrameX, float BossFrameZ, float ArenaX, float ArenaZ, List<RoleSample> Roles);
public sealed class MechanicRecord
{
    public int PullsObserved;
    public List<PullSample> Pulls = [];      // capped at MaxPulls (20), oldest dropped
    public string LearnedEntryId = "";       // LearnedId of the generated plan entry ("" = none yet)
    public int DeathsSinceEntry;
    public int IneffectiveRefinements;
    public bool Suppressed;                  // stop patching this mechanic (spec par.2.3 effectiveness)
}
public sealed class LearningStore
{
    public const int MaxPulls = 20;
    public Dictionary<string, MechanicRecord> Records = [];   // key = MechanicFingerprint.ToString()
    public HashSet<string> ProcessedLogs = [];                 // backfill idempotence keys
    public MechanicRecord GetOrAdd(MechanicFingerprint fp);
    public static LearningStore Load(string path);             // tolerant: missing/corrupt → empty
    public bool Save(string path);                              // atomic write-temp-then-rename
}
```

- [ ] **Step 1: Write the failing test**

```csharp
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class LearningStoreTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"bmr-learn-{Guid.NewGuid()}.json");

    [Fact]
    public void RoundTripsRecords()
    {
        var fp = new MechanicFingerprint(0x10u, 0x4501u, 111u, 0);
        var store = new LearningStore();
        var rec = store.GetOrAdd(fp);
        rec.PullsObserved = 3;
        rec.LearnedEntryId = "id-1";
        rec.Pulls.Add(new(5f, 8f, 1f, 2f, 3f, 4f, [new(0, 1f, 1f, 0f, 0f, false, false)]));

        var path = TempPath();
        Assert.True(store.Save(path));
        var loaded = LearningStore.Load(path);
        File.Delete(path);

        var lrec = Assert.Contains(fp.ToString(), (IDictionary<string, MechanicRecord>)loaded.Records);
        Assert.Equal(3, lrec.PullsObserved);
        Assert.Equal("id-1", lrec.LearnedEntryId);
        Assert.Single(lrec.Pulls);
        Assert.Single(lrec.Pulls[0].Roles);
    }

    [Fact]
    public void LoadToleratesMissingAndCorruptFiles()
    {
        Assert.Empty(LearningStore.Load(TempPath()).Records);

        var path = TempPath();
        File.WriteAllText(path, "{not json!");
        Assert.Empty(LearningStore.Load(path).Records);
        File.Delete(path);
    }

    [Fact]
    public void PullListIsCapped()
    {
        var store = new LearningStore();
        var rec = store.GetOrAdd(new(1u, 1u, 1u, 0));
        for (var i = 0; i < LearningStore.MaxPulls + 5; ++i)
            rec.AddPull(new(i, i + 1, 0f, 0f, 0f, 0f, []));
        Assert.Equal(LearningStore.MaxPulls, rec.Pulls.Count);
        Assert.Equal(5f, rec.Pulls[0].CastStateTime); // oldest 5 dropped
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter LearningStoreTests -v q`
Expected: FAIL — types not defined.

- [ ] **Step 3: Implement**

`BossMod/Coordination/Learning/LearningStore.cs`:

```csharp
using System.IO;
using System.Text.Json;

namespace BossMod.Coordination.Learning;

// one position sample: a role's location at cast resolve, expressed in both candidate frames
// (boss = caster-facing frame, arena = world offset from arena center); spec par.2.3
public sealed record class RoleSample(int Role, float BossX, float BossZ, float ArenaX, float ArenaZ, bool Hit, bool Died);

// one observed cast instance of a mechanic in one pull
public sealed record class PullSample(float CastStateTime, float ResolveStateTime,
    float BossFrameX, float BossFrameZ, float ArenaX, float ArenaZ, List<RoleSample> Roles);

public sealed class MechanicRecord
{
    public int PullsObserved;
    public List<PullSample> Pulls = [];
    public string LearnedEntryId = "";
    public int DeathsSinceEntry;
    public int IneffectiveRefinements;
    public bool Suppressed;

    public void AddPull(PullSample sample)
    {
        Pulls.Add(sample);
        if (Pulls.Count > LearningStore.MaxPulls)
            Pulls.RemoveAt(0);
    }
}

// per-encounter statistical memory, persisted as a sidecar JSON next to the plan database
public sealed class LearningStore
{
    public const int MaxPulls = 20;

    public Dictionary<string, MechanicRecord> Records { get; set; } = [];
    public HashSet<string> ProcessedLogs { get; set; } = [];

    public MechanicRecord GetOrAdd(MechanicFingerprint fp)
    {
        var key = fp.ToString();
        if (!Records.TryGetValue(key, out var rec))
            Records[key] = rec = new();
        return rec;
    }

    private static readonly JsonSerializerOptions _jsonOptions = new() { IncludeFields = true, WriteIndented = true };

    public static LearningStore Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new();
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<LearningStore>(stream, _jsonOptions) ?? new();
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] failed to load store '{path}', starting empty: {ex.Message}");
            return new();
        }
    }

    public bool Save(string path)
    {
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = File.Create(tmp))
                JsonSerializer.Serialize(stream, this, _jsonOptions);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] failed to save store '{path}': {ex}");
            try { File.Delete(tmp); } catch { /* best-effort temp cleanup */ }
            return false;
        }
    }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter LearningStoreTests -v q`
Expected: PASS. (If `Service.Log` throws without Dalamud, check `Service.cs` — handlers are nullable delegates, so it is a no-op in tests; if not, guard the calls.)

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/LearningStore.cs BossMod.Tests/Coordination/Learning/LearningStoreTests.cs
git commit -m "feat: per-encounter learning store with atomic tolerant persistence"
```

### Task 5: Synthetic replay test builder

**Files:**
- Create: `BossMod.Tests/TestInfra/ReplayTestBuilder.cs`
- Test: `BossMod.Tests/TestInfra/ReplayTestBuilderTests.cs`

**Interfaces:**
- Produces the fluent factory every analyzer test uses:

```csharp
public sealed class ReplayTestBuilder   // all times are seconds since pull start
{
    public ReplayTestBuilder(int partyCount = 8);            // creates party participants, roles = slot index (0=MT..7=R2)
    public ReplayTestBuilder AddState(uint id, float enterAt, float exitAt);
    public ReplayTestBuilder AddBoss(uint oid, float x, float z, float rotDeg = 0);
    public ReplayTestBuilder MovePlayer(int slot, float t, float x, float z);
    public ReplayTestBuilder AddCast(uint sourceOid, uint actionId, float castStart, float castEnd,
        float locX, float locZ, params (int slot, bool damage)[] targets); // cast + resolve Action with per-target damage effects
    public ReplayTestBuilder KillPlayer(int slot, float t);   // DeadHistory transition
    public (Replay replay, Replay.Encounter enc, Dictionary<ulong, int> roleByInstance) Build();
}
```

Implementation notes for the engineer (read the referenced types first — `BossMod/Replay/Replay.cs`):
- Pull start = an arbitrary fixed `DateTime` (e.g. `new DateTime(2026, 1, 1)`); expose it as `ReplayTestBuilder.T0` so tests convert seconds↔timestamps.
- Party participants: `Replay.Participant(instanceId)` with `Type = ActorType.Player`, one `PosRotHistory` entry at t=0, `HPMPHistory` entry with max HP 100000, added to `enc.PartyMembers`.
- `AddState`: append `Replay.EncounterState(id, $"S{id:X}", "", exitAt - enterAt, [], T0 + exitAt)` — states must be appended in chronological order; `enc.Time = new(T0, <last exit>)`.
- `AddCast`: a `Replay.Cast` on the source participant with `Time = new(T0+castStart, T0+castEnd)`, plus a `Replay.Action` at `T0+castEnd` whose `Targets` contain an `ActionTarget` per hit slot; a damage `ActionEffects` can be built the same way `BossMod.Tests` smoke-checks it — find a damage-effect constructor pattern via `rg "ActionEffectType.Damage" BossMod/Replay` and reuse it. HP effect magnitude: 50000 (half of max HP) unless the test overrides.
- `KillPlayer`: `participant.DeadHistory.Add(T0+t, true)` and an `HPMPHistory` entry with 0 HP.
- `Build` returns `roleByInstance` = instance id → slot index.

- [ ] **Step 1: Write the failing self-test**

```csharp
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.TestInfra;

public class ReplayTestBuilderTests
{
    [Fact]
    public void BuildsMinimalWipeReplay()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 999, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();

        Assert.Equal(8, enc.PartyMembers.Count);
        Assert.Single(enc.States);
        Assert.Equal(8, roles.Count);
        var mt = enc.PartyMembers[0].p;
        Assert.True(mt.DeadAt(ReplayTestBuilder.T0.AddSeconds(9)));
        Assert.False(mt.DeadAt(ReplayTestBuilder.T0.AddSeconds(7)));
        Assert.Single(replay.Actions);
        Assert.Single(replay.Actions[0].Targets);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter ReplayTestBuilderTests -v q`
Expected: FAIL — builder not defined.

- [ ] **Step 3: Implement the builder per the notes above**

Keep it under 200 lines; it is test infrastructure, not production code, but it still gets reviewed for clarity.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter ReplayTestBuilderTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod.Tests/TestInfra
git commit -m "test: synthetic replay builder for learning tests"
```

### Task 6: State anchoring

**Files:**
- Create: `BossMod/Coordination/Learning/StateAnchor.cs`
- Test: `BossMod.Tests/Coordination/Learning/StateAnchorTests.cs`

**Interfaces:**
- Produces: `static (uint StateID, float TimeSinceActivation)? StateAnchor.Map(Replay.Encounter enc, DateTime t)` — state entry time of `enc.States[i]` is `enc.States[i-1].Exit` (or `enc.Time.Start` for i=0); returns null when `t` is outside the encounter.

- [ ] **Step 1: Write the failing test**

```csharp
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class StateAnchorTests
{
    [Fact]
    public void MapsTimestampsToStateRelativeTimes()
    {
        var (_, enc, _) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 10f)
            .AddState(0x20, 10f, 25f)
            .Build();

        var a = StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(4));
        Assert.Equal((0x10u, 4f), (a!.Value.StateID, a.Value.TimeSinceActivation));

        var b = StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(12));
        Assert.Equal((0x20u, 2f), (b!.Value.StateID, b.Value.TimeSinceActivation));

        Assert.Null(StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(-1)));
        Assert.Null(StateAnchor.Map(enc, ReplayTestBuilder.T0.AddSeconds(30)));
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter StateAnchorTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement**

```csharp
namespace BossMod.Coordination.Learning;

// maps a replay timestamp onto the encounter's state machine timeline - the same
// (StateID, TimeSinceActivation) anchor hand-authored plan entries use (spec par.2.2)
public static class StateAnchor
{
    public static (uint StateID, float TimeSinceActivation)? Map(Replay.Encounter enc, DateTime t)
    {
        if (t < enc.Time.Start || t > enc.Time.End)
            return null;
        var enter = enc.Time.Start;
        foreach (var s in enc.States)
        {
            if (t <= s.Exit)
                return (s.ID, (float)(t - enter).TotalSeconds);
            enter = s.Exit;
        }
        return null;
    }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter StateAnchorTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/StateAnchor.cs BossMod.Tests/Coordination/Learning/StateAnchorTests.cs
git commit -m "feat: replay timestamp to state-machine anchor mapping"
```

### Task 7: Death detection & contributing-hit attribution

**Files:**
- Create: `BossMod/Coordination/Learning/DeathAnalysis.cs`
- Test: `BossMod.Tests/Coordination/Learning/DeathAnalysisTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed record class ContributingHit(Replay.Action Action, float HpFraction); // fraction of victim max HP
public sealed record class DeathEvent(int Role, ulong VictimInstanceId, DateTime Time, List<ContributingHit> Hits);
public static class DeathAnalysis
{
    public const float AttributionWindowSec = 6f;   // spec par.2.2 initial constants
    public const float HpFractionThreshold = 0.4f;
    // deaths of party members inside the encounter, each with the damaging hits that plausibly
    // caused it: every damaging hit within AttributionWindowSec before death, plus any hit
    // costing >= HpFractionThreshold of max HP earlier in the same state window
    public static List<DeathEvent> FindDeaths(Replay replay, Replay.Encounter enc, IReadOnlyDictionary<ulong, int> roleByInstance);
}
```

- [ ] **Step 1: Write the failing test**

```csharp
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class DeathAnalysisTests
{
    [Fact]
    public void AttributesAvoidableHitBeforeKillingBlow()
    {
        // player 0 eats an avoidable AOE at t=8 (50% HP), then dies to a raidwide at t=10:
        // BOTH hits must be attributed, not just the killing blow (spec par.2.2)
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))                    // avoidable AOE
            .AddCast(0x4501, 222, 9f, 10f, 100f, 100f, (0, true), (1, true), (2, true)) // raidwide
            .KillPlayer(0, 10.1f)
            .Build();

        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        var d = Assert.Single(deaths);
        Assert.Equal(0, d.Role);
        Assert.Equal(2, d.Hits.Count);
        Assert.Contains(d.Hits, h => h.Action.ID.ID == 111);
    }

    [Fact]
    public void IgnoresHitsOutsideAttributionWindow()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 40f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 2f, 4f, 100f, 100f, (0, true))   // 26s before death, small hit
            .AddCast(0x4501, 222, 29f, 30f, 100f, 100f, (0, true))
            .KillPlayer(0, 30.1f)
            .Build();
        // builder default hit = 50% max HP which exceeds HpFractionThreshold, so pass a small
        // magnitude for the early hit via the builder's damage overload (add one: (slot, damage, hpFraction))
        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        var d = Assert.Single(deaths);
        Assert.Single(d.Hits);
        Assert.Equal(222u, d.Hits[0].Action.ID.ID);
    }

    [Fact]
    public void NoDeathsNoEvents()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))
            .Build();
        Assert.Empty(DeathAnalysis.FindDeaths(replay, enc, roles));
    }
}
```

Note: the second test requires extending `ReplayTestBuilder.AddCast` with an `(int slot, bool damage, float hpFraction)` overload — do that as part of this task's test step.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter DeathAnalysisTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement**

```csharp
namespace BossMod.Coordination.Learning;

public sealed record class ContributingHit(Replay.Action Action, float HpFraction);
public sealed record class DeathEvent(int Role, ulong VictimInstanceId, DateTime Time, List<ContributingHit> Hits);

// finds party deaths and the damaging hits that plausibly caused each one; considering
// contributing hits (not just the killing blow) is what lets us catch "ate an avoidable AOE,
// then died to the raidwide" (spec par.2.2)
public static class DeathAnalysis
{
    public const float AttributionWindowSec = 6f;
    public const float HpFractionThreshold = 0.4f;

    public static List<DeathEvent> FindDeaths(Replay replay, Replay.Encounter enc, IReadOnlyDictionary<ulong, int> roleByInstance)
    {
        var res = new List<DeathEvent>();
        foreach (var (p, _, _) in enc.PartyMembers)
        {
            if (!roleByInstance.TryGetValue(p.InstanceID, out var role))
                continue;
            foreach (var (time, dead) in p.DeadHistory)
            {
                if (!dead || !enc.Time.Contains(time))
                    continue;
                res.Add(new(role, p.InstanceID, time, CollectHits(replay, enc, p, time)));
            }
        }
        return res;
    }

    private static List<ContributingHit> CollectHits(Replay replay, Replay.Encounter enc, Replay.Participant victim, DateTime death)
    {
        var maxHp = Math.Max(1u, victim.HPMPAt(enc.Time.Start).MaxHP);
        var hits = new List<ContributingHit>();
        foreach (var a in replay.EncounterActions(enc))
        {
            if (a.Timestamp > death)
                break;
            foreach (var t in a.Targets)
            {
                if (t.Target != victim)
                    continue;
                var dmg = TotalDamage(t.Effects);
                if (dmg <= 0)
                    continue;
                var frac = (float)dmg / maxHp;
                var withinWindow = (death - a.Timestamp).TotalSeconds <= AttributionWindowSec;
                if (withinWindow || frac >= HpFractionThreshold)
                    hits.Add(new(a, frac));
            }
        }
        return hits;
    }

    private static int TotalDamage(ActionEffects effects)
    {
        var total = 0;
        foreach (ref readonly var eff in effects)
            if (eff.Type is ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage)
                total += ActionEffectParser.DamageAmount(eff); // check real helper name via rg "ActionEffectType.Damage" BossMod/Replay
        return total;
    }
}
```

The `TotalDamage` helper must be adapted to the real `ActionEffects` iteration and damage-amount extraction idiom — find it with `rg -n "ActionEffectType.Damage" BossMod/` and copy the established pattern (`ReplayUtils` and `Replay/Analysis/AbilityInfo.cs` both decode effects). Do not invent a decoder.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter DeathAnalysisTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/DeathAnalysis.cs BossMod.Tests/Coordination/Learning/DeathAnalysisTests.cs BossMod.Tests/TestInfra/ReplayTestBuilder.cs
git commit -m "feat: death detection with contributing-hit attribution"
```

### Task 8: Cast extraction — observations with fingerprints and dual-frame samples

**Files:**
- Create: `BossMod/Coordination/Learning/CastExtraction.cs`
- Test: `BossMod.Tests/Coordination/Learning/CastExtractionTests.cs`

**Interfaces:**
- Consumes: `MechanicFingerprint`, `StateAnchor.Map`, `RoleSample`/`PullSample` (Task 4), `DeathEvent` (Task 7).
- Produces:

```csharp
public sealed record class CastObservation(MechanicFingerprint Fingerprint, PullSample Sample,
    Replay.Cast Cast, Replay.Participant Source, bool AnyDeath); // AnyDeath = a party death was attributed to this cast's action
public static class CastExtraction
{
    // one observation per damaging enemy cast that hit or targeted party members; occurrence
    // indices per (state, source OID, action); samples = all 8 roles' positions at resolve time
    // in both candidate frames (boss frame = rotated by source rotation; arena = offset from arenaCenter)
    public static List<CastObservation> Extract(Replay replay, Replay.Encounter enc,
        IReadOnlyDictionary<ulong, int> roleByInstance, List<DeathEvent> deaths, WPos arenaCenter);
}
```

- [ ] **Step 1: Write the failing test**

```csharp
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class CastExtractionTests
{
    [Fact]
    public void RepeatedCastsGetDistinctOccurrences()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 2f, 5f, 100f, 100f, (0, true))
            .AddCast(0x4501, 111, 8f, 11f, 100f, 100f, (1, true))
            .Build();

        var obs = CastExtraction.Extract(replay, enc, roles, [], new(100f, 100f));
        Assert.Equal(2, obs.Count);
        Assert.Equal(0, obs[0].Fingerprint.Occurrence);
        Assert.Equal(1, obs[1].Fingerprint.Occurrence);
        Assert.Equal(obs[0].Fingerprint with { Occurrence = 1 }, obs[1].Fingerprint);
    }

    [Fact]
    public void SamplesRecordHitAndFrames()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 105f, 100f)   // 5 east of boss/arena center
            .AddCast(0x4501, 111, 2f, 5f, 100f, 100f, (0, true))
            .KillPlayer(0, 5.1f)
            .Build();
        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);

        var o = Assert.Single(CastExtraction.Extract(replay, enc, roles, deaths, new(100f, 100f)));
        Assert.True(o.AnyDeath);
        var s0 = o.Sample.Roles.Single(r => r.Role == 0);
        Assert.True(s0.Hit);
        Assert.True(s0.Died);
        Assert.Equal(5f, s0.ArenaX, 1);
        Assert.Equal(0f, s0.ArenaZ, 1);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter CastExtractionTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement**

Outline (complete the details against `Replay.cs`; boss-frame conversion mirrors `CoordinationResolve.ResolveBossRelative` inverted):

```csharp
namespace BossMod.Coordination.Learning;

public sealed record class CastObservation(MechanicFingerprint Fingerprint, PullSample Sample,
    Replay.Cast Cast, Replay.Participant Source, bool AnyDeath);

public static class CastExtraction
{
    public static List<CastObservation> Extract(Replay replay, Replay.Encounter enc,
        IReadOnlyDictionary<ulong, int> roleByInstance, List<DeathEvent> deaths, WPos arenaCenter)
    {
        var res = new List<CastObservation>();
        var occurrences = new Dictionary<(uint state, uint oid, uint aid), int>();
        var deadlyActions = deaths.SelectMany(d => d.Hits.Select(h => h.Action)).ToHashSet();

        foreach (var (oid, participants) in enc.ParticipantsByOID)
        {
            foreach (var src in participants)
            {
                if (src.WasAlly)
                    continue;
                foreach (var cast in src.Casts)
                {
                    if (!enc.Time.Contains(cast.Time.Start))
                        continue;
                    var resolve = FindResolveAction(replay, enc, src, cast);
                    if (resolve == null || !HitsParty(resolve, roleByInstance))
                        continue;
                    if (StateAnchor.Map(enc, cast.Time.Start) is not { } start || StateAnchor.Map(enc, resolve.Timestamp) is not { } end)
                        continue;

                    var key = (start.StateID, oid, cast.ID.ID);
                    var occ = occurrences.GetValueOrDefault(key);
                    occurrences[key] = occ + 1;

                    var srcPosRot = src.PosRotAt(resolve.Timestamp);
                    var srcPos = new WPos(srcPosRot.X, srcPosRot.Z);
                    var srcRot = new Angle(srcPosRot.W);
                    var impact = new WPos(cast.Location.X, cast.Location.Z);
                    var impactBoss = ToFrame(impact - srcPos, srcRot);
                    var impactArena = impact - arenaCenter;

                    var samples = BuildRoleSamples(enc, roleByInstance, deaths, resolve, srcPos, srcRot, arenaCenter);
                    var fp = new MechanicFingerprint(start.StateID, oid, cast.ID.ID, occ);
                    var pull = new PullSample(start.TimeSinceActivation, end.TimeSinceActivation,
                        impactBoss.X, impactBoss.Z, impactArena.X, impactArena.Z, samples);
                    res.Add(new(fp, pull, cast, src, deadlyActions.Contains(resolve)));
                }
            }
        }
        return [.. res.OrderBy(o => o.Cast.Time.Start)];
    }

    // rotate a world offset into the caster's facing frame (x = right, z = forward),
    // the inverse of CoordinationResolve's boss-frame resolve
    private static WDir ToFrame(WDir world, Angle rot)
    {
        var fwd = rot.ToDirection();
        var right = fwd.OrthoR();
        return new(world.Dot(right), world.Dot(fwd));
    }

    // resolve action = the Action fired by this cast (same source + action id, first within a
    // few seconds after cast end); null for casts that never resolved (wipe interrupted them)
    private static Replay.Action? FindResolveAction(Replay replay, Replay.Encounter enc, Replay.Participant src, Replay.Cast cast)
        => replay.EncounterActions(enc).FirstOrDefault(a =>
            a.Source == src && a.ID == cast.ID && a.Timestamp >= cast.Time.End.AddSeconds(-1) && a.Timestamp <= cast.Time.End.AddSeconds(3));

    private static bool HitsParty(Replay.Action a, IReadOnlyDictionary<ulong, int> roleByInstance)
        => a.Targets.Any(t => roleByInstance.ContainsKey(t.Target.InstanceID));

    private static List<RoleSample> BuildRoleSamples(Replay.Encounter enc, IReadOnlyDictionary<ulong, int> roleByInstance,
        List<DeathEvent> deaths, Replay.Action resolve, WPos srcPos, Angle srcRot, WPos arenaCenter)
    {
        var res = new List<RoleSample>();
        foreach (var (p, _, _) in enc.PartyMembers)
        {
            if (!roleByInstance.TryGetValue(p.InstanceID, out var role))
                continue;
            var posRot = p.PosRotAt(resolve.Timestamp);
            var pos = new WPos(posRot.X, posRot.Z);
            var boss = ToFrame(pos - srcPos, srcRot);
            var arena = pos - arenaCenter;
            var hit = resolve.Targets.Any(t => t.Target == p);
            var died = deaths.Any(d => d.VictimInstanceId == p.InstanceID && d.Hits.Any(h => h.Action == resolve));
            res.Add(new(role, boss.X, boss.Z, arena.X, arena.Z, hit, died));
        }
        return res;
    }
}
```

Adapt `WDir.Dot`/`OrthoR` names to the real vector API (`rg -n "OrthoR|Dot" BossMod/Core` for the exact members).

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter CastExtractionTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/CastExtraction.cs BossMod.Tests/Coordination/Learning/CastExtractionTests.cs
git commit -m "feat: cast observation extraction with dual-frame role samples"
```

### Task 9: Frame election

**Files:**
- Create: `BossMod/Coordination/Learning/FrameElection.cs`
- Test: `BossMod.Tests/Coordination/Learning/FrameElectionTests.cs`

**Interfaces:**
- Produces:

```csharp
public enum LearnedFrame { None, Boss, Arena }   // None = no stable frame -> observation-only
public static class FrameElection
{
    public const float StableStdDev = 2f;  // meters; below this a frame counts as stable
    // >=2 pulls: frame with lower impact-position variance wins if stable; both unstable -> None.
    // 1 pull: caller decides via the immediate-patch gate (this returns the tentative frame:
    // Boss when the impact tracks the caster (impact ~= caster pos), Arena otherwise)
    public static LearnedFrame Elect(MechanicRecord rec);
}
```

- [ ] **Step 1: Write the failing test**

```csharp
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class FrameElectionTests
{
    private static MechanicRecord Rec(params (float bx, float bz, float ax, float az)[] pulls)
    {
        var rec = new MechanicRecord();
        foreach (var (bx, bz, ax, az) in pulls)
            rec.AddPull(new(5f, 8f, bx, bz, ax, az, []));
        rec.PullsObserved = pulls.Length;
        return rec;
    }

    [Fact]
    public void CasterLockedElectsBoss()
    {
        // impact stable in boss frame (0,0 = self-centered), moving in arena frame
        var rec = Rec((0, 0, 3, 4), (0.1f, 0, -5, 2), (0, 0.1f, 8, -1));
        Assert.Equal(LearnedFrame.Boss, FrameElection.Elect(rec));
    }

    [Fact]
    public void ArenaLockedElectsArena()
    {
        var rec = Rec((3, 4, 10, 0), (-5, 2, 10.2f, 0.1f), (8, -1, 9.9f, -0.2f));
        Assert.Equal(LearnedFrame.Arena, FrameElection.Elect(rec));
    }

    [Fact]
    public void UnstableInBothFramesElectsNone()
    {
        // target-baited: high variance everywhere (spec par.2.2 "never learn garbage")
        var rec = Rec((0, 0, 3, 4), (12, -7, -5, 2), (-9, 15, 8, -1));
        Assert.Equal(LearnedFrame.None, FrameElection.Elect(rec));
    }

    [Fact]
    public void SinglePullSelfCenteredTendsBoss()
    {
        Assert.Equal(LearnedFrame.Boss, FrameElection.Elect(Rec((0.2f, 0.1f, 7, -3))));
        Assert.Equal(LearnedFrame.Arena, FrameElection.Elect(Rec((6f, -8f, 7, -3))));
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter FrameElectionTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement**

```csharp
namespace BossMod.Coordination.Learning;

public enum LearnedFrame { None, Boss, Arena }

// decides which relative reference frame the mechanic's impact position is locked to;
// no stable frame means the mechanic is target-anchored or random -> never patched (spec par.2.2/2.3)
public static class FrameElection
{
    public const float StableStdDev = 2f;
    private const float SelfCenteredRadius = 1f; // single pull: impact within 1m of caster reads as self-centered

    public static LearnedFrame Elect(MechanicRecord rec)
    {
        if (rec.Pulls.Count == 0)
            return LearnedFrame.None;
        if (rec.Pulls.Count == 1)
        {
            var p = rec.Pulls[0];
            return p.BossFrameX * p.BossFrameX + p.BossFrameZ * p.BossFrameZ <= SelfCenteredRadius * SelfCenteredRadius
                ? LearnedFrame.Boss
                : LearnedFrame.Arena;
        }

        var bossDev = StdDev(rec.Pulls, p => (p.BossFrameX, p.BossFrameZ));
        var arenaDev = StdDev(rec.Pulls, p => (p.ArenaX, p.ArenaZ));
        var bossStable = bossDev <= StableStdDev;
        var arenaStable = arenaDev <= StableStdDev;
        if (!bossStable && !arenaStable)
            return LearnedFrame.None;
        return bossStable && (!arenaStable || bossDev <= arenaDev) ? LearnedFrame.Boss : LearnedFrame.Arena;
    }

    private static float StdDev(List<PullSample> pulls, Func<PullSample, (float x, float z)> sel)
    {
        var mx = pulls.Average(p => sel(p).x);
        var mz = pulls.Average(p => sel(p).z);
        var var2 = pulls.Average(p => { var (x, z) = sel(p); return (x - mx) * (x - mx) + (z - mz) * (z - mz); });
        return MathF.Sqrt(var2);
    }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter FrameElectionTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/FrameElection.cs BossMod.Tests/Coordination/Learning/FrameElectionTests.cs
git commit -m "feat: reference-frame election with no-stable-frame rejection"
```

### Task 10: Shape inference with area cap

**Files:**
- Create: `BossMod/Coordination/Learning/ShapeInference.cs`
- Test: `BossMod.Tests/Coordination/Learning/ShapeInferenceTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed record class ActionShapeInfo(ZoneShape Shape, float Radius, float SectorWidthDeg,
    float RectLength, float RectHalfWidth, bool SelfCentered, bool Targeted); // from game sheets
public interface IActionShapeProvider { ActionShapeInfo? GetShape(ActionID id); }
public sealed record class InferredZone(ZoneShape Shape, float RangeMax, float SectorWidthDeg,
    float RectLenFront, float RectHalfWidth);
public static class ShapeInference
{
    public const float Padding = 2f;         // meters added to first-pull estimates
    public const float MaxAreaFraction = 0.3f; // spec par.2.4 area cap
    // sheet shape when available, else hit/miss geometry bracket; padded; clipped so the
    // resulting zone area <= MaxAreaFraction of a circular arena of arenaRadius; null when
    // no shape can be inferred (no unhit players to bracket against, zero radius, ...)
    public static InferredZone? Infer(ActionShapeInfo? sheet, PullSample sample, float arenaRadius);
}
```

- [ ] **Step 1: Write the failing test**

```csharp
using BossMod.Coordination;
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class ShapeInferenceTests
{
    private static PullSample Sample(params (float ax, float az, bool hit)[] roles)
        => new(5f, 8f, 0f, 0f, 0f, 0f,
            [.. roles.Select((r, i) => new RoleSample(i, r.ax, r.az, r.ax, r.az, r.hit, false))]);

    [Fact]
    public void SheetShapeIsPaddedAndUsed()
    {
        var sheet = new ActionShapeInfo(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.Equal(ZoneShape.Circle, z!.Shape);
        Assert.Equal(8f + ShapeInference.Padding, z.RangeMax);
    }

    [Fact]
    public void FallbackBracketsRadiusBetweenHitAndUnhit()
    {
        // hit at 4m, unhit at 9m -> radius in (4, 9], padded but never past the unhit player
        var z = ShapeInference.Infer(null, Sample((4, 0, true), (9, 0, false)), arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.InRange(z!.RangeMax, 4f, 9f);
    }

    [Fact]
    public void NoUnhitPlayersNoFallbackInference()
    {
        Assert.Null(ShapeInference.Infer(null, Sample((4, 0, true), (5, 0, true)), arenaRadius: 20f));
    }

    [Fact]
    public void AreaCapClipsOversizedZones()
    {
        // padded 18m circle in a 20m arena would cover 81% -> clipped to sqrt(0.3)*20 = ~10.95m
        var sheet = new ActionShapeInfo(ZoneShape.Circle, 16f, 0f, 0f, 0f, true, false);
        var z = ShapeInference.Infer(sheet, Sample((3, 0, true)), arenaRadius: 20f);
        Assert.NotNull(z);
        Assert.True(z!.RangeMax <= MathF.Sqrt(ShapeInference.MaxAreaFraction) * 20f + 0.01f);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter ShapeInferenceTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement**

```csharp
namespace BossMod.Coordination.Learning;

public sealed record class ActionShapeInfo(ZoneShape Shape, float Radius, float SectorWidthDeg,
    float RectLength, float RectHalfWidth, bool SelfCentered, bool Targeted);

public interface IActionShapeProvider
{
    ActionShapeInfo? GetShape(ActionID id);
}

public sealed record class InferredZone(ZoneShape Shape, float RangeMax, float SectorWidthDeg,
    float RectLenFront, float RectHalfWidth);

// derives a conservative KeepOut geometry for a mechanic: sheet data first, hit/miss geometry
// fallback; padded first estimates, clipped by the arena-area cap (spec par.2.2/2.4)
public static class ShapeInference
{
    public const float Padding = 2f;
    public const float MaxAreaFraction = 0.3f;

    public static InferredZone? Infer(ActionShapeInfo? sheet, PullSample sample, float arenaRadius)
    {
        var zone = sheet != null ? FromSheet(sheet) : FromHitGeometry(sample);
        return zone == null ? null : ClipToAreaCap(zone, arenaRadius);
    }

    private static InferredZone? FromSheet(ActionShapeInfo s) => s.Shape switch
    {
        ZoneShape.Circle => new(ZoneShape.Circle, s.Radius + Padding, 0f, 0f, 0f),
        ZoneShape.Cone => new(ZoneShape.Cone, s.Radius + Padding, Math.Min(360f, s.SectorWidthDeg + 15f), 0f, 0f),
        ZoneShape.Rect => new(ZoneShape.Rect, 0f, 0f, s.RectLength + Padding, s.RectHalfWidth + Padding),
        _ => null,
    };

    private static InferredZone? FromHitGeometry(PullSample sample)
    {
        var hitDists = sample.Roles.Where(r => r.Hit).Select(Dist).ToList();
        var unhitDists = sample.Roles.Where(r => !r.Hit).Select(Dist).ToList();
        if (hitDists.Count == 0 || unhitDists.Count == 0)
            return null; // nothing to bracket against - everyone hit (raidwide) or nobody
        var inner = hitDists.Max();
        var outer = unhitDists.Min();
        if (outer <= inner)
            return null; // not a distance-based shape (cone/line/spread) - needs sheet data or more pulls
        return new(ZoneShape.Circle, Math.Min(inner + Padding, outer), 0f, 0f, 0f);
    }

    private static float Dist(RoleSample r) => MathF.Sqrt(r.ArenaX * r.ArenaX + r.ArenaZ * r.ArenaZ);

    private static InferredZone ClipToAreaCap(InferredZone z, float arenaRadius)
    {
        var arenaArea = MathF.PI * arenaRadius * arenaRadius;
        var maxArea = MaxAreaFraction * arenaArea;
        return z.Shape switch
        {
            ZoneShape.Circle => ClipCircle(z, maxArea),
            ZoneShape.Cone => ClipCone(z, maxArea),
            ZoneShape.Rect => ClipRect(z, maxArea),
            _ => z,
        };
    }

    private static InferredZone ClipCircle(InferredZone z, float maxArea)
    {
        var area = MathF.PI * z.RangeMax * z.RangeMax;
        return area <= maxArea ? z : z with { RangeMax = MathF.Sqrt(maxArea / MathF.PI) };
    }

    private static InferredZone ClipCone(InferredZone z, float maxArea)
    {
        var area = MathF.PI * z.RangeMax * z.RangeMax * z.SectorWidthDeg / 360f;
        return area <= maxArea ? z : z with { RangeMax = MathF.Sqrt(maxArea * 360f / (MathF.PI * z.SectorWidthDeg)) };
    }

    private static InferredZone ClipRect(InferredZone z, float maxArea)
    {
        var area = z.RectLenFront * 2f * z.RectHalfWidth;
        return area <= maxArea ? z : z with { RectHalfWidth = maxArea / (2f * z.RectLenFront) };
    }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test BossMod.Tests --filter ShapeInferenceTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/ShapeInference.cs BossMod.Tests/Coordination/Learning/ShapeInferenceTests.cs
git commit -m "feat: AOE shape inference with padding and arena-area cap"
```

### Task 11: WipeAnalyzer — gate, classification, adjustment emission, refinement

**Files:**
- Create: `BossMod/Coordination/Learning/WipeAnalyzer.cs`
- Test: `BossMod.Tests/Coordination/Learning/WipeAnalyzerTests.cs`

**Interfaces:**
- Consumes: everything from Tasks 3–10.
- Produces:

```csharp
public enum AdjustmentKind { AddConstraint, AddMovement, RefineValue, DisableEntry }
public sealed record class PlanAdjustment(AdjustmentKind Kind, MechanicFingerprint Fingerprint,
    int Role, uint StateID, float TimeSinceActivation, float WindowLength, CoordinationValue Value);
public sealed record class AnalysisInput(Replay Replay, Replay.Encounter Encounter, CoordinationPlan? Plan,
    IReadOnlyDictionary<ulong, int> RoleByInstance, IReadOnlyDictionary<MechanicFingerprint, bool> ModuleCovered,
    IActionShapeProvider Shapes, WPos ArenaCenter, float ArenaRadius);
public sealed record class AnalysisResult(List<PlanAdjustment> Adjustments, List<string> Warnings, int MechanicsObserving);
public static class WipeAnalyzer
{
    public const float ReactionMarginSec = 1.5f;   // spec par.2.3 initial constant
    public const int IneffectiveLimit = 2;         // spec par.2.3 effectiveness check
    // mutates ONLY the store (observations + refinement bookkeeping); everything else is input
    public static AnalysisResult Analyze(AnalysisInput input, LearningStore store);
}
```

Behavior contract (each bullet gets at least one test):
1. Every observation is written into the store first (`AddPull` + `PullsObserved`), then adjustments are derived from refined store state.
2. R2 + gate pass (sheet shape known, untargeted or self-centered, stable frame, all hit players inside inferred shape, no plan coverage) → one `AddConstraint` (KeepOut) per dead role, deduplicated per (fingerprint, role), window `[cast start − ReactionMarginSec, resolve]`, value has fresh `LearnedId = Guid.NewGuid().ToString("N")`, frame per `FrameElection` (`PositionRef.Boss` / `PositionRef.ArenaCenter`), `Hard = false` irrelevant for constraints but `Weight` left default. Record's `LearnedEntryId` is set.
3. Gate fail (targeted AOE / no sheet + no bracket / `LearnedFrame.None`) → no adjustment, mechanic counted in `MechanicsObserving`.
4. ≥2 corroborating pulls of a previously-ambiguous mechanic with a stable frame → adjustment now emitted (the gate consults the store, not just this pull).
5. Deaths to a mechanic whose learned entry exists → `RefineValue` adjustment carrying a NEW `CoordinationValue` (median-of-survivors offsets in the elected frame, widened window from timing stats, same `LearnedId`); `DeathsSinceEntry`/`IneffectiveRefinements` bookkeeping; after `IneffectiveLimit` ineffective cycles → `DisableEntry` + `Suppressed = true` + warning.
6. R1 with a hand-authored directive (active Movement/Constraint entry for the victim's role whose window covers the death and whose `LearnedId` is empty) → warning string naming role, state, and action; NO adjustment.
7. Module-covered deaths with no plan involvement → warning only (pathfinding/latency diagnosis), no adjustment.
8. `AddMovement` (GoTo toward same-role survivor median) is emitted only when the store has ≥1 *same-role survivor* sample from a *previous* pull; first response is KeepOut-only.

- [ ] **Step 1: Write the failing tests** — one `[Fact]` per numbered bullet above, built on `ReplayTestBuilder` + a stub `IActionShapeProvider`:

```csharp
private sealed class StubShapes(ActionShapeInfo? shape) : IActionShapeProvider
{
    public ActionShapeInfo? GetShape(ActionID id) => shape;
}
```

Example for bullet 2 (write the remaining seven following the same pattern — each sets up a minimal replay via the builder, calls `WipeAnalyzer.Analyze`, and asserts on `Adjustments`/`Warnings`/store state):

```csharp
[Fact]
public void UnambiguousUncoveredDeathEmitsKeepOut()
{
    var (replay, enc, roles) = new ReplayTestBuilder()
        .AddState(0x10, 0f, 30f)
        .AddBoss(0x4501, 100f, 100f)
        .MovePlayer(0, 1f, 103f, 100f)
        .MovePlayer(1, 1f, 115f, 100f)
        .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))
        .KillPlayer(0, 8.1f)
        .Build();
    var input = new AnalysisInput(replay, enc, Plan: null, roles,
        ModuleCovered: new Dictionary<MechanicFingerprint, bool>(),
        new StubShapes(new(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false)),
        ArenaCenter: new(100f, 100f), ArenaRadius: 20f);
    var store = new LearningStore();

    var result = WipeAnalyzer.Analyze(input, store);

    var adj = Assert.Single(result.Adjustments);
    Assert.Equal(AdjustmentKind.AddConstraint, adj.Kind);
    Assert.Equal(0, adj.Role);
    Assert.Equal(0x10u, adj.StateID);
    Assert.Equal(CoordinationDirective.KeepOut, adj.Value.Option);
    Assert.Equal(PositionRef.Boss, adj.Value.Ref);
    Assert.True(adj.Value.IsLearned);
    Assert.Equal(5f - WipeAnalyzer.ReactionMarginSec, adj.TimeSinceActivation, 2);
    Assert.Equal(adj.Value.LearnedId, store.Records.Values.Single().LearnedEntryId);
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests --filter WipeAnalyzerTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement `WipeAnalyzer.Analyze`**

Structure (keep the file under 400 lines by delegating to the Task 3–10 units):

```csharp
public static AnalysisResult Analyze(AnalysisInput input, LearningStore store)
{
    var deaths = DeathAnalysis.FindDeaths(input.Replay, input.Encounter, input.RoleByInstance);
    var observations = CastExtraction.Extract(input.Replay, input.Encounter, input.RoleByInstance, deaths, input.ArenaCenter);

    // 1) observations first
    foreach (var obs in observations)
    {
        var rec = store.GetOrAdd(obs.Fingerprint);
        rec.AddPull(obs.Sample);
        rec.PullsObserved++;
        if (obs.AnyDeath && rec.LearnedEntryId.Length > 0)
            rec.DeathsSinceEntry++;
    }

    // 2) adjustments from refined store state
    var adjustments = new List<PlanAdjustment>();
    var warnings = new List<string>();
    var observing = 0;
    foreach (var obs in observations.Where(o => o.AnyDeath).DistinctBy(o => o.Fingerprint))
        EmitForMechanic(input, store, obs, deaths, adjustments, warnings, ref observing);
    return new(adjustments, warnings, observing);
}
```

`EmitForMechanic` implements bullets 2–8: R1 hand-authored check (walk `input.Plan` lanes for the victim's role, find entries whose `StateID` matches and window covers the death anchor and `!Value.IsLearned` → warning, skip), suppressed-record check, gate (`FrameElection.Elect`, `ShapeInference.Infer`, `sheet.Targeted`, hit-players-inside-shape validation), KeepOut construction:

```csharp
private static CoordinationValue MakeKeepOut(LearnedFrame frame, PullSample sample, InferredZone zone, string learnedId) => new()
{
    Option = CoordinationDirective.KeepOut,
    Ref = frame == LearnedFrame.Boss ? PositionRef.Boss : PositionRef.ArenaCenter,
    Offset1 = frame == LearnedFrame.Boss ? Median(sample, p => p.BossFrameX) : Median(sample, p => p.ArenaX),
    Offset2 = frame == LearnedFrame.Boss ? Median(sample, p => p.BossFrameZ) : Median(sample, p => p.ArenaZ),
    Shape = zone.Shape,
    RangeMax = zone.RangeMax,
    SectorWidth = zone.SectorWidthDeg,
    RectLenFront = zone.RectLenFront,
    RectHalfWidth = zone.RectHalfWidth,
    LearnedId = learnedId,
    Comment = "learned",
};
```

(where `Median` runs over the record's pulls, not just the current sample — 1 pull median = that pull's value). Refinement (bullet 5): a fresh value via `existing with { Offset1 = ..., Offset2 = ..., RangeMax = ... }` — never mutate; window widening from `rec.Pulls.Min(p => p.CastStateTime) - ReactionMarginSec` to `rec.Pulls.Max(p => p.ResolveStateTime)`. GoTo (bullet 8): same-role survivor samples from pulls other than the last; median offsets; `Hard = false` explicit.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test BossMod.Tests --filter WipeAnalyzerTests -v q`
Expected: PASS (8+ tests).

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/WipeAnalyzer.cs BossMod.Tests/Coordination/Learning/WipeAnalyzerTests.cs
git commit -m "feat: wipe analyzer with immediate-patch gate and statistical refinement"
```

### Task 12: PlanPatcher + `TryModifyPlan`

**Files:**
- Create: `BossMod/Coordination/Learning/PlanPatcher.cs`
- Modify: `BossMod/Coordination/CoordinationPlanDatabase.cs` (add `TryModifyPlan`, make `SavePlan` return bool)
- Test: `BossMod.Tests/Coordination/Learning/PlanPatcherTests.cs`

**Interfaces:**
- Consumes: `PlanAdjustment` (Task 11), `CoordinationValidator.Validate(CoordinationPlan, WorldState?) → List<string>`.
- Produces:

```csharp
public static class PlanPatcher
{
    // returns a patched deep clone, or null when nothing applied; never mutates 'plan'.
    // rejected collects human-readable reasons for dropped adjustments.
    public static CoordinationPlan? Apply(CoordinationPlan plan, IReadOnlyList<PlanAdjustment> adjustments,
        WorldState? ws, List<string> rejected);
}
// on CoordinationPlanDatabase:
public bool TryModifyPlan(CoordinationPlan existing, CoordinationPlan modified); // persist FIRST; false (no swap, no event) if the file write failed
```

Behavior contract:
1. **Gap-fill both lanes**: `AddConstraint`/`AddMovement` is dropped (with reason) when the target role's lane has a non-learned entry overlapping `[TimeSinceActivation, +WindowLength]` in the same `StateID`.
2. **Deep replacement**: the returned plan shares no `CoordinationValue` reference with the input (walk all lanes, assert `!ReferenceEquals`).
3. **RefineValue/DisableEntry** target the entry whose `Value.LearnedId` matches; refine swaps in the adjustment's value; disable sets `Disabled = true` on a replaced entry. Unknown `LearnedId` → dropped with reason.
4. **Validation gate**: warnings from `CoordinationValidator.Validate(patched, ws)` that are not already present for the input plan → entire patch rejected (return null, reasons in `rejected`).
5. Hand-authored entries are byte-identical in the output (same serialized JSON), though not reference-identical.

- [ ] **Step 1: Write the failing tests** — one per bullet; construct plans inline:

```csharp
private static CoordinationPlan PlanWith(int role, uint stateId, float t, float len, CoordinationValue v)
{
    var plan = new CoordinationPlan("test", typeof(object)); // check ctor: Encounter type is only used by the converter, any Type works for patcher tests
    var lane = v.Option.IsConstraint() ? plan.Constraint[role] : plan.Movement[role];
    lane.Add(new(v) { StateID = stateId, TimeSinceActivation = t, WindowLength = len });
    return plan;
}

[Fact]
public void GapFillRefusesOverlapWithHandAuthoredConstraint()
{
    var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.KeepOut });
    var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 0, 0x10, 5f, 4f,
        new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
    var rejected = new List<string>();
    Assert.Null(PlanPatcher.Apply(plan, [adj], null, rejected));
    Assert.Single(rejected);
}

[Fact]
public void PatchedPlanSharesNoValueInstances()
{
    var plan = PlanWith(0, 0x10, 3f, 6f, new() { Option = CoordinationDirective.GoTo });
    var adj = new PlanAdjustment(AdjustmentKind.AddConstraint, new(0x10, 1, 1, 0), 1, 0x10, 5f, 4f,
        new() { Option = CoordinationDirective.KeepOut, LearnedId = "x" });
    var patched = PlanPatcher.Apply(plan, [adj], null, []);
    Assert.NotNull(patched);
    var originalValues = plan.Movement.Concat(plan.Constraint).SelectMany(l => l).Select(e => e.Value).ToHashSet(ReferenceEqualityComparer.Instance);
    foreach (var lane in patched!.Movement.Concat(patched.Constraint))
        foreach (var e in lane)
            Assert.DoesNotContain(e.Value, originalValues);
}
```

Plus tests for refine-by-LearnedId, disable-by-LearnedId, unknown-LearnedId rejection, and the validation-gate diff (craft an adjustment the validator warns about — read `CoordinationValidator.cs` first to pick a warned condition, e.g. an out-of-bounds zone, and assert `Apply` returns null). If `CoordinationPlan`'s ctor genuinely requires a registered encounter type, use any type from `BossModuleRegistry` in tests.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests --filter PlanPatcherTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement**

`PlanPatcher.Apply` core:

```csharp
public static CoordinationPlan? Apply(CoordinationPlan plan, IReadOnlyList<PlanAdjustment> adjustments,
    WorldState? ws, List<string> rejected)
{
    var patched = DeepClone(plan);
    var applied = 0;
    foreach (var adj in adjustments)
    {
        var ok = adj.Kind switch
        {
            AdjustmentKind.AddConstraint or AdjustmentKind.AddMovement => TryInsert(patched, adj, rejected),
            AdjustmentKind.RefineValue => TryReplace(patched, adj, disable: false, rejected),
            AdjustmentKind.DisableEntry => TryReplace(patched, adj, disable: true, rejected),
            _ => false,
        };
        if (ok)
            ++applied;
    }
    if (applied == 0)
        return null;

    var baseWarnings = CoordinationValidator.Validate(plan, ws);
    var newWarnings = CoordinationValidator.Validate(patched, ws).Except(baseWarnings).ToList();
    if (newWarnings.Count > 0)
    {
        rejected.AddRange(newWarnings.Select(w => $"validation: {w}"));
        return null;
    }
    return patched;
}

// clone with fresh CoordinationValue instances everywhere: Plan.Entry is a record struct whose
// Value is a shared class reference, so MakeClone() alone is NOT enough (spec par.2.4)
private static CoordinationPlan DeepClone(CoordinationPlan plan)
{
    var res = plan.MakeClone();
    for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
    {
        CloneLane(res.Movement[i]);
        CloneLane(res.Constraint[i]);
    }
    CloneLane(res.Utility);
    CloneLane(res.BossLane);
    return res;
}

private static void CloneLane(List<Plan.Entry> lane)
{
    for (var i = 0; i < lane.Count; ++i)
        lane[i] = lane[i] with { Value = (CoordinationValue)lane[i].Value with { } };
}
```

(`record with { }` on `CoordinationValue` produces a shallow copy of an all-value-field record — verify `StrategyValue` supports it; otherwise add `MakeValueClone()` to `CoordinationValue` doing a member-wise copy.)

`TryInsert`: locate lane by role + kind; overlap check `e.StateID == adj.StateID && !e.Value.IsLearned && Overlaps(e, adj)` where `Overlaps` compares `[TimeSinceActivation, +WindowLength]` intervals; learned-vs-learned overlap with the same fingerprint's `LearnedId` → replace instead of add.

`TryReplace`: scan all Movement/Constraint lanes for `((CoordinationValue)e.Value).LearnedId == adj.Value.LearnedId`; replace the entry (`with { Value = adj.Value }`, plus `Disabled = true` when disabling); false + reason when not found.

`CoordinationPlanDatabase.TryModifyPlan`:

```csharp
// learned-patch path: persistence must succeed BEFORE the in-memory swap and any sync push
// (spec par.2.4); ModifyPlan keeps its lenient semantics for interactive editor use
public bool TryModifyPlan(CoordinationPlan existing, CoordinationPlan modified)
{
    if (existing.Guid != modified.Guid || existing.Encounter != modified.Encounter)
        return false;
    if (!SavePlan(modified))
        return false;
    var plans = Plans[existing.Encounter].Plans;
    var index = plans.IndexOf(existing);
    if (index < 0)
        return false;
    plans[index] = modified;
    PlanModified.Fire(existing, modified);
    return true;
}
```

and change `private void SavePlan` → `private bool SavePlan` (return true on success, false in the catch; `ModifyPlan` ignores the result, preserving current behavior).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test BossMod.Tests --filter PlanPatcherTests -v q`
Expected: PASS.

- [ ] **Step 5: Run the full suite (regression)**

Run: `dotnet test BossMod.Tests -v q`
Expected: all pass.

- [ ] **Step 6: Commit**

```bash
git add BossMod/Coordination/Learning/PlanPatcher.cs BossMod/Coordination/CoordinationPlanDatabase.cs BossMod.Tests/Coordination/Learning/PlanPatcherTests.cs
git commit -m "feat: plan patcher with gap-fill, deep replacement and validation gate"
```

---

# Phase B — in-game integration

### Task 13: Hint-coverage reconstruction

**Files:**
- Create: `BossMod/Coordination/Learning/HintCoverageAnalyzer.cs`
- Test: `BossMod.Tests/Coordination/Learning/HintCoverageAnalyzerTests.cs` (golden-replay based, see Step 1)

**Interfaces:**
- Produces:

```csharp
public sealed record class CoverageQuery(MechanicFingerprint Fingerprint, DateTime ResolveTime, ulong VictimInstanceId);
public static class HintCoverageAnalyzer
{
    // second pass over the pull's ops: replays them through a private WorldState + BossModuleManager,
    // and at each query's resolve time checks whether the module's AIHints forbade the victim's
    // position -> exact module-coverage classification (spec par.2.1)
    public static Dictionary<MechanicFingerprint, bool> Reconstruct(
        IReadOnlyList<WorldState.Operation> ops, ulong qpf, string gameVersion, IReadOnlyList<CoverageQuery> queries);
}
```

Implementation guide: mirror `ReplayBuilder`'s private world/module setup (`new WorldState(qpf, gameVersion)`, `new BossModuleManager(ws)`), apply ops in order; before applying an op that advances time past a pending query's `ResolveTime`, evaluate the query: find the victim actor, build fresh `AIHints`, call `module.CalculateAIHints(slot, actor, assignment, hints)` on the active module (find the exact signature via `rg -n "CalculateAIHints" BossMod/BossModule/`), then check `hints.ForbiddenZones.Any(z => z.shapeDistance(victimPos) <= 0)` — read `AIHints.ForbiddenZones`' actual tuple layout first. Sort queries by time; a query whose module isn't active resolves to `false` (not covered).

- [ ] **Step 1: Write the test (golden replay, skippable)**

Golden fixtures: real `.log` replays from the `BMR_REPLAY_DIR` environment variable. The test must skip cleanly when unset so CI/dev machines without replays stay green:

```csharp
public class HintCoverageAnalyzerTests
{
    public static string? ReplayDir => Environment.GetEnvironmentVariable("BMR_REPLAY_DIR");

    [SkippableFact] // add Xunit.SkippableFact package, or use Skip.If pattern already available
    public void ReconstructsCoverageFromRealReplay()
    {
        Skip.If(ReplayDir == null, "BMR_REPLAY_DIR not set");
        var log = Directory.EnumerateFiles(ReplayDir!, "*.log").First();
        float progress = 0;
        var replay = ReplayParserLog.Parse(log, ref progress, CancellationToken.None);
        Assert.NotEmpty(replay.Ops);
        // smoke assertion: reconstruction runs to completion over a real op stream with no queries
        var res = HintCoverageAnalyzer.Reconstruct(replay.Ops, replay.QPF, replay.GameVersion, []);
        Assert.Empty(res);
    }
}
```

Plus a pure unit test: empty ops + one query → `false` result for that fingerprint.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests --filter HintCoverageAnalyzerTests -v q`
Expected: FAIL (type missing); the golden test skips without `BMR_REPLAY_DIR`.

- [ ] **Step 3: Implement per the guide above**

- [ ] **Step 4: Run tests (with `BMR_REPLAY_DIR` set if replays are available locally)**

Run: `BMR_REPLAY_DIR=~/path/to/replays dotnet test BossMod.Tests --filter HintCoverageAnalyzerTests -v q`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/HintCoverageAnalyzer.cs BossMod.Tests/Coordination/Learning/HintCoverageAnalyzerTests.cs
git commit -m "feat: module hint-coverage reconstruction from buffered ops"
```

### Task 14: PullObserver + sheet shape provider

**Files:**
- Create: `BossMod/Coordination/Learning/PullObserver.cs`
- Create: `BossMod/Coordination/Learning/SheetShapeProvider.cs`
- Test: `BossMod.Tests/Coordination/Learning/PullObserverTests.cs` (buffer logic only)

**Interfaces:**
- Consumes: `WorldState.Modified.Subscribe`, `WorldState.CompareToInitial()` (the `ReplayRecorder.cs:327-335` idiom), `BossModuleManager.ModuleActivated/ModuleDeactivated` events, `PartyRolesConfig.AssignmentsPerSlotPartial(PartyState)`, Tasks 11–13.
- Produces:

```csharp
public sealed record class LearningReport(int NewEntries, int Refined, int Warnings, int Observing, List<string> Messages);
public sealed class PullObserver : IDisposable
{
    public PullObserver(WorldState ws, BossModuleManager mgr);
    public event Action<CoordinationPlan, LearningReport>? PatchApplied; // fired on the MAIN thread with the patched plan (for the sync push)
    public void Dispose();
}
```

Behavior:
- On `ModuleActivated` with `EnableLearning`: capture `CompareToInitial()` ops, role mapping (slot → assignment, instance id → role int), module type + arena center/radius; start appending every op from `ws.Modified`.
- On `ModuleDeactivated`: stop buffering; hand the buffer to a background task: `ReplayBuilder` pass → `Replay`; `DeathAnalysis`/`CastExtraction` implicit via `WipeAnalyzer`; `HintCoverageAnalyzer` second pass for the death-related fingerprints; `LearningStore.Load` → `WipeAnalyzer.Analyze` → `store.Save`. Post the `AnalysisResult` back to the main thread via a thread-safe pending slot polled from the framework update (same pattern as other deferred work in `Plugin.cs` — find one with `rg -n "ConcurrentQueue|_pending" BossMod/Framework/Plugin.cs`).
- Main-thread application: CAS — re-check `CoordinationManager.SelectedPlan(moduleType)` is reference-equal to the plan snapshot taken at analysis start; changed → drop patch, log, keep observations. Then `PlanPatcher.Apply` → `Database.TryModifyPlan` → fire `PatchApplied`.
- Any exception in the background task: log `[Learning]` + skip (never rethrow). An exception while buffering: log, clear buffer, set a session-disable flag.
- Store path: `<plan db root>/learning/<EncounterTypeFullName>.json`.
- `SheetShapeProvider : IActionShapeProvider` — Lumina `Lumina.Excel.Sheets.Action` row → `CastType`/`EffectRange` mapping to `ActionShapeInfo` (CastType 2 = self circle, 3 = cone, 4 = rect, 5 = target circle, 6/7 = ground circle — verify against `Replay/Analysis/AbilityInfo.cs`'s existing CastType handling and reuse its mapping). `Targeted` = CastType targets a player. Returns null when the sheet row is missing.

- [ ] **Step 1: Write the failing test for the pure buffer logic** (extract it as `internal sealed class OpBuffer` inside `PullObserver.cs`: `Begin(initialOps)`, `Add(op)`, `TakeAll()`, `Active` flag; test begin→add→take ordering, take-clears, add-while-inactive-ignored)

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests --filter PullObserverTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement `OpBuffer`, then `PullObserver` and `SheetShapeProvider` per the behavior above**

Wire nothing into `Plugin.cs` yet — that is Task 15. `PullObserver` stays glue-thin: every decision is delegated to the tested Phase A units.

- [ ] **Step 4: Run tests + build the plugin**

Run: `dotnet test BossMod.Tests -v q && dotnet build BossMod/BossModReborn.csproj -v q`
Expected: tests pass, build clean (zero warnings from new files).

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/Learning/PullObserver.cs BossMod/Coordination/Learning/SheetShapeProvider.cs BossMod.Tests/Coordination/Learning/PullObserverTests.cs
git commit -m "feat: pull observer with buffered ops and background analysis"
```

### Task 15: Config, Plugin wiring, sync push, toast

**Files:**
- Modify: `BossMod/Coordination/CoordinationConfig.cs` (add `EnableLearning`)
- Modify: `BossMod/Framework/Plugin.cs` (instantiate `PullObserver`, subscribe `PatchApplied` → `_mboxPlanWriter.Write(CoordinationPlanSync.Serialize(patched))` + `Service.ChatGui.Print` toast; dispose)

**Interfaces:**
- Consumes: `PullObserver` (Task 14), `_mboxPlanWriter` (`Plugin.cs:746` idiom), `CoordinationPlanSync.Serialize`.
- Produces: user-visible feature switch + post-analysis report line: `[BMR] Learned: {NewEntries} new, {Refined} refined, {Warnings} warnings, {Observing} observing`.

- [ ] **Step 1: Add the config option**

In `CoordinationConfig` (match the existing property style in that file — read it first):

```csharp
[PropertyDisplay("Enable learning from replays (main client only): analyze each pull and auto-add learned plan entries")]
public bool EnableLearning = false;
```

- [ ] **Step 2: Wire the observer in `Plugin.cs`**

Instantiate next to the existing coordination/replay setup (find the `ReplayManager` construction site); subscribe:

```csharp
_pullObserver = new(_ws, _bossmod);
_pullObserver.PatchApplied += (plan, report) =>
{
    _mboxPlanWriter.Write(Coordination.CoordinationPlanSync.Serialize(plan));
    Service.ChatGui.Print($"[BMR] Learned: {report.NewEntries} new, {report.Refined} refined, {report.Warnings} warnings, {report.Observing} observing");
    foreach (var msg in report.Messages)
        Service.Log($"[Learning] {msg}");
};
```

Add `_pullObserver.Dispose()` to the plugin's `Dispose` next to the other disposals. Guard the sync write the same way the existing plan-push command does (main-client / writer-initialized checks around `Plugin.cs:746`).

- [ ] **Step 3: Build and verify zero warnings**

Run: `dotnet build BossMod/BossModReborn.csproj -v q`
Expected: build clean.

- [ ] **Step 4: In-game smoke test (user-assisted)**

This step needs the game: enable `EnableLearning`, run a trivial duty with a module, wipe intentionally, confirm the toast appears and a `learning/*.json` store file is written, and the plan editor shows a learned entry if a positional death occurred. Record the outcome in the PR description; if no game access, mark the step as pending user verification.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/CoordinationConfig.cs BossMod/Framework/Plugin.cs
git commit -m "feat: wire learning observer into plugin with sync push and toast"
```

### Task 16: Editor UI — learned tag, promote, delete

**Files:**
- Modify: `BossMod/Coordination/UICoordinationValue.cs` (learned banner: tag + promote button)
- Modify: `BossMod/BossModule/...` timeline column that renders coordination entries — locate with `rg -n "CoordinationValue" BossMod/BossModule BossMod/Autorotation --type cs -l` and find where entry colors are chosen; learned entries get a distinct color.

**Interfaces:**
- Consumes: `CoordinationValue.IsLearned`, `LearnedId`.
- Produces: editor affordances per spec par.3 (promote = `LearnedId = ""`; delete = existing entry deletion path).

- [ ] **Step 1: Read the existing editor drawing code** (`UICoordinationValue.cs`, `UICoordinationPlanEditorWindow.cs`) and identify (a) where per-entry widgets render, (b) how entry colors are computed in the timeline.

- [ ] **Step 2: Add the learned banner to the value editor**

At the top of the value editor draw function, for learned values:

```csharp
if (value.LearnedId.Length > 0)
{
    ImGui.TextColored(new Vector4(0.4f, 0.8f, 1f, 1f), $"Learned entry ({value.LearnedId[..8]})");
    ImGui.SameLine();
    if (ImGui.Button("Promote to hand-authored"))
    {
        value.LearnedId = ""; // freezes it from machine edits; goes through the editor's normal modified-flag path
        modified = true;
    }
}
```

Match the surrounding code's exact idiom for marking the plan modified (read how other widgets set it). Delete already exists for any entry — verify, don't rebuild.

- [ ] **Step 3: Distinct timeline color for learned entries** — in the color-selection spot found in Step 1, branch on `((CoordinationValue)entry.Value).IsLearned`.

- [ ] **Step 4: Build**

Run: `dotnet build BossMod/BossModReborn.csproj -v q`
Expected: clean. Visual verification is part of Task 15's in-game smoke test scope; note it in the PR.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/UICoordinationValue.cs <timeline file>
git commit -m "feat: learned-entry tag, promote and distinct color in plan editor"
```

### Task 17: Backfill + golden analyzer test

**Files:**
- Create: `BossMod/Coordination/Learning/LearningBackfill.cs`
- Test: `BossMod.Tests/Coordination/Learning/LearningBackfillTests.cs`

**Interfaces:**
- Consumes: `ReplayParserLog.Parse(path, ref progress, ct)`, `WipeAnalyzer`, `LearningStore`.
- Produces:

```csharp
public static class LearningBackfill
{
    // processes one parsed replay into the store (all encounters matching encounterType);
    // roleBySlot maps party slot index -> role (offline default: slot order MT,OT,H1,H2,M1,M2,R1,R2).
    // idempotent: replay.Path is recorded in store.ProcessedLogs and skipped on re-run.
    // returns number of encounters processed (0 when already processed or no match).
    public static int ProcessReplay(Replay replay, Type encounterType, LearningStore store,
        IActionShapeProvider shapes, WPos arenaCenter, float arenaRadius);
}
```

The user's external headless harness calls `ReplayParserLog.Parse` + this method per log file — no new console project in this repo (YAGNI; the harness already exists outside).

- [ ] **Step 1: Write the failing tests**

  - Idempotence: synthetic `Replay` with `Path = "x.log"` (via `ReplayTestBuilder`, extended with `.WithPath(string)` and `.WithEncounterOID(uint)` if needed) → first `ProcessReplay` returns 1 and populates records; second returns 0 and store unchanged.
  - Golden (skippable, `BMR_REPLAY_DIR`): parse a real wipe log, run `ProcessReplay`, assert `store.Records` is non-empty and every record's fingerprint round-trips `MechanicFingerprint.TryParse`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests --filter LearningBackfillTests -v q`
Expected: FAIL.

- [ ] **Step 3: Implement** — thin composition: guard `ProcessedLogs`, find matching encounters (`replay.Encounters` filtered by the module registry mapping OID→type, see `BossModuleRegistry`), build `roleByInstance` from `enc.PartyMembers` slot order, build `AnalysisInput` with `Plan: null` and `ModuleCovered: empty`, call `WipeAnalyzer.Analyze`, record the path.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test BossMod.Tests --filter LearningBackfillTests -v q` (and once with `BMR_REPLAY_DIR` set)
Expected: PASS.

- [ ] **Step 5: Full suite + build + commit**

```bash
dotnet test BossMod.Tests -v q && dotnet build BossMod/BossModReborn.csproj -v q
git add BossMod/Coordination/Learning/LearningBackfill.cs BossMod.Tests/Coordination/Learning/LearningBackfillTests.cs
git commit -m "feat: replay backfill entry point for offline learning-store seeding"
```

---

## Final verification (after Task 17)

- [ ] Full test suite: `dotnet test BossMod.Tests -v q` — all pass.
- [ ] Plugin build with zero new warnings: `dotnet build BossMod/BossModReborn.csproj -v q`.
- [ ] Re-read the spec (`docs/superpowers/specs/2026-07-17-coordination-learning-design.md`) section by section and confirm each requirement maps to shipped code; list any gaps to the user.
- [ ] `git log --oneline main..HEAD` reads as a coherent feature history.
