# Per-Fight Role Overrides & Per-Mechanic Role Remaps Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Party role assignments (MT/OT/H1/H2/M1/M2/R1/R2) become overridable per boss module and remappable per mechanic (state-machine window), with every consumer — boss modules, coordination planner, group assignments, autorotation — acting on the effective role, and multibox alts following the main's authoritative snapshot.

**Architecture:** A pure static resolver `BossMod.Assignments.EffectiveAssignments` layers: global `PartyRolesConfig` → per-module `PartyRolesPerFightConfig` (per-player merge) → the active `CoordinationPlan` role-remap window (a validated `RolePermutation`, ≤1 active, half-open windows). Multibox alts short-circuit to an effective-roles snapshot carried in the existing per-frame state broadcast. Coordination registers a remap-provider delegate with the resolver so Assignments never references Coordination types.

**Tech Stack:** C# (LangVersion preview), .NET `net10.0-windows10.0.26100.0`, Dalamud plugin, ImGui, System.Text.Json, xunit (new test project).

**Spec:** `docs/superpowers/specs/2026-07-17-per-fight-role-assignments-design.md`

**Approved deviations from the spec (rationale inline):**
1. `GroupAssignment`'s module-less overloads are **rewired through `EffectiveAssignments`** instead of removed — 30+ encounter call sites use `Resolve(Raid)`; rewiring gives the identical effective-role outcome with no signature churn. The `(party, PartyRolesConfig)` overload stays for config-editor baseline previews.
2. The permutation editor uses **swap semantics** (picking a new target for a role swaps targets with the role that had it) so the table is a valid permutation at every moment — strictly stronger than the spec's "invalid shown in red" wording, and simpler.

## Global Constraints

- Zero **new** compiler warnings; repo `.editorconfig` governs style.
- Fail fast, fail closed: malformed remap data resolves to identity with a `Service.Log` message; it must never produce duplicate roles at runtime.
- No constructor-time caching of assignment arrays anywhere (cached values cannot see mid-fight remaps).
- Allocation-light per-frame paths: no LINQ in per-frame resolver code; match existing patterns (`Utils.MakeArray`, manual loops).
- Serialization is forward-compatible: plans without a `RoleRemap` section must deserialize unchanged.
- Remap entries have **no condition support** (v1) — keeps `EffectiveAssignments` non-recursive with `CoordinationResolve.EvaluateCondition`.
- Commit after every task (`feat:`/`test:`/`refactor:` prefixes, ≤72-char subject, no attribution footer).
- Build command: `dotnet build BossMod/BossModReborn.csproj -c Debug` (macOS: `DALAMUD_HOME` or the XIV-on-Mac default path per csproj). Test command: `dotnet test BossMod.Tests -v q` (build the main project first — tests reference the built DLL).

---

### Task 1: Test project scaffold + `RolePermutation`

**Files:**
- Create: `BossMod.Tests/BossMod.Tests.csproj`
- Create: `BossMod.Tests/RolePermutationTests.cs`
- Create: `BossMod/Assignments/RolePermutation.cs`

**Interfaces:**
- Consumes: `PartyRolesConfig.Assignment` (existing enum, values MT=0..R2=7, Unassigned=8).
- Produces: `readonly struct RolePermutation` with `Identity`, indexer `this[Assignment]`, `IsIdentity`, `TryCreate(ReadOnlySpan<Assignment>, out RolePermutation)`, `TryCreate(IReadOnlyList<(Assignment From, Assignment To)>, out RolePermutation)`, `const int NumRoles = 8`. Later tasks (2, 4, 5, 6, 11) depend on these exact names.

- [ ] **Step 1: Build the main project (prerequisite for the test reference)**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: `Build succeeded` (output at `BossMod/bin/x64/Debug/BossModReborn.dll` — verify the exact path with `ls BossMod/bin` and adjust the HintPath below if it differs).

- [ ] **Step 2: Create the test project**

Run: `dotnet new xunit -o BossMod.Tests` then replace `BossMod.Tests/BossMod.Tests.csproj` with (keep the xunit `PackageReference` versions the template generated — do not downgrade them by hand):

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <LangVersion>preview</LangVersion>
    <IsPackable>false</IsPackable>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
  <!-- keep the ItemGroup with xunit/test-sdk PackageReferences exactly as `dotnet new xunit` generated it -->
  <ItemGroup>
    <!-- reference the built plugin DLL, not the project: the plugin targets net10.0-windows and
         its DalamudPackager targets must not run inside the test build -->
    <Reference Include="BossModReborn">
      <HintPath>../BossMod/bin/x64/Debug/BossModReborn.dll</HintPath>
    </Reference>
  </ItemGroup>
  <PropertyGroup>
    <DalamudLibPath>$(appdata)\XIVLauncher\addon\Hooks\dev\</DalamudLibPath>
  </PropertyGroup>
  <PropertyGroup Condition="'$([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform($([System.Runtime.InteropServices.OSPlatform]::OSX)))'">
    <DalamudLibPath Condition="'$(DALAMUD_HOME)' != ''">$(DALAMUD_HOME)/</DalamudLibPath>
    <DalamudLibPath Condition="'$(DALAMUD_HOME)' == ''">$(HOME)/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/</DalamudLibPath>
  </PropertyGroup>
  <ItemGroup>
    <!-- copied locally so the test host can resolve transitive type references -->
    <Reference Include="Dalamud"><HintPath>$(DalamudLibPath)Dalamud.dll</HintPath><Private>true</Private></Reference>
    <Reference Include="Dalamud.Bindings.ImGui"><HintPath>$(DalamudLibPath)Dalamud.Bindings.ImGui.dll</HintPath><Private>true</Private></Reference>
  </ItemGroup>
</Project>
```

Delete the template's `UnitTest1.cs`. Do NOT add the test project to `BossModReborn.sln` (keeps the plugin packaging pipeline untouched).

- [ ] **Step 3: Write the failing tests**

`BossMod.Tests/RolePermutationTests.cs`:

```csharp
using BossMod;
using BossMod.Assignments;
using Xunit;

public class RolePermutationTests
{
    private static PartyRolesConfig.Assignment A(int i) => (PartyRolesConfig.Assignment)i;

    [Fact]
    public void DefaultInstanceIsIdentity()
    {
        RolePermutation p = default;
        Assert.True(p.IsIdentity);
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
            Assert.Equal(A(i), p[A(i)]);
    }

    [Fact]
    public void UnassignedPassesThrough()
    {
        Assert.Equal(PartyRolesConfig.Assignment.Unassigned, RolePermutation.Identity[PartyRolesConfig.Assignment.Unassigned]);
    }

    [Fact]
    public void ValidPermutationMapsRoles()
    {
        // swap M1<->M2 (indices 4,5)
        var map = new PartyRolesConfig.Assignment[] { A(0), A(1), A(2), A(3), A(5), A(4), A(6), A(7) };
        Assert.True(RolePermutation.TryCreate(map, out var p));
        Assert.False(p.IsIdentity);
        Assert.Equal(PartyRolesConfig.Assignment.M2, p[PartyRolesConfig.Assignment.M1]);
        Assert.Equal(PartyRolesConfig.Assignment.M1, p[PartyRolesConfig.Assignment.M2]);
        Assert.Equal(PartyRolesConfig.Assignment.MT, p[PartyRolesConfig.Assignment.MT]);
    }

    [Fact]
    public void DuplicateTargetFailsClosed()
    {
        var map = new PartyRolesConfig.Assignment[] { A(0), A(0), A(2), A(3), A(4), A(5), A(6), A(7) };
        Assert.False(RolePermutation.TryCreate(map, out var p));
        Assert.True(p.IsIdentity);
    }

    [Fact]
    public void WrongLengthFailsClosed()
    {
        Assert.False(RolePermutation.TryCreate(new PartyRolesConfig.Assignment[] { A(0), A(1) }, out var p));
        Assert.True(p.IsIdentity);
    }

    [Fact]
    public void OutOfRangeTargetFailsClosed()
    {
        var map = new PartyRolesConfig.Assignment[] { PartyRolesConfig.Assignment.Unassigned, A(1), A(2), A(3), A(4), A(5), A(6), A(7) };
        Assert.False(RolePermutation.TryCreate(map, out var p));
        Assert.True(p.IsIdentity);
    }

    [Fact]
    public void SparsePairsBuildPermutation()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.H1, PartyRolesConfig.Assignment.H2),
            (PartyRolesConfig.Assignment.H2, PartyRolesConfig.Assignment.H1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var p));
        Assert.Equal(PartyRolesConfig.Assignment.H2, p[PartyRolesConfig.Assignment.H1]);
        Assert.Equal(PartyRolesConfig.Assignment.MT, p[PartyRolesConfig.Assignment.MT]);
    }

    [Fact]
    public void SparsePairsCollidingTargetsFailClosed()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.H1, PartyRolesConfig.Assignment.H2),
            // H2 still maps to H2 -> duplicate target H2
        };
        Assert.False(RolePermutation.TryCreate(pairs, out var p));
        Assert.True(p.IsIdentity);
    }
}
```

Note the last test pins the sparse-pairs contract: pairs REPLACE targets for the listed roles and every unlisted role keeps itself, so a "half swap" is invalid — the editor always writes both directions.

- [ ] **Step 4: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests -v q`
Expected: compile FAILURE — `RolePermutation` does not exist. (If instead the test HOST fails to start on macOS, stop and surface it — the test project approach needs rework before continuing.)

- [ ] **Step 5: Implement `RolePermutation`**

`BossMod/Assignments/RolePermutation.cs`:

```csharp
namespace BossMod.Assignments;

// validated role->role permutation over MT..R2 (PartyRolesConfig.Assignment 0..7).
// fail-closed: every factory yields identity when the input is not a valid permutation, so a
// malformed table can never exist at runtime. Immutable: the backing array is allocated by the
// factory and never exposed or mutated afterwards - copying the struct is always safe.
public readonly struct RolePermutation
{
    public const int NumRoles = (int)PartyRolesConfig.Assignment.Unassigned;

    private readonly byte[]? _map; // null = identity (the default instance)

    public static readonly RolePermutation Identity;

    private RolePermutation(byte[] map) => _map = map;

    // Unassigned (and any out-of-range value) passes through untouched
    public PartyRolesConfig.Assignment this[PartyRolesConfig.Assignment role]
        => _map != null && (uint)role < NumRoles ? (PartyRolesConfig.Assignment)_map[(int)role] : role;

    public bool IsIdentity
    {
        get
        {
            if (_map == null)
                return true;
            for (var i = 0; i < NumRoles; ++i)
                if (_map[i] != i)
                    return false;
            return true;
        }
    }

    public static bool TryCreate(ReadOnlySpan<PartyRolesConfig.Assignment> map, out RolePermutation result)
    {
        result = Identity;
        if (map.Length != NumRoles)
            return false;
        var seen = 0;
        var m = new byte[NumRoles];
        for (var i = 0; i < NumRoles; ++i)
        {
            var v = (int)map[i];
            if ((uint)v >= NumRoles || (seen & (1 << v)) != 0)
                return false;
            seen |= 1 << v;
            m[i] = (byte)v;
        }
        result = new(m);
        return true;
    }

    // sparse form: listed roles get the given target, every other role keeps itself;
    // the combined table must still be a permutation (a one-sided "half swap" fails closed)
    public static bool TryCreate(IReadOnlyList<(PartyRolesConfig.Assignment From, PartyRolesConfig.Assignment To)> pairs, out RolePermutation result)
    {
        result = Identity;
        Span<PartyRolesConfig.Assignment> map = stackalloc PartyRolesConfig.Assignment[NumRoles];
        for (var i = 0; i < NumRoles; ++i)
            map[i] = (PartyRolesConfig.Assignment)i;
        var count = pairs.Count;
        for (var i = 0; i < count; ++i)
        {
            var (from, to) = pairs[i];
            if ((uint)from >= NumRoles || (uint)to >= NumRoles)
                return false;
            map[(int)from] = to;
        }
        return TryCreate(map, out result);
    }
}
```

- [ ] **Step 6: Run tests to verify they pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet test BossMod.Tests -v q`
Expected: build succeeds with no new warnings, all 8 tests PASS.

- [ ] **Step 7: Commit**

```bash
git add BossMod.Tests BossMod/Assignments/RolePermutation.cs
git commit -m "feat: RolePermutation value type + BossMod.Tests project"
```

---

### Task 2: `RoleRemapValue` — the plan-entry payload

**Files:**
- Create: `BossMod/Coordination/RoleRemapValue.cs`
- Test: `BossMod.Tests/RoleRemapValueTests.cs`

**Interfaces:**
- Consumes: `RolePermutation` (Task 1), `StrategyValue` (abstract record in `BossMod/Autorotation/Strategy.cs:232` — abstract members `DeserializeFields(JsonElement)` / `SerializeFields(Utf8JsonWriter)`).
- Produces: `sealed record class RoleRemapValue : StrategyValue` with public field `RolePermutation Map`. Tasks 3, 6, 11 depend on this exact type name.

- [ ] **Step 1: Write the failing tests**

`BossMod.Tests/RoleRemapValueTests.cs`:

```csharp
using System.Text;
using System.Text.Json;
using BossMod;
using BossMod.Assignments;
using BossMod.Coordination;
using Xunit;

