# Pullplanner Phase 1 — ReplayDump Extractor + Pull Database Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A C# headless CLI (`Tools/ReplayDump`) that turns BossmodReborn `.log` replays into mechanic-anchored `pull.json` files, and a Python package (`Tools/pullplanner`) that ingests them into a duckdb-indexed pull database and renders a per-state damage/timeline report.

**Architecture:** ReplayDump reuses the plugin's own `ReplayParserLog`/`Replay`/`BossModuleRegistry` via ProjectReference (the BossMod.Tests csproj proves this builds and runs on this Mac). Everything downstream is keyed to the module state machine: every track sample, cast, damage event, and death carries a `stateId`. Python never touches game types — it consumes `pull.json` (contract: `Tools/pullplanner/pullplanner/schema/pull.schema.json`).

**Tech Stack:** .NET 10 (`net10.0-windows10.0.26100.0`, `EnableWindowsTargeting`), xunit (existing BossMod.Tests), System.Text.Json; Python 3.13 + uv, duckdb, jsonschema, pytest, ruff, ty.

**Spec:** `docs/superpowers/specs/2026-07-19-pullplanner-design.md` (this plan implements Phasing item 1 only).

## Global Constraints

- Branch: all work on `feat/pullplanner-extractor` (created in Task 1).
- C# TFM: `net10.0-windows10.0.26100.0`, `<EnableWindowsTargeting>true</EnableWindowsTargeting>`, `<Platforms>x64</Platforms>` — copy the BossMod.Tests conventions, including the three `DalamudLibPath` PropertyGroups (macOS fallback `$(HOME)/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/`).
- All builds/tests on this Mac: `dotnet build BossModReborn.sln -c Debug` cross-compiles fine; never reference fork-only ClientStructs members.
- `pull.json`: camelCase keys; all times are `float` seconds relative to pull start (`enc.Time.Start`); positions are `[x, y, z]` float arrays; headings are radians (`PosRot.W`); `schemaVersion` is `"1"`.
- Idempotence key convention (matches `LearningBackfill`): `"{replayPath}|{EncounterTypeFullName}"`.
- Python: 3.13, `uv` for everything, `ruff check` + `ruff format`, `ty check`, `pytest -q`. Runtime deps limited to `duckdb` + `jsonschema`, pinned `==` to the versions `uv add` resolves. Absolute imports only. No mutation of loaded pull dicts — build new structures.
- Commits: conventional format (`feat:`/`fix:`/`test:`/`docs:`), ≤72-char subject, no attribution footer.
- C# style: match repo (braces on own lines, braces even for single statements, no `var` abuse changes, comments only for non-obvious constraints).

---

### Task 1: Permanent headless Lumina guards

The parser/registry path must work with `Service.LuminaGameData == null` (headless Mac, no sqpack). Two call sites currently NRE; guard them permanently — both are no-ops in-game where Lumina is always set.

**Files:**
- Modify: `BossMod/Data/ClientState.cs:195-202` (ctor)
- Modify: `BossMod/Data/ActionID.cs:97-109` (`GetSpellData`)
- Test: `BossMod.Tests/HeadlessLuminaTests.cs` (create)

**Interfaces:**
- Consumes: `Service.LuminaGameData` (`BossMod/Framework/Service.cs:41`, static, `null!` when headless).
- Produces: `new ClientState()` and `ActionID.Name()` safe to call headless. Every later task depends on this.

- [ ] **Step 1: Create the branch**

```bash
cd /Volumes/Data/Git/BossmodReborn
git checkout -b feat/pullplanner-extractor
```

- [ ] **Step 2: Write the failing tests**

Create `BossMod.Tests/HeadlessLuminaTests.cs`:

```csharp
using Xunit;

namespace BossMod.Tests;

public class HeadlessLuminaTests
{
    [Fact]
    public void ClientState_Constructs_WithoutGameData()
    {
        var cs = new ClientState();
        Assert.Empty(cs.Inventory);
    }

    [Fact]
    public void ActionID_Name_ReturnsEmpty_WithoutGameData()
    {
        var aid = new ActionID(ActionType.Spell, 3593u);
        Assert.Equal("", aid.Name());
    }
}
```

- [ ] **Step 3: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter HeadlessLuminaTests -v minimal`
Expected: both FAIL with `NullReferenceException` or `TypeInitializationException` (Lumina access with null `LuminaGameData`).

- [ ] **Step 4: Guard the ClientState ctor**

In `BossMod/Data/ClientState.cs`, replace:

```csharp
    public ClientState()
    {
        Inventory = [];
        foreach (var it in ActionDefinitions.Instance.SupportedItems)
        {
            Inventory[it] = default;
        }
    }
```

with:

```csharp
    public ClientState()
    {
        Inventory = [];
        if (Service.LuminaGameData == null)
        {
            return; // headless (tests/replay tools): ActionDefinitions requires game data
        }

        foreach (var it in ActionDefinitions.Instance.SupportedItems)
        {
            Inventory[it] = default;
        }
    }
```

- [ ] **Step 5: Guard GetSpellData**

In `BossMod/Data/ActionID.cs`, replace:

```csharp
        var row = Service.LuminaRow<Lumina.Excel.Sheets.Action>(actionID);
        (float, string)? data;

        data = (row!.Value.ExtraCastTime100ms * 0.1f, row.Value.Name.ToString());
        return _spellCache[actionID] = data!.Value;
```

with:

```csharp
        var row = Service.LuminaGameData != null ? Service.LuminaRow<Lumina.Excel.Sheets.Action>(actionID) : null;
        if (row == null)
        {
            return _spellCache[actionID] = (0f, "");
        }

        return _spellCache[actionID] = (row.Value.ExtraCastTime100ms * 0.1f, row.Value.Name.ToString());
```

(This also removes the `row!` null-forgiveness, so an unknown action id no longer NREs in-game.)

- [ ] **Step 6: Run tests to verify they pass**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter HeadlessLuminaTests -v minimal`
Expected: 2 passed.

- [ ] **Step 7: Verify the plugin still builds clean**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: Build succeeded, 0 warnings introduced by this change.

- [ ] **Step 8: Commit**

```bash
git add BossMod/Data/ClientState.cs BossMod/Data/ActionID.cs BossMod.Tests/HeadlessLuminaTests.cs
git commit -m "fix: guard ClientState ctor and GetSpellData for headless use"
```

---

### Task 2: ReplayDump project scaffold + `info` subcommand

**Files:**
- Create: `Tools/ReplayDump/ReplayDump.csproj`
- Create: `Tools/ReplayDump/HeadlessEnv.cs`
- Create: `Tools/ReplayDump/Program.cs`
- Modify: `BossModReborn.sln` (via `dotnet sln add`)

**Interfaces:**
- Consumes: `ReplayParserLog.Parse(string path, ref float progress, CancellationToken cancel)` → `Replay`; `BossModuleRegistry.FindByOID(uint)` → `Info?` (`.ModuleType`); `Service.Config` (`ConfigRoot`), `BossModuleConfig.MinMaturity`.
- Produces: `HeadlessEnv.Initialize()` (public, idempotent); `Program.LoadReplay(string path)` (public static → `Replay`); CLI `ReplayDump info <replay.log>`. Tasks 3–7 add code to this project; Task 7's test references both.

- [ ] **Step 1: Create the csproj**

Create `Tools/ReplayDump/ReplayDump.csproj`:

```xml
<?xml version="1.0" encoding="utf-8"?>
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows10.0.26100.0</TargetFramework>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
    <Platforms>x64</Platforms>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <LangVersion>latest</LangVersion>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <PropertyGroup>
    <DalamudLibPath>$(appdata)\XIVLauncher\addon\Hooks\dev\</DalamudLibPath>
  </PropertyGroup>
  <PropertyGroup Condition="'$([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform($([System.Runtime.InteropServices.OSPlatform]::Linux)))'">
    <DalamudLibPath>$(DALAMUD_HOME)/</DalamudLibPath>
  </PropertyGroup>
  <PropertyGroup Condition="'$([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform($([System.Runtime.InteropServices.OSPlatform]::OSX)))'">
    <DalamudLibPath Condition="'$(DALAMUD_HOME)' != ''">$(DALAMUD_HOME)/</DalamudLibPath>
    <DalamudLibPath Condition="'$(DALAMUD_HOME)' == ''">$(HOME)/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/</DalamudLibPath>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="../../BossMod/BossModReborn.csproj" />
  </ItemGroup>
  <ItemGroup>
    <!-- host needs Dalamud's transitive dlls (Lumina etc.) that Private=false references don't copy -->
    <None Include="$(DalamudLibPath)*.dll" CopyToOutputDirectory="PreserveNewest" Visible="false" />
  </ItemGroup>
</Project>
```

- [ ] **Step 2: Write HeadlessEnv**

Create `Tools/ReplayDump/HeadlessEnv.cs`:

```csharp
using BossMod;

namespace ReplayDump;

public static class HeadlessEnv
{
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        Service.Config.Initialize();
        // default Contributed filters out WIP modules, leaving Encounters empty for in-progress fights
        Service.Config.Get<BossModuleConfig>().MinMaturity = BossModuleInfo.Maturity.WIP;
    }
}
```

- [ ] **Step 3: Write Program with the `info` subcommand**

Create `Tools/ReplayDump/Program.cs`:

```csharp
using BossMod;

namespace ReplayDump;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            return Usage();
        }

        HeadlessEnv.Initialize();
        return args[0] switch
        {
            "info" => Info(args[1]),
            _ => Usage(),
        };
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: ReplayDump info <replay.log>");
        return 2;
    }

    private static int Info(string path)
    {
        var replay = LoadReplay(path);
        Console.WriteLine($"{replay.Path}: game version {replay.GameVersion}, {replay.Ops.Count} ops, {replay.Encounters.Count} encounters");
        for (var i = 0; i < replay.Encounters.Count; ++i)
        {
            var enc = replay.Encounters[i];
            var module = BossModuleRegistry.FindByOID(enc.OID);
            Console.WriteLine($"  [{i}] oid={enc.OID:X} zone={enc.Zone} module={module?.ModuleType.Name ?? "<none>"} duration={enc.Time.Duration:f1}s states={enc.States.Count} errors={enc.Errors.Count} party={enc.PartyMembers.Count}");
        }
        return 0;
    }

    public static Replay LoadReplay(string path)
    {
        var progress = 0f;
        return ReplayParserLog.Parse(path, ref progress, CancellationToken.None);
    }
}
```

- [ ] **Step 4: Add to solution and build**

```bash
dotnet sln BossModReborn.sln add Tools/ReplayDump/ReplayDump.csproj
dotnet build Tools/ReplayDump/ReplayDump.csproj -c Release
```
Expected: Build succeeded.

- [ ] **Step 5: Smoke-test on a real replay**

`BMR_REPLAY_DIR` is the user's replay folder (same env var the golden tests use). Pick any `.log`:

```bash
LOG=$(find "$BMR_REPLAY_DIR" -name '*.log' | head -1)
dotnet run --project Tools/ReplayDump -c Release -- info "$LOG"
```
Expected: one line per encounter with oid/zone/module/duration/states; no exception. If `BMR_REPLAY_DIR` is unset, ask the user for their replay folder path — do not skip this step.

- [ ] **Step 6: Commit**

```bash
git add Tools/ReplayDump BossModReborn.sln
git commit -m "feat: add ReplayDump headless CLI with info subcommand"
```

---

### Task 3: pull.json DTOs + serialization

**Files:**
- Create: `Tools/ReplayDump/PullData.cs`
- Test: `BossMod.Tests/PullDataTests.cs` (create) — requires adding a ProjectReference to ReplayDump in `BossMod.Tests/BossMod.Tests.csproj`

**Interfaces:**
- Produces (used by Tasks 4–7 and mirrored by the Python schema in Task 8): records `PullMeta`, `CompMember`, `ArenaInfo`, `StateEntry`, `TrackSample`, `ActorTrack`, `StatusRef`, `CastEntry`, `DamageTarget`, `DamageEvent`, `DeathEntry`, `PullData`; `PullData.ToJson()` / `PullData.FromJson(string)`; `PullData.JsonOptions` (camelCase, omit nulls).

- [ ] **Step 1: Add the test project reference**

In `BossMod.Tests/BossMod.Tests.csproj`, inside the existing `<ItemGroup>` with the BossModReborn ProjectReference, add:

```xml
    <ProjectReference Include="../Tools/ReplayDump/ReplayDump.csproj" />
```

- [ ] **Step 2: Write the failing round-trip test**

Create `BossMod.Tests/PullDataTests.cs`:

```csharp
using System.Collections.Generic;
using ReplayDump;
using Xunit;

namespace BossMod.Tests;

public class PullDataTests
{
    internal static PullData Sample() => new(
        new("1", "bmr", "/replays/a.log", 0, 0x4640u, "BossMod.Modules.Dawntrail.Savage.M09SVampFatale.M09SVampFatale", 1234, "2026.07.01.0000.0000", "abc1234", 512.3f, "wipe", 1u, 15.9f,
            [new(0x1000_0001ul, "Tank One", "WAR", "Tank", 100, 0)],
            new([100f, 100f], "ArenaBoundsCircle", 20f, null, null),
            new Dictionary<string, float[]> { ["A"] = [100f, 0f, 90f] }),
        [new(1u, "VampStomp", "raidwide", 0f, 12.5f, 0)],
        [new(0x1000_0001ul, 0u, true, [new(0f, 1u, [100f, 0f, 95f], 1.57f)])],
        [new(40001u, 0x4000_0001ul, false, 5f, 10f, 1u, [100f, 0f, 90f], 0f, [100f, 0f, 91f], 0.1f, null, [100f, 0f, 100f])],
        [new(12.5f, 1u, 40001u, 0x4000_0001ul, [100f, 0f, 91f], 0.1f, [new(0x1000_0001ul, [100f, 0f, 95f], 1.57f, 85000, 12000, 143000u, 168000u, 12000u, [new(1193u, 0x1000_0002ul, (ushort)0)])])],
        [new(0x1000_0001ul, 13f, 1u, [100f, 0f, 95f], 40001u)]);

    [Fact]
    public void JsonRoundTrip_PreservesStructure()
    {
        var json = Sample().ToJson();
        Assert.Contains("\"schemaVersion\":\"1\"", json);
        Assert.Contains("\"damageEvents\"", json);

        var back = PullData.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal("wipe", back.Meta.Outcome);
        Assert.Equal(1u, back.Meta.WipeStateId);
        Assert.Equal("Tank", back.Meta.Comp[0].Role);
        Assert.Single(back.Timeline);
        Assert.Single(back.DamageEvents);
        Assert.Equal(85000, back.DamageEvents[0].Targets[0].Taken);
        Assert.Equal(12000, back.DamageEvents[0].Targets[0].Absorbed);
        Assert.Single(back.Deaths);
    }
}
```

- [ ] **Step 3: Run test to verify it fails**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter PullDataTests -v minimal`
Expected: FAIL to compile — `PullData` does not exist.

- [ ] **Step 4: Write the DTOs**

Create `Tools/ReplayDump/PullData.cs`:

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReplayDump;

public sealed record PullMeta(
    string SchemaVersion,
    string Source,
    string ReplayPath,
    int EncounterIndex,
    uint Oid,
    string? ModuleType,
    ushort ZoneId,
    string GameVersion,
    string ExtractorSha,
    float Duration,
    string Outcome, // "kill" | "wipe" | "unknown"
    uint? WipeStateId, // last reached state for wipes, null otherwise
    float CountdownOnPull,
    IReadOnlyList<CompMember> Comp,
    ArenaInfo? Arena,
    IReadOnlyDictionary<string, float[]> Waymarks);

public sealed record CompMember(ulong Id, string Name, string Class, string Role, int Level, int Slot);

// HalfWidth/HalfHeight set for rect/square bounds; custom polygon bounds fall back to the
// circumscribed radius — exact geometry stays C#-side, where phase-3 validation runs the module itself
public sealed record ArenaInfo(float[] Center, string BoundsType, float Radius, float? HalfWidth, float? HalfHeight);

public sealed record StateEntry(uint Id, string Name, string Comment, float Enter, float Exit, int Phase);

public sealed record TrackSample(float T, uint StateId, float[] Pos, float Heading);

public sealed record ActorTrack(ulong Id, uint Oid, bool Player, IReadOnlyList<TrackSample> Samples);

public sealed record StatusRef(uint Id, ulong SourceId, ushort Extra);

public sealed record CastEntry(
    uint Aid, ulong SourceId, bool Player, float Start, float Resolve, uint StateId,
    float[] SourcePosStart, float HeadingStart, float[] SourcePosResolve, float HeadingResolve,
    ulong? TargetId, float[]? TargetLoc);

// Absorbed is the min(taken, shield-before-hit) estimate; CurHp/MaxHp/Shield are the raw
// pre-hit snapshot so Python can refine absorb math with cross-hit context
public sealed record DamageTarget(ulong Id, float[] Pos, float Heading, int Taken, int Absorbed, uint CurHp, uint MaxHp, uint Shield, IReadOnlyList<StatusRef> Statuses);

public sealed record DamageEvent(float T, uint StateId, uint Aid, ulong SourceId, float[] SourcePos, float SourceHeading, IReadOnlyList<DamageTarget> Targets);

public sealed record DeathEntry(ulong Id, float T, uint StateId, float[] Pos, uint? KillingAid);

public sealed record PullData(
    PullMeta Meta,
    IReadOnlyList<StateEntry> Timeline,
    IReadOnlyList<ActorTrack> Tracks,
    IReadOnlyList<CastEntry> Casts,
    IReadOnlyList<DamageEvent> DamageEvents,
    IReadOnlyList<DeathEntry> Deaths)
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    public static PullData? FromJson(string json) => JsonSerializer.Deserialize<PullData>(json, JsonOptions);
}
```

- [ ] **Step 5: Run test to verify it passes**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter PullDataTests -v minimal`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add Tools/ReplayDump/PullData.cs BossMod.Tests/PullDataTests.cs BossMod.Tests/BossMod.Tests.csproj
git commit -m "feat: add pull.json DTOs with camelCase serialization"
```

---

### Task 4: PullExtractor — meta, timeline, state tagging

**Files:**
- Create: `Tools/ReplayDump/PullExtractor.cs`
- Test: `BossMod.Tests/PullExtractorTests.cs` (create)

**Interfaces:**
- Consumes: `Replay`/`Replay.Encounter` (constructible headless — plain records); `BossModuleRegistry.FindByOID`, `BossModuleRegistry.CreateModuleForTimeline(uint)` (`BossModule.Center` WPos, `.Bounds` ArenaBounds); `ReplayPlayer` for waymarks; Task 3 DTOs.
- Produces: `PullExtractor(Replay replay)` with `PullData Extract(int encounterIndex)`; `PullExtractor.StateAt(IReadOnlyList<StateEntry>, float)` (internal static); `PullExtractor.ExtractorSha()` (internal static). Tasks 5–6 add `partial` methods `BuildTracks`/`BuildCasts`/`BuildDamageEvents`/`BuildDeaths`; this task stubs them returning empty lists so the file compiles standalone.

- [ ] **Step 1: Write the failing tests**

Create `BossMod.Tests/PullExtractorTests.cs`. `Replay.Encounter`/`EncounterState` are plain records, so the tests build a synthetic replay — no game data, no replay files:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using ReplayDump;
using Xunit;

namespace BossMod.Tests;

public class PullExtractorTests
{
    private static readonly DateTime T0 = new(2026, 7, 19, 20, 0, 0, DateTimeKind.Utc);

    internal static (Replay replay, Replay.Encounter enc) SyntheticEncounter()
    {
        var replay = new Replay { Path = "/replays/synth.log", GameVersion = "2026.07.01.0000.0000" };
        var enc = new Replay.Encounter(0x4000_0001ul, 0x4640u, 1234) { Time = new(T0, T0.AddSeconds(100)) };
        enc.States.Add(new(0x10u, "Intro", "", 10f, [0x20u], T0.AddSeconds(10)));
        enc.States.Add(new(0x20u, "Raidwide", "", 30f, [], T0.AddSeconds(40)));
        enc.Phases.Add(new(0, 0x20u, T0.AddSeconds(100)));

        var tank = new Replay.Participant(0x1000_0001ul) { OID = 0, Type = ActorType.Player, EffectiveExistence = new(T0, T0.AddSeconds(100)) };
        tank.WorldExistence.Add(new(T0, T0.AddSeconds(100)));
        tank.NameHistory[T0] = ("Tank One", 0u);
        tank.PosRotHistory[T0] = new(100f, 0f, 95f, 1.5f);
        tank.DeadHistory[T0.AddSeconds(50)] = true;
        replay.Participants.Add(tank);
        enc.PartyMembers.Add((tank, Class.WAR, 100));

        var boss = new Replay.Participant(0x4000_0001ul) { OID = 0x4640u, Type = ActorType.Enemy, EffectiveExistence = new(T0, T0.AddSeconds(100)) };
        boss.WorldExistence.Add(new(T0, T0.AddSeconds(100)));
        boss.PosRotHistory[T0] = new(100f, 0f, 100f, 0f);
        replay.Participants.Add(boss);
        enc.ParticipantsByOID[0x4640u] = [boss];

        replay.Encounters.Add(enc);
        return (replay, enc);
    }