public class RoleRemapValueTests
{
    private static string Serialize(RoleRemapValue v)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            v.SerializeFields(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static RoleRemapValue Deserialize(string json)
    {
        var v = new RoleRemapValue();
        using var doc = JsonDocument.Parse(json);
        v.DeserializeFields(doc.RootElement);
        return v;
    }

    [Fact]
    public void RoundTripsNonIdentityMap()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.M1, PartyRolesConfig.Assignment.M2),
            (PartyRolesConfig.Assignment.M2, PartyRolesConfig.Assignment.M1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var map));
        var v = new RoleRemapValue { Map = map };

        var round = Deserialize(Serialize(v));
        Assert.Equal(PartyRolesConfig.Assignment.M2, round.Map[PartyRolesConfig.Assignment.M1]);
        Assert.Equal(PartyRolesConfig.Assignment.MT, round.Map[PartyRolesConfig.Assignment.MT]);
    }

    [Fact]
    public void IdentitySerializesToNothing()
    {
        Assert.Equal("{}", Serialize(new RoleRemapValue()));
    }

    [Fact]
    public void MalformedTargetFailsClosedToIdentity()
    {
        var v = Deserialize("""{"Map":{"M1":"NotARole"}}""");
        Assert.True(v.Map.IsIdentity);
    }

    [Fact]
    public void HalfSwapFailsClosedToIdentity()
    {
        // M1->M2 with no reverse mapping is not a permutation
        var v = Deserialize("""{"Map":{"M1":"M2"}}""");
        Assert.True(v.Map.IsIdentity);
    }

    [Fact]
    public void MissingMapPropertyIsIdentity()
    {
        Assert.True(Deserialize("{}").Map.IsIdentity);
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests -v q`
Expected: compile FAILURE — `RoleRemapValue` does not exist.

- [ ] **Step 3: Implement `RoleRemapValue`**

`BossMod/Coordination/RoleRemapValue.cs`:

```csharp
using System.Text.Json;
using BossMod.Assignments;
using BossMod.Autorotation;

namespace BossMod.Coordination;

// payload of one role-remap plan entry: while its (half-open) window is active the party acts
// under Map-permuted roles. No condition support (v1) - conditions evaluate through
// CoordinationResolve, which itself queries effective assignments; keeping remaps unconditional
// keeps that resolution non-recursive.
public sealed record class RoleRemapValue : StrategyValue
{
    public RolePermutation Map;

    public override void DeserializeFields(JsonElement js)
    {
        if (!js.TryGetProperty(nameof(Map), out var jmap))
            return;
        List<(PartyRolesConfig.Assignment From, PartyRolesConfig.Assignment To)> pairs = [];
        var ok = true;
        foreach (var jpair in jmap.EnumerateObject())
        {
            if (Enum.TryParse<PartyRolesConfig.Assignment>(jpair.Name, out var from) && from < PartyRolesConfig.Assignment.Unassigned
                && Enum.TryParse<PartyRolesConfig.Assignment>(jpair.Value.GetString(), out var to) && to < PartyRolesConfig.Assignment.Unassigned)
            {
                pairs.Add((from, to));
            }
            else
            {
                ok = false;
            }
        }
        if (!ok || !RolePermutation.TryCreate(pairs, out Map))
        {
            Map = RolePermutation.Identity;
            Service.Log("[Coordination] invalid role remap table in plan entry - falling back to identity");
        }
    }

    public override void SerializeFields(Utf8JsonWriter writer)
    {
        if (Map.IsIdentity)
            return;
        writer.WriteStartObject(nameof(Map));
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
        {
            var from = (PartyRolesConfig.Assignment)i;
            var to = Map[from];
            if (to != from)
                writer.WriteString(from.ToString(), to.ToString());
        }
        writer.WriteEndObject();
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet test BossMod.Tests -v q`
Expected: all tests PASS (`Service.Log` is a null-safe no-op outside the plugin — `Service.cs:38`).

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/RoleRemapValue.cs BossMod.Tests/RoleRemapValueTests.cs
git commit -m "feat: RoleRemapValue plan-entry payload with fail-closed serde"
```

---

### Task 3: `CoordinationPlan.RoleRemap` lane — storage, clone isolation, converter

**Files:**
- Modify: `BossMod/Coordination/CoordinationPlan.cs` (lane field + `MakeClone` + both converter methods)
- Test: `BossMod.Tests/CoordinationPlanRemapTests.cs`

**Interfaces:**
- Consumes: `RoleRemapValue` (Task 2), `Plan.Entry` (struct in `BossMod/Autorotation/Plan.cs`: ctor takes the value, `StateID`/`TimeSinceActivation`/`WindowLength`/`Disabled` are settable — see the `new(e.Value) { StateID = ... }` pattern in `CoordinationPlannerColumns.cs:229`).
- Produces: `public List<Plan.Entry> RoleRemap` on `CoordinationPlan`; JSON section name `"RoleRemap"`. Tasks 6 and 11 depend on the field name.

- [ ] **Step 1: Write the failing test (clone isolation)**

`BossMod.Tests/CoordinationPlanRemapTests.cs`:

```csharp
using BossMod;
using BossMod.Assignments;
using BossMod.Autorotation;
using BossMod.Coordination;
using Xunit;

public class CoordinationPlanRemapTests
{
    [Fact]
    public void MakeCloneIsolatesRemapEntries()
    {
        var plan = new CoordinationPlan("test", typeof(object));
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.M1, PartyRolesConfig.Assignment.M2),
            (PartyRolesConfig.Assignment.M2, PartyRolesConfig.Assignment.M1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var map));
        plan.RoleRemap.Add(new Plan.Entry(new RoleRemapValue { Map = map }) { StateID = 0x1234, WindowLength = 5f });

        var clone = plan.MakeClone();
        Assert.Single(clone.RoleRemap);
        Assert.NotSame(plan.RoleRemap, clone.RoleRemap);
        Assert.NotSame(plan.RoleRemap[0].Value, clone.RoleRemap[0].Value);

        // editing the clone's value must not leak into the original
        ((RoleRemapValue)clone.RoleRemap[0].Value).Map = RolePermutation.Identity;
        Assert.Equal(PartyRolesConfig.Assignment.M2,
            ((RoleRemapValue)plan.RoleRemap[0].Value).Map[PartyRolesConfig.Assignment.M1]);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test BossMod.Tests -v q`
Expected: compile FAILURE — `CoordinationPlan.RoleRemap` does not exist. (If `new Plan.Entry(...)` or `CoordinationPlan("test", typeof(object))` fails to compile, read `BossMod/Autorotation/Plan.cs` and fix the test's construction syntax — not the production design.)

- [ ] **Step 3: Add the lane to `CoordinationPlan`**

In `BossMod/Coordination/CoordinationPlan.cs` after the `BossLane` field (line 21):

```csharp
    public List<Plan.Entry> RoleRemap = []; // single shared lane: windowed role permutations (half-open windows, at most one active; earliest window start wins)
```

Extend `MakeClone` (values must be deep-copied — the editor mutates `Map` on shared instances otherwise):

```csharp
    public CoordinationPlan MakeClone() => this with
    {
        PhaseDurations = [.. PhaseDurations],
        Movement = [.. Movement.Select(l => new List<Plan.Entry>([.. l]))],
        Constraint = [.. Constraint.Select(l => new List<Plan.Entry>([.. l]))],
        Utility = [.. Utility],
        BossLane = [.. BossLane],
        RoleRemap = [.. RoleRemap.Select(static e => e.Value is RoleRemapValue rv
            ? new Plan.Entry(rv with { }) { StateID = e.StateID, TimeSinceActivation = e.TimeSinceActivation, WindowLength = e.WindowLength, Disabled = e.Disabled }
            : e)]
    };
```

(`rv with { }` copies the record; `RolePermutation` inside is immutable so the shared backing array is safe.)

- [ ] **Step 4: Extend the JSON converter**

In `JsonCoordinationPlanConverter.Read`, after the `"Utility"` block (line 81-82):

```csharp
        if (jdoc.RootElement.TryGetProperty(nameof(CoordinationPlan.RoleRemap), out var jremap))
        {
            foreach (var js in jremap.EnumerateArray())
            {
                var e = new Plan.Entry(new RoleRemapValue());
                ReadEntryFields(ref e, js);
                res.RoleRemap.Add(e);
            }
        }
```

In `Write`, after `WriteLane(writer, "Utility", value.Utility);` (line 111):

```csharp
        WriteRemapLane(writer, value.RoleRemap);
```

and add alongside `WriteLane`:

```csharp
    private static void WriteRemapLane(Utf8JsonWriter writer, List<Plan.Entry> lane)
    {
        if (lane.Count == 0)
            return;
        writer.WriteStartArray(nameof(CoordinationPlan.RoleRemap));
        foreach (var e in lane)
        {
            writer.WriteStartObject();
            WriteEntryFields(writer, e);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
```

(`WriteEntryFields`/`ReadEntryFields` already delegate to `Value.SerializeFields`/`DeserializeFields`, which Task 2 implemented — no `Option` property is written for remap entries.)

- [ ] **Step 5: Run tests, build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet test BossMod.Tests -v q`
Expected: build clean, all tests PASS.

- [ ] **Step 6: Commit**

```bash
git add BossMod/Coordination/CoordinationPlan.cs BossMod.Tests/CoordinationPlanRemapTests.cs
git commit -m "feat: RoleRemap lane on CoordinationPlan with clone isolation and serde"
```

---

### Task 4: `PartyRolesPerFightConfig` + `EffectiveAssignments` resolver

**Files:**
- Create: `BossMod/Config/PartyRolesPerFightConfig.cs`
- Create: `BossMod/Assignments/EffectiveAssignments.cs`
- Test: `BossMod.Tests/EffectiveAssignmentsTests.cs`

**Interfaces:**
- Consumes: `RolePermutation` (Task 1), `PartyRolesConfig`, `PartyState`, `Utils.MakeArray`, `ConfigNode`/`ConfigDisplayAttribute` (supports `Parent`).
- Produces (later tasks depend on these exact signatures):
  - `PartyRolesPerFightConfig.Overrides : Dictionary<string, Dictionary<ulong, PartyRolesConfig.Assignment>>`
  - `PartyRolesPerFightConfig.For(Type? moduleType) : Dictionary<ulong, PartyRolesConfig.Assignment>?`
  - `EffectiveAssignments.RemapProvider : Func<BossModule, RolePermutation>?` (set in Task 5)
  - `EffectiveAssignments.ActiveModuleProvider : Func<BossModule?>?` (set in Task 5)
  - `EffectiveAssignments.SetAltSnapshot(ReadOnlySpan<(ulong ContentId, PartyRolesConfig.Assignment Role)>)` / `ClearAltSnapshot()` (used in Task 9)
  - `EffectiveAssignments.For(ulong contentId, BossModule? module) : Assignment`
  - `EffectiveAssignments.PerSlot / PerSlotPartial / SlotsPerAssignment / SlotsPerAssignmentPartial (PartyState party, BossModule? module)` plus module-less overloads of each that call `ActiveModuleProvider`
  - `EffectiveAssignments.EffectiveRolePerSlot(PartyState party, BossModule? module) : Role[]`
  - pure kernel `EffectiveAssignments.ResolveRole(Assignment baseline, ulong contentId, Dictionary<ulong, Assignment>? ov, RolePermutation remap) : Assignment` (public, unit-tested)

- [ ] **Step 1: Write the failing tests (pure kernel only — `PartyState` needs a world, so the per-slot wrappers are exercised in Task 12's replay walkthrough)**

`BossMod.Tests/EffectiveAssignmentsTests.cs`:

```csharp
using BossMod;
using BossMod.Assignments;
using Xunit;

public class EffectiveAssignmentsTests
{
    private static RolePermutation SwapM1M2()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.M1, PartyRolesConfig.Assignment.M2),
            (PartyRolesConfig.Assignment.M2, PartyRolesConfig.Assignment.M1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var p));
        return p;
    }

    [Fact]
    public void BaselinePassesThroughWithoutLayers()
    {
        Assert.Equal(PartyRolesConfig.Assignment.H1,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.H1, 42, null, RolePermutation.Identity));
    }

    [Fact]
    public void OverrideReplacesBaselineForListedPlayer()
    {
        var ov = new Dictionary<ulong, PartyRolesConfig.Assignment> { [42] = PartyRolesConfig.Assignment.H2 };
        Assert.Equal(PartyRolesConfig.Assignment.H2,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.H1, 42, ov, RolePermutation.Identity));
        // unlisted player inherits baseline
        Assert.Equal(PartyRolesConfig.Assignment.H1,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.H1, 7, ov, RolePermutation.Identity));
    }

    [Fact]
    public void RemapAppliesOnTopOfOverride()
    {
        var ov = new Dictionary<ulong, PartyRolesConfig.Assignment> { [42] = PartyRolesConfig.Assignment.M1 };
        Assert.Equal(PartyRolesConfig.Assignment.M2,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.R1, 42, ov, SwapM1M2()));
    }

    [Fact]
    public void UnassignedNeverRemaps()
    {
        Assert.Equal(PartyRolesConfig.Assignment.Unassigned,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.Unassigned, 42, null, SwapM1M2()));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test BossMod.Tests -v q`
Expected: compile FAILURE — `EffectiveAssignments` does not exist.

- [ ] **Step 3: Implement the config node**

`BossMod/Config/PartyRolesPerFightConfig.cs`:

```csharp
namespace BossMod;

[ConfigDisplay(Name = "Party roles per fight", Order = 3, Parent = typeof(PartyRolesConfig))]
public sealed class PartyRolesPerFightConfig : ConfigNode
{
    // module full type name -> (contentId -> role); players absent from an override inherit
    // their global PartyRolesConfig role. Only deviations are stored.
    public Dictionary<string, Dictionary<ulong, PartyRolesConfig.Assignment>> Overrides = [];

    public Dictionary<ulong, PartyRolesConfig.Assignment>? For(Type? moduleType)
        => moduleType?.FullName is { } key ? Overrides.GetValueOrDefault(key) : null;
}
```

(`DrawCustom` UI comes in Task 10; the node renders its empty page until then. Verify after this task that the node appears under "Party roles assignment" in the config window tree — `ConfigRoot` discovers `ConfigNode` subclasses by reflection; if it does not appear, read `BossMod/Config/ConfigRoot.cs` and register it the way the other nodes are.)

- [ ] **Step 4: Implement the resolver**

`BossMod/Assignments/EffectiveAssignments.cs`:

```csharp
namespace BossMod.Assignments;

// single source of truth for "who holds which role right now": global PartyRolesConfig
// -> per-fight override (PartyRolesPerFightConfig, per-player merge) -> active coordination
// role remap (RolePermutation). Multibox alts short-circuit to the authoritative snapshot
// broadcast by the main. Pure function of its inputs - identical on every client with the
// same configs + plan (the IMechanicResolver determinism argument).
public static class EffectiveAssignments
{
    // active remap for a module (identity when none); registered by CoordinationManager at
    // startup so this class never references Coordination types
    public static Func<BossModule, RolePermutation>? RemapProvider;

    // module whose encounter is currently running (null outside); registered by Plugin.
    // backs the module-less overloads used by GroupAssignment and autorotation
    public static Func<BossModule?>? ActiveModuleProvider;

    // authoritative contentId->role snapshot from the multibox main's state frame; transient,
    // never persisted - cleared when frames stop arriving
    private static Dictionary<ulong, PartyRolesConfig.Assignment>? _altSnapshot;