    [Fact]
    public void Timeline_EnterExitAreRelativeAndContiguous()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal(2, pull.Timeline.Count);
        Assert.Equal(0f, pull.Timeline[0].Enter);
        Assert.Equal(10f, pull.Timeline[0].Exit, 0.01f);
        Assert.Equal(10f, pull.Timeline[1].Enter, 0.01f);
        Assert.Equal(40f, pull.Timeline[1].Exit, 0.01f);
        Assert.Equal(0, pull.Timeline[1].Phase);
    }

    [Fact]
    public void Meta_OutcomeIsWipe_WhenAllPartyDeadAtEnd()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal("wipe", pull.Meta.Outcome);
        Assert.Equal(0x20u, pull.Meta.WipeStateId); // last reached state
        Assert.Equal(0x4640u, pull.Meta.Oid);
        Assert.Single(pull.Meta.Comp);
        Assert.Equal("WAR", pull.Meta.Comp[0].Class);
        Assert.Equal("Tank", pull.Meta.Comp[0].Role);
        Assert.Equal(100f, pull.Meta.Duration, 0.01f);
    }

    [Fact]
    public void Meta_OutcomeIsKill_WhenBossDies()
    {
        var (replay, enc) = SyntheticEncounter();
        enc.ParticipantsByOID[0x4640u][0].DeadHistory[T0.AddSeconds(99)] = true;
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal("kill", pull.Meta.Outcome);
        Assert.Null(pull.Meta.WipeStateId);
    }

    [Fact]
    public void StateAt_MapsTimesToStates()
    {
        var timeline = new List<StateEntry> { new(0x10u, "a", "", 0f, 10f, 0), new(0x20u, "b", "", 10f, 40f, 0) };
        Assert.Equal(0x10u, PullExtractor.StateAt(timeline, 5f));
        Assert.Equal(0x20u, PullExtractor.StateAt(timeline, 10f));
        Assert.Equal(0x20u, PullExtractor.StateAt(timeline, 40f));
        // past the last state's exit (desync/shutdown tail): unanchored, NOT the last mechanic
        Assert.Equal(0u, PullExtractor.StateAt(timeline, 40.1f));
        Assert.Equal(0u, PullExtractor.StateAt(timeline, 99f));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter PullExtractorTests -v minimal`
Expected: FAIL to compile — `PullExtractor` does not exist.

- [ ] **Step 3: Implement PullExtractor (meta + timeline; empty stubs for the rest)**

Create `Tools/ReplayDump/PullExtractor.cs`:

```csharp
using System.Reflection;
using BossMod;

namespace ReplayDump;

public sealed partial class PullExtractor(Replay replay)
{
    private const string SchemaVersion = "1";

    public PullData Extract(int encounterIndex)
    {
        var enc = replay.Encounters[encounterIndex];
        var timeline = BuildTimeline(enc);
        return new(
            BuildMeta(enc, encounterIndex, timeline),
            timeline,
            BuildTracks(enc, timeline),
            BuildCasts(enc, timeline),
            BuildDamageEvents(enc, timeline),
            BuildDeaths(enc, timeline));
    }

    private static float Rel(DateTime t, Replay.Encounter enc) => (float)(t - enc.Time.Start).TotalSeconds;

    // last state whose enter <= t; 0 if timeline is empty, t precedes it, or t is past the last
    // state's exit — post-timeline tails (desync, module shutdown) must stay unanchored rather
    // than contaminate the final mechanic ("truncate at the last clean state" per spec)
    internal static uint StateAt(IReadOnlyList<StateEntry> timeline, float t)
    {
        if (timeline.Count == 0 || t > timeline[^1].Exit)
        {
            return 0u;
        }

        var result = 0u;
        foreach (var s in timeline)
        {
            if (s.Enter > t)
            {
                break;
            }
            result = s.Id;
        }
        return result;
    }

    internal static string ExtractorSha()
    {
        var ver = typeof(Replay).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = ver.IndexOf('+');
        return plus >= 0 ? ver[(plus + 1)..] : "unknown";
    }

    private static List<StateEntry> BuildTimeline(Replay.Encounter enc)
    {
        var result = new List<StateEntry>(enc.States.Count);
        var enter = 0f;
        foreach (var s in enc.States)
        {
            var exit = Rel(s.Exit, enc);
            var phase = enc.Phases.FindIndex(p => s.Exit <= p.Exit);
            result.Add(new(s.ID, s.Name, s.Comment, enter, exit, phase < 0 ? Math.Max(0, enc.Phases.Count - 1) : phase));
            enter = exit;
        }
        return result;
    }

    private PullMeta BuildMeta(Replay.Encounter enc, int index, IReadOnlyList<StateEntry> timeline)
    {
        var info = BossModuleRegistry.FindByOID(enc.OID);
        var comp = new List<CompMember>();
        for (var i = 0; i < enc.PartyMembers.Count; ++i)
        {
            var (p, cls, level) = enc.PartyMembers[i];
            comp.Add(new(p.InstanceID, p.NameAt(enc.Time.Start).name ?? "", cls.ToString(), cls.GetRole().ToString(), level, i));
        }

        var outcome = DetermineOutcome(enc);
        var wipeStateId = outcome == "wipe" && timeline.Count > 0 ? timeline[^1].Id : (uint?)null;
        return new(
            SchemaVersion, "bmr", replay.Path, index, enc.OID, info?.ModuleType.FullName, enc.Zone,
            replay.GameVersion, ExtractorSha(), enc.Time.Duration, outcome, wipeStateId, enc.CountdownOnPull,
            comp, BuildArena(enc), BuildWaymarks(enc));
    }

    private static string DetermineOutcome(Replay.Encounter enc)
    {
        var bosses = enc.ParticipantsByOID.GetValueOrDefault(enc.OID);
        if (bosses != null && bosses.Any(b => b.DeadHistory.Any(kv => kv.Value && enc.Time.Contains(kv.Key))))
        {
            return "kill";
        }

        return enc.PartyMembers.Count > 0 && enc.PartyMembers.All(m => m.p.DeadAt(enc.Time.End)) ? "wipe" : "unknown";
    }

    private static ArenaInfo? BuildArena(Replay.Encounter enc)
    {
        BossModule? module = null;
        try
        {
            module = BossModuleRegistry.CreateModuleForTimeline(enc.OID);
            if (module == null)
            {
                return null;
            }

            float? halfW = null, halfH = null;
            if (module.Bounds is ABRect rect)
            {
                halfW = rect.HalfWidth;
                halfH = rect.HalfHeight;
            }
            return new([module.Center.X, module.Center.Z], module.Bounds.GetType().Name, module.Bounds.Radius, halfW, halfH);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"arena info unavailable for oid {enc.OID:X}: {e.Message}");
            return null;
        }
        finally
        {
            (module as IDisposable)?.Dispose();
        }
    }

    private Dictionary<string, float[]> BuildWaymarks(Replay.Encounter enc)
    {
        var result = new Dictionary<string, float[]>();
        if (replay.Ops.Count == 0)
        {
            return result; // synthetic replay without ops (tests)
        }

        var player = new ReplayPlayer(replay);
        player.AdvanceTo(enc.Time.Start, () => { });
        for (var wm = Waymark.A; wm < Waymark.Count; ++wm)
        {
            if (player.WorldState.Waymarks[wm] is { } pos)
            {
                result[wm.ToString()] = [pos.X, pos.Y, pos.Z];
            }
        }
        return result;
    }

    // implemented in Task 5
    private List<ActorTrack> BuildTracks(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
    private List<CastEntry> BuildCasts(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
    // implemented in Task 6
    private List<DamageEvent> BuildDamageEvents(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
    private List<DeathEntry> BuildDeaths(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
}
```

Note: `BuildArena` runs module code headless; if a specific module's ctor needs game data the catch turns it into a stderr warning and `arena: null` — never a crash. If `ArenaBounds` has no `Radius` member at compile time, check `BossMod/BossModule/ArenaBounds.cs` for the actual field name and use that (it is the circumscribed radius used by all bounds types).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter PullExtractorTests -v minimal`
Expected: 4 passed. (If `Meta_OutcomeIsWipe` fails on `Comp`, check `NameAt` tuple member casing against `Replay.Participant.NameAt`.)

- [ ] **Step 5: Commit**

```bash
git add Tools/ReplayDump/PullExtractor.cs BossMod.Tests/PullExtractorTests.cs
git commit -m "feat: extract pull meta and state timeline from replays"
```

---

### Task 5: Tracks and casts extraction

**Files:**
- Modify: `Tools/ReplayDump/PullExtractor.cs` (replace the two stubs; add `TrackSampleInterval` const)
- Test: `BossMod.Tests/PullExtractorTests.cs` (extend)

**Interfaces:**
- Consumes: `Replay.Participant.PosRotHistory`/`PosRotAt`/`ExistsInWorldAt`; `Replay.Cast` (`ID`, `Time`, `Target`, `Location`); `Replay.EncounterActions(enc)` (`Action.ID.ID`, `.Timestamp`, `.Source`, `.MainTarget`, `.TargetPos`); Task 4's `StateAt`/`Rel`.
- Produces: real `BuildTracks` (4 Hz party+boss tracks) and `BuildCasts` (enemy cast-bar casts + player instant actions as zero-duration entries).

- [ ] **Step 1: Extend the synthetic test**

Add to `BossMod.Tests/PullExtractorTests.cs` (inside the class). Extend `SyntheticEncounter` by adding, just before `replay.Encounters.Add(enc);`:

```csharp
        var bossCast = new Replay.Cast(new(ActionType.Spell, 40001u), 5f, null, new(100f, 0f, 100f), default, false) { Time = new(T0.AddSeconds(15), T0.AddSeconds(20)) };
        boss.Casts.Add(bossCast);

        var fx = new ActionEffects();
        var playerAction = new Replay.Action(new(ActionType.Spell, 7535u), T0.AddSeconds(18), tank, boss, new(100f, 0f, 100f), 0.6f, 1u, 1u, default);
        playerAction.Targets.Add(new(boss, fx));
        replay.Actions.Add(playerAction);

        // player cast-bar cast + its resolution action: must emit ONE entry with real start/resolve
        var tankCast = new Replay.Cast(new(ActionType.Spell, 16552u), 2.5f, boss, new(100f, 0f, 100f), default, false) { Time = new(T0.AddSeconds(30), T0.AddSeconds(32.5)) };
        tank.Casts.Add(tankCast);
        var tankCastResolve = new Replay.Action(new(ActionType.Spell, 16552u), T0.AddSeconds(32.6), tank, boss, new(100f, 0f, 100f), 0.6f, 3u, 3u, default);
        tankCastResolve.Targets.Add(new(boss, fx));
        replay.Actions.Add(tankCastResolve);
```

Then add the tests:

```csharp
    [Fact]
    public void Tracks_SamplePartyAndBossWithStateTags()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal(2, pull.Tracks.Count);
        var tank = pull.Tracks.Single(t => t.Player);
        Assert.True(tank.Samples.Count > 300); // 100s at 4 Hz
        Assert.Equal(0x10u, tank.Samples[0].StateId);
        Assert.Equal([100f, 0f, 95f], tank.Samples[0].Pos);
        Assert.Equal(0x20u, tank.Samples.First(s => s.T >= 10f).StateId);
    }

    [Fact]
    public void Casts_EnemyCastBarPlayerCastBarAndInstantAction()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        var enemy = pull.Casts.Single(c => !c.Player);
        Assert.Equal(40001u, enemy.Aid);
        Assert.Equal(15f, enemy.Start, 0.01f);
        Assert.Equal(20f, enemy.Resolve, 0.01f);
        Assert.Equal(0x20u, enemy.StateId);
        Assert.NotNull(enemy.TargetLoc);

        var instant = pull.Casts.Single(c => c.Player && c.Aid == 7535u);
        Assert.Equal(instant.Start, instant.Resolve);
        Assert.Equal(0x4000_0001ul, instant.TargetId);

        // cast-bar cast keeps real timings; its resolution action must NOT emit a duplicate
        var hardcast = Assert.Single(pull.Casts.Where(c => c.Player && c.Aid == 16552u));
        Assert.Equal(30f, hardcast.Start, 0.01f);
        Assert.Equal(32.5f, hardcast.Resolve, 0.01f);
    }
```

- [ ] **Step 2: Run tests to verify the new ones fail**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter PullExtractorTests -v minimal`
Expected: the two new tests FAIL (stubs return empty lists); the four old ones still pass.

- [ ] **Step 3: Implement BuildTracks and BuildCasts**

In `Tools/ReplayDump/PullExtractor.cs`, add `private const float TrackSampleInterval = 0.25f;` next to `SchemaVersion`, then replace the two stubs:

```csharp
    private List<ActorTrack> BuildTracks(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var result = new List<ActorTrack>();
        var end = Rel(enc.Time.End, enc);
        foreach (var (p, oid, isPlayer) in TrackedParticipants(enc))
        {
            var samples = new List<TrackSample>();
            for (var t = 0f; t <= end; t += TrackSampleInterval)
            {
                var ts = enc.Time.Start.AddSeconds(t);
                if (!p.ExistsInWorldAt(ts))
                {
                    continue;
                }

                var pr = p.PosRotAt(ts);
                samples.Add(new(t, StateAt(timeline, t), [pr.X, pr.Y, pr.Z], pr.W));
            }

            if (samples.Count > 0)
            {
                result.Add(new(p.InstanceID, oid, isPlayer, samples));
            }
        }
        return result;
    }

    private static IEnumerable<(Replay.Participant p, uint oid, bool player)> TrackedParticipants(Replay.Encounter enc)
    {
        foreach (var (p, _, _) in enc.PartyMembers)
        {
            yield return (p, p.OID, true);
        }

        foreach (var b in enc.ParticipantsByOID.GetValueOrDefault(enc.OID) ?? [])
        {
            yield return (b, enc.OID, false);
        }
    }

    private List<CastEntry> BuildCasts(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var result = new List<CastEntry>();
        var partySet = enc.PartyMembers.Select(m => m.p).ToHashSet();

        // cast-bar casts (enemy AND player): where mechanics get aimed / real hardcast timings;
        // party members are unioned in explicitly — they are not reliably in ParticipantsByOID
        var castSources = enc.ParticipantsByOID.Values.SelectMany(v => v).Concat(partySet).Distinct();
        foreach (var p in castSources)
        {
            foreach (var c in p.Casts)
            {
                if (!enc.Time.Contains(c.Time.Start))
                {
                    continue;
                }

                var start = Rel(c.Time.Start, enc);
                var resolve = Rel(c.Time.End, enc);
                var pr0 = p.PosRotAt(c.Time.Start);
                var pr1 = p.PosRotAt(c.Time.End);
                result.Add(new(c.ID.ID, p.InstanceID, partySet.Contains(p), start, resolve, StateAt(timeline, start),
                    [pr0.X, pr0.Y, pr0.Z], pr0.W, [pr1.X, pr1.Y, pr1.Z], pr1.W,
                    c.Target?.InstanceID, c.Target == null ? [c.Location.X, c.Location.Y, c.Location.Z] : null));
            }
        }

        // instant player actions — CD usage tracking; actions that resolved a cast-bar cast are
        // already covered above (same aid, resolution within 1s of cast end)
        foreach (var a in replay.EncounterActions(enc))
        {
            if (!partySet.Contains(a.Source))
            {
                continue;
            }

            if (a.Source.Casts.Any(c => c.ID == a.ID && Math.Abs((a.Timestamp - c.Time.End).TotalSeconds) < 1))
            {
                continue;
            }

            var t = Rel(a.Timestamp, enc);
            var pr = a.Source.PosRotAt(a.Timestamp);
            result.Add(new(a.ID.ID, a.Source.InstanceID, true, t, t, StateAt(timeline, t),
                [pr.X, pr.Y, pr.Z], pr.W, [pr.X, pr.Y, pr.Z], pr.W,
                a.MainTarget?.InstanceID, a.MainTarget == null ? [a.TargetPos.X, a.TargetPos.Y, a.TargetPos.Z] : null));
        }

        result.Sort((x, y) => x.Start.CompareTo(y.Start));
        return result;
    }
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter PullExtractorTests -v minimal`
Expected: 6 passed.

- [ ] **Step 5: Commit**

```bash
git add Tools/ReplayDump/PullExtractor.cs BossMod.Tests/PullExtractorTests.cs
git commit -m "feat: extract position tracks and cast entries from replays"
```

---

### Task 6: Damage events and deaths extraction

**Files:**
- Modify: `Tools/ReplayDump/PullExtractor.cs` (replace the remaining two stubs)
- Test: `BossMod.Tests/PullExtractorTests.cs` (extend)

**Interfaces:**
- Consumes: `ReplayUtils.ActionDamage(Replay.ActionTarget)` (`BossMod/Replay/ReplayUtils.cs` — the canonical damage sum: damage/blocked/parried types, excludes `AtSource` effects, uses `ValidEffects()`); `ActionEffects` ulong indexer (test packing only); `Replay.EncounterStatuses(enc)`; `Participant.HPMPAt` (`ActorHPMP.CurHP/MaxHP/Shield`), `.DeadHistory`.
- Produces: real `BuildDamageEvents` (enemy→party only) and `BuildDeaths`; test helper `PackDamageEffect(int)`.

ActionEffect bit layout (LayoutKind.Sequential, Pack=1, little-endian ulong): byte 0 = `Type`, bytes 1–5 = `Param0..Param4`, bytes 6–7 = `Value` (ushort). `DamageHealValue` = `Value + (Param4 & 0x40 ? Param3 * 0x10000 : 0)`, so amounts above 65535 need the high byte in `Param3` (bit shift 32) plus the `0x40` flag in `Param4` (bit shift 40).

- [ ] **Step 1: Extend the synthetic test**

In `SyntheticEncounter`, add just before `replay.Encounters.Add(enc);` (after the Task 5 additions):

```csharp
        var dmgFx = new ActionEffects();
        dmgFx[0] = PackDamageEffect(85000);
        var bossHit = new Replay.Action(new(ActionType.Spell, 40001u), T0.AddSeconds(20), boss, tank, new(100f, 0f, 95f), 0f, 2u, 2u, default);
        bossHit.Targets.Add(new(tank, dmgFx));
        replay.Actions.Add(bossHit);

        replay.Statuses.Add(new(1193u, 0, tank, tank, 15f, 0) { Time = new(T0.AddSeconds(14), T0.AddSeconds(29)) }); // reprisal-style mit active at the hit
        replay.Statuses.Add(new(2707u, 1, tank, tank, 5f, 0) { Time = new(T0.AddSeconds(30), T0.AddSeconds(35)) }); // not active at the hit
        tank.HPMPHistory[T0] = new(143000u, 168000u, 12000u, 10000u, 10000u);
```

Add the helper and tests to the class:

```csharp
    // amounts > 0xFFFF need the high byte (Param3, shift 32) and the 0x40 flag (Param4, shift 40)
    private static ulong PackDamageEffect(int amount) =>
        (ulong)ActionEffectType.Damage
        | ((ulong)((amount >> 16) & 0xFF) << 32)
        | (amount > 0xFFFF ? (ulong)0x40 << 40 : 0)
        | ((ulong)(amount & 0xFFFF) << 48);

    [Fact]
    public void DamageEvents_CaptureTakenAbsorbedHpStatusesAndPositions()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        var ev = Assert.Single(pull.DamageEvents);
        Assert.Equal(20f, ev.T, 0.01f);
        Assert.Equal(0x20u, ev.StateId);
        Assert.Equal(40001u, ev.Aid);

        var tgt = Assert.Single(ev.Targets);
        Assert.Equal(85000, tgt.Taken); // > 0xFFFF: exercises the high-damage encoding
        Assert.Equal(12000, tgt.Absorbed); // min(taken, shield before the hit)
        Assert.Equal(143000u, tgt.CurHp);
        Assert.Equal(12000u, tgt.Shield);
        Assert.Equal([100f, 0f, 95f], tgt.Pos);
        Assert.Equal(1193u, Assert.Single(tgt.Statuses).Id); // only the status active at snapshot
    }

    [Fact]
    public void DamageEvents_ExcludePlayerSourcedDamage()
    {
        var (replay, enc) = SyntheticEncounter();
        var boss = enc.ParticipantsByOID[0x4640u][0];
        var fx = new ActionEffects();
        fx[0] = PackDamageEffect(50000);
        var playerHit = new Replay.Action(new(ActionType.Spell, 7536u), T0.AddSeconds(22), enc.PartyMembers[0].p, boss, new(100f, 0f, 100f), 0.6f, 4u, 4u, default);
        playerHit.Targets.Add(new(boss, fx));
        replay.Actions.Add(playerHit);

        var pull = new PullExtractor(replay).Extract(0);
        Assert.Single(pull.DamageEvents); // still only the boss raidwide — party GCDs are not mitigation data
    }

    [Fact]
    public void Deaths_CarryPositionStateAndKillingBlow()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        var death = Assert.Single(pull.Deaths);
        Assert.Equal(0x1000_0001ul, death.Id);
        Assert.Equal(50f, death.T, 0.01f);
        Assert.Equal(0u, death.StateId); // t=50 is past the last state's exit (40s) — unanchored tail
        Assert.Null(death.KillingAid); // only damage was at t=20, outside the 10s killing-blow window
    }

    [Fact]
    public void Deaths_KillingBlowFoundWithinWindow()
    {
        var (replay, enc) = SyntheticEncounter();
        var tank = enc.PartyMembers[0].p;
        tank.DeadHistory.Clear();
        tank.DeadHistory[T0.AddSeconds(25)] = true;
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal(40001u, Assert.Single(pull.Deaths).KillingAid);
    }
```

- [ ] **Step 2: Run tests to verify the new ones fail**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter PullExtractorTests -v minimal`
Expected: 4 new tests FAIL (stubs return empty); 6 older tests pass.

- [ ] **Step 3: Implement BuildDamageEvents and BuildDeaths**

Replace the remaining stubs in `Tools/ReplayDump/PullExtractor.cs`:

```csharp
    // enemy→party damage only: this feeds the mitigation profile. Player damage dealt lives in
    // casts (CD tracking) and meta.duration (kill-time estimation) — including it here would
    // drown raidwides in GCD noise.
    private List<DamageEvent> BuildDamageEvents(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var partySet = enc.PartyMembers.Select(m => m.p).ToHashSet();
        var statusesByTarget = new Dictionary<Replay.Participant, List<Replay.Status>>();
        foreach (var s in replay.EncounterStatuses(enc))
        {
            if (!statusesByTarget.TryGetValue(s.Target, out var list))
            {
                statusesByTarget[s.Target] = list = [];
            }
            list.Add(s);
        }

        var result = new List<DamageEvent>();
        foreach (var a in replay.EncounterActions(enc))
        {
            if (partySet.Contains(a.Source))
            {
                continue;
            }

            var targets = new List<DamageTarget>();
            foreach (var tgt in a.Targets)
            {
                if (!partySet.Contains(tgt.Target))
                {
                    continue;
                }

                var taken = ReplayUtils.ActionDamage(tgt);
                if (taken == 0)
                {
                    continue;
                }

                var pr = tgt.Target.PosRotAt(a.Timestamp);
                var hp = tgt.Target.HPMPAt(a.Timestamp);
                var statuses = new List<StatusRef>();
                foreach (var s in statusesByTarget.GetValueOrDefault(tgt.Target) ?? [])
                {
                    if (s.Time.Contains(a.Timestamp))
                    {
                        statuses.Add(new(s.ID, s.Source?.InstanceID ?? 0, s.StartingExtra));
                    }
                }

                targets.Add(new(tgt.Target.InstanceID, [pr.X, pr.Y, pr.Z], pr.W, taken, Math.Min(taken, (int)hp.Shield), hp.CurHP, hp.MaxHP, hp.Shield, statuses));
            }

            if (targets.Count == 0)
            {
                continue;
            }

            var t = Rel(a.Timestamp, enc);
            var spr = a.Source.PosRotAt(a.Timestamp);
            result.Add(new(t, StateAt(timeline, t), a.ID.ID, a.Source.InstanceID, [spr.X, spr.Y, spr.Z], spr.W, targets));
        }
        return result;
    }

    private List<DeathEntry> BuildDeaths(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var result = new List<DeathEntry>();
        foreach (var (p, _, _) in enc.PartyMembers)
        {
            foreach (var kv in p.DeadHistory)
            {
                if (!kv.Value || !enc.Time.Contains(kv.Key))
                {
                    continue;
                }

                var t = Rel(kv.Key, enc);
                var pr = p.PosRotAt(kv.Key);
                result.Add(new(p.InstanceID, t, StateAt(timeline, t), [pr.X, pr.Y, pr.Z], FindKillingBlow(enc, p, kv.Key)));
            }
        }
        result.Sort((x, y) => x.T.CompareTo(y.T));
        return result;
    }

    private uint? FindKillingBlow(Replay.Encounter enc, Replay.Participant victim, DateTime death)
    {
        uint? result = null;
        foreach (var a in replay.EncounterActions(enc))
        {
            if (a.Timestamp > death)
            {
                break;
            }

            if ((death - a.Timestamp).TotalSeconds <= 10 && a.Targets.Any(t => t.Target == victim && ReplayUtils.ActionDamage(t) > 0))
            {
                result = a.ID.ID;
            }
        }
        return result;
    }
```

- [ ] **Step 4: Run tests to verify all pass**

Run: `dotnet test BossMod.Tests/BossMod.Tests.csproj --filter "PullExtractorTests|PullDataTests|HeadlessLuminaTests" -v minimal`
Expected: 13 passed.

- [ ] **Step 5: Commit**

```bash
git add Tools/ReplayDump/PullExtractor.cs BossMod.Tests/PullExtractorTests.cs
git commit -m "feat: extract damage events and deaths with status snapshots"
```

---

### Task 7: `extract` subcommand with batch mode + golden invariant test

**Files:**
- Modify: `Tools/ReplayDump/Program.cs`
- Create: `Tools/ReplayDump/README.md`
- Test: `BossMod.Tests/ReplayDumpGoldenTests.cs` (create; env-guarded like the existing golden tests)

**Interfaces:**
- Consumes: everything from Tasks 2–6.
- Produces: CLI `ReplayDump extract <replay.log|dir> -o <outdir>` writing `{logStem}-{pathHash8}.e{encounterIndex}.{ModuleTypeName}.json` per module-matched encounter (`pathHash8` = first 8 hex chars of SHA-256 of the full log path, so identically-named logs in different directories never collide); per-encounter failure isolation (stderr `FAIL ...` lines, processing continues); stdout `OK <filename> ...` per written pull (Task 10's ingester parses these lines — never globs) and a final `extracted N pulls, M failures` summary; exit 0 only when `failures == 0`, else 1. Task 10's Python ingester shells out to exactly this.

- [ ] **Step 1: Write the env-guarded golden invariant test**

Create `BossMod.Tests/ReplayDumpGoldenTests.cs` (skips silently when `BMR_REPLAY_DIR` is unset — the established convention for game-data-dependent tests):

```csharp
using System;
using System.IO;
using System.Linq;
using ReplayDump;
using Xunit;

namespace BossMod.Tests;

public class ReplayDumpGoldenTests
{
    [Fact]
    public void ExtractRealReplay_SatisfiesInvariants()
    {
        var dir = Environment.GetEnvironmentVariable("BMR_REPLAY_DIR");
        if (dir == null)
        {
            return; // requires real replays
        }

        HeadlessEnv.Initialize();
        var extracted = 0;
        foreach (var log in Directory.EnumerateFiles(dir, "*.log", SearchOption.AllDirectories).Order())
        {
            var replay = Program.LoadReplay(log);
            var extractor = new PullExtractor(replay);
            for (var i = 0; i < replay.Encounters.Count; ++i)
            {
                if (BossModuleRegistry.FindByOID(replay.Encounters[i].OID) == null)
                {
                    continue;
                }

                var pull = extractor.Extract(i);
                AssertInvariants(pull);
                ++extracted;
            }

            if (extracted > 0)
            {
                return; // one replay with encounters is enough
            }
        }

        Assert.True(extracted > 0, "BMR_REPLAY_DIR is set but no module-matched encounter was extracted — the test proved nothing");
    }

    private static void AssertInvariants(PullData pull)
    {
        Assert.NotEmpty(pull.Meta.ExtractorSha);
        Assert.True(pull.Meta.Duration > 0);
        Assert.NotEmpty(pull.Meta.Comp);

        var prevExit = 0f;
        foreach (var s in pull.Timeline)
        {
            Assert.True(s.Enter <= s.Exit, $"state {s.Id:X} enter>{s.Exit}");
            Assert.True(s.Enter >= prevExit - 0.01f, $"state {s.Id:X} overlaps previous");
            prevExit = s.Exit;
        }

        var stateIds = pull.Timeline.Select(s => s.Id).ToHashSet();
        stateIds.Add(0u);
        Assert.All(pull.DamageEvents, e => Assert.Contains(e.StateId, stateIds));
        Assert.All(pull.Deaths, d => Assert.Contains(d.StateId, stateIds));
        Assert.Contains(pull.Tracks, t => t.Player && t.Samples.Count > 0);

        // serialization round-trip survives
        var back = PullData.FromJson(pull.ToJson());
        Assert.NotNull(back);
        Assert.Equal(pull.DamageEvents.Count, back.DamageEvents.Count);
        Assert.Equal(pull.Tracks.Count, back.Tracks.Count);
    }
}
```

- [ ] **Step 2: Run it (unset first to check the guard, then real)**

```bash
dotnet test BossMod.Tests/BossMod.Tests.csproj --filter ReplayDumpGoldenTests -v minimal
BMR_REPLAY_DIR=<user replay dir> dotnet test BossMod.Tests/BossMod.Tests.csproj --filter ReplayDumpGoldenTests -v minimal
```
Expected: passes both ways (first is a silent skip). If invariants fail on real data, fix the extractor — not the invariant — unless the invariant itself is provably wrong (e.g. legitimate state overlap from phase transitions; loosen with a comment then).

- [ ] **Step 3: Implement `extract` in Program.cs**

Replace the `switch` in `Main` and add the method:

```csharp
        return args[0] switch
        {
            "info" => Info(args[1]),
            "extract" when args.Length == 4 && args[2] == "-o" => Extract(args[1], args[3]),
            _ => Usage(),
        };
```

Update `Usage` to include the new form:

```csharp
    private static int Usage()
    {
        Console.Error.WriteLine("usage: ReplayDump info <replay.log>");
        Console.Error.WriteLine("       ReplayDump extract <replay.log|dir> -o <outdir>");
        return 2;
    }
```

Add:

```csharp
    private static int Extract(string path, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var logs = Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*.log", SearchOption.AllDirectories).Order().ToList()
            : [path];

        int written = 0, failed = 0;
        foreach (var log in logs)
        {
            try
            {
                var replay = LoadReplay(log);
                var extractor = new PullExtractor(replay);
                for (var i = 0; i < replay.Encounters.Count; ++i)
                {
                    var info = BossModuleRegistry.FindByOID(replay.Encounters[i].OID);
                    if (info == null)
                    {
                        continue; // no module — nothing downstream can anchor to
                    }

                    try
                    {
                        var pull = extractor.Extract(i);
                        var name = $"{Path.GetFileNameWithoutExtension(log)}-{PathHash(log)}.e{i}.{info.ModuleType.Name}.json";
                        File.WriteAllText(Path.Combine(outDir, name), pull.ToJson());
                        Console.WriteLine($"OK {name} ({pull.Meta.Outcome}, {pull.Meta.Duration:f0}s, {pull.DamageEvents.Count} dmg events, {pull.Deaths.Count} deaths)");
                        ++written;
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"FAIL {log} encounter {i} ({info.ModuleType.Name}): {e.Message}");
                        ++failed;
                    }
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAIL {log}: {e.Message}");
                ++failed;
            }
        }

        Console.WriteLine($"extracted {written} pulls, {failed} failures");
        return failed == 0 ? 0 : 1; // partial success is still exit 1 — the ingester must know about failed encounters
    }

    // stable disambiguator: identically named logs in different directories must not collide in outDir
    private static string PathHash(string logPath) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(logPath))))[..8];
```

- [ ] **Step 4: Smoke-test extract end-to-end**

```bash
dotnet run --project Tools/ReplayDump -c Release -- extract "$LOG" -o /tmp/pulls
python3 -c "import json,sys,glob; d=json.load(open(glob.glob('/tmp/pulls/*.json')[0])); print(d['meta']['outcome'], len(d['timeline']), len(d['damageEvents']))"
```
Expected: `OK <name>.json (...)` lines; the python one-liner prints outcome/state-count/damage-count without KeyError.

- [ ] **Step 5: Write the README**

Create `Tools/ReplayDump/README.md`:

```markdown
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
- Output naming: `{logStem}-{pathHash8}.e{encounterIndex}.{ModuleTypeName}.json`; encounters
  without a registered module are skipped. Exit 0 only when every module-matched encounter
  extracted cleanly; stdout `OK <filename> ...` lines are the machine-readable output list.
- Contract schema: `Tools/pullplanner/pullplanner/schema/pull.schema.json`. All times are
  seconds relative to pull start; every entity carries the state-machine `stateId` it
  falls into.
```

- [ ] **Step 6: Full C# test pass + commit**

```bash
dotnet test BossMod.Tests/BossMod.Tests.csproj -v minimal
git add Tools/ReplayDump BossMod.Tests/ReplayDumpGoldenTests.cs
git commit -m "feat: add extract subcommand with batch mode and golden test"
```
Expected before commit: all tests green (pre-existing tests included).

---

### Task 8: Python package scaffold + pull.json schema + fixture

**Files:**
- Create: `Tools/pullplanner/pyproject.toml`
- Create: `Tools/pullplanner/.gitignore` (`.venv/`, `__pycache__/`, `*.duckdb`)
- Create: `Tools/pullplanner/pullplanner/__init__.py` (empty), `pullplanner/ingest/__init__.py` (empty), `pullplanner/store/__init__.py` (empty), `pullplanner/emit/__init__.py` (empty)
- Create: `Tools/pullplanner/pullplanner/schema/pull.schema.json`
- Create: `Tools/pullplanner/pullplanner/schema.py`
- Create: `Tools/pullplanner/tests/fixtures/pull_small.json`
- Test: `Tools/pullplanner/tests/test_schema.py`

**Interfaces:**
- Produces: `pullplanner.schema.load_pull(path: Path) -> dict` — parses + validates against the JSON Schema, raises `PullValidationError` (subclass of `ValueError`) with file + reason on failure. Fixture `pull_small.json` used by Tasks 9–11 tests.

- [ ] **Step 1: Scaffold the package**

```bash
cd /Volumes/Data/Git/BossmodReborn/Tools/pullplanner
uv init --bare --name pullplanner
uv add duckdb jsonschema
uv add --dev pytest ruff ty
```

Then edit `pyproject.toml` so it reads (pin the dependency versions to exactly what `uv add` resolved — check `uv tree -d 0`):

```toml
[project]
name = "pullplanner"
version = "0.1.0"
description = "Offline coordination and cooldown plan generation from BMR replays and FFLogs"
requires-python = ">=3.13"
dependencies = [
    "duckdb==<resolved>",
    "jsonschema==<resolved>",
]

[project.scripts]
pullplanner = "pullplanner.cli:main"

[dependency-groups]
dev = ["pytest", "ruff", "ty"]

[build-system]
requires = ["uv_build>=0.7.19,<0.8.0"]
build-backend = "uv_build"

[tool.uv.build-backend]
module-name = "pullplanner"
module-root = ""

[tool.ruff]
line-length = 100
target-version = "py313"

[tool.ruff.lint]
select = ["E", "F", "W", "I", "UP", "B", "SIM", "PTH"]

[tool.pytest.ini_options]
testpaths = ["tests"]
addopts = "-q"
```

Create the four empty `__init__.py` files and the `.gitignore`:

```
.venv/
__pycache__/
*.duckdb
out/
```

- [ ] **Step 2: Write the contract schema**

Create `Tools/pullplanner/pullplanner/schema/pull.schema.json` — this is the single source of truth for the C#↔Python boundary:

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "pull.schema.json",
  "title": "BMR extracted pull",
  "type": "object",
  "required": ["meta", "timeline", "tracks", "casts", "damageEvents", "deaths"],
  "additionalProperties": false,
  "$defs": {
    "vec3": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
    "statusRef": {
      "type": "object",
      "required": ["id", "sourceId", "extra"],
      "properties": {"id": {"type": "integer"}, "sourceId": {"type": "integer"}, "extra": {"type": "integer"}}
    }
  },
  "properties": {
    "meta": {
      "type": "object",
      "required": ["schemaVersion", "source", "replayPath", "encounterIndex", "oid", "zoneId", "gameVersion", "extractorSha", "duration", "outcome", "countdownOnPull", "comp", "waymarks"],
      "properties": {
        "schemaVersion": {"const": "1"},
        "source": {"enum": ["bmr", "fflogs"]},
        "replayPath": {"type": "string"},
        "encounterIndex": {"type": "integer", "minimum": 0},
        "oid": {"type": "integer"},
        "moduleType": {"type": ["string", "null"]},
        "zoneId": {"type": "integer"},
        "gameVersion": {"type": "string"},
        "extractorSha": {"type": "string", "minLength": 1},
        "duration": {"type": "number", "exclusiveMinimum": 0},
        "outcome": {"enum": ["kill", "wipe", "unknown"]},
        "wipeStateId": {"type": ["integer", "null"]},
        "countdownOnPull": {"type": "number"},
        "comp": {
          "type": "array",
          "items": {
            "type": "object",
            "required": ["id", "name", "class", "role", "level", "slot"],
            "properties": {"id": {"type": "integer"}, "name": {"type": "string"}, "class": {"type": "string"}, "role": {"type": "string"}, "level": {"type": "integer"}, "slot": {"type": "integer"}}
          }
        },
        "arena": {
          "type": ["object", "null"],
          "required": ["center", "boundsType", "radius"],
          "properties": {
            "center": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2},
            "boundsType": {"type": "string"},
            "radius": {"type": "number"},
            "halfWidth": {"type": ["number", "null"]},
            "halfHeight": {"type": ["number", "null"]}
          }
        },
        "waymarks": {"type": "object", "additionalProperties": {"$ref": "#/$defs/vec3"}}
      }
    },
    "timeline": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["id", "name", "comment", "enter", "exit", "phase"],
        "properties": {"id": {"type": "integer"}, "name": {"type": "string"}, "comment": {"type": "string"}, "enter": {"type": "number"}, "exit": {"type": "number"}, "phase": {"type": "integer"}}
      }
    },
    "tracks": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["id", "oid", "player", "samples"],
        "properties": {
          "id": {"type": "integer"}, "oid": {"type": "integer"}, "player": {"type": "boolean"},
          "samples": {
            "type": "array",
            "items": {
              "type": "object",
              "required": ["t", "stateId", "pos", "heading"],
              "properties": {"t": {"type": "number"}, "stateId": {"type": "integer"}, "pos": {"$ref": "#/$defs/vec3"}, "heading": {"type": "number"}}
            }
          }
        }
      }
    },
    "casts": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["aid", "sourceId", "player", "start", "resolve", "stateId", "sourcePosStart", "headingStart", "sourcePosResolve", "headingResolve"],
        "properties": {
          "aid": {"type": "integer"}, "sourceId": {"type": "integer"}, "player": {"type": "boolean"},
          "start": {"type": "number"}, "resolve": {"type": "number"}, "stateId": {"type": "integer"},
          "sourcePosStart": {"$ref": "#/$defs/vec3"}, "headingStart": {"type": "number"},
          "sourcePosResolve": {"$ref": "#/$defs/vec3"}, "headingResolve": {"type": "number"},
          "targetId": {"type": ["integer", "null"]}, "targetLoc": {"anyOf": [{"$ref": "#/$defs/vec3"}, {"type": "null"}]}
        }
      }
    },
    "damageEvents": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["t", "stateId", "aid", "sourceId", "sourcePos", "sourceHeading", "targets"],
        "properties": {
          "t": {"type": "number"}, "stateId": {"type": "integer"}, "aid": {"type": "integer"}, "sourceId": {"type": "integer"},
          "sourcePos": {"$ref": "#/$defs/vec3"}, "sourceHeading": {"type": "number"},
          "targets": {
            "type": "array",
            "minItems": 1,
            "items": {
              "type": "object",
              "required": ["id", "pos", "heading", "taken", "absorbed", "curHp", "maxHp", "shield", "statuses"],
              "properties": {
                "id": {"type": "integer"}, "pos": {"$ref": "#/$defs/vec3"}, "heading": {"type": "number"},
                "taken": {"type": "integer", "minimum": 0}, "absorbed": {"type": "integer", "minimum": 0},
                "curHp": {"type": "integer"}, "maxHp": {"type": "integer"}, "shield": {"type": "integer"},
                "statuses": {"type": "array", "items": {"$ref": "#/$defs/statusRef"}}
              }
            }
          }
        }
      }
    },
    "deaths": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["id", "t", "stateId", "pos"],
        "properties": {"id": {"type": "integer"}, "t": {"type": "number"}, "stateId": {"type": "integer"}, "pos": {"$ref": "#/$defs/vec3"}, "killingAid": {"type": ["integer", "null"]}}
      }
    }
  }
}
```

- [ ] **Step 3: Write the fixture**

Create `Tools/pullplanner/tests/fixtures/pull_small.json` — a valid minimal pull (M9S-flavored, 2 states, 1 player, 2 damage events, 1 death):

```json
{
  "meta": {
    "schemaVersion": "1", "source": "bmr", "replayPath": "/replays/synth.log", "encounterIndex": 0,
    "oid": 17984, "moduleType": "BossMod.Modules.Dawntrail.Savage.M09SVampFatale.M09SVampFatale",
    "zoneId": 1234, "gameVersion": "2026.07.01.0000.0000", "extractorSha": "abc1234",
    "duration": 100.0, "outcome": "wipe", "wipeStateId": 32, "countdownOnPull": 15.9,
    "comp": [{"id": 268435457, "name": "Tank One", "class": "WAR", "role": "Tank", "level": 100, "slot": 0}],
    "arena": {"center": [100.0, 100.0], "boundsType": "ArenaBoundsCircle", "radius": 20.0},
    "waymarks": {"A": [100.0, 0.0, 90.0]}
  },
  "timeline": [
    {"id": 16, "name": "Intro", "comment": "", "enter": 0.0, "exit": 10.0, "phase": 0},
    {"id": 32, "name": "VampStomp", "comment": "raidwide", "enter": 10.0, "exit": 40.0, "phase": 0}
  ],
  "tracks": [
    {"id": 268435457, "oid": 0, "player": true, "samples": [
      {"t": 0.0, "stateId": 16, "pos": [100.0, 0.0, 95.0], "heading": 1.57},
      {"t": 20.0, "stateId": 32, "pos": [100.0, 0.0, 96.0], "heading": 1.57}
    ]}
  ],
  "casts": [
    {"aid": 40001, "sourceId": 1073741825, "player": false, "start": 15.0, "resolve": 20.0, "stateId": 32,
     "sourcePosStart": [100.0, 0.0, 100.0], "headingStart": 0.0, "sourcePosResolve": [100.0, 0.0, 100.0], "headingResolve": 0.0,
     "targetId": null, "targetLoc": [100.0, 0.0, 100.0]}
  ],
  "damageEvents": [
    {"t": 20.0, "stateId": 32, "aid": 40001, "sourceId": 1073741825, "sourcePos": [100.0, 0.0, 100.0], "sourceHeading": 0.0,
     "targets": [{"id": 268435457, "pos": [100.0, 0.0, 96.0], "heading": 1.57, "taken": 85000, "absorbed": 12000, "curHp": 143000, "maxHp": 168000, "shield": 12000,
                  "statuses": [{"id": 1193, "sourceId": 268435457, "extra": 0}]}]},
    {"t": 35.0, "stateId": 32, "aid": 40002, "sourceId": 1073741825, "sourcePos": [100.0, 0.0, 100.0], "sourceHeading": 0.0,
     "targets": [{"id": 268435457, "pos": [100.0, 0.0, 96.0], "heading": 1.57, "taken": 60000, "absorbed": 0, "curHp": 58000, "maxHp": 168000, "shield": 0,
                  "statuses": []}]}
  ],
  "deaths": [
    {"id": 268435457, "t": 36.0, "stateId": 32, "pos": [100.0, 0.0, 96.0], "killingAid": 40002}
  ]
}
```

- [ ] **Step 4: Write the failing schema tests**

Create `Tools/pullplanner/tests/test_schema.py`:

```python
import json
from pathlib import Path

import pytest

from pullplanner.schema import PullValidationError, load_pull

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def test_load_pull_valid_fixture():
    pull = load_pull(FIXTURE)
    assert pull["meta"]["outcome"] == "wipe"
    assert len(pull["timeline"]) == 2
    assert pull["damageEvents"][0]["targets"][0]["taken"] == 85000


def test_load_pull_rejects_missing_section(tmp_path):
    broken = json.loads(FIXTURE.read_text())
    del broken["damageEvents"]
    p = tmp_path / "broken.json"
    p.write_text(json.dumps(broken))
    with pytest.raises(PullValidationError, match="damageEvents"):
        load_pull(p)


def test_load_pull_rejects_bad_outcome(tmp_path):
    broken = json.loads(FIXTURE.read_text())
    broken["meta"]["outcome"] = "victory"
    p = tmp_path / "broken.json"
    p.write_text(json.dumps(broken))
    with pytest.raises(PullValidationError, match="outcome"):
        load_pull(p)


def test_load_pull_rejects_invalid_json(tmp_path):
    p = tmp_path / "broken.json"
    p.write_text("{not json")
    with pytest.raises(PullValidationError, match="broken.json"):
        load_pull(p)
```

- [ ] **Step 5: Run tests to verify they fail**

Run: `cd Tools/pullplanner && uv run pytest tests/test_schema.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.schema`.

- [ ] **Step 6: Implement schema.py**

Create `Tools/pullplanner/pullplanner/schema.py`:

```python
"""Load and validate extracted pull.json files against the C# contract schema."""