    public static void SetAltSnapshot(ReadOnlySpan<(ulong ContentId, PartyRolesConfig.Assignment Role)> entries)
    {
        Dictionary<ulong, PartyRolesConfig.Assignment> snap = [];
        foreach (ref readonly var e in entries)
            snap[e.ContentId] = e.Role;
        _altSnapshot = snap;
    }

    public static void ClearAltSnapshot() => _altSnapshot = null;

    // pure kernel shared by all queries: per-player override merge, then role permutation.
    // Unassigned never remaps - permutations only move real roles between real players.
    public static PartyRolesConfig.Assignment ResolveRole(PartyRolesConfig.Assignment baseline, ulong contentId,
        Dictionary<ulong, PartyRolesConfig.Assignment>? ov, RolePermutation remap)
    {
        var r = ov != null && ov.TryGetValue(contentId, out var o) ? o : baseline;
        return r == PartyRolesConfig.Assignment.Unassigned ? r : remap[r];
    }

    public static PartyRolesConfig.Assignment For(ulong contentId, BossModule? module)
    {
        if (_altSnapshot != null)
            return _altSnapshot.GetValueOrDefault(contentId, PartyRolesConfig.Assignment.Unassigned);
        var (ov, remap) = LayersFor(module);
        return ResolveRole(Service.Config.Get<PartyRolesConfig>()[contentId], contentId, ov, remap);
    }

    // strict: [] unless every valid party member holds a unique role (PartyRolesConfig.AssignmentsPerSlot contract)
    public static PartyRolesConfig.Assignment[] PerSlot(PartyState party, BossModule? module)
        => Compute(party, module, relaxed: false);

    // relaxed for partial parties (PartyRolesConfig.AssignmentsPerSlotPartial contract)
    public static PartyRolesConfig.Assignment[] PerSlotPartial(PartyState party, BossModule? module)
        => Compute(party, module, relaxed: true);

    public static int[] SlotsPerAssignment(PartyState party, BossModule? module)
        => SlotsFrom(PerSlot(party, module), missing: PartyState.MaxPartySize);

    public static int[] SlotsPerAssignmentPartial(PartyState party, BossModule? module)
        => SlotsFrom(PerSlotPartial(party, module), missing: -1);

    public static Role[] EffectiveRolePerSlot(PartyState party, BossModule? module)
    {
        var res = new Role[PartyState.MaxPartySize];
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            res[i] = For(party.Members[i].ContentId, module) switch
            {
                PartyRolesConfig.Assignment.MT or PartyRolesConfig.Assignment.OT => Role.Tank,
                PartyRolesConfig.Assignment.H1 or PartyRolesConfig.Assignment.H2 => Role.Healer,
                PartyRolesConfig.Assignment.M1 or PartyRolesConfig.Assignment.M2 => Role.Melee,
                PartyRolesConfig.Assignment.R1 or PartyRolesConfig.Assignment.R2 => Role.Ranged,
                _ => party[i]?.Role ?? Role.None
            };
        }
        return res;
    }

    // module-less conveniences: resolve against the live encounter (GroupAssignment, autorotation)
    public static PartyRolesConfig.Assignment[] PerSlot(PartyState party) => PerSlot(party, ActiveModuleProvider?.Invoke());
    public static PartyRolesConfig.Assignment[] PerSlotPartial(PartyState party) => PerSlotPartial(party, ActiveModuleProvider?.Invoke());
    public static int[] SlotsPerAssignment(PartyState party) => SlotsPerAssignment(party, ActiveModuleProvider?.Invoke());
    public static int[] SlotsPerAssignmentPartial(PartyState party) => SlotsPerAssignmentPartial(party, ActiveModuleProvider?.Invoke());

    private static (Dictionary<ulong, PartyRolesConfig.Assignment>? ov, RolePermutation remap) LayersFor(BossModule? module)
        => module == null
            ? (null, RolePermutation.Identity)
            : (Service.Config.Get<PartyRolesPerFightConfig>().For(module.GetType()), RemapProvider?.Invoke(module) ?? RolePermutation.Identity);

    private static PartyRolesConfig.Assignment[] Compute(PartyState party, BossModule? module, bool relaxed)
    {
        if (_altSnapshot != null)
            return SnapshotPerSlot(party, relaxed);
        var prc = Service.Config.Get<PartyRolesConfig>();
        var (ov, remap) = LayersFor(module);
        var counts = new int[(int)PartyRolesConfig.Assignment.Unassigned];
        var res = Utils.MakeArray(PartyState.MaxPartySize, PartyRolesConfig.Assignment.Unassigned);
        var anyAssigned = false;
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            ref var m = ref party.Members[i];
            if (relaxed && (!m.IsValid() || m.ContentId == 0))
                continue;
            var r = ResolveRole(prc[m.ContentId], m.ContentId, ov, remap);
            if (r == PartyRolesConfig.Assignment.Unassigned)
                return [];
            if (counts[(int)r]++ > 0)
                return [];
            res[i] = r;
            anyAssigned = true;
        }
        return relaxed && !anyAssigned ? [] : res;
    }

    private static PartyRolesConfig.Assignment[] SnapshotPerSlot(PartyState party, bool relaxed)
    {
        var snap = _altSnapshot!;
        var res = Utils.MakeArray(PartyState.MaxPartySize, PartyRolesConfig.Assignment.Unassigned);
        var anyAssigned = false;
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            ref var m = ref party.Members[i];
            if (!m.IsValid() || m.ContentId == 0)
            {
                if (!relaxed)
                    return [];
                continue;
            }
            var r = snap.GetValueOrDefault(m.ContentId, PartyRolesConfig.Assignment.Unassigned);
            if (r == PartyRolesConfig.Assignment.Unassigned)
            {
                if (!relaxed)
                    return [];
                continue;
            }
            res[i] = r;
            anyAssigned = true;
        }
        return relaxed && !anyAssigned ? [] : res;
    }

    private static int[] SlotsFrom(PartyRolesConfig.Assignment[] perSlot, int missing)
    {
        if (perSlot.Length == 0)
            return [];
        var res = Utils.MakeArray((int)PartyRolesConfig.Assignment.Unassigned, missing);
        for (var i = 0; i < perSlot.Length; ++i)
            if (perSlot[i] != PartyRolesConfig.Assignment.Unassigned)
                res[(int)perSlot[i]] = i;
        return res;
    }
}
```

Note the strict-vs-partial contract mirrors `PartyRolesConfig` exactly: strict `PerSlot` requires all 8 slots valid+assigned+unique (missing marker `MaxPartySize`), partial skips empty/NPC slots (missing marker `-1`). Compare with `PartyRolesConfig.cs:28-124` while implementing.

- [ ] **Step 5: Run tests + build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet test BossMod.Tests -v q`
Expected: build clean, all tests PASS.

- [ ] **Step 6: Commit**

```bash
git add BossMod/Config/PartyRolesPerFightConfig.cs BossMod/Assignments/EffectiveAssignments.cs BossMod.Tests/EffectiveAssignmentsTests.cs
git commit -m "feat: EffectiveAssignments resolver and per-fight roles config node"
```

---

### Task 5: Live remap window + provider registrations

**Files:**
- Modify: `BossMod/Coordination/CoordinationPlanExecution.cs` (remap lane + `ActiveRemap`)
- Modify: `BossMod/Coordination/CoordinationManager.cs` (register `RemapProvider`)
- Modify: `BossMod/Framework/Plugin.cs` (register `ActiveModuleProvider`)

**Interfaces:**
- Consumes: `CoordinationPlan.RoleRemap` (Task 3), `EffectiveAssignments.RemapProvider`/`ActiveModuleProvider` (Task 4), `PlanExecution.BuildEntries`/`FindCurrentStateData`/`GetVirtualTime` (existing).
- Produces: `CoordinationPlanExecution.ActiveRemap() : RolePermutation` (half-open windows, earliest start wins).

- [ ] **Step 1: Add the remap lane to `CoordinationPlanExecution`**

Field next to `_boss` (line 16):

```csharp
    private readonly List<PlanExecution.EntryData> _remap;
```

In the constructor after `_boss = ...` (line 29):

```csharp
        _remap = plan != null ? _timeline.BuildEntries(plan.RoleRemap) : [];
```

Public accessor after `ActiveBoss()` (line 48):

```csharp
    // active role remap this instant. Windows are HALF-OPEN [start, end) - unlike
    // EntryData.IsActive's end-inclusive check - so adjacent windows never both apply at the
    // boundary instant. At most one remap should be active (validator enforces); if invalid
    // data slips through, the earliest window start wins deterministically on every client.
    public RolePermutation ActiveRemap()
    {
        var s = _timeline.FindCurrentStateData();
        var t = _timeline.GetVirtualTime(s);
        PlanExecution.EntryData? best = null;
        foreach (var e in _remap)
        {
            if (t >= e.WindowStart && t < e.WindowEnd && e.IntersectBranchRange(s.BranchID, s.NumBranches) && e.Value is RoleRemapValue)
            {
                if (best == null || e.WindowStart < best.WindowStart)
                    best = e;
            }
        }
        return best?.Value is RoleRemapValue rv ? rv.Map : RolePermutation.Identity;
    }
```

- [ ] **Step 2: Register the remap provider in `CoordinationManager`**

Add `using BossMod.Assignments;` is already present (line 1). In `Initialize(string rootPath)` (line 16), append after the try/catch:

```csharp
        // effective-assignment integration: the resolver asks us for the live remap; registering a
        // delegate (instead of the resolver referencing Coordination) keeps the dependency one-way
        EffectiveAssignments.RemapProvider = static m =>
            Service.Config.Get<CoordinationConfig>().Enabled && GetExecution(m) is { } exec ? exec.ActiveRemap() : RolePermutation.Identity;
```