from __future__ import annotations

import json
from functools import cache
from pathlib import Path

import jsonschema

_SCHEMA_PATH = Path(__file__).parent / "schema" / "pull.schema.json"


class PullValidationError(ValueError):
    """A pull.json file failed schema validation or could not be parsed."""


@cache
def _validator() -> jsonschema.Validator:
    schema = json.loads(_SCHEMA_PATH.read_text())
    cls = jsonschema.validators.validator_for(schema)
    cls.check_schema(schema)
    return cls(schema)


def load_pull(path: Path) -> dict:
    """Parse and validate one extracted pull; raises PullValidationError with context."""
    try:
        pull = json.loads(path.read_text())
    except (OSError, json.JSONDecodeError) as e:
        raise PullValidationError(f"{path.name}: unreadable pull json: {e}") from e

    errors = sorted(_validator().iter_errors(pull), key=lambda e: e.json_path)
    if errors:
        first = errors[0]
        raise PullValidationError(f"{path.name}: {first.json_path}: {first.message} ({len(errors)} total errors)")
    return pull
```

(If `ty check` flags the `jsonschema.Validator` annotation, use the concrete `jsonschema.protocols.Validator` or drop the return annotation on `_validator` — whichever validates clean.)

- [ ] **Step 7: Run tests + linters to verify green**

```bash
cd Tools/pullplanner
uv run pytest tests/test_schema.py
uv run ruff check . && uv run ruff format --check .
uv run ty check
```
Expected: 4 passed; no lint/type errors (fix any before committing).

- [ ] **Step 8: Commit**

```bash
git add Tools/pullplanner
git commit -m "feat: scaffold pullplanner package with pull.json contract schema"
```

---

### Task 9: Pull store (duckdb index)

**Files:**
- Create: `Tools/pullplanner/pullplanner/store/pulls.py`
- Test: `Tools/pullplanner/tests/test_store.py`

**Interfaces:**
- Consumes: `duckdb`; pull dicts from `schema.load_pull`.
- Produces: `pullplanner.store.pulls.PullStore` —
  - `PullStore(db_path: Path)` (creates tables; context manager, `close()`)
  - `pull_key(replay_path: str, module_type: str | None, encounter_index: int) -> str` (module function: `f"{replay_path}|{module_type or '<none>'}|e{encounter_index}"` — one BMR log holds many pulls of the same fight, so the encounter index MUST be part of pull identity or later pulls overwrite earlier ones)
  - `log_needs_processing(path: Path) -> bool` (unseen or mtime changed)
  - `mark_log_processed(path: Path) -> None`
  - `record_ok(key: str, json_path: Path, meta: dict) -> None` (upsert; stores module/outcome/duration/sha)
  - `record_failed(key: str, replay_path: str, error: str) -> None` (upsert)
  - `modules_matching(substring: str) -> list[str]` (distinct exact module names of `ok` pulls containing the substring)
  - `pulls_for_module(module: str) -> list[Path]` (json paths of `ok` pulls with EXACTLY this module type, ordered by ingestion — exact match so distinct fights/phase modules are never silently combined)
  - `counts() -> dict[str, int]` (`{"ok": n, "failed": m}`)

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_store.py`:

```python
import json
from pathlib import Path

from pullplanner.store.pulls import PullStore, pull_key

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def make_store(tmp_path: Path) -> PullStore:
    return PullStore(tmp_path / "pulls.duckdb")


def meta() -> dict:
    return json.loads(FIXTURE.read_text())["meta"]


def test_pull_key_is_encounter_unique():
    assert pull_key("/r/a.log", "Foo.Bar", 0) == "/r/a.log|Foo.Bar|e0"
    assert pull_key("/r/a.log", None, 3) == "/r/a.log|<none>|e3"
    # two pulls of the SAME fight in the same log must not collide
    assert pull_key("/r/a.log", "Foo.Bar", 0) != pull_key("/r/a.log", "Foo.Bar", 1)


def test_record_ok_and_query_by_exact_module(tmp_path):
    with make_store(tmp_path) as store:
        module = meta()["moduleType"]
        store.record_ok(pull_key("/r/a.log", module, 0), FIXTURE, meta())
        assert store.modules_matching("M09S") == [module]
        assert store.pulls_for_module(module) == [FIXTURE]
        assert store.pulls_for_module("M09SVampFatale") == []  # exact match only, not substring
        assert store.counts() == {"ok": 1, "failed": 0}


def test_same_fight_multiple_encounters_both_kept(tmp_path):
    with make_store(tmp_path) as store:
        module = meta()["moduleType"]
        store.record_ok(pull_key("/r/a.log", module, 0), FIXTURE, meta())
        store.record_ok(pull_key("/r/a.log", module, 1), FIXTURE, meta())
        assert store.counts() == {"ok": 2, "failed": 0}


def test_record_ok_is_idempotent(tmp_path):
    with make_store(tmp_path) as store:
        key = pull_key("/r/a.log", meta()["moduleType"], 0)
        store.record_ok(key, FIXTURE, meta())
        store.record_ok(key, FIXTURE, meta())
        assert store.counts() == {"ok": 1, "failed": 0}


def test_record_failed_then_ok_upgrades(tmp_path):
    with make_store(tmp_path) as store:
        key = pull_key("/r/a.log", None, 0)
        store.record_failed(key, "/r/a.log", "parse exploded")
        assert store.counts() == {"ok": 0, "failed": 1}
        store.record_ok(key, FIXTURE, meta())
        assert store.counts() == {"ok": 1, "failed": 0}


def test_log_processing_tracks_mtime(tmp_path):
    log = tmp_path / "a.log"
    log.write_text("x")
    with make_store(tmp_path) as store:
        assert store.log_needs_processing(log)
        store.mark_log_processed(log)
        assert not store.log_needs_processing(log)
        log.write_text("xy")  # mtime/content changed
        import os
        os.utime(log, (log.stat().st_atime, log.stat().st_mtime + 5))
        assert store.log_needs_processing(log)
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd Tools/pullplanner && uv run pytest tests/test_store.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.store.pulls`.

- [ ] **Step 3: Implement the store**

Create `Tools/pullplanner/pullplanner/store/pulls.py`:

```python
"""Duckdb-backed index of extracted pulls; pull payloads stay as pull.json files on disk."""

from __future__ import annotations

from datetime import UTC, datetime
from pathlib import Path
from types import TracebackType

import duckdb

_SCHEMA = """
CREATE TABLE IF NOT EXISTS pulls (
    key TEXT PRIMARY KEY,
    replay_path TEXT NOT NULL,
    module TEXT,
    status TEXT NOT NULL,
    error TEXT,
    json_path TEXT,
    outcome TEXT,
    duration REAL,
    extractor_sha TEXT,
    ingested_at TIMESTAMP NOT NULL
);
CREATE TABLE IF NOT EXISTS logs (
    path TEXT PRIMARY KEY,
    mtime REAL NOT NULL,
    processed_at TIMESTAMP NOT NULL
);
"""


def pull_key(replay_path: str, module_type: str | None, encounter_index: int) -> str:
    """Unique pull identity: path|module|encounterIndex.

    Extends the plugin's LearningBackfill path|EncounterTypeFullName convention with the
    encounter index — one log holds many pulls of the same fight.
    """
    return f"{replay_path}|{module_type or '<none>'}|e{encounter_index}"


class PullStore:
    def __init__(self, db_path: Path) -> None:
        self._con = duckdb.connect(str(db_path))
        self._con.execute(_SCHEMA)

    def __enter__(self) -> PullStore:
        return self

    def __exit__(self, exc_type: type[BaseException] | None, exc: BaseException | None, tb: TracebackType | None) -> None:
        self.close()

    def close(self) -> None:
        self._con.close()

    def log_needs_processing(self, path: Path) -> bool:
        row = self._con.execute("SELECT mtime FROM logs WHERE path = ?", [str(path)]).fetchone()
        return row is None or row[0] != path.stat().st_mtime

    def mark_log_processed(self, path: Path) -> None:
        self._con.execute(
            "INSERT OR REPLACE INTO logs VALUES (?, ?, ?)",
            [str(path), path.stat().st_mtime, datetime.now(UTC)],
        )

    def record_ok(self, key: str, json_path: Path, meta: dict) -> None:
        self._con.execute(
            "INSERT OR REPLACE INTO pulls VALUES (?, ?, ?, 'ok', NULL, ?, ?, ?, ?, ?)",
            [key, meta["replayPath"], meta.get("moduleType"), str(json_path),
             meta["outcome"], meta["duration"], meta["extractorSha"], datetime.now(UTC)],
        )

    def record_failed(self, key: str, replay_path: str, error: str) -> None:
        self._con.execute(
            "INSERT OR REPLACE INTO pulls VALUES (?, ?, NULL, 'failed', ?, NULL, NULL, NULL, NULL, ?)",
            [key, replay_path, error, datetime.now(UTC)],
        )

    def modules_matching(self, substring: str) -> list[str]:
        rows = self._con.execute(
            "SELECT DISTINCT module FROM pulls WHERE status = 'ok' AND module LIKE ? ORDER BY module",
            [f"%{substring}%"],
        ).fetchall()
        return [r[0] for r in rows]

    def pulls_for_module(self, module: str) -> list[Path]:
        rows = self._con.execute(
            "SELECT json_path FROM pulls WHERE status = 'ok' AND module = ? ORDER BY ingested_at, key",
            [module],
        ).fetchall()
        return [Path(r[0]) for r in rows]

    def counts(self) -> dict[str, int]:
        rows = self._con.execute("SELECT status, COUNT(*) FROM pulls GROUP BY status").fetchall()
        result = {"ok": 0, "failed": 0}
        for status, n in rows:
            result[status] = n
        return result
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_store.py`
Expected: 6 passed. (If duckdb rejects `INSERT OR REPLACE`, it is supported in current duckdb; on an error use `INSERT ... ON CONFLICT (key) DO UPDATE SET` equivalents instead.)

- [ ] **Step 5: Lint, typecheck, commit**

```bash
cd Tools/pullplanner && uv run ruff check . && uv run ty check && uv run pytest
git add pullplanner/store/pulls.py tests/test_store.py
git commit -m "feat: add duckdb-backed pull store with idempotent ingestion keys"
```

---

### Task 10: BMR replay-dir ingester

**Files:**
- Create: `Tools/pullplanner/pullplanner/ingest/bmr.py`
- Test: `Tools/pullplanner/tests/test_ingest_bmr.py`

**Interfaces:**
- Consumes: `PullStore`/`pull_key` (Task 9), `schema.load_pull` (Task 8), `subprocess` (default extractor runner only — injected in tests).
- Produces: `pullplanner.ingest.bmr` —
  - `ExtractRun` (frozen dataclass: `outputs: list[Path], failures: int`) — one extractor invocation's result.
  - `IngestResult` (frozen dataclass: `logs_processed: int, pulls_ok: int, pulls_failed: int, skipped_logs: int`)
  - `ingest_replay_dir(replay_dir: Path, out_dir: Path, store: PullStore, run_extractor: Callable[[Path, Path], ExtractRun] | None = None) -> IngestResult` — walks `*.log` recursively (sorted), skips logs whose mtime is unchanged, runs the extractor per log, validates + records every emitted json, records `failed` rows for crashes/invalid outputs/failed encounters, never raises for a single bad log. **Retry semantics (spec: "re-runs skip clean and retry failures"): a log is marked processed ONLY when its run was fully clean — any crash, encounter failure, or validation failure leaves it unmarked so the next run retries it.**
  - `run_replaydump(log: Path, out_dir: Path) -> ExtractRun` — default runner: `dotnet run --project <repo>/Tools/ReplayDump -c Release -- extract <log> -o <out_dir>`. Output files are parsed from stdout `OK <filename>` lines and the failure count from the `extracted N pulls, M failures` summary — never globbed (globbing would pick up stale files from previous runs). Exit codes 0/1 are normal (1 = some encounters failed); anything else raises `RuntimeError`. Command overridable via `REPLAYDUMP_CMD` env (whitespace-split prefix).

- [ ] **Step 1: Write the failing tests**

Create `Tools/pullplanner/tests/test_ingest_bmr.py`:

```python
import json
from pathlib import Path

from pullplanner.ingest.bmr import ExtractRun, IngestResult, ingest_replay_dir
from pullplanner.store.pulls import PullStore

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"
MODULE = json.loads(FIXTURE.read_text())["meta"]["moduleType"]


def fake_extractor_ok(log: Path, out_dir: Path) -> ExtractRun:
    dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
    pull = json.loads(FIXTURE.read_text())
    pull["meta"]["replayPath"] = str(log)
    dst.write_text(json.dumps(pull))
    return ExtractRun(outputs=[dst], failures=0)


def fake_extractor_invalid(log: Path, out_dir: Path) -> ExtractRun:
    dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
    dst.write_text("{}")
    return ExtractRun(outputs=[dst], failures=0)


def setup_dirs(tmp_path: Path, n_logs: int) -> tuple[Path, Path, PullStore]:
    replays = tmp_path / "replays"
    replays.mkdir()
    for i in range(n_logs):
        (replays / f"pull{i}.log").write_text(f"log{i}")
    out = tmp_path / "out"
    out.mkdir()
    return replays, out, PullStore(tmp_path / "pulls.duckdb")


def test_ingest_records_ok_pulls(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 2)
    with store:
        result = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok)
        assert result == IngestResult(logs_processed=2, pulls_ok=2, pulls_failed=0, skipped_logs=0)
        assert len(store.pulls_for_module(MODULE)) == 2


def test_ingest_skips_unchanged_clean_logs_on_rerun(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 2)
    with store:
        ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok)
        again = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok)
        assert again == IngestResult(logs_processed=0, pulls_ok=0, pulls_failed=0, skipped_logs=2)


def test_failed_log_is_retried_on_rerun(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 1)
    with store:
        attempts = []

        def flaky(log: Path, out_dir: Path) -> ExtractRun:
            attempts.append(log.name)
            if len(attempts) == 1:
                raise RuntimeError("dotnet exploded")
            return fake_extractor_ok(log, out_dir)

        first = ingest_replay_dir(replays, out, store, run_extractor=flaky)
        assert first.pulls_failed == 1
        # crash did NOT mark the log processed — the rerun retries and succeeds
        second = ingest_replay_dir(replays, out, store, run_extractor=flaky)
        assert attempts == ["pull0.log", "pull0.log"]
        assert second == IngestResult(logs_processed=1, pulls_ok=1, pulls_failed=0, skipped_logs=0)


def test_ingest_records_invalid_pull_as_failed_and_retries(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 1)
    with store:
        result = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_invalid)
        assert result.pulls_failed == 1
        assert store.counts() == {"ok": 0, "failed": 1}
        # invalid output leaves the log unmarked → retried, not skipped
        again = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_invalid)
        assert again.skipped_logs == 0
        assert again.logs_processed == 1


def test_partial_encounter_failure_keeps_ok_pulls_and_retries(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 1)
    with store:
        def partial(log: Path, out_dir: Path) -> ExtractRun:
            run = fake_extractor_ok(log, out_dir)
            return ExtractRun(outputs=run.outputs, failures=1)  # one encounter extracted, one failed

        result = ingest_replay_dir(replays, out, store, run_extractor=partial)
        assert result == IngestResult(logs_processed=1, pulls_ok=1, pulls_failed=1, skipped_logs=0)
        again = ingest_replay_dir(replays, out, store, run_extractor=partial)
        assert again.skipped_logs == 0  # partial failure → retried


def test_ingest_extractor_crash_is_isolated(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 2)
    with store:
        calls = []

        def flaky(log: Path, out_dir: Path) -> ExtractRun:
            calls.append(log.name)
            if log.name == "pull0.log":
                raise RuntimeError("dotnet exploded")
            return fake_extractor_ok(log, out_dir)

        result = ingest_replay_dir(replays, out, store, run_extractor=flaky)
        assert calls == ["pull0.log", "pull1.log"]  # second log still processed
        assert result.pulls_ok == 1
        assert result.pulls_failed == 1
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd Tools/pullplanner && uv run pytest tests/test_ingest_bmr.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.ingest.bmr`.

- [ ] **Step 3: Implement the ingester**

Create `Tools/pullplanner/pullplanner/ingest/bmr.py`:

```python
"""Walk a BMR replay directory, run ReplayDump extract, and index the results."""

from __future__ import annotations

import os
import subprocess
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

from pullplanner.schema import PullValidationError, load_pull
from pullplanner.store.pulls import PullStore, pull_key

_REPO_ROOT = Path(__file__).parents[4]


@dataclass(frozen=True)
class ExtractRun:
    outputs: list[Path]
    failures: int


@dataclass(frozen=True)
class IngestResult:
    logs_processed: int = 0
    pulls_ok: int = 0
    pulls_failed: int = 0
    skipped_logs: int = 0


def run_replaydump(log: Path, out_dir: Path) -> ExtractRun:
    """Default extractor runner; override the command with REPLAYDUMP_CMD.

    Outputs are parsed from stdout 'OK <filename>' lines — never globbed, which would
    pick up stale files from previous runs or same-stem logs.
    """
    cmd_prefix = os.environ.get("REPLAYDUMP_CMD", "").split() or [
        "dotnet", "run", "--project", str(_REPO_ROOT / "Tools" / "ReplayDump"), "-c", "Release", "--",
    ]
    proc = subprocess.run(
        [*cmd_prefix, "extract", str(log), "-o", str(out_dir)],
        capture_output=True, text=True, timeout=600, check=False,
    )
    if proc.returncode not in (0, 1):
        raise RuntimeError(f"ReplayDump crashed for {log.name} (exit {proc.returncode}): {proc.stderr.strip()[-500:]}")

    outputs = [out_dir / line.split()[1] for line in proc.stdout.splitlines() if line.startswith("OK ")]
    failures = 0
    for line in proc.stdout.splitlines():
        if line.startswith("extracted "):
            failures = int(line.split()[-2])
    if proc.returncode == 1 and not outputs and failures == 0:
        raise RuntimeError(f"ReplayDump failed for {log.name} with unparseable output: {proc.stderr.strip()[-500:]}")
    return ExtractRun(outputs=outputs, failures=failures)


def ingest_replay_dir(
    replay_dir: Path,
    out_dir: Path,
    store: PullStore,
    run_extractor: Callable[[Path, Path], ExtractRun] | None = None,
) -> IngestResult:
    """Extract and index every new/changed .log under replay_dir; one bad log never stops the batch.

    A log is marked processed only when its run was fully clean — crashes, failed encounters,
    and invalid outputs leave it unmarked so the next run retries it (spec: retry failures).
    """
    extract = run_extractor or run_replaydump
    logs_processed = pulls_ok = pulls_failed = skipped = 0

    for log in sorted(replay_dir.rglob("*.log")):
        if not store.log_needs_processing(log):
            skipped += 1
            continue

        logs_processed += 1
        try:
            run = extract(log, out_dir)
        except (RuntimeError, subprocess.TimeoutExpired) as e:
            store.record_failed(pull_key(str(log), None, -1), str(log), str(e))
            pulls_failed += 1
            continue  # not marked processed → retried next run

        clean = run.failures == 0
        for json_path in run.outputs:
            try:
                pull = load_pull(json_path)
            except PullValidationError as e:
                store.record_failed(pull_key(str(log), f"<invalid:{json_path.name}>", -1), str(log), str(e))
                pulls_failed += 1
                clean = False
                continue

            m = pull["meta"]
            store.record_ok(pull_key(m["replayPath"], m.get("moduleType"), m["encounterIndex"]), json_path, m)
            pulls_ok += 1

        pulls_failed += run.failures
        if clean:
            store.mark_log_processed(log)

    return IngestResult(logs_processed, pulls_ok, pulls_failed, skipped)
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_ingest_bmr.py`
Expected: 6 passed.

- [ ] **Step 5: Lint, typecheck, commit**

```bash
cd Tools/pullplanner && uv run ruff check . && uv run ty check && uv run pytest
git add pullplanner/ingest/bmr.py tests/test_ingest_bmr.py
git commit -m "feat: add BMR replay-dir ingester with per-log failure isolation"
```

---

### Task 11: Damage/timeline report + CLI

**Files:**
- Create: `Tools/pullplanner/pullplanner/emit/report.py`
- Create: `Tools/pullplanner/pullplanner/cli.py`
- Test: `Tools/pullplanner/tests/test_report.py`, `Tools/pullplanner/tests/test_cli.py`