(`GetExecution` is the existing cached lookup — cheap on the hot path. `ActiveRemap` itself queries no assignments, so there is no recursion through `EffectiveAssignments`.)

- [ ] **Step 3: Register the active-module provider in `Plugin`**

In `Plugin.cs`, locate where `AssignmentManager.Initialize` is called (line 145) and the field holding the boss module manager (`_bmm`, created in the constructor — grep `_bmm =`). After `_bmm` is constructed, add:

```csharp
        Assignments.EffectiveAssignments.ActiveModuleProvider = () => _bmm.ActiveModule?.StateMachine.ActivePhase != null ? _bmm.ActiveModule : null;
```

(The `ActivePhase != null` gate matches `AIHintsBuilder.Update`'s definition of "encounter running" — see `AIHintsBuilder.cs:73`.)

- [ ] **Step 4: Build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: clean build, no new warnings.

- [ ] **Step 5: Commit**

```bash
git add BossMod/Coordination/CoordinationPlanExecution.cs BossMod/Coordination/CoordinationManager.cs BossMod/Framework/Plugin.cs
git commit -m "feat: live role-remap window resolution and resolver provider wiring"
```

---

### Task 6: Switch framework consumers to `EffectiveAssignments`

**Files:**
- Modify: `BossMod/BossModule/AIHintsBuilder.cs:72-73`
- Modify: `BossMod/Assignments/AssignedMechanic.cs:47-53`
- Modify: `BossMod/Coordination/CoordinationManager.cs:70,188`
- Modify: `BossMod/Coordination/CoordinationResolve.cs:150`
- Modify: `BossMod/Coordination/CoordinationOverlay.cs:34,173`
- Modify: `BossMod/Autorotation/RotationModuleManager.cs:174`
- Modify: `BossMod/Assignments/AssignmentValidator.cs:14`
- Modify: `BossMod/BossModule/BossComponent.cs` (protected helpers)

**Interfaces:**
- Consumes: everything Task 4/5 produced.
- Produces: protected `BossComponent` helpers used by Task 8's module sweep:
  - `EffectiveAssignment(ulong contentId) : PartyRolesConfig.Assignment`
  - `EffectiveAssignmentsPerSlot() : PartyRolesConfig.Assignment[]` (strict)
  - `EffectiveSlotsPerAssignment() : int[]` (strict)
  - `EffectiveSlotsPerAssignmentPartial() : int[]`
  - `EffectiveRolePerSlot() : Role[]`

- [ ] **Step 1: `BossComponent` helpers**

In `BossMod/BossModule/BossComponent.cs` (the class every mechanic component derives from — it exposes `Module`, `WorldState`, `Raid`), add:

```csharp
    // effective role assignments (global config + per-fight override + active coordination remap).
    // ALWAYS use these instead of reading PartyRolesConfig directly, and never cache the results
    // in a constructor - a mid-fight remap changes them frame to frame.
    protected PartyRolesConfig.Assignment EffectiveAssignment(ulong contentId) => Assignments.EffectiveAssignments.For(contentId, Module);
    protected PartyRolesConfig.Assignment[] EffectiveAssignmentsPerSlot() => Assignments.EffectiveAssignments.PerSlot(Raid, Module);
    protected int[] EffectiveSlotsPerAssignment() => Assignments.EffectiveAssignments.SlotsPerAssignment(Raid, Module);
    protected int[] EffectiveSlotsPerAssignmentPartial() => Assignments.EffectiveAssignments.SlotsPerAssignmentPartial(Raid, Module);
    protected Role[] EffectiveRolePerSlot() => Assignments.EffectiveAssignments.EffectiveRolePerSlot(Raid, Module);
```

(If `BossComponent` has no `Raid` property, use `Module.Raid`.)

- [ ] **Step 2: `AIHintsBuilder` — the assignment fed to every boss module**

Replace lines 72-73 (order flips so the module is known first):

```csharp
            var activeModule = _bmm.ActiveModule?.StateMachine.ActivePhase != null ? _bmm.ActiveModule : null;
            var playerAssignment = Assignments.EffectiveAssignments.For(_ws.Party.Members[playerSlot].ContentId, activeModule);
```

If the `_partyConfig` field is now unused in this file, delete it (and its ctor init).

- [ ] **Step 3: `AssignedMechanic.AssignmentFor`**

Replace the private method body (lines 47-53):

```csharp
    private PartyRolesConfig.Assignment AssignmentFor(int slot)
    {
        var members = WorldState.Party.Members;
        return slot >= 0 && slot < members.Length
            ? EffectiveAssignment(members[slot].ContentId)
            : PartyRolesConfig.Assignment.Unassigned;
    }
```

- [ ] **Step 4: Coordination consumers**

`CoordinationManager.cs:70`:
```csharp
        var roles = EffectiveAssignments.PerSlotPartial(module.Raid, module);
```
`CoordinationManager.cs:188` (inside `ApplyBossLane`):
```csharp
            var spa = EffectiveAssignments.SlotsPerAssignmentPartial(module.Raid, module);
```
`CoordinationResolve.cs:150` (inside `FindRoleActor` — add `using BossMod.Assignments;`):
```csharp
        var spa = EffectiveAssignments.SlotsPerAssignmentPartial(module.Raid, module);
```
`CoordinationOverlay.cs:34`:
```csharp
        var roles = Assignments.EffectiveAssignments.PerSlotPartial(module.Raid, module);
```
`CoordinationOverlay.cs:173`:
```csharp
            var spa = Assignments.EffectiveAssignments.SlotsPerAssignmentPartial(module.Raid, module);
```

Safety note recorded for the reviewer: `FindRoleActor` is reached from `EvaluateCondition` → `CoordinationPlanExecution.Select`; `EffectiveAssignments` reaches back into coordination ONLY through `RemapProvider` → `ActiveRemap`, which evaluates no conditions — no recursion.

- [ ] **Step 5: Autorotation + validator**

`RotationModuleManager.cs:174` (module-less overload — autorotation must track mid-fight swaps):
```csharp
        StrategyTarget.PartyByAssignment => Assignments.EffectiveAssignments.SlotsPerAssignment(WorldState.Party) is var spa && param < spa.Length ? WorldState.Party[spa[param]] : null,
```
If `_prc` becomes unused in that file, delete the field.

`AssignmentValidator.cs:14`:
```csharp
        var roles = EffectiveAssignments.PerSlot(party);
```
(Read the surrounding method first; keep its parameters/return shape unchanged.)

- [ ] **Step 6: Build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: clean build. Then `dotnet test BossMod.Tests -v q` still green.

- [ ] **Step 7: Commit**

```bash
git add BossMod/BossModule/AIHintsBuilder.cs BossMod/BossModule/BossComponent.cs BossMod/Assignments/AssignedMechanic.cs BossMod/Assignments/AssignmentValidator.cs BossMod/Coordination/CoordinationManager.cs BossMod/Coordination/CoordinationResolve.cs BossMod/Coordination/CoordinationOverlay.cs BossMod/Autorotation/RotationModuleManager.cs
git commit -m "refactor: route framework assignment reads through EffectiveAssignments"
```

---

### Task 7: `GroupAssignment` rewiring

**Files:**
- Modify: `BossMod/Config/GroupAssignment.cs:33-65`

**Interfaces:**
- Consumes: `EffectiveAssignments.SlotsPerAssignment(PartyState)` (module-less, Task 4).
- Produces: unchanged public signatures — `Resolve(PartyState)`, `Resolve(PartyState, PartyRolesConfig)`, `BuildGroupMask(int, PartyState)`, `BuildGroupMask(int, PartyState, PartyRolesConfig)` — so the 30+ encounter call sites compile untouched.

- [ ] **Step 1: Refactor to a roleToSlot core**

Replace lines 33-65 with:

```csharp
    // core: role->group assignments applied to a role->slot table; empty if either is invalid
    private IEnumerable<(int slot, int group)> ResolveCore(int[] roleToSlot)
    {
        if (Validate() && roleToSlot.Length == Assignments.Length)
        {
            for (var role = 0; role < Assignments.Length; ++role)
            {
                yield return (roleToSlot[role], Assignments[role]);
            }
        }
    }

    // baseline view for config editors (previews the raw global assignments)
    public IEnumerable<(int slot, int group)> Resolve(PartyState party, PartyRolesConfig actorAssignments)
        => ResolveCore(actorAssignments.SlotsPerAssignment(party));

    // build slot mask for members of specified group; returns 0 if resolve fails
    public BitMask BuildGroupMask(int group, PartyState party, PartyRolesConfig actorAssignments)
    {
        BitMask mask = default;
        foreach (var (slot, g) in Resolve(party, actorAssignments))
        {
            if (g == group)
            {
                mask.Set(slot);
            }
        }

        return mask;
    }

    // shortcuts used by encounter code: EFFECTIVE assignments (global + per-fight override + live remap)
    public IEnumerable<(int slot, int group)> Resolve(PartyState party)
        => ResolveCore(Assignments2(party));

    public BitMask BuildGroupMask(int group, PartyState party)
    {
        BitMask mask = default;
        foreach (var (slot, g) in Resolve(party))
        {
            if (g == group)
            {
                mask.Set(slot);
            }
        }

        return mask;
    }

    private static int[] Assignments2(PartyState party) => BossMod.Assignments.EffectiveAssignments.SlotsPerAssignment(party);
```

(Rename `Assignments2` to something clearer if you prefer — e.g. `EffectiveRoleToSlot` — it exists only to keep the expression-bodied overload readable.)

- [ ] **Step 2: Build and check `ConfigUI.cs:650`**

`ConfigUI.cs:650` calls the `(party, PartyRolesConfig)` overload for editor previews — unchanged by design (editors show the baseline). Run: `dotnet build BossMod/BossModReborn.csproj -c Debug` — expected clean.

- [ ] **Step 3: Commit**

```bash
git add BossMod/Config/GroupAssignment.cs
git commit -m "refactor: GroupAssignment default overloads use effective assignments"
```

---

### Task 8: Encounter-code sweep — eliminate raw `PartyRolesConfig` role reads

**Files:** (complete list of the 34 direct-read sites; verify with `grep -rn "Get<PartyRolesConfig>" BossMod/Modules --include='*.cs'` before starting — the branch may have drifted)

| File | Site(s) | Action |
|---|---|---|
| `Modules/Endwalker/Ultimate/DSW2/P6MortalVow.cs` | 88 | `EffectiveSlotsPerAssignment()` |
| `Modules/Endwalker/Ultimate/DSW2/P2SanctityOfTheWard1.cs` | 228 | `EffectiveRolePerSlot()` |
| `Modules/RealmReborn/Raid/T02MultiADS/AllaganRot.cs` | 72 | `EffectiveSlotsPerAssignment()` |
| `Modules/Dawntrail/Criterion/C01AMT/C013PariOfPlenty/ParisCurse.cs` | 282, 369 | `EffectiveRolePerSlot()` (282 passes `partyState` — check it is `Raid`; if it can differ, call `EffectiveAssignments.EffectiveRolePerSlot(partyState, Module)` directly) |
| `Modules/Dawntrail/Ultimate/FRU/P4CrystallizeTime.cs` | 726 | `EffectiveAssignment(Raid.Members[pcSlot].ContentId)` |
| `Modules/Dawntrail/Ultimate/FRU/FRUAI.cs` | 27 (cached `_prc` field) | delete field; replace each use with the matching `Effective*` helper if the class is a `BossComponent`, else `EffectiveAssignments.*` with an explicit module |
| `Modules/Dawntrail/Ultimate/DMU/Phase1.cs` | 412, 956 (cached `partyConfig` fields) | delete fields; replace uses per pattern below |
| `Modules/Dawntrail/Ultimate/DMU/Phase2.cs` | 53, 486, 674, 912 | same |
| `Modules/Dawntrail/Ultimate/DMU/Phase3.cs` | 10, 152, 235, 389, 931, 1134 | same |
| `Modules/Dawntrail/Savage/M11STheTyrant/Meteorain.cs` | 569 | same (`_roles`) |
| `Modules/Dawntrail/Savage/M11STheTyrant/SharedAOEs.cs` | 129 | same |
| `Modules/Dawntrail/Savage/M11STheTyrant/AssaultEvolved.cs` | 552 | same |
| `Modules/Dawntrail/Savage/M09SVampFatale/HellInACell.cs` | 9, 221 (static fields) | same |
| `Modules/Dawntrail/Savage/M09SVampFatale/Aetherletting.cs` | 37 | same |
| `Modules/Dawntrail/Savage/M08SHowlingBlade/WolvesReign.cs` | 12 | same |
| `Modules/Dawntrail/Savage/M10STheXtremes/M10STheXtremesConfig.cs` | 50 | **leave unchanged** — this is a `ConfigNode` editor drawing a baseline preview, not encounter logic; add a `// baseline view: config editor` comment |
| `Modules/Dawntrail/Savage/M10STheXtremes/RedHot.cs` | 125 | delete cached field; replace uses |
| `Modules/Dawntrail/Savage/M10STheXtremes/DeepBlue.cs` | 126 | same |
| `Modules/Dawntrail/Savage/M12SP1Lindwurm/MortalSlayer.cs` | 10 | same |
| `Modules/Dawntrail/Savage/M12SP2Lindwurm/Replication1.cs` | 608 (`_prc`), **652 ctor-cached `_assignments`** | delete both; every `_assignments` use becomes a fresh `EffectiveAssignmentsPerSlot()` call at the point of use (per-frame correctness beats the micro-optimization) |
| `Modules/Dawntrail/Savage/M12SP2Lindwurm/IdyllicDreamTowers.cs` | 289 | `EffectiveSlotsPerAssignment()` |
| `Modules/Dawntrail/Savage/M12SP2Lindwurm/IdyllicDreamTowerAssignment.cs` | 60 | read context; replace role lookups with `EffectiveAssignment(cid)` / `EffectiveSlotsPerAssignment()` |

**Replacement patterns** (the helpers come from Task 6's `BossComponent`):

```csharp
// BEFORE (cached config object)
private readonly PartyRolesConfig partyConfig = Service.Config.Get<PartyRolesConfig>();
...
var role = partyConfig[Raid.Members[slot].ContentId];
var spa = partyConfig.SlotsPerAssignment(Raid);

// AFTER (field deleted)
var role = EffectiveAssignment(Raid.Members[slot].ContentId);
var spa = EffectiveSlotsPerAssignment();
```

```csharp
// BEFORE (ctor-cached ARRAY - Replication1Guidance)
_assignments = _prc.AssignmentsPerSlot(Module.WorldState.Party);
// AFTER: no field; at each use site:
var assignments = EffectiveAssignmentsPerSlot();
```

- [ ] **Step 1:** Work through the table file by file. For classes that are not `BossComponent` subclasses (check each), call `BossMod.Assignments.EffectiveAssignments.*` directly, passing the module if one is reachable, otherwise the module-less overload.
- [ ] **Step 2:** Re-run the grep — the only remaining `Get<PartyRolesConfig>` hits under `BossMod/Modules/` must be the `M10STheXtremesConfig.cs` baseline-editor site.

Run: `grep -rn "Get<PartyRolesConfig>" BossMod/Modules --include='*.cs'`
Expected: exactly 1 hit (`M10STheXtremesConfig.cs:50`).

- [ ] **Step 3:** Build: `dotnet build BossMod/BossModReborn.csproj -c Debug` — clean, no new warnings.
- [ ] **Step 4: Commit**

```bash
git add BossMod/Modules
git commit -m "refactor: encounter code reads effective assignments, drop ctor caching"
```

---

### Task 9: Multibox — authoritative effective-roles snapshot in the state frame

**Files:**
- Modify: `BossMod/Multibox/MultiboxSyncState.cs` (fields + safe accessors)
- Modify: `BossMod/Framework/Plugin.cs` (main fill ~line 1245; alt consume ~line 1108)
- Test: `BossMod.Tests/MultiboxSyncStateTests.cs`

**Interfaces:**
- Consumes: `EffectiveAssignments.PerSlotPartial(PartyState)` module-less (main side), `SetAltSnapshot`/`ClearAltSnapshot` (alt side), from Task 4.
- Produces: `MultiboxSyncState.EffectiveRolesValid : byte`, `SetEffectiveRole(int, PartyRolesConfig.Assignment)`, `GetEffectiveRole(int) : PartyRolesConfig.Assignment`.

- [ ] **Step 1: Write the failing layout test**

`BossMod.Tests/MultiboxSyncStateTests.cs`:

```csharp
using BossMod;
using Xunit;

public class MultiboxSyncStateTests
{
    [Fact]
    public void StateFitsInsidePaddedFrame()
    {
        // the wire format pads to TotalSize (512); legacy-collision guard depends on never exceeding it
        Assert.True(System.Runtime.InteropServices.Marshal.SizeOf<MultiboxSyncState>() <= MultiboxSyncState.TotalSize);
    }

    [Fact]
    public void EffectiveRoleRoundTrips()
    {
        var s = default(MultiboxSyncState);
        s.SetEffectiveRole(3, PartyRolesConfig.Assignment.H2);
        Assert.Equal(PartyRolesConfig.Assignment.H2, s.GetEffectiveRole(3));
        Assert.Equal(PartyRolesConfig.Assignment.MT, s.GetEffectiveRole(0)); // zero-initialized = MT, which is why EffectiveRolesValid gates reads
    }
}
```

- [ ] **Step 2: Run to verify failure** — `dotnet test BossMod.Tests -v q` → compile FAILURE (`SetEffectiveRole` missing). The first test also pins today's size before the change if you run it against a stub — its real value is guarding the addition.

- [ ] **Step 3: Extend the struct**

In `MultiboxSyncState` after `public fixed byte ActivePresetName[PresetNameMaxBytes];` (line 53):

```csharp
    // main's per-slot EFFECTIVE assignments (global + per-fight override + live remap), aligned
    // with Slot0..7 by index / matched by ContentId on the alt. Appended after all legacy fields
    // so an older client simply ignores them; EffectiveRolesValid==0 (also what an old main
    // sends) means "no snapshot - compute locally". Transient: never persisted into any config.
    public byte EffectiveRolesValid;
    public fixed byte EffectiveRoles[MaxSlots];
```

and next to `SetPresetName`/`GetPresetName`:

```csharp
    public void SetEffectiveRole(int index, PartyRolesConfig.Assignment role)
    {
        fixed (byte* ptr = EffectiveRoles)
        {
            ptr[index] = (byte)role;
        }
    }

    public readonly PartyRolesConfig.Assignment GetEffectiveRole(int index)
    {
        fixed (byte* ptr = EffectiveRoles)
        {
            var v = ptr[index];
            return v <= (byte)PartyRolesConfig.Assignment.Unassigned ? (PartyRolesConfig.Assignment)v : PartyRolesConfig.Assignment.Unassigned;
        }
    }
```

- [ ] **Step 4: Main-side fill**

In `Plugin.cs`, directly after the per-slot fill loop that ends with `slot.Flags = 0;` (~line 1246):

```csharp
        var effectiveRoles = Assignments.EffectiveAssignments.PerSlotPartial(_ws.Party);
        _mboxState.EffectiveRolesValid = (byte)(effectiveRoles.Length != 0 ? 1 : 0);
        for (var i = 0; i < MultiboxSyncState.MaxSlots; ++i)
            _mboxState.SetEffectiveRole(i, effectiveRoles.Length != 0 ? effectiveRoles[i] : PartyRolesConfig.Assignment.Unassigned);
```

(On the main, `EffectiveAssignments` has no alt snapshot, so this is the locally-computed authoritative answer. The module-less overload applies the `ActivePhase != null` gate registered in Task 5.)

- [ ] **Step 5: Alt-side consume + staleness clear**

In the alt state-consumption block (starts `var myContentId = (long)_ws.Party.Members[PartyState.PlayerSlot].ContentId;` ~line 1108), add BEFORE the `if (mySlot >= 0)` check:

```csharp
        if (state.EffectiveRolesValid == 1)
        {
            Span<(ulong ContentId, PartyRolesConfig.Assignment Role)> entries = stackalloc (ulong, PartyRolesConfig.Assignment)[MultiboxSyncState.MaxSlots];
            var n = 0;
            for (var i = 0; i < MultiboxSyncState.MaxSlots; ++i)
            {
                ref var sd = ref state.Slot(i);
                if (sd.ContentId != 0)
                    entries[n++] = ((ulong)sd.ContentId, state.GetEffectiveRole(i));
            }
            Assignments.EffectiveAssignments.SetAltSnapshot(entries[..n]);
        }
        else
        {
            Assignments.EffectiveAssignments.ClearAltSnapshot();
        }
```

Then find every path where the alt STOPS consuming fresh state — the enclosing conditional's else-branch / early-return when no fresh frame was read this tick, and wherever the multibox alt session is torn down (reader disposed / mode switched off; grep `_mboxState` and the reader's `TryRead` in `Plugin.cs`) — and add `Assignments.EffectiveAssignments.ClearAltSnapshot();` there. **This is the safety-critical half**: a stale snapshot must not outlive the frames that justified it. Verify by reading the surrounding control flow, not by pattern-matching.

- [ ] **Step 6: Run tests + build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet test BossMod.Tests -v q`
Expected: clean build; layout test confirms `sizeof ≤ 512`; role round-trip passes.

- [ ] **Step 7: Commit**

```bash
git add BossMod/Multibox/MultiboxSyncState.cs BossMod/Framework/Plugin.cs BossMod.Tests/MultiboxSyncStateTests.cs
git commit -m "feat: broadcast effective roles in multibox state frame, alt snapshot"
```

---

### Task 10: Config UI — shared grid + per-fight override page

**Files:**
- Modify: `BossMod/Config/PartyRolesConfig.cs` (extract grid from `DrawCustom` lines 446-493)
- Modify: `BossMod/Config/PartyRolesPerFightConfig.cs` (implement `DrawCustom`)

**Interfaces:**
- Consumes: `CoordinationManager.LiveModule` (static, for "current encounter" default), `BossModuleRegistry.RegisteredModules` (`Dictionary<uint, Info>`; `Info.ModuleType`), `PartyRolesPerFightConfig.Overrides`.
- Produces: `PartyRolesConfig.DrawAssignmentsGrid(...)` shared helper (exact signature below).

- [ ] **Step 1: Extract the grid helper**

In `PartyRolesConfig`, add (lifting the table body from `DrawCustom` lines 446-493 — parameterized, same widgets):

```csharp
    // shared 10-column role radio grid (8 roles + unassigned + name). get returns the value to
    // display; set applies a selection, where Unassigned means "clear" (global page: remove
    // assignment; per-fight page: remove override = inherit). isOverridden != null draws a '*'
    // marker after overridden players' names. Returns true if anything changed (caller fires Modified).
    internal static bool DrawAssignmentsGrid(string id, WorldState ws,
        Func<ulong, Assignment> get, Action<ulong, Assignment> set, Func<ulong, bool>? isOverridden = null)
    {
        var changed = false;
        using var table = ImRaii.Table(id, 10, ImGuiTableFlags.SizingFixedFit);
        if (!table)
            return false;

        foreach (var r in typeof(Assignment).GetEnumValues())
        {
            ImGui.TableSetupColumn(r.ToString(), ImGuiTableColumnFlags.None, 25);
        }

        ImGui.TableSetupColumn("Name");
        ImGui.TableHeadersRow();

        List<(ulong cid, string name, char role, Assignment assignment)> party = [];
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            ref var m = ref ws.Party.Members[i];
            if (m.IsValid())
            {
                party.Add((m.ContentId, m.Name, ws.Party[i]?.Role.ToString()[0] ?? '?', get(m.ContentId)));
            }
        }

        party.Sort(static (a, b) => a.role.CompareTo(b.role));
        foreach (var (contentID, name, classRole, assignment) in party)
        {
            ImGui.TableNextRow();
            foreach (var r in (Assignment[])typeof(Assignment).GetEnumValues())
            {
                ImGui.TableNextColumn();
                if (ImGui.RadioButton($"###{id}{contentID:X}:{r}", assignment == r))
                {
                    set(contentID, r);
                    changed = true;
                }
            }
            ImGui.TableNextColumn();
            var marker = isOverridden != null && isOverridden(contentID) ? " *" : "";
            ImGui.TextUnformatted($"({classRole}) {name}{marker}");
        }
        return changed;
    }