**Interfaces:**
- Consumes: pull dicts (Task 8), `PullStore` (Task 9), `ingest_replay_dir` (Task 10).
- Produces:
  - `pullplanner.emit.report.damage_report(pulls: list[dict]) -> str` — markdown; pure function, does not mutate inputs; warns when pulls span multiple extractor SHAs (spec's version-drift requirement).
  - `pullplanner.cli.main(argv: list[str] | None = None) -> int` — subcommands:
    - `pullplanner ingest --replay-dir DIR --data-dir DIR`
    - `pullplanner report --data-dir DIR --module SUBSTRING` — the substring is resolved to exactly one module type via `modules_matching`; zero or multiple matches exit 1 with a clear message (never silently merges distinct fights).
    - data-dir layout: `{data_dir}/pulls.duckdb` + `{data_dir}/pulls/*.json`.

- [ ] **Step 1: Write the failing report test**

Create `Tools/pullplanner/tests/test_report.py`:

```python
import json
from pathlib import Path

from pullplanner.emit.report import damage_report

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def load_fixture() -> dict:
    return json.loads(FIXTURE.read_text())


def test_report_lists_states_in_order_with_damage():
    report = damage_report([load_fixture(), load_fixture()])
    assert "# Damage report" in report
    assert "M09SVampFatale" in report
    assert "2 pulls" in report

    intro = report.index("Intro")
    stomp = report.index("VampStomp")
    assert intro < stomp  # timeline order preserved

    assert "40001" in report  # damaging aid appears
    assert "85,000" in report  # median per-target damage formatted
    assert "deaths: 2" in report  # 1 death per pull x 2 pulls, VampStomp state


def test_report_flags_events_absent_from_some_pulls():
    short = load_fixture()
    short["timeline"] = short["timeline"][:1]
    short["damageEvents"] = []
    short["deaths"] = []
    report = damage_report([load_fixture(), short])
    assert "1/2" in report  # VampStomp only reached in one pull


def test_report_does_not_mutate_input():
    pull = load_fixture()
    snapshot = json.dumps(pull, sort_keys=True)
    damage_report([pull])
    assert json.dumps(pull, sort_keys=True) == snapshot


def test_report_warns_on_mixed_extractor_versions():
    a = load_fixture()
    b = load_fixture()
    b["meta"] = {**b["meta"], "extractorSha": "def5678"}
    report = damage_report([a, b])
    assert "extractor versions" in report  # spec: warn when pulls span module versions


def test_report_single_version_has_no_warning():
    assert "extractor versions" not in damage_report([load_fixture()])


def test_report_empty_pull_list():
    assert "no pulls" in damage_report([])
```

- [ ] **Step 2: Run to verify failure**

Run: `cd Tools/pullplanner && uv run pytest tests/test_report.py`
Expected: FAIL — `ModuleNotFoundError: pullplanner.emit.report`.

- [ ] **Step 3: Implement the report**

Create `Tools/pullplanner/pullplanner/emit/report.py`:

```python
"""Plain damage/timeline report: what hits when, how hard, who died where."""

from __future__ import annotations

from statistics import median


def damage_report(pulls: list[dict]) -> str:
    if not pulls:
        return "# Damage report\n\nno pulls.\n"

    module = pulls[0]["meta"].get("moduleType") or "<unknown module>"
    lines = [
        "# Damage report",
        "",
        f"**Module:** {module}  ",
        f"**Pulls:** {len(pulls)} pulls "
        f"({sum(1 for p in pulls if p['meta']['outcome'] == 'kill')} kills, "
        f"{sum(1 for p in pulls if p['meta']['outcome'] == 'wipe')} wipes)",
    ]

    shas = sorted({p["meta"]["extractorSha"] for p in pulls})
    if len(shas) > 1:
        lines += ["", f"> WARNING: pulls span {len(shas)} extractor versions ({', '.join(shas)}) — timings and state IDs may not be comparable"]

    lines += [
        "",
        "| state | reached | median enter | damaging aid | hits/pull | median/target | max/target | deaths |",
        "|---|---|---|---|---|---|---|---|",
    ]

    reference = max(pulls, key=lambda p: len(p["timeline"]))
    for state in reference["timeline"]:
        sid = state["id"]
        reached = [p for p in pulls if any(s["id"] == sid for s in p["timeline"])]
        enters = [next(s["enter"] for s in p["timeline"] if s["id"] == sid) for p in reached]
        deaths = sum(1 for p in reached for d in p["deaths"] if d["stateId"] == sid)

        by_aid: dict[int, list[int]] = {}
        hits_by_aid: dict[int, int] = {}
        for p in reached:
            for ev in p["damageEvents"]:
                if ev["stateId"] != sid:
                    continue
                hits_by_aid[ev["aid"]] = hits_by_aid.get(ev["aid"], 0) + 1
                for tgt in ev["targets"]:
                    by_aid.setdefault(ev["aid"], []).append(tgt["taken"])

        label = f"`{sid:X}` {state['name'] or state['comment']}"
        prefix = f"| {label} | {len(reached)}/{len(pulls)} | {median(enters):.1f}s |"
        if not by_aid:
            lines.append(f"{prefix} — | — | — | — | deaths: {deaths} |")
        else:
            for aid, takens in sorted(by_aid.items()):
                lines.append(
                    f"{prefix} {aid} | {hits_by_aid[aid] / len(reached):.1f} "
                    f"| {median(takens):,.0f} | {max(takens):,} | deaths: {deaths} |"
                )
                prefix = "| | | |"

    lines.append("")
    return "\n".join(lines)
```

- [ ] **Step 4: Run report tests to verify they pass**

Run: `cd Tools/pullplanner && uv run pytest tests/test_report.py`
Expected: 6 passed. (Adjust assertions only if the produced markdown is genuinely better structured than the assertion assumed — e.g. exact separator counts — never to hide wrong numbers.)

- [ ] **Step 5: Write the failing CLI test**

Create `Tools/pullplanner/tests/test_cli.py`:

```python
import json
from pathlib import Path

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def test_ingest_then_report_roundtrip(tmp_path, capsys, monkeypatch):
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(FIXTURE.read_text())
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)

    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    out = capsys.readouterr().out
    assert "1 ok" in out

    assert main(["report", "--data-dir", str(data), "--module", "M09S"]) == 0
    out = capsys.readouterr().out
    assert "# Damage report" in out
    assert "VampStomp" in out


def test_report_ambiguous_module_fails_cleanly(tmp_path, capsys, monkeypatch):
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        outputs = []
        for i, suffix in enumerate(["M09SVampFatale", "M09SVampFataleP2"]):
            pull = json.loads(FIXTURE.read_text())
            pull["meta"]["moduleType"] = f"BossMod.Modules.{suffix}"
            pull["meta"]["encounterIndex"] = i
            dst = out_dir / f"{log.stem}-00000000.e{i}.{suffix}.json"
            dst.write_text(json.dumps(pull))
            outputs.append(dst)
        return ExtractRun(outputs=outputs, failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    capsys.readouterr()

    # substring matching two distinct modules must refuse, not silently merge fights
    assert main(["report", "--data-dir", str(data), "--module", "M09S"]) == 1
    assert "ambiguous" in capsys.readouterr().err

    assert main(["report", "--data-dir", str(data), "--module", "M09SVampFataleP2"]) == 0


def test_report_unknown_module_fails_cleanly(tmp_path, capsys):
    data = tmp_path / "data"
    assert main(["report", "--data-dir", str(data), "--module", "Nope"]) == 1
    assert "no pulls" in capsys.readouterr().err
```

- [ ] **Step 6: Run to verify failure, then implement the CLI**

Run: `cd Tools/pullplanner && uv run pytest tests/test_cli.py` → `ModuleNotFoundError`.

Create `Tools/pullplanner/pullplanner/cli.py`:

```python
"""pullplanner CLI: ingest BMR replays, report per-state damage across pulls."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from pullplanner.emit.report import damage_report
from pullplanner.ingest import bmr
from pullplanner.schema import load_pull
from pullplanner.store.pulls import PullStore


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="pullplanner")
    sub = parser.add_subparsers(dest="command", required=True)

    ingest = sub.add_parser("ingest", help="extract + index new replays")
    ingest.add_argument("--replay-dir", type=Path, required=True)
    ingest.add_argument("--data-dir", type=Path, required=True)

    report = sub.add_parser("report", help="per-state damage report for a module")
    report.add_argument("--data-dir", type=Path, required=True)
    report.add_argument("--module", required=True, help="module type name substring, e.g. M09SVampFatale")

    args = parser.parse_args(argv)
    args.data_dir.mkdir(parents=True, exist_ok=True)

    with PullStore(args.data_dir / "pulls.duckdb") as store:
        if args.command == "ingest":
            pulls_dir = args.data_dir / "pulls"
            pulls_dir.mkdir(exist_ok=True)
            result = bmr.ingest_replay_dir(args.replay_dir, pulls_dir, store, run_extractor=bmr.run_replaydump)
            print(
                f"{result.logs_processed} logs processed ({result.skipped_logs} unchanged), "
                f"{result.pulls_ok} ok, {result.pulls_failed} failed"
            )
            return 0

        modules = store.modules_matching(args.module)
        if not modules:
            print(f"no pulls for module '{args.module}' in {args.data_dir}", file=sys.stderr)
            return 1
        if len(modules) > 1:
            print(f"module '{args.module}' is ambiguous, matches: {', '.join(modules)}", file=sys.stderr)
            return 1

        print(damage_report([load_pull(p) for p in store.pulls_for_module(modules[0])]))
        return 0


if __name__ == "__main__":
    sys.exit(main())
```

Note for the monkeypatch in the test: `ingest_replay_dir` must receive the runner via the CLI passing `run_extractor=bmr.run_replaydump` (module attribute lookup at call time is what makes `monkeypatch.setattr` work) — keep that exact call shape.

- [ ] **Step 7: Run all Python tests + linters**

```bash
cd Tools/pullplanner && uv run pytest && uv run ruff check . && uv run ruff format --check . && uv run ty check
```
Expected: all green.

- [ ] **Step 8: Commit**

```bash
git add pullplanner/emit/report.py pullplanner/cli.py tests/test_report.py tests/test_cli.py
git commit -m "feat: add damage report and pullplanner CLI"
```

---

### Task 12: End-to-end run, README, final verification

**Files:**
- Create: `Tools/pullplanner/README.md`
- No code changes expected — fixes only if E2E surfaces bugs.

**Interfaces:** none new; this is the phase gate.

- [ ] **Step 1: End-to-end on real data**

```bash
cd /Volumes/Data/Git/BossmodReborn/Tools/pullplanner
uv run pullplanner ingest --replay-dir "$BMR_REPLAY_DIR" --data-dir out
uv run pullplanner report --data-dir out --module <module name of a fight present in the replays, e.g. M09SVampFatale>
```
Expected: ingest prints non-zero ok count; report renders a state table whose mechanic names/timings look sane against the fight. Spot-check one number: pick a raidwide in the report and confirm its median per-target damage is plausible (compare against an FFLogs log of the same fight if in doubt). If `BMR_REPLAY_DIR` is unset, ask the user; do not skip.

- [ ] **Step 2: Write the pullplanner README**

Create `Tools/pullplanner/README.md`:

```markdown
# pullplanner

Offline plan-generation pipeline (spec: `docs/superpowers/specs/2026-07-19-pullplanner-design.md`).
Phase 1: ingest BMR replays via `Tools/ReplayDump` into a duckdb-indexed pull database and
report per-state damage timelines.

    uv sync
    uv run pullplanner ingest --replay-dir <bmr replay folder> --data-dir out
    uv run pullplanner report --data-dir out --module M09SVampFatale

- `out/pulls.duckdb` — index (idempotent: unchanged logs are skipped on re-run; delete the
  db to force full re-ingestion). `out/pulls/*.json` — extracted pulls.
- Contract: `pullplanner/schema/pull.schema.json`; every pull is validated on load.
- `REPLAYDUMP_CMD` overrides the extractor invocation (default: `dotnet run --project ../ReplayDump -c Release --`).
- Dev: `uv run pytest`, `uv run ruff check .`, `uv run ty check`.

Next phases (not yet implemented): FFLogs ingestion (builds on `Tools/fflogs_positions`),
mitigation CP-SAT solver, movement clustering, `ReplayDump validate`.
```

- [ ] **Step 3: Full verification sweep**

```bash
cd /Volumes/Data/Git/BossmodReborn
dotnet build BossModReborn.sln -c Debug
dotnet test BossMod.Tests/BossMod.Tests.csproj -v minimal
cd Tools/pullplanner && uv run pytest && uv run ruff check . && uv run ty check
```
Expected: everything green, zero new warnings. Fix anything that isn't before committing.

- [ ] **Step 4: Commit**

```bash
git add Tools/pullplanner/README.md
git commit -m "docs: add pullplanner phase-1 README"
```

---

## Self-Review Notes (already applied; revised after external review 2026-07-19)

- Spec coverage for phase 1: extractor (Tasks 2–7), pull DB (Task 9), report (Task 11), malformed-replay isolation + retry-failures semantics (Tasks 7 & 10), encounter-unique pull identity (Task 9), version-drift SHA in meta (Task 4) and report warning (Task 11), waymarks/arena in meta (Task 4), state-anchored everything (Tasks 4–6). FFLogs, solver, movement, `validate` are later phases by design.
- Applied from external review: encounter index in pull keys and path-hash in output names; retry-on-failure ingest semantics with partial-failure signaling via stdout/exit-code contract; `PackDamageEffect` high-damage encoding; damage events restricted to enemy→party via canonical `ReplayUtils.ActionDamage` (excludes `AtSource`); `StateAt` returns 0 past the last state's exit; schema gains role/wipeStateId/absorbed/rect half-dims; report groups by exact module type and warns on mixed extractor SHAs; player cast-bar casts keep real start/resolve with dedup of their resolution actions; golden test fails when the env var is set but nothing was extracted.
- Known deliberate simplifications (documented, not placeholders): killing-blow is "last damaging aid within 10 s"; outcome heuristic is boss-death / all-party-dead; `absorbed` is the min(taken, shield-before) estimate — raw CurHp/MaxHp/Shield are emitted so Python can refine; arena info is the module's default bounds with rect half-dims, full custom-bounds geometry stays C#-side where phase-3 validation runs the module itself; `casts` drops the `ActionType` discriminator (IDs suffice for module-enum matching); no checked-in golden JSON — that requires committing a replay fixture (replays are private local data), deferred until a small shareable replay exists.
- Type consistency: `PullData` record shapes in Tasks 3–7 match the JSON Schema in Task 8 field-for-field (camelCase applied by the serializer); `IngestResult`/`ExtractRun` field order matches positional construction in Task 10 tests.
```