```

Then replace the original inline table in `PartyRolesConfig.DrawCustom` with:

```csharp
        if (DrawAssignmentsGrid("tab2", ws,
            get: cid => this[cid],
            set: (cid, r) => { if (r != Assignment.Unassigned) Assignments[cid] = r; else Assignments.Remove(cid); }))
        {
            Modified.Fire();
        }
```

(Keep the auto-assign button, tank-priority tree, and validity message around it exactly as they are.)

- [ ] **Step 2: Implement `PartyRolesPerFightConfig.DrawCustom`**

```csharp
using BossMod.Coordination;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
```

```csharp
    private string _search = "";
    private string? _selectedKey; // module full type name currently being edited

    public override void DrawCustom(UITree tree, WorldState ws)
    {
        ImGui.TextUnformatted("Per-fight overrides replace a player's global role while that encounter is active.");
        ImGui.TextUnformatted("Players without an override inherit their global role; the Unassigned column removes an override (= inherit).");

        // default to the live encounter when nothing is selected yet
        var live = CoordinationManager.LiveModule?.GetType();
        _selectedKey ??= live?.FullName;

        if (live != null && _selectedKey != live.FullName && ImGui.Button($"Edit current encounter ({live.Name})"))
            _selectedKey = live.FullName;

        // encounters that already have overrides
        foreach (var key in Overrides.Keys.ToList())
        {
            if (ImGui.RadioButton($"{key.Substring(key.LastIndexOf('.') + 1)} ({Overrides[key].Count} overridden)###ov{key}", _selectedKey == key))
                _selectedKey = key;
        }

        // registry search for any other encounter
        ImGui.SetNextItemWidth(300);
        ImGui.InputTextWithHint("###modsearch", "search encounters...", ref _search, 256);
        if (_search.Length >= 3)
        {
            var shown = 0;
            foreach (var info in BossModuleRegistry.RegisteredModules.Values)
            {
                var fn = info.ModuleType.FullName ?? "";
                if (!fn.Contains(_search, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ImGui.Selectable(fn, _selectedKey == fn))
                    _selectedKey = fn;
                if (++shown >= 20)
                {
                    ImGui.TextUnformatted("...");
                    break;
                }
            }
        }

        if (_selectedKey == null)
        {
            ImGui.TextUnformatted("Select an encounter to edit its role override.");
            return;
        }

        ImGui.Separator();
        ImGui.TextUnformatted($"Override for: {_selectedKey}");
        if (Overrides.ContainsKey(_selectedKey) && ImGui.Button("Clear this encounter's override"))
        {
            Overrides.Remove(_selectedKey);
            Modified.Fire();
            return;
        }

        var global = Service.Config.Get<PartyRolesConfig>();
        var ov = Overrides.GetValueOrDefault(_selectedKey);
        if (PartyRolesConfig.DrawAssignmentsGrid("perfight", ws,
            get: cid => ov != null && ov.TryGetValue(cid, out var o) ? o : global[cid],
            set: (cid, r) =>
            {
                var dict = Overrides.TryGetValue(_selectedKey, out var d) ? d : Overrides[_selectedKey] = [];
                if (r != PartyRolesConfig.Assignment.Unassigned)
                    dict[cid] = r;
                else
                    dict.Remove(cid);
                if (dict.Count == 0)
                    Overrides.Remove(_selectedKey);
            },
            isOverridden: cid => ov != null && ov.ContainsKey(cid)))
        {
            Modified.Fire();
        }

        ImGui.TextUnformatted("* = overridden for this fight; other players inherit their global role.");
    }
```

- [ ] **Step 3: Build + manual check**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug` — clean. (In-game/UIDev verification happens in Task 12; note that `ws.Party` must have members for the grid to show rows.)

- [ ] **Step 4: Commit**

```bash
git add BossMod/Config/PartyRolesConfig.cs BossMod/Config/PartyRolesPerFightConfig.cs
git commit -m "feat: per-fight role override config page with shared role grid"
```

---

### Task 11: Plan editor — remap lane, permutation editor, validation

**Files:**
- Create: `BossMod/Coordination/UIRoleRemapValue.cs`
- Create: `BossMod/Timeline/ColumnPlannerTrackRoleRemap.cs`
- Modify: `BossMod/Timeline/CoordinationPlannerColumns.cs` (add the lane)
- Modify: `BossMod/Coordination/CoordinationValidator.cs` (remap checks)

**Interfaces:**
- Consumes: `RoleRemapValue`/`RolePermutation`, `ColumnPlannerTrack` base (see `ColumnPlannerTrackCoordination.cs` for the override surface: `GetDefaultValue`, `RefreshElement`, `DescribeElement`, `EditElement`, `EditElementWindow`, `AddElement`, `Elements`, `NotifyModified`), `CoordinationPlan.RoleRemap` (Task 3), existing `Overlaps` helper (`CoordinationValidator.cs:189` — strict inequalities, which is exactly correct for half-open windows).
- Produces: `UIRoleRemapValue.Preview(RolePermutation) : List<string>`, `UIRoleRemapValue.DrawEditor(RoleRemapValue) : bool`.

- [ ] **Step 1: Permutation editor + preview**

`BossMod/Coordination/UIRoleRemapValue.cs`:

```csharp
using BossMod.Assignments;
using Dalamud.Bindings.ImGui;

namespace BossMod.Coordination;

public static class UIRoleRemapValue
{
    public static List<string> Preview(RolePermutation map)
    {
        if (map.IsIdentity)
            return ["remap: identity (does nothing)"];
        List<string> res = [];
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
        {
            var from = (PartyRolesConfig.Assignment)i;
            var to = map[from];
            if (to != from)
                res.Add($"{from} → {to}");
        }
        return res;
    }

    // permutation editor with SWAP semantics: assigning a new target to a role exchanges targets
    // with the role that previously held it, so the table is a valid permutation at every moment
    // and no invalid intermediate state can be committed.
    public static bool DrawEditor(RoleRemapValue v)
    {
        var modified = false;
        Span<PartyRolesConfig.Assignment> cur = stackalloc PartyRolesConfig.Assignment[RolePermutation.NumRoles];
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
            cur[i] = v.Map[(PartyRolesConfig.Assignment)i];

        ImGui.TextUnformatted("While this window is active, each role acts as:");
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
        {
            var from = (PartyRolesConfig.Assignment)i;
            ImGui.SetNextItemWidth(80);
            using var combo = Dalamud.Interface.Utility.Raii.ImRaii.Combo($"{from}###remap{i}", cur[i].ToString());
            if (!combo)
                continue;
            for (var j = 0; j < RolePermutation.NumRoles; ++j)
            {
                var target = (PartyRolesConfig.Assignment)j;
                if (!ImGui.Selectable(target.ToString(), cur[i] == target) || cur[i] == target)
                    continue;
                // swap: the role currently mapping to 'target' takes our old target
                for (var k = 0; k < RolePermutation.NumRoles; ++k)
                {
                    if (cur[k] == target)
                    {
                        cur[k] = cur[i];
                        break;
                    }
                }
                cur[i] = target;
                if (RolePermutation.TryCreate(cur, out var map))
                {
                    v.Map = map;
                    modified = true;
                }
            }
        }

        if (ImGui.Button("Reset to identity") && !v.Map.IsIdentity)
        {
            v.Map = RolePermutation.Identity;
            modified = true;
        }
        return modified;
    }
}
```

- [ ] **Step 2: Timeline track**

`BossMod/Timeline/ColumnPlannerTrackRoleRemap.cs`:

```csharp
using BossMod.Autorotation;
using BossMod.Coordination;

namespace BossMod;

// timeline column for the coordination plan's shared role-remap lane
public sealed class ColumnPlannerTrackRoleRemap(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name)
    : ColumnPlannerTrack(timeline, tree, phaseBranches, name)
{
    protected override StrategyValue GetDefaultValue() => new RoleRemapValue();

    protected override void RefreshElement(Element e)
    {
        e.Window.Color = Timeline.Colors.PlannerWindow[7 % Timeline.Colors.PlannerWindow.Length];
        e.EffectLength = 0;
        e.CooldownLength = 0;
    }

    protected override List<string> DescribeElement(Element e)
        => e.Value is RoleRemapValue v ? UIRoleRemapValue.Preview(v.Map) : [];

    protected override bool EditElement(Element e)
    {
        var modified = e.Value is RoleRemapValue v && UIRoleRemapValue.DrawEditor(v);
        var windowModified = EditElementWindow(e);
        return modified || windowModified;
    }
}
```

(Match the base-class override signatures against `ColumnPlannerTrackCoordination.cs` — if `ColumnPlannerTrack` requires additional ctor args, mirror how that file passes them.)

- [ ] **Step 3: Wire the lane into `CoordinationPlannerColumns`**

Field next to `_colBoss` (line 22):
```csharp
    private readonly ColumnPlannerTrackRoleRemap _colRemap;
```
Constructor, after the `_colBoss` block (line 56):
```csharp
        _colRemap = Add(new ColumnPlannerTrackRoleRemap(timeline, tree, phaseBranches, "Remap"));
        _colRemap.Width = _trackWidth;
        _colRemap.NotifyModified = OnRemapModified;
```
Visibility popup (`DrawCommonControls`, after the Boss checkbox at line 100):
```csharp
                ImGui.SameLine();
                var rv2 = _colRemap.Width > 0;
                if (ImGui.Checkbox("Role remap", ref rv2))
                    _colRemap.Width = rv2 ? _trackWidth : 0;
```
Phase-duration refresh (`DrawPhaseControls`, next to `_colBoss.UpdateAllElements()` at line 126):
```csharp
            _colRemap.UpdateAllElements();
```
Import/create sync (`SyncCreateImport`, after `SyncLane(Plan.BossLane, _colBoss);` at line 181):
```csharp
        SyncLane(Plan.RoleRemap, _colRemap);
```
(`SyncLane` takes `ColumnPlannerTrackCoordination` — widen its parameter type to the common base `ColumnPlannerTrack`; its body only uses base members.)
New handler mirroring `OnBossModified`:
```csharp
    private void OnRemapModified()
    {
        Modified = true;
        ++ModCount;
        Plan.RoleRemap.Clear();
        foreach (var e in _colRemap.Elements)
            Plan.RoleRemap.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }
```

- [ ] **Step 4: Validator additions**

In `CoordinationValidator.Validate` (line 8), after `ValidateUtilityLane(res, plan.Utility);`:

```csharp
        ValidateRemapLane(res, plan.RoleRemap);
```

New method (the existing `Overlaps` helper uses strict `<`, which under half-open windows means touching windows are correctly non-overlapping):

```csharp
    // remap windows are half-open and at most one may be active: overlap is an ERROR (resolution
    // falls back to earliest-start deterministically, but the author must fix the plan)
    private static void ValidateRemapLane(List<string> res, List<Plan.Entry> lane)
    {
        var count = lane.Count;
        for (var i = 0; i < count; ++i)
        {
            var a = lane[i];
            if (a.Disabled || a.Value is not RoleRemapValue va)
                continue;
            if (va.Map.IsIdentity)
                res.Add("Role remap entry is an identity map - it does nothing");
            for (var j = i + 1; j < count; ++j)
            {
                var b = lane[j];
                if (b.Disabled || b.Value is not RoleRemapValue)
                    continue;
                if (Overlaps(a, b))
                    res.Add("ERROR: overlapping role remap windows - at most one remap may be active at a time");
            }
        }
    }
```

- [ ] **Step 5: Build**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug`
Expected: clean, no new warnings. Also `dotnet test BossMod.Tests -v q` stays green.

- [ ] **Step 6: Commit**

```bash
git add BossMod/Coordination/UIRoleRemapValue.cs BossMod/Timeline/ColumnPlannerTrackRoleRemap.cs BossMod/Timeline/CoordinationPlannerColumns.cs BossMod/Coordination/CoordinationValidator.cs
git commit -m "feat: role remap lane in coordination plan editor with validation"
```

---

### Task 12: Final verification

**Files:** none (verification only)

- [ ] **Step 1: Full rebuild + tests**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet test BossMod.Tests -v q`
Expected: zero NEW warnings vs pre-branch baseline (compare with `git stash`-style before/after if unsure), all tests PASS.

- [ ] **Step 2: Plan JSON round-trip smoke (manual)**

In the plan editor: create a plan with one remap window (M1↔M2), Export to clipboard, Import from clipboard — the remap entry and its map must survive. Also confirm a pre-existing plan file (no `RoleRemap` section) still loads.

- [ ] **Step 3: Replay/UIDev walkthrough**

Load a replay of any supported encounter (DMU or a savage fight from the sweep list is ideal):
1. Set a per-fight override for that module (e.g. swap two players' H1/H2) — confirm the config grid shows `*` markers and the AI hints / overlay lane labels follow the overridden roles while the module is active, and revert outside it.
2. Add a remap window over one mechanic — confirm the swap applies ONLY inside the window (watch the coordination overlay role labels and `AssignedMechanic` markers) and that adjacent windows don't double-apply at the boundary.
3. Confirm autorotation `PartyByAssignment` targeting follows the swap (e.g. a "cover H1" strategy retargets during the window).

- [ ] **Step 4: Multibox smoke (2 clients minimum)**

1. Main + one alt in a duty with a plan: alt's overlay shows the same effective roles as main during a remap window.
2. Kill and restart the alt mid-fight (late joiner): it picks up effective roles from the next state frame without a plan re-push.
3. Stop the main (frames cease): alt's snapshot clears and it falls back to local computation (verify via `/bmr` debug UI or log).

- [ ] **Step 5: Update the spec status**

Edit `docs/superpowers/specs/2026-07-17-per-fight-role-assignments-design.md` header: `**Status:** Implemented` and note the two approved deviations from this plan's header. Commit:

```bash
git add docs/superpowers/specs/2026-07-17-per-fight-role-assignments-design.md
git commit -m "docs: mark per-fight role assignment spec implemented"
```
