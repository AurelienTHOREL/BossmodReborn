# Log-Driven Cooldown Planning (raalm.com) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** From the multibox main client, pick a fight and a top-parse kill matched to the party composition, generate a native autorotation `Plan` per party member (mitigation, potions, healing CDs, offensive holds), review, and push to all alts with one button.

**Architecture:** New `BossMod/LogPlanner/` unit downloads raalm.com spec-ranking JSON (cached), joins the top kills across the party's jobs, converts the ranked player's cast timeline into `Plan` entries anchored to the boss module state machine via `StateMachineTree`, and distributes all plans in one batched multibox sync message (new type `0x03`) that alts upsert + select in their `PlanDatabase`. Alt AI stops forcing its preset while a planner plan is active.

**Tech Stack:** C# (`net10.0-windows10.0.26100.0`, LangVersion preview), System.Text.Json, first `HttpClient` in the plugin, existing MMF/TCP multibox transports, ImGui via `UIWindow`.

**Spec:** `docs/superpowers/specs/2026-07-17-log-driven-cooldown-planning-design.md`

## Global Constraints

- Base branch: `feat/coordination-planner-c`. `BossMod/Framework/Plugin.cs` and `BossMod/BossModule/StateMachine.cs` carry **uncommitted local modifications** — never revert or reformat them; edit on top and keep unrelated hunks untouched.
- Build: `dotnet build BossMod/BossModReborn.csproj -c Debug` (works on macOS via `EnableWindowsTargeting`; Dalamud DLLs resolve from `$DALAMUD_HOME` or `~/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/`). Zero warnings.
- **No test project exists and a csproj ProjectReference to BossModReborn fails** (FFXIVClientStructs source-gen). All automated checks run through the console harness `Tools/LogPlannerTests/` (Task 1) which references the **built** `BossModReborn.dll`. "Run tests" always means: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests`.
- Commit style: `<type>: <description>` (feat/fix/test/docs/chore), ≤72-char subject, no attribution footers.
- Code style: file-scoped namespaces, `Nullable=enable`, collection expressions (`[]`, `[.. x]`), 100-char lines, files ≤ ~400 lines, match surrounding idiom. Comments only for non-obvious constraints.
- All timestamps from raalm are **ms from pull** (`long`). All plan-side times are **seconds** (`float`). Convert at the LogPlanner boundary, never store ms in plan types.
- Item encoding in raalm cast lists: `spell_id >= 0x2000000` is an item; `itemId = spell_id - 0x2000000` (verified: `34603667 - 0x2000000 = 1049235 = ActionDefinitions.IDPotionDex`).
- New multibox message type byte: `0x03` (`CdPlanBatch`). Do not renumber `0x00/0x01/0x02`.

## File Structure

```
Tools/LogPlannerTests/LogPlannerTests.csproj   console test harness (references built DLL)
Tools/LogPlannerTests/Program.cs               test registry + runner
Tools/LogPlannerTests/Checks/*.cs              one file of checks per unit
Tools/LogPlannerTests/fixtures/raalm_trimmed.json  1-report fixture cut from real data
BossMod/LogPlanner/RaalmModels.cs              DTOs + Parse
BossMod/LogPlanner/RaalmSlugs.cs               Class→spec slug, encounter→boss slug, URL builder
BossMod/LogPlanner/RaalmClient.cs              HTTP fetch + disk cache (TTL 7d, stale fallback)
BossMod/LogPlanner/LogCandidateSelector.cs     cross-file join, scoring, fill-ins
BossMod/LogPlanner/LogActionMapper.cs          ActionID→(module,track,option) resolution
BossMod/LogPlanner/LogHoldDetector.cs          pure offensive-hold detection
BossMod/LogPlanner/LogTimeAnchor.cs            ms→(StateID, delay) via StateMachineTree
BossMod/LogPlanner/LogPlanGenerator.cs         classify→map→anchor→emit Plan
BossMod/LogPlanner/LogPlanValidator.cs         static feasibility checks
BossMod/LogPlanner/LogPlanBatchSync.cs         batch envelope serialize/apply
BossMod/LogPlanner/UILogPlannerWindow.cs       main-only UI window
BossMod/Multibox/MultiboxCdPlanSyncMMF.cs      new 512KB MMF channel
BossMod/Multibox/IMultiboxSyncTransport.cs     modify: new interfaces + 0x03
BossMod/Multibox/MultiboxSyncState.cs          modify: alt-report ack fields
BossMod/Multibox/TcpSyncServer.cs              modify: versioned cd-plan broadcast
BossMod/Multibox/TcpSyncClient.cs              modify: 0x03 receive path
BossMod/Multibox/MultiboxConfig.cs             modify: PreferPlanOverPreset
BossMod/AI/AIBehaviour.cs                      modify: preset gate
BossMod/Framework/Plugin.cs                    modify: wiring + /bmr logplan
```

---

### Task 1: Test harness + fixture

**Files:**
- Create: `Tools/LogPlannerTests/LogPlannerTests.csproj`
- Create: `Tools/LogPlannerTests/Program.cs`
- Create: `Tools/LogPlannerTests/fixtures/raalm_trimmed.json` (generated, checked in)
- Create: `Tools/LogPlannerTests/.gitignore` (`bin/`, `obj/`)

**Interfaces:**
- Consumes: built `BossMod/bin/x64/Debug/BossModReborn.dll` (verify exact path after building; adjust `HintPath` if the build lands in `BossMod/bin/Debug/`).
- Produces: `static class Tests { static void Add(string name, Action body); static int RunAll(string? filter); }` and `static class Check { static void That(bool cond, string msg); static void Eq<T>(T expected, T actual, string label); }` — every later task registers checks through these.

- [ ] **Step 1: Build the plugin and locate the DLL**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && ls BossMod/bin/x64/Debug/BossModReborn.dll || ls BossMod/bin/Debug/BossModReborn.dll`
Expected: build succeeds; note which path exists — use it in the csproj below.

- [ ] **Step 2: Create the harness project**

`Tools/LogPlannerTests/LogPlannerTests.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows10.0.26100.0</TargetFramework>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
    <PlatformTarget>x64</PlatformTarget>
    <Nullable>enable</Nullable>
    <LangVersion>preview</LangVersion>
    <BossModDll Condition="'$(BossModDll)'==''">../../BossMod/bin/x64/Debug/BossModReborn.dll</BossModDll>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="BossModReborn"><HintPath>$(BossModDll)</HintPath></Reference>
  </ItemGroup>
</Project>
```

`Tools/LogPlannerTests/Program.cs`:
```csharp
using System.Reflection;
using System.Runtime.Loader;

// resolve Dalamud dependency DLLs next to the dev install, same trick as the headless replay harness
var dalamudDir = Environment.GetEnvironmentVariable("DALAMUD_HOME")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library/Application Support/XIV on Mac/dalamud/Hooks/dev");
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    var candidate = Path.Combine(dalamudDir, name.Name + ".dll");
    return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
};

return Tests.RunAll(args.Length > 0 ? args[0] : null);

static class Check
{
    public static void That(bool cond, string msg) { if (!cond) throw new($"CHECK FAILED: {msg}"); }
    public static void Eq<T>(T expected, T actual, string label)
        => That(Equals(expected, actual), $"{label}: expected {expected}, got {actual}");
}

static class Tests
{
    private static readonly List<(string Name, Action Body)> _all = [];
    public static void Add(string name, Action body) => _all.Add((name, body));
    public static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory,
        "../../../fixtures", name);

    public static int RunAll(string? filter)
    {
        RegisterAll();
        int pass = 0, fail = 0;
        foreach (var (name, body) in _all)
        {
            if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            try { body(); Console.WriteLine($"PASS {name}"); ++pass; }
            catch (Exception ex) { Console.WriteLine($"FAIL {name}: {ex.Message}"); ++fail; }
        }
        Console.WriteLine($"{pass} passed, {fail} failed");
        return fail == 0 ? 0 : 1;
    }

    private static void RegisterAll()
    {
        Tests.Add("smoke_dll_loads", () =>
            Check.That(typeof(BossMod.ActionID).Assembly != null, "BossModReborn.dll loads"));
        // later tasks append Register*() calls here
    }
}
```
Checks from later tasks live in `Tools/LogPlannerTests/Checks/<Unit>Checks.cs` as `static class <Unit>Checks { public static void Register() { Tests.Add(...); } }`, invoked from `RegisterAll()`.

- [ ] **Step 3: Generate the fixture** (uses the already-downloaded sample; re-download if absent)

Run:
```bash
curl -s "https://raalm.com/m-spec/data/spec_ranking_bard-bard_dancing-mad.json" -o /tmp/raalm_full.json 2>/dev/null || true
python3 - <<'EOF'
import json, pathlib
src = json.load(open('/tmp/raalm_full.json'))
src['reports'] = src['reports'][:1]
src['reports'][0]['fights'] = src['reports'][0]['fights'][:1]
out = pathlib.Path('Tools/LogPlannerTests/fixtures/raalm_trimmed.json')
out.parent.mkdir(parents=True, exist_ok=True)
out.write_text(json.dumps(src))
print(out.stat().st_size, 'bytes')
EOF
```
Expected: fixture file ~30-60 KB containing 1 report with 1 fight (bard has `casts`, 7 other players do not).

- [ ] **Step 4: Run the harness**

Run: `dotnet run --project Tools/LogPlannerTests`
Expected: `PASS smoke_dll_loads` … `1 passed, 0 failed`, exit 0.

- [ ] **Step 5: Commit**

```bash
git add Tools/LogPlannerTests
git commit -m "test: add LogPlanner console test harness and raalm fixture"
```

---

### Task 2: RaalmModels — DTOs + parser

**Files:**
- Create: `BossMod/LogPlanner/RaalmModels.cs`
- Create: `Tools/LogPlannerTests/Checks/RaalmModelsChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `RaalmModelsChecks.Register();`)

**Interfaces:**
- Produces:
  - `RaalmSpecRanking { string SpecSlug; string BossSlug; List<RaalmReport> Reports; static RaalmSpecRanking? Parse(Stream); }`
  - `RaalmReport { string ReportId; string Region; List<RaalmFight> Fights; }`
  - `RaalmFight { int FightId; long DurationMS; List<RaalmPlayer> Players; List<RaalmPhase> Phases; List<string> Composition; RaalmPlayer? RankedPlayer; }`
  - `RaalmPlayer { int SourceId; string Name; string ClassSlug; string SpecSlug; double Total; List<RaalmCast>? Casts; int DeathCount; }`
  - `RaalmPhase { long TimestampMS; string Name; }`
  - `RaalmCast { long SpellId; long TimestampMS; bool IsItem; uint ItemId; }` with `const long ItemIdBase = 0x2000000`

- [ ] **Step 1: Write failing checks**

`Tools/LogPlannerTests/Checks/RaalmModelsChecks.cs`:
```csharp
using BossMod.LogPlanner;

static class RaalmModelsChecks
{
    public static void Register()
    {
        Tests.Add("raalm_parse_fixture", () =>
        {
            using var s = File.OpenRead(Tests.FixturePath("raalm_trimmed.json"));
            var r = RaalmSpecRanking.Parse(s);
            Check.That(r != null, "fixture parses");
            Check.Eq("bard-bard", r!.SpecSlug, "spec slug");
            Check.Eq("dancing-mad", r.BossSlug, "boss slug");
            Check.Eq(1, r.Reports.Count, "report count");
            var f = r.Reports[0].Fights[0];
            Check.Eq(8, f.Players.Count, "player count");
            Check.Eq(8, f.Composition.Count, "comp count");
            Check.That(f.Phases.Count >= 2, "has phases");
            Check.That(f.DurationMS > 60_000, "duration plausible");
            var ranked = f.RankedPlayer;
            Check.That(ranked != null && ranked!.Casts!.Count > 100, "ranked player has casts");
            Check.Eq(1, f.Players.Count(p => p.Casts != null), "exactly one cast-detailed player");
        });
        Tests.Add("raalm_item_decode", () =>
        {
            var pot = new RaalmCast { SpellId = 34603667, TimestampMS = 114969 };
            Check.That(pot.IsItem, "pot is item");
            Check.Eq(1049235u, pot.ItemId, "HQ dex tincture id");
            var spell = new RaalmCast { SpellId = 118 };
            Check.That(!spell.IsItem, "spell not item");
        });
        Tests.Add("raalm_parse_garbage", () =>
        {
            using var s = new MemoryStream("{\"nope\": true}"u8.ToArray());
            var r = RaalmSpecRanking.Parse(s);
            Check.That(r == null || r.Reports.Count == 0, "garbage yields null or empty");
        });
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- raalm`
Expected: compile error — `BossMod.LogPlanner.RaalmSpecRanking` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/RaalmModels.cs`:
```csharp
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BossMod.LogPlanner;

// DTOs for raalm.com spec-ranking files (top ~100 FFLogs kills per spec per boss).
// Only the ranked spec's player carries a cast timeline; the other 7 players are summary-only.
public sealed class RaalmCast
{
    public const long ItemIdBase = 0x2000000; // fflogs encodes item use as 0x2000000 | itemId

    [JsonPropertyName("spell_id")] public long SpellId { get; set; }
    [JsonPropertyName("ts")] public long TimestampMS { get; set; }

    [JsonIgnore] public bool IsItem => SpellId >= ItemIdBase;
    [JsonIgnore] public uint ItemId => IsItem ? (uint)(SpellId - ItemIdBase) : 0u;
}

public sealed class RaalmPlayer
{
    [JsonPropertyName("source_id")] public int SourceId { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("class_slug")] public string ClassSlug { get; set; } = "";
    [JsonPropertyName("spec_slug")] public string SpecSlug { get; set; } = "";
    [JsonPropertyName("total")] public double Total { get; set; }
    [JsonPropertyName("casts")] public List<RaalmCast>? Casts { get; set; }
    [JsonPropertyName("deaths")] public List<JsonElement> Deaths { get; set; } = [];

    [JsonIgnore] public int DeathCount => Deaths.Count;
}

public sealed class RaalmPhase
{
    [JsonPropertyName("ts")] public long TimestampMS { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class RaalmFight
{
    [JsonPropertyName("fight_id")] public int FightId { get; set; }
    [JsonPropertyName("duration")] public long DurationMS { get; set; }
    [JsonPropertyName("players")] public List<RaalmPlayer> Players { get; set; } = [];
    [JsonPropertyName("phases")] public List<RaalmPhase> Phases { get; set; } = [];
    [JsonPropertyName("composition")] public List<string> Composition { get; set; } = [];

    [JsonIgnore] public RaalmPlayer? RankedPlayer => Players.Find(p => p.Casts != null);
}

public sealed class RaalmReport
{
    [JsonPropertyName("report_id")] public string ReportId { get; set; } = "";
    [JsonPropertyName("region")] public string Region { get; set; } = "";
    [JsonPropertyName("fights")] public List<RaalmFight> Fights { get; set; } = [];
}

public sealed class RaalmSpecRanking
{
    public static readonly JsonSerializerOptions Options = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    [JsonPropertyName("spec_slug")] public string SpecSlug { get; set; } = "";
    [JsonPropertyName("boss_slug")] public string BossSlug { get; set; } = "";
    [JsonPropertyName("reports")] public List<RaalmReport> Reports { get; set; } = [];

    public static RaalmSpecRanking? Parse(Stream stream)
    {
        try
        {
            return JsonSerializer.Deserialize<RaalmSpecRanking>(stream, Options);
        }
        catch (JsonException ex)
        {
            Service.Log($"[LogPlanner] failed to parse raalm json: {ex.Message}");
            return null;
        }
    }
}
```
Also register in `Program.cs` `RegisterAll()`: add `RaalmModelsChecks.Register();` after the smoke test.

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- raalm`
Expected: `PASS raalm_parse_fixture`, `PASS raalm_item_decode`, `PASS raalm_parse_garbage`, 0 failed.
Note: if `raalm_parse_garbage` fails because deserialize returns a non-null object with default fields, the `r.Reports.Count == 0` arm covers it — the check accepts either.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/RaalmModels.cs Tools/LogPlannerTests
git commit -m "feat: raalm spec-ranking DTOs and parser"
```

---

### Task 3: RaalmSlugs — job/encounter slug tables + URL builder

**Files:**
- Create: `BossMod/LogPlanner/RaalmSlugs.cs`
- Create: `Tools/LogPlannerTests/Checks/RaalmSlugsChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `RaalmSlugsChecks.Register();`)

**Interfaces:**
- Consumes: `BossMod.Class` enum.
- Produces:
  - `static class RaalmSlugs { static string? SpecSlug(Class cls); static string? BossSlug(Type encounter); static string Url(string specSlug, string bossSlug); static IReadOnlyDictionary<string, Class> ClassBySpecSlug; }`
  - Boss slugs are looked up by `encounter.FullName`; unknown encounters return null (the UI lets the user type a slug manually — Task 13).

- [ ] **Step 1: Write failing checks**

`Tools/LogPlannerTests/Checks/RaalmSlugsChecks.cs`:
```csharp
using BossMod;
using BossMod.LogPlanner;

static class RaalmSlugsChecks
{
    public static void Register()
    {
        Tests.Add("slugs_all_combat_jobs", () =>
        {
            Class[] jobs = [Class.PLD, Class.WAR, Class.DRK, Class.GNB, Class.WHM, Class.SCH,
                Class.AST, Class.SGE, Class.MNK, Class.DRG, Class.NIN, Class.SAM, Class.RPR,
                Class.VPR, Class.BRD, Class.MCH, Class.DNC, Class.BLM, Class.SMN, Class.RDM,
                Class.PCT];
            foreach (var j in jobs)
                Check.That(RaalmSlugs.SpecSlug(j) != null, $"spec slug for {j}");
            Check.Eq("bard-bard", RaalmSlugs.SpecSlug(Class.BRD)!, "bard slug");
            Check.Eq("darkknight-darkknight", RaalmSlugs.SpecSlug(Class.DRK)!, "drk slug");
            Check.That(RaalmSlugs.SpecSlug(Class.None) == null, "no slug for None");
        });
        Tests.Add("slugs_reverse_lookup", () =>
        {
            Check.Eq(Class.SGE, RaalmSlugs.ClassBySpecSlug["sage-sage"], "reverse sage");
            Check.Eq(Class.PLD, RaalmSlugs.ClassBySpecSlug["paladin-paladin"], "reverse pld");
        });
        Tests.Add("slugs_url", () => Check.Eq(
            "https://raalm.com/m-spec/data/spec_ranking_bard-bard_dancing-mad.json",
            RaalmSlugs.Url("bard-bard", "dancing-mad"), "url"));
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- slugs`
Expected: compile error — `RaalmSlugs` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/RaalmSlugs.cs`:
```csharp
namespace BossMod.LogPlanner;

// raalm.com slug tables. Spec slugs follow "{englishjobname}-{englishjobname}".
// Boss slugs are per-encounter and must be curated; unknown encounters fall back to a
// user-typed slug in the planner UI.
public static class RaalmSlugs
{
    private static readonly Dictionary<Class, string> _specByClass = new()
    {
        [Class.PLD] = "paladin-paladin", [Class.WAR] = "warrior-warrior",
        [Class.DRK] = "darkknight-darkknight", [Class.GNB] = "gunbreaker-gunbreaker",
        [Class.WHM] = "whitemage-whitemage", [Class.SCH] = "scholar-scholar",
        [Class.AST] = "astrologian-astrologian", [Class.SGE] = "sage-sage",
        [Class.MNK] = "monk-monk", [Class.DRG] = "dragoon-dragoon",
        [Class.NIN] = "ninja-ninja", [Class.SAM] = "samurai-samurai",
        [Class.RPR] = "reaper-reaper", [Class.VPR] = "viper-viper",
        [Class.BRD] = "bard-bard", [Class.MCH] = "machinist-machinist",
        [Class.DNC] = "dancer-dancer", [Class.BLM] = "blackmage-blackmage",
        [Class.SMN] = "summoner-summoner", [Class.RDM] = "redmage-redmage",
        [Class.PCT] = "pictomancer-pictomancer",
    };

    // key: boss module Type.FullName. Extend as encounters get raalm coverage.
    private static readonly Dictionary<string, string> _bossByEncounter = new()
    {
        // ["BossMod.Dawntrail.Ultimate.DMU.DMU"] = "dancing-mad", // enable once module lands
    };

    public static IReadOnlyDictionary<string, Class> ClassBySpecSlug { get; } =
        _specByClass.ToDictionary(kv => kv.Value, kv => kv.Key);

    public static string? SpecSlug(Class cls) => _specByClass.GetValueOrDefault(cls);
    public static string? BossSlug(Type encounter) =>
        encounter.FullName is var fn && fn != null ? _bossByEncounter.GetValueOrDefault(fn) : null;
    public static string Url(string specSlug, string bossSlug) =>
        $"https://raalm.com/m-spec/data/spec_ranking_{specSlug}_{bossSlug}.json";
}
```
Verify the exact `Class` enum member names against `BossMod/Data/ClassRole.cs` (e.g. base-class aliases like `GLA`) — the table must use the *job* values that `player.Class` reports at level cap.

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- slugs`
Expected: 3 PASS, 0 failed.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/RaalmSlugs.cs Tools/LogPlannerTests
git commit -m "feat: raalm slug tables and url builder"
```

---

### Task 4: RaalmClient — fetch + disk cache

**Files:**
- Create: `BossMod/LogPlanner/RaalmClient.cs`
- Create: `Tools/LogPlannerTests/Checks/RaalmClientChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `RaalmClientChecks.Register();`)

**Interfaces:**
- Consumes: `RaalmSpecRanking.Parse`, `RaalmSlugs.Url`.
- Produces:
  - `sealed record class RaalmFetchResult(RaalmSpecRanking? Data, DateTime? FetchedAtUtc, string? Error)` — `Data != null` with non-null `Error` means stale cache was used.
  - `sealed class RaalmClient(string cacheDir) : IDisposable { Task<RaalmFetchResult> GetRankingAsync(string specSlug, string bossSlug, bool forceRefresh = false); Func<string, Task<byte[]>>? FetchOverride; static TimeSpan CacheTTL; }`
  - Tests inject `FetchOverride`; production leaves it null (real `HttpClient`).

- [ ] **Step 1: Write failing checks**

`Tools/LogPlannerTests/Checks/RaalmClientChecks.cs`:
```csharp
using BossMod.LogPlanner;

static class RaalmClientChecks
{
    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "logplanner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    public static void Register()
    {
        Tests.Add("client_fetch_writes_cache", () =>
        {
            var dir = TempDir();
            using var c = new RaalmClient(dir)
            {
                FetchOverride = _ => Task.FromResult(File.ReadAllBytes(Tests.FixturePath("raalm_trimmed.json"))),
            };
            var r = c.GetRankingAsync("bard-bard", "dancing-mad").GetAwaiter().GetResult();
            Check.That(r.Data != null && r.Error == null, "fetch ok");
            Check.That(File.Exists(Path.Combine(dir, "spec_ranking_bard-bard_dancing-mad.json")), "cached");
        });
        Tests.Add("client_cache_hit_skips_fetch", () =>
        {
            var dir = TempDir();
            var calls = 0;
            using var c = new RaalmClient(dir)
            {
                FetchOverride = _ => { ++calls; return Task.FromResult(File.ReadAllBytes(Tests.FixturePath("raalm_trimmed.json"))); },
            };
            c.GetRankingAsync("bard-bard", "dancing-mad").GetAwaiter().GetResult();
            c.GetRankingAsync("bard-bard", "dancing-mad").GetAwaiter().GetResult();
            Check.Eq(1, calls, "second call served from cache");
        });
        Tests.Add("client_stale_fallback_on_error", () =>
        {
            var dir = TempDir();
            var path = Path.Combine(dir, "spec_ranking_bard-bard_dancing-mad.json");
            File.Copy(Tests.FixturePath("raalm_trimmed.json"), path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromDays(30)); // expired
            using var c = new RaalmClient(dir)
            {
                FetchOverride = _ => Task.FromException<byte[]>(new HttpRequestException("offline")),
            };
            var r = c.GetRankingAsync("bard-bard", "dancing-mad").GetAwaiter().GetResult();
            Check.That(r.Data != null, "stale cache still parsed");
            Check.That(r.Error != null, "error surfaced");
            Check.That(r.FetchedAtUtc < DateTime.UtcNow - TimeSpan.FromDays(29), "age reported");
        });
        Tests.Add("client_error_no_cache", () =>
        {
            using var c = new RaalmClient(TempDir())
            {
                FetchOverride = _ => Task.FromException<byte[]>(new HttpRequestException("offline")),
            };
            var r = c.GetRankingAsync("bard-bard", "dancing-mad").GetAwaiter().GetResult();
            Check.That(r.Data == null && r.Error != null, "hard failure surfaces error");
        });
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- client`
Expected: compile error — `RaalmClient` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/RaalmClient.cs`:
```csharp
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace BossMod.LogPlanner;

public sealed record class RaalmFetchResult(RaalmSpecRanking? Data, DateTime? FetchedAtUtc, string? Error);

// Downloads raalm spec-ranking files with a disk cache. Files are ~3.4MB each and change rarely,
// so default TTL is generous; the UI exposes force-refresh. Must be called off the framework
// thread (the UI wraps calls in Task.Run).
public sealed class RaalmClient(string cacheDir) : IDisposable
{
    public static readonly TimeSpan CacheTTL = TimeSpan.FromDays(7);

    // test seam: replaces the real HTTP GET; production leaves null
    public Func<string, Task<byte[]>>? FetchOverride;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public string CachePath(string specSlug, string bossSlug) =>
        Path.Combine(cacheDir, $"spec_ranking_{specSlug}_{bossSlug}.json");

    public async Task<RaalmFetchResult> GetRankingAsync(string specSlug, string bossSlug, bool forceRefresh = false)
    {
        var path = CachePath(specSlug, bossSlug);
        var haveCache = File.Exists(path);
        var fresh = haveCache && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow - CacheTTL;
        string? error = null;

        if (forceRefresh || !fresh)
        {
            var url = RaalmSlugs.Url(specSlug, bossSlug);
            try
            {
                var bytes = await (FetchOverride?.Invoke(url) ?? _http.GetByteArrayAsync(url)).ConfigureAwait(false);
                Directory.CreateDirectory(cacheDir);
                await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
                haveCache = true;
            }
            catch (Exception ex)
            {
                error = $"{url}: {ex.Message}";
                Service.Log($"[LogPlanner] fetch failed, {(haveCache ? "using stale cache" : "no cache")}: {error}");
            }
        }

        if (!haveCache)
            return new(null, null, error);

        await using var stream = File.OpenRead(path);
        var data = RaalmSpecRanking.Parse(stream);
        if (data == null && error == null)
            error = $"{path}: cached file failed to parse";
        return new(data, File.GetLastWriteTimeUtc(path), error);
    }

    public void Dispose() => _http.Dispose();
}
```

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- client`
Expected: 4 PASS, 0 failed.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/RaalmClient.cs Tools/LogPlannerTests
git commit -m "feat: raalm client with disk cache and stale fallback"
```

---

### Task 5: LogCandidateSelector — join, scoring, fill-ins

**Files:**
- Create: `BossMod/LogPlanner/LogCandidateSelector.cs`
- Create: `Tools/LogPlannerTests/Checks/SelectorChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `SelectorChecks.Register();`)

**Interfaces:**
- Consumes: `RaalmSpecRanking`, `RaalmSlugs.SpecSlug/ClassBySpecSlug`.
- Produces:
  - `sealed record class LogCandidate(string ReportId, int FightId, long DurationMS, List<string> Composition, Dictionary<Class, RaalmFight> FightByClass) { int Coverage; int CompMatch; }`
  - `static class LogCandidateSelector { static List<LogCandidate> Rank(IReadOnlyDictionary<Class, RaalmSpecRanking> files, IReadOnlyList<Class> party); static Dictionary<Class, (string ReportId, RaalmFight Fight)> FillIns(IReadOnlyDictionary<Class, RaalmSpecRanking> files, IReadOnlyList<Class> party, LogCandidate chosen); static int CompMatchScore(IReadOnlyList<string> composition, IReadOnlyList<Class> party); }`
  - Only fights whose ranked player is death-free participate. Rank order: `Coverage` desc, `CompMatch` desc, `DurationMS` asc.

- [ ] **Step 1: Write failing checks**

`Tools/LogPlannerTests/Checks/SelectorChecks.cs`:
```csharp
using BossMod;
using BossMod.LogPlanner;
using System.Text.Json;

static class SelectorChecks
{
    // build a synthetic spec-ranking file for one job with given (reportId, fightId, comp, deaths)
    private static RaalmSpecRanking File_(string spec, params (string Rep, int Fight, string[] Comp, int Deaths)[] fights)
        => new()
        {
            SpecSlug = spec,
            Reports = [.. fights.GroupBy(f => f.Rep).Select(g => new RaalmReport
            {
                ReportId = g.Key,
                Fights = [.. g.Select(f => new RaalmFight
                {
                    FightId = f.Fight,
                    DurationMS = 1_000_000,
                    Composition = [.. f.Comp],
                    Players = [new RaalmPlayer
                    {
                        ClassSlug = spec.Split('-')[0], SpecSlug = spec,
                        Casts = [new RaalmCast { SpellId = 118, TimestampMS = 100 }],
                        Deaths = [.. Enumerable.Repeat(JsonDocument.Parse("{}").RootElement, f.Deaths)],
                    }],
                })],
            })],
        };

    private static readonly string[] CompAB = ["bard-bard", "sage-sage"];

    public static void Register()
    {
        Tests.Add("selector_joins_across_files", () =>
        {
            var files = new Dictionary<Class, RaalmSpecRanking>
            {
                [Class.BRD] = File_("bard-bard", ("R1", 7, CompAB, 0), ("R2", 1, CompAB, 0)),
                [Class.SGE] = File_("sage-sage", ("R1", 7, CompAB, 0)),
            };
            var ranked = LogCandidateSelector.Rank(files, [Class.BRD, Class.SGE]);
            Check.That(ranked.Count >= 2, "both reports are candidates");
            Check.Eq("R1", ranked[0].ReportId, "joined report ranks first");
            Check.Eq(2, ranked[0].Coverage, "R1 covers both jobs");
            Check.Eq(1, ranked[1].Coverage, "R2 covers one job");
        });
        Tests.Add("selector_skips_deaths", () =>
        {
            var files = new Dictionary<Class, RaalmSpecRanking>
            {
                [Class.BRD] = File_("bard-bard", ("R1", 7, CompAB, 2), ("R2", 1, CompAB, 0)),
            };
            var ranked = LogCandidateSelector.Rank(files, [Class.BRD]);
            Check.Eq(1, ranked.Count, "death fight excluded");
            Check.Eq("R2", ranked[0].ReportId, "death-free fight kept");
        });
        Tests.Add("selector_comp_match_multiset", () =>
        {
            string[] comp = ["bard-bard", "bard-bard", "sage-sage"];
            Check.Eq(2, LogCandidateSelector.CompMatchScore(comp, [Class.BRD, Class.BRD]), "dup jobs count twice");
            Check.Eq(1, LogCandidateSelector.CompMatchScore(comp, [Class.BRD, Class.WAR]), "missing job no credit");
        });
        Tests.Add("selector_fillins", () =>
        {
            var files = new Dictionary<Class, RaalmSpecRanking>
            {
                [Class.BRD] = File_("bard-bard", ("R1", 7, CompAB, 0)),
                [Class.SGE] = File_("sage-sage", ("R9", 3, CompAB, 0)),
            };
            var ranked = LogCandidateSelector.Rank(files, [Class.BRD, Class.SGE]);
            var chosen = ranked[0]; // R1, covers BRD only
            var fill = LogCandidateSelector.FillIns(files, [Class.BRD, Class.SGE], chosen);
            Check.Eq(1, fill.Count, "one fill-in needed");
            Check.Eq("R9", fill[Class.SGE].ReportId, "sage filled from own file");
        });
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- selector`
Expected: compile error — `LogCandidateSelector` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/LogCandidateSelector.cs`:
```csharp
namespace BossMod.LogPlanner;

public sealed record class LogCandidate(
    string ReportId, int FightId, long DurationMS, List<string> Composition,
    Dictionary<Class, RaalmFight> FightByClass)
{
    public int Coverage => FightByClass.Count;
    public int CompMatch; // filled by Rank against the requesting party
}

// Joins per-spec ranking files on (report, fight) and ranks kills for a specific party.
public static class LogCandidateSelector
{
    public static List<LogCandidate> Rank(
        IReadOnlyDictionary<Class, RaalmSpecRanking> files, IReadOnlyList<Class> party)
    {
        Dictionary<(string, int), LogCandidate> byKey = [];
        foreach (var (cls, file) in files)
        {
            foreach (var report in file.Reports)
            {
                foreach (var fight in report.Fights)
                {
                    if (fight.RankedPlayer is not { DeathCount: 0 })
                        continue;
                    var key = (report.ReportId, fight.FightId);
                    if (!byKey.TryGetValue(key, out var cand))
                        byKey[key] = cand = new(report.ReportId, fight.FightId, fight.DurationMS,
                            fight.Composition, []);
                    cand.FightByClass[cls] = fight;
                }
            }
        }
        var result = byKey.Values.ToList();
        foreach (var c in result)
            c.CompMatch = CompMatchScore(c.Composition, party);
        result.Sort((a, b) => b.Coverage != a.Coverage ? b.Coverage - a.Coverage
            : b.CompMatch != a.CompMatch ? b.CompMatch - a.CompMatch
            : a.DurationMS.CompareTo(b.DurationMS));
        return result;
    }

    public static Dictionary<Class, (string ReportId, RaalmFight Fight)> FillIns(
        IReadOnlyDictionary<Class, RaalmSpecRanking> files, IReadOnlyList<Class> party,
        LogCandidate chosen)
    {
        Dictionary<Class, (string, RaalmFight)> result = [];
        foreach (var cls in party.Distinct())
        {
            if (chosen.FightByClass.ContainsKey(cls) || !files.TryGetValue(cls, out var file))
                continue;
            (string, RaalmFight)? best = null;
            var bestScore = (-1, long.MaxValue);
            foreach (var report in file.Reports)
            {
                foreach (var fight in report.Fights)
                {
                    if (fight.RankedPlayer is not { DeathCount: 0 })
                        continue;
                    var score = (CompMatchScore(fight.Composition, party), fight.DurationMS);
                    if (score.Item1 > bestScore.Item1
                        || score.Item1 == bestScore.Item1 && score.Item2 < bestScore.Item2)
                    {
                        bestScore = score;
                        best = (report.ReportId, fight);
                    }
                }
            }
            if (best != null)
                result[cls] = best.Value;
        }
        return result;
    }

    public static int CompMatchScore(IReadOnlyList<string> composition, IReadOnlyList<Class> party)
    {
        List<Class> pool = [.. composition
            .Select(s => RaalmSlugs.ClassBySpecSlug.GetValueOrDefault(s))
            .Where(c => c != Class.None)];
        var score = 0;
        foreach (var cls in party)
        {
            if (pool.Remove(cls)) // multiset: each comp slot consumable once
                ++score;
        }
        return score;
    }
}
```

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- selector`
Expected: 4 PASS, 0 failed.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/LogCandidateSelector.cs Tools/LogPlannerTests
git commit -m "feat: log candidate join, scoring and per-job fill-ins"
```

---

### Task 6: LogActionMapper — ActionID → (module, track, option)

**Files:**
- Create: `BossMod/LogPlanner/LogActionMapper.cs`
- Create: `Tools/LogPlannerTests/Checks/MapperChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `MapperChecks.Register();`)

**Interfaces:**
- Consumes: `RotationModuleRegistry.Modules` (`Dictionary<Type, Entry(RotationModuleDefinition Definition, Func<...> Builder)>`), `StrategyConfigTrack { Options, AssociatedActions }` (track-level!), `StrategyOption { Cooldown, Effect, MinLevel, MaxLevel, SupportedTargets, InternalName }`, `ActionID`.
- Produces:
  - `sealed record class TrackBinding(Type ModuleType, RotationModuleDefinition Definition, int ConfigIndex, StrategyConfigTrack Track, bool IsUtility)`
  - `sealed record class MappedAction(TrackBinding Binding, int OptionIndex, StrategyOption Option, bool Ambiguous)`
  - `sealed class LogActionMapper { LogActionMapper(Class cls, int level, Type standardModuleType); MappedAction? Resolve(ActionID action); MappedAction? ResolvePotion(); IReadOnlyList<Type> ModuleTypes; }`
  - `ModuleTypes` = the module stack the generated plan must include (utility module(s) + `standardModuleType`), in `Definition.Order` order.

- [ ] **Step 1: Write failing checks**

Checks use the real registry (loaded from the DLL) with WAR — its utility module tracks are stable reference data (`ClassWARUtility`: Vengeance track has options None/Vengeance/Damnation with associated actions Vengeance, Damnation).

`Tools/LogPlannerTests/Checks/MapperChecks.cs`:
```csharp
using BossMod;
using BossMod.Autorotation;
using BossMod.LogPlanner;

static class MapperChecks
{
    private static Type StandardWarModule() =>
        RotationModuleRegistry.Modules.Keys.First(t =>
            RotationModuleRegistry.Modules[t].Definition.Classes[(int)Class.WAR]
            && !RotationModuleRegistry.Modules[t].Definition.DisplayName.StartsWith("Utility:", StringComparison.Ordinal));

    public static void Register()
    {
        Tests.Add("mapper_defensive_resolves_to_utility", () =>
        {
            var m = new LogActionMapper(Class.WAR, 100, StandardWarModule());
            var holmgang = m.Resolve(ActionID.MakeSpell(WAR.AID.Holmgang));
            Check.That(holmgang != null, "holmgang mapped");
            Check.That(holmgang!.Binding.IsUtility, "holmgang bound to utility module");
            Check.That(holmgang.OptionIndex > 0, "non-disabled option chosen");
        });
        Tests.Add("mapper_level_gated_option", () =>
        {
            var m = new LogActionMapper(Class.WAR, 100, StandardWarModule());
            var dmn = m.Resolve(ActionID.MakeSpell(WAR.AID.Damnation)); // 92+ upgrade of Vengeance
            Check.That(dmn != null, "damnation mapped");
            Check.Eq("Damnation", dmn!.Option.InternalName, "level 100 picks Damnation option");
        });
        Tests.Add("mapper_unknown_action_null", () =>
        {
            var m = new LogActionMapper(Class.WAR, 100, StandardWarModule());
            Check.That(m.Resolve(new ActionID(ActionType.Spell, 999999u)) == null, "unknown → null");
        });
        Tests.Add("mapper_module_stack", () =>
        {
            var std = StandardWarModule();
            var m = new LogActionMapper(Class.WAR, 100, std);
            Check.That(m.ModuleTypes.Contains(std), "stack contains standard module");
            Check.That(m.ModuleTypes.Any(t =>
                RotationModuleRegistry.Modules[t].Definition.DisplayName.StartsWith("Utility:", StringComparison.Ordinal)),
                "stack contains utility module");
        });
    }
}
```
If `WAR.AID` lives in a different namespace than `BossMod`, fix the `using` accordingly (check `BossMod/ActionQueue/Tanks/WAR.cs` for the enum's namespace).

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- mapper`
Expected: compile error — `LogActionMapper` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/LogActionMapper.cs`:
```csharp
using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record class TrackBinding(
    Type ModuleType, RotationModuleDefinition Definition, int ConfigIndex,
    StrategyConfigTrack Track, bool IsUtility);

public sealed record class MappedAction(
    TrackBinding Binding, int OptionIndex, StrategyOption Option, bool Ambiguous);

// Reverse index from log cast ActionIDs to plannable strategy tracks. AssociatedActions is
// track-level metadata; the option inside a track is resolved by level bounds, using the
// convention that AssociatedActions[i] corresponds to Options[i+1] when counts line up
// (option 0 is always the "do not use" default).
public sealed class LogActionMapper
{
    private readonly int _level;
    private readonly Dictionary<ActionID, List<(TrackBinding Binding, int AssocIndex)>> _index = [];
    private readonly TrackBinding? _potionTrack;

    public List<Type> ModuleTypes { get; } = [];

    public LogActionMapper(Class cls, int level, Type standardModuleType)
    {
        _level = level;
        foreach (var (type, entry) in RotationModuleRegistry.Modules)
        {
            var def = entry.Definition;
            if (!def.Classes[(int)cls])
                continue;
            var isUtility = def.DisplayName.StartsWith("Utility:", StringComparison.Ordinal)
                || def.Category.Contains("Utility", StringComparison.OrdinalIgnoreCase);
            if (!isUtility && type != standardModuleType)
                continue;
            ModuleTypes.Add(type);
            for (var ci = 0; ci < def.Configs.Count; ++ci)
            {
                if (def.Configs[ci] is not StrategyConfigTrack track)
                    continue;
                var binding = new TrackBinding(type, def, ci, track, isUtility);
                if (!isUtility && _potionTrack == null
                    && track.AssociatedActions.Any(a => a.Type == ActionType.Item))
                    _potionTrack = binding;
                for (var ai = 0; ai < track.AssociatedActions.Count; ++ai)
                    _index.GetOrAdd(track.AssociatedActions[ai]).Add((binding, ai));
            }
        }
        ModuleTypes.Sort((a, b) => RotationModuleRegistry.Modules[a].Definition.Order
            .CompareTo(RotationModuleRegistry.Modules[b].Definition.Order));
        _potionTrack ??= FindPotionTrackByName(standardModuleType);
    }

    public MappedAction? Resolve(ActionID action)
    {
        if (!_index.TryGetValue(action, out var bindings))
            return null;
        // defensive actions can be claimed by both utility and standard modules - prefer utility
        var (binding, assocIndex) = bindings.Find(b => b.Binding.IsUtility) is { Binding: not null } u
            ? u : bindings[0];
        return ResolveOption(binding, assocIndex);
    }

    // any potion item cast maps to the standard module's potion track regardless of grade
    public MappedAction? ResolvePotion() =>
        _potionTrack != null ? ResolveOption(_potionTrack, assocIndex: 0) : null;

    private MappedAction? ResolveOption(TrackBinding binding, int assocIndex)
    {
        var opts = binding.Track.Options;
        // convention: AssociatedActions[i] <-> Options[i+1]; validated by level bounds
        if (binding.Track.AssociatedActions.Count == opts.Count - 1)
        {
            var byConvention = opts[assocIndex + 1];
            if (_level >= byConvention.MinLevel && _level <= byConvention.MaxLevel)
                return new(binding, assocIndex + 1, byConvention, Ambiguous: false);
        }
        List<int> valid = [];
        for (var i = 1; i < opts.Count; ++i)
        {
            if (_level >= opts[i].MinLevel && _level <= opts[i].MaxLevel)
                valid.Add(i);
        }
        return valid.Count switch
        {
            0 => null,
            1 => new(binding, valid[0], opts[valid[0]], Ambiguous: false),
            _ => new(binding, valid[0], opts[valid[0]], Ambiguous: true),
        };
    }

    private TrackBinding? FindPotionTrackByName(Type standardModuleType)
    {
        if (!RotationModuleRegistry.Modules.TryGetValue(standardModuleType, out var entry))
            return null;
        var def = entry.Definition;
        for (var ci = 0; ci < def.Configs.Count; ++ci)
        {
            if (def.Configs[ci] is StrategyConfigTrack t
                && t.InternalName.Contains("Potion", StringComparison.OrdinalIgnoreCase))
                return new(standardModuleType, def, ci, t, IsUtility: false);
        }
        return null;
    }
}
```
If `Dictionary` lacks a `GetOrAdd` extension in this codebase, check `BossMod/Util` for the existing helper (`Utils.GetOrAdd` or similar — `PlanDatabase.cs:117` uses one); reuse it rather than adding a new one.

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- mapper`
Expected: 4 PASS, 0 failed. If `mapper_level_gated_option` fails because the convention branch mis-selects, inspect `ClassWARUtility.Definition()` option order and fix `ResolveOption`, not the test.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/LogActionMapper.cs Tools/LogPlannerTests
git commit -m "feat: map log cast actions to strategy tracks and options"
```

---

### Task 7: LogHoldDetector — offensive-hold detection (pure)

**Files:**
- Create: `BossMod/LogPlanner/LogHoldDetector.cs`
- Create: `Tools/LogPlannerTests/Checks/HoldChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `HoldChecks.Register();`)

**Interfaces:**
- Produces: `static class LogHoldDetector { const float ThresholdSeconds = 10f; const float OpenerSlackSeconds = 20f; static List<int> DetectHolds(IReadOnlyList<long> useTimestampsMS, float cooldownSeconds); }` — returns indices into the timestamp list of uses that were meaningfully delayed (these become plan entries; on-CD uses emit nothing).

- [ ] **Step 1: Write failing checks**

`Tools/LogPlannerTests/Checks/HoldChecks.cs`:
```csharp
using BossMod.LogPlanner;

static class HoldChecks
{
    public static void Register()
    {
        Tests.Add("holds_on_cd_usage_empty", () =>
        {
            long[] ts = [5_000, 126_000, 247_000]; // 120s CD used within threshold
            Check.Eq(0, LogHoldDetector.DetectHolds(ts, 120f).Count, "on-cd usage → no holds");
        });
        Tests.Add("holds_detects_delayed_use", () =>
        {
            long[] ts = [5_000, 180_000]; // 2nd use 175s after 1st, 120+10 exceeded
            var holds = LogHoldDetector.DetectHolds(ts, 120f);
            Check.Eq(1, holds.Count, "one hold");
            Check.Eq(1, holds[0], "second use is the held one");
        });
        Tests.Add("holds_late_first_use", () =>
        {
            long[] ts = [45_000]; // first use past 10+20s opener slack
            var holds = LogHoldDetector.DetectHolds(ts, 120f);
            Check.Eq(1, holds.Count, "late opener flagged");
            Check.Eq(0, holds[0], "first use held");
        });
        Tests.Add("holds_zero_cooldown_skipped", () =>
        {
            long[] ts = [5_000, 500_000];
            Check.Eq(0, LogHoldDetector.DetectHolds(ts, 0f).Count, "no CD metadata → skip");
        });
        Tests.Add("holds_empty_input", () =>
            Check.Eq(0, LogHoldDetector.DetectHolds([], 120f).Count, "empty in, empty out"));
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- holds`
Expected: compile error — `LogHoldDetector` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/LogHoldDetector.cs`:
```csharp
namespace BossMod.LogPlanner;

// Flags offensive cooldown uses that top logs deliberately delayed (burst re-alignment around
// phase transitions). On-cooldown usage produces no plan entries - autorotation already does that.
public static class LogHoldDetector
{
    public const float ThresholdSeconds = 10f;
    public const float OpenerSlackSeconds = 20f;

    public static List<int> DetectHolds(IReadOnlyList<long> useTimestampsMS, float cooldownSeconds)
    {
        List<int> result = [];
        if (cooldownSeconds <= 0 || useTimestampsMS.Count == 0)
            return result;
        if (useTimestampsMS[0] > (ThresholdSeconds + OpenerSlackSeconds) * 1000)
            result.Add(0);
        for (var i = 1; i < useTimestampsMS.Count; ++i)
        {
            if (useTimestampsMS[i] - useTimestampsMS[i - 1] > (cooldownSeconds + ThresholdSeconds) * 1000)
                result.Add(i);
        }
        return result;
    }
}
```

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- holds`
Expected: 5 PASS, 0 failed.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/LogHoldDetector.cs Tools/LogPlannerTests
git commit -m "feat: offensive cooldown hold detection"
```

---

### Task 8: LogTimeAnchor — ms → (StateID, delay)

**Files:**
- Create: `BossMod/LogPlanner/LogTimeAnchor.cs`
- Create: `Tools/LogPlannerTests/Checks/AnchorChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `AnchorChecks.Register();`)

**Interfaces:**
- Consumes: `StateMachine` (`Phases`, `Phase(State initial, string name, float expectedDuration)`, `State { ID, Duration, Name, NextStates, EndHint }`), `StateMachineTree` (`Phases[].StartTime/Duration/MaxTime`, `ApplyTimings(List<float>?)`, `AbsoluteTimeToNodeAndDelay(float, List<int>)`, `Nodes`), `RaalmPhase`.
- Produces:
  - `sealed record class AnchoredTime(uint StateID, float Delay, bool Clamped, bool WholeFightFallback)`
  - `sealed class LogTimeAnchor { LogTimeAnchor(StateMachine sm, IReadOnlyList<RaalmPhase> logPhases, long fightDurationMS); AnchoredTime Anchor(long castTsMS); List<float> PlanPhaseDurations; bool PhaseAligned; }`
  - Semantics: when `logPhases.Count == tree.Phases.Count`, per-phase re-basing with `ApplyTimings` fed the log's actual phase durations (so `PlanPhaseDurations` also becomes the generated plan's `PhaseDurations`); otherwise whole-fight offset with `WholeFightFallback = true` on every result.

- [ ] **Step 1: Write failing checks**

The synthetic state machine: 2 phases; P1 = two 10s states (`0x00000001`, `0x00000002`), P2 = one 30s state (`0x01000001`). `StateMachine.State`/`Phase` are plain constructible classes.

`Tools/LogPlannerTests/Checks/AnchorChecks.cs`:
```csharp
using BossMod;
using BossMod.LogPlanner;

static class AnchorChecks
{
    private static StateMachine BuildSM()
    {
        StateMachine.State s2 = new() { ID = 0x00000002u, Duration = 10, Name = "S2" };
        StateMachine.State s1 = new() { ID = 0x00000001u, Duration = 10, Name = "S1", NextStates = [s2] };
        StateMachine.State s3 = new() { ID = 0x01000001u, Duration = 30, Name = "S3" };
        return new([new(s1, "P1", 20), new(s3, "P2", 30)]);
    }

    private static List<RaalmPhase> LogPhases(params (long Ts, string Name)[] ps) =>
        [.. ps.Select(p => new RaalmPhase { TimestampMS = p.Ts, Name = p.Name })];

    public static void Register()
    {
        Tests.Add("anchor_phase_aligned_basic", () =>
        {
            // log phases: P1 at 0, P2 at 25s (log P1 ran 25s vs module's expected 20)
            var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
            Check.That(a.PhaseAligned, "aligned");
            var r = a.Anchor(5_000); // 5s into P1 → inside S1 (0..10)
            Check.Eq(0x00000001u, r.StateID, "early P1 cast anchors to S1");
            Check.That(!r.WholeFightFallback && !r.Clamped, "clean anchor");
            var r2 = a.Anchor(15_000); // 15s into P1 → S2 (10..20)
            Check.Eq(0x00000002u, r2.StateID, "later P1 cast anchors to S2");
            Check.Eq(5f, MathF.Round(r2.Delay), "delay within S2");
        });
        Tests.Add("anchor_phase_rebase", () =>
        {
            var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
            var r = a.Anchor(30_000); // 5s after log P2 start → 5s into module P2 → S3
            Check.Eq(0x01000001u, r.StateID, "P2 cast anchors to S3");
            Check.Eq(5f, MathF.Round(r.Delay), "offset from phase start, not from pull");
        });
        Tests.Add("anchor_overrun_clamps", () =>
        {
            var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
            var r = a.Anchor(24_000); // 24s into log P1, module P1 max 20s → clamp into last P1 state
            Check.Eq(0x00000002u, r.StateID, "clamped to last P1 state");
            Check.That(r.Clamped, "flagged clamped");
        });
        Tests.Add("anchor_mismatch_fallback", () =>
        {
            var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "OnlyPhase")), 60_000);
            Check.That(!a.PhaseAligned, "not aligned");
            var r = a.Anchor(15_000);
            Check.That(r.WholeFightFallback, "fallback flagged");
            Check.Eq(0x00000002u, r.StateID, "raw offset walk still lands in tree");
        });
        Tests.Add("anchor_plan_phase_durations", () =>
        {
            var a = new LogTimeAnchor(BuildSM(), LogPhases((1, "P1"), (25_000, "P2")), 60_000);
            Check.Eq(2, a.PlanPhaseDurations.Count, "one duration per phase");
            Check.Eq(20f, a.PlanPhaseDurations[0], "log 25s capped at module MaxTime 20");
            Check.Eq(30f, MathF.Round(a.PlanPhaseDurations[1]), "P2 duration from log tail (35s) capped at 30");
        });
    }
}
```
If `StateMachine.State` initialization differs (e.g. required ctor args) adjust `BuildSM` to the actual shape from `BossMod/BossModule/StateMachine.cs:37-48` — fields are settable, ctor is parameterless per current source. `StateMachine`'s ctor takes `List<Phase>`.

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- anchor`
Expected: compile error — `LogTimeAnchor` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/LogTimeAnchor.cs`:
```csharp
namespace BossMod.LogPlanner;

public sealed record class AnchoredTime(uint StateID, float Delay, bool Clamped, bool WholeFightFallback);

// Converts log ms-from-pull timestamps into plan anchors (StateID + delay-since-state-enter).
// When the log's phase markers match the module's phase count, each cast is re-based against its
// own phase start, which absorbs cross-phase kill-speed drift; the log's actual phase durations
// (capped at the tree's per-phase MaxTime) become the plan's PhaseDurations so the timeline the
// entries were anchored against is exactly the timeline the plan replays.
public sealed class LogTimeAnchor
{
    private readonly StateMachineTree _tree;
    private readonly List<int> _phaseBranches;
    private readonly IReadOnlyList<RaalmPhase> _logPhases;

    public bool PhaseAligned { get; }
    public List<float> PlanPhaseDurations { get; } = [];

    public LogTimeAnchor(StateMachine sm, IReadOnlyList<RaalmPhase> logPhases, long fightDurationMS)
    {
        _tree = new(sm);
        _phaseBranches = [.. Enumerable.Repeat(0, _tree.Phases.Count)];
        _logPhases = logPhases;
        PhaseAligned = logPhases.Count == _tree.Phases.Count && logPhases.Count > 0;
        if (PhaseAligned)
        {
            for (var i = 0; i < logPhases.Count; ++i)
            {
                var endMS = i + 1 < logPhases.Count ? logPhases[i + 1].TimestampMS : fightDurationMS;
                var logDur = (endMS - logPhases[i].TimestampMS) / 1000f;
                PlanPhaseDurations.Add(MathF.Min(logDur, _tree.Phases[i].MaxTime));
            }
            _tree.ApplyTimings(PlanPhaseDurations);
        }
    }

    public AnchoredTime Anchor(long castTsMS)
    {
        float t;
        var clamped = false;
        if (PhaseAligned)
        {
            var pi = 0;
            while (pi + 1 < _logPhases.Count && _logPhases[pi + 1].TimestampMS <= castTsMS)
                ++pi;
            var offset = (castTsMS - _logPhases[pi].TimestampMS) / 1000f;
            var phase = _tree.Phases[pi];
            if (offset >= phase.Duration)
            {
                offset = MathF.Max(0, phase.Duration - 0.1f);
                clamped = true;
            }
            t = phase.StartTime + offset;
        }
        else
        {
            t = castTsMS / 1000f;
            if (t >= _tree.TotalMaxTime)
            {
                t = MathF.Max(0, _tree.TotalMaxTime - 0.1f);
                clamped = true;
            }
        }
        var (node, delay) = _tree.AbsoluteTimeToNodeAndDelay(t, _phaseBranches);
        return new(node.State.ID, delay, clamped, !PhaseAligned);
    }
}
```
Note: `AbsoluteTimeToNodeAndDelay` returns the node whose window contains `t` on the default branch (branch offset 0 everywhere), matching how the plan editor lays entries out. If its actual return shape is `(StateMachineTree.Node, float)` deconstruct accordingly (see `StateMachineTree.cs:163-167`).

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- anchor`
Expected: 5 PASS, 0 failed. If `anchor_plan_phase_durations` disagrees on P2's cap, print `_tree.Phases[1].MaxTime` — the check assumes 30 (single 30s state).

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/LogTimeAnchor.cs Tools/LogPlannerTests
git commit -m "feat: anchor log timestamps to state machine timeline"
```

---

### Task 9: LogPlanGenerator — classify → map → anchor → emit

**Files:**
- Create: `BossMod/LogPlanner/LogPlanGenerator.cs`
- Create: `Tools/LogPlannerTests/Checks/GeneratorChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `GeneratorChecks.Register();`)

**Interfaces:**
- Consumes: `LogActionMapper`, `LogHoldDetector`, `LogTimeAnchor`, `Plan { AddModule(Type, RotationModuleDefinition, Func<...>), Modules[].Tracks, PhaseDurations }`, `Plan.Entry`, `StrategyValueTrack { Option }`, `RotationModuleRegistry.Modules`.
- Produces:
  - `sealed record class GeneratedPlan(Plan Plan, List<string> Warnings, List<string> UnmappedActions, bool UsedFallbackAnchoring)`
  - `static class LogPlanGenerator { const float LeadSeconds = 1f; const float WindowSeconds = 10f; static GeneratedPlan Generate(Type encounter, int planLevel, Class cls, Type standardModuleType, RaalmFight fight, string reportId, StateMachine sm); }`
  - Entry rules: defensive (utility-bound) and potion casts → one entry per cast at `Anchor(ts - 1000ms)` with 10s window; offensive (standard-bound) casts → entries only at indices flagged by `DetectHolds` using the mapped option's `Cooldown`; clamped/fallback anchors and ambiguous options append to `Warnings`; unresolvable action IDs append `"spellId=<id>"` (or the item id) to `UnmappedActions`.

- [ ] **Step 1: Write failing checks**

Checks reuse `AnchorChecks.BuildSM()`-style synthetic SM (duplicate the helper locally — tasks may execute in isolation) and synthesize a WAR fight: Holmgang cast (defensive), a potion cast, and an offensive cast pattern with one hold if the standard WAR module exposes a track for it — offensive coverage is asserted structurally (no crash, only-holds rule) rather than against a specific module track.

`Tools/LogPlannerTests/Checks/GeneratorChecks.cs`:
```csharp
using BossMod;
using BossMod.Autorotation;
using BossMod.LogPlanner;

static class GeneratorChecks
{
    private static StateMachine BuildSM()
    {
        StateMachine.State s2 = new() { ID = 0x00000002u, Duration = 10, Name = "S2" };
        StateMachine.State s1 = new() { ID = 0x00000001u, Duration = 10, Name = "S1", NextStates = [s2] };
        StateMachine.State s3 = new() { ID = 0x01000001u, Duration = 300, Name = "S3" };
        return new([new(s1, "P1", 20), new(s3, "P2", 300)]);
    }

    private static Type StandardWarModule() =>
        RotationModuleRegistry.Modules.Keys.First(t =>
            RotationModuleRegistry.Modules[t].Definition.Classes[(int)Class.WAR]
            && !RotationModuleRegistry.Modules[t].Definition.DisplayName.StartsWith("Utility:", StringComparison.Ordinal));

    private static RaalmFight WarFight() => new()
    {
        FightId = 1,
        DurationMS = 320_000,
        Phases = [new() { TimestampMS = 1, Name = "P1" }, new() { TimestampMS = 20_000, Name = "P2" }],
        Composition = ["warrior-warrior"],
        Players = [new()
        {
            ClassSlug = "warrior", SpecSlug = "warrior-warrior",
            Casts =
            [
                new() { SpellId = (long)WAR.AID.Holmgang, TimestampMS = 30_000 },
                new() { SpellId = RaalmCast.ItemIdBase + 1049236, TimestampMS = 5_000 }, // vit pot
                new() { SpellId = 999_999, TimestampMS = 6_000 }, // unmappable
            ],
        }],
    };

    public static void Register()
    {
        Tests.Add("generator_emits_plan", () =>
        {
            var enc = BossModuleRegistry.RegisteredModules.Values.First().ModuleType;
            var g = LogPlanGenerator.Generate(enc, 100, Class.WAR, StandardWarModule(),
                WarFight(), "R1", BuildSM());
            Check.Eq(Class.WAR, g.Plan.Class, "plan class");
            Check.Eq(100, g.Plan.Level, "plan level");
            Check.That(g.Plan.Guid.Length > 0, "guid assigned");
            Check.Eq(2, g.Plan.PhaseDurations.Count, "phase durations from log");
            Check.That(g.Plan.Modules.Count >= 2, "utility + standard modules present");
            Check.That(!g.UsedFallbackAnchoring, "phase-aligned");
        });
        Tests.Add("generator_defensive_entry", () =>
        {
            var enc = BossModuleRegistry.RegisteredModules.Values.First().ModuleType;
            var g = LogPlanGenerator.Generate(enc, 100, Class.WAR, StandardWarModule(),
                WarFight(), "R1", BuildSM());
            // Holmgang at 30s = 10s into P2, minus 1s lead → S3 delay ~9
            var entries = g.Plan.Modules.SelectMany(m => m.Tracks.SelectMany(t => t)).ToList();
            Check.That(entries.Count >= 2, "holmgang + potion entries");
            var holm = entries.Find(e => e.StateID == 0x01000001u && e.TimeSinceActivation > 5);
            Check.That(holm.StateID != 0, "holmgang anchored in P2 state");
            Check.Eq(10f, holm.WindowLength, "default window");
        });
        Tests.Add("generator_reports_unmapped", () =>
        {
            var enc = BossModuleRegistry.RegisteredModules.Values.First().ModuleType;
            var g = LogPlanGenerator.Generate(enc, 100, Class.WAR, StandardWarModule(),
                WarFight(), "R1", BuildSM());
            Check.Eq(1, g.UnmappedActions.Count, "unknown spell reported");
            Check.That(g.UnmappedActions[0].Contains("999999"), "spell id in report");
        });
    }
}
```
`WAR.AID.Holmgang` casts to `long` via its underlying uint — raalm spell ids for normal spells are plain game action ids (verified against `spell_id 118 = Peloton`-range bard ids), so `new ActionID(ActionType.Spell, (uint)cast.SpellId)` is the non-item decode rule in the generator.

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- generator`
Expected: compile error — `LogPlanGenerator` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/LogPlanGenerator.cs`:
```csharp
using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record class GeneratedPlan(
    Plan Plan, List<string> Warnings, List<string> UnmappedActions, bool UsedFallbackAnchoring);

// Turns one log fight's ranked-player cast timeline into a native autorotation Plan.
public static class LogPlanGenerator
{
    public const float LeadSeconds = 1f;    // press slightly before the log timing
    public const float WindowSeconds = 10f; // tolerance window for PlanExecution

    public static GeneratedPlan Generate(
        Type encounter, int planLevel, Class cls, Type standardModuleType,
        RaalmFight fight, string reportId, StateMachine sm)
    {
        List<string> warnings = [];
        List<string> unmapped = [];
        var ranked = fight.RankedPlayer
            ?? throw new ArgumentException($"fight {reportId}#{fight.FightId} has no cast data");

        var anchor = new LogTimeAnchor(sm, fight.Phases, fight.DurationMS);
        if (!anchor.PhaseAligned)
            warnings.Add($"log has {fight.Phases.Count} phases, module has different count - using whole-fight offsets");

        var mapper = new LogActionMapper(cls, planLevel, standardModuleType);
        var plan = new Plan($"raalm {reportId}#{fight.FightId}", encounter)
        {
            Guid = Guid.NewGuid().ToString(),
            Class = cls,
            Level = planLevel,
            PhaseDurations = anchor.PlanPhaseDurations,
        };
        Dictionary<Type, int> moduleIndex = [];
        foreach (var type in mapper.ModuleTypes)
        {
            var entry = RotationModuleRegistry.Modules[type];
            moduleIndex[type] = plan.AddModule(type, entry.Definition, entry.Builder);
        }

        foreach (var group in ranked.Casts!.GroupBy(c => c.SpellId))
        {
            var casts = group.OrderBy(c => c.TimestampMS).ToList();
            var mapped = casts[0].IsItem
                ? mapper.ResolvePotion()
                : mapper.Resolve(new ActionID(ActionType.Spell, (uint)group.Key));
            if (mapped == null)
            {
                // GCDs/filler are unmappable by design; only surface low-frequency (cooldown-like)
                // casts so the review list stays readable
                if (casts[0].IsItem || casts.Count <= 6)
                    unmapped.Add(casts[0].IsItem ? $"item {casts[0].ItemId}" : $"spellId={group.Key}");
                continue;
            }
            if (mapped.Ambiguous)
                warnings.Add($"{mapped.Binding.Track.InternalName}: option choice ambiguous, picked {mapped.Option.InternalName}");

            var emitAll = mapped.Binding.IsUtility || casts[0].IsItem;
            var indices = emitAll
                ? [.. Enumerable.Range(0, casts.Count)]
                : LogHoldDetector.DetectHolds([.. casts.Select(c => c.TimestampMS)], mapped.Option.Cooldown);
            foreach (var i in indices)
            {
                var at = anchor.Anchor(Math.Max(0, casts[i].TimestampMS - (long)(LeadSeconds * 1000)));
                if (at.Clamped)
                    warnings.Add($"{mapped.Binding.Track.InternalName}: cast at {casts[i].TimestampMS / 1000f:f0}s clamped to phase end");
                var value = new StrategyValueTrack { Option = mapped.OptionIndex };
                plan.Modules[moduleIndex[mapped.Binding.ModuleType]]
                    .Tracks[mapped.Binding.ConfigIndex]
                    .Add(new(value)
                    {
                        StateID = at.StateID,
                        TimeSinceActivation = at.Delay,
                        WindowLength = WindowSeconds,
                    });
            }
        }
        return new(plan, warnings, unmapped, !anchor.PhaseAligned);
    }
}
```
Note on targets: entries carry only `Option`; `StrategyValueTrack.Target` stays at its default (`Automatic`), which each module's `Execute` interprets per track semantics (self, or module-chosen party target) — raalm casts have no target data, and the review editor is where targets get adjusted. This matches the spec's default-target rule.

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- generator`
Expected: 3 PASS, 0 failed.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/LogPlanGenerator.cs Tools/LogPlannerTests
git commit -m "feat: generate autorotation plans from log cast timelines"
```

---

### Task 10: LogPlanValidator — static feasibility checks

**Files:**
- Create: `BossMod/LogPlanner/LogPlanValidator.cs`
- Create: `Tools/LogPlannerTests/Checks/ValidatorChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `ValidatorChecks.Register();`)

**Interfaces:**
- Consumes: `Plan`, `StateMachineTree` (`Nodes`, `Phases[].StartTime`), `StrategyConfigTrack.Options[].Cooldown/MinLevel`.
- Produces:
  - `sealed record class PlanIssue(string Severity, string Message)` — Severity `"error"` or `"warning"`.
  - `static class LogPlanValidator { static List<PlanIssue> Validate(Plan plan, StateMachineTree tree); static List<PlanIssue> ValidateParty(IReadOnlyList<(Class Class, Plan Plan)> plans, StateMachineTree tree); }`
  - `Validate` checks: (a) **error** — two entries on the same track closer than the chosen option's `Cooldown`; (b) **error** — entry option `MinLevel > plan.Level`; (c) **warning** — entry anchored to a `StateID` absent from `tree.Nodes`. Absolute entry time = `tree.Phases[node.PhaseID].StartTime + node.Predecessor?.Time ?? 0 + entry.TimeSinceActivation` — reuse the same node lookup the editor uses (`tree.Nodes.GetValueOrDefault(entry.StateID)`, delay relative to predecessor time as in `CooldownPlannerColumns.cs:305`).
  - `ValidateParty` check (spec: overlapping same-raidwide party mits): collect every **utility-module** entry across all plans whose option has `Effect > 0` (a party-mit-like buff); any two from *different* classes within 5s of each other yields a **warning** naming both classes and tracks — top logs stagger mits deliberately, so tight overlap usually means the fill-in fights disagree about coverage.

- [ ] **Step 1: Write failing checks**

`Tools/LogPlannerTests/Checks/ValidatorChecks.cs`:
```csharp
using BossMod;
using BossMod.Autorotation;
using BossMod.LogPlanner;

static class ValidatorChecks
{
    private static StateMachine BuildSM()
    {
        StateMachine.State s1 = new() { ID = 0x00000001u, Duration = 600, Name = "S1" };
        return new([new(s1, "P1", 600)]);
    }

    private static (Plan, StateMachineTree) WarPlanWithHolmgangAt(params float[] times)
    {
        var enc = BossModuleRegistry.RegisteredModules.Values.First().ModuleType;
        var utilType = RotationModuleRegistry.Modules.Keys.First(t =>
            RotationModuleRegistry.Modules[t].Definition.Classes[(int)Class.WAR]
            && RotationModuleRegistry.Modules[t].Definition.DisplayName.StartsWith("Utility:", StringComparison.Ordinal));
        var entry = RotationModuleRegistry.Modules[utilType];
        var trackIdx = entry.Definition.Configs.FindIndex(c =>
            c is StrategyConfigTrack t && t.AssociatedActions.Contains(ActionID.MakeSpell(WAR.AID.Holmgang)));
        Check.That(trackIdx >= 0, "holmgang track exists");
        var plan = new Plan("test", enc) { Guid = "g", Class = Class.WAR, Level = 100 };
        var mi = plan.AddModule(utilType, entry.Definition, entry.Builder);
        foreach (var t in times)
            plan.Modules[mi].Tracks[trackIdx].Add(new(new StrategyValueTrack { Option = 1 })
            { StateID = 0x00000001u, TimeSinceActivation = t, WindowLength = 10 });
        return (plan, new StateMachineTree(BuildSM()));
    }

    public static void Register()
    {
        Tests.Add("validator_recharge_violation", () =>
        {
            var (plan, tree) = WarPlanWithHolmgangAt(10, 60); // holmgang CD 240s
            var issues = LogPlanValidator.Validate(plan, tree);
            Check.That(issues.Any(i => i.Severity == "error" && i.Message.Contains("cooldown")),
                "recharge violation flagged");
        });
        Tests.Add("validator_clean_plan", () =>
        {
            var (plan, tree) = WarPlanWithHolmgangAt(10, 300);
            Check.Eq(0, LogPlanValidator.Validate(plan, tree).Count(i => i.Severity == "error"),
                "no errors for spaced uses");
        });
        Tests.Add("validator_orphan_state", () =>
        {
            var (plan, tree) = WarPlanWithHolmgangAt(10);
            var mi = 0;
            var ti = plan.Modules[mi].Tracks.FindIndex(t => t.Count > 0);
            var e = plan.Modules[mi].Tracks[ti][0];
            e.StateID = 0xDEADBEEFu;
            plan.Modules[mi].Tracks[ti][0] = e;
            Check.That(LogPlanValidator.Validate(plan, tree)
                .Any(i => i.Severity == "warning" && i.Message.Contains("unknown state")),
                "orphan state flagged");
        });
        Tests.Add("validator_party_overlap", () =>
        {
            // two different classes with an Effect>0 utility entry 2s apart → warning;
            // build a second plan by cloning the WAR one under a different class label
            var (planA, tree) = WarPlanWithHolmgangAt(10); // Holmgang Effect 10s
            var (planB, _) = WarPlanWithHolmgangAt(12);
            planB.Class = Class.PLD; // only the class label matters to the overlap check
            var issues = LogPlanValidator.ValidateParty([(Class.WAR, planA), (Class.PLD, planB)], tree);
            Check.That(issues.Any(i => i.Severity == "warning" && i.Message.Contains("overlap")),
                "cross-class overlap flagged");
            var (planC, _) = WarPlanWithHolmgangAt(60);
            planC.Class = Class.PLD;
            Check.Eq(0, LogPlanValidator.ValidateParty([(Class.WAR, planA), (Class.PLD, planC)], tree)
                .Count(i => i.Message.Contains("overlap")), "staggered mits clean");
        });
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- validator`
Expected: compile error — `LogPlanValidator` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/LogPlanValidator.cs`:
```csharp
using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record class PlanIssue(string Severity, string Message);

// Static feasibility checks over a generated plan. Damage-event validation is impossible from
// raalm data; this catches the mechanical impossibilities (recharge, level) before push.
public static class LogPlanValidator
{
    public static List<PlanIssue> Validate(Plan plan, StateMachineTree tree)
    {
        List<PlanIssue> issues = [];
        foreach (var module in plan.Modules)
        {
            for (var ti = 0; ti < module.Tracks.Count; ++ti)
            {
                if (module.Definition.Configs[ti] is not StrategyConfigTrack track)
                    continue;
                List<(float At, Plan.Entry E)> timed = [];
                foreach (var entry in module.Tracks[ti])
                {
                    if (entry.Disabled)
                        continue;
                    var node = tree.Nodes.GetValueOrDefault(entry.StateID);
                    if (node == null)
                    {
                        issues.Add(new("warning",
                            $"{track.InternalName}: entry anchored to unknown state 0x{entry.StateID:X8}"));
                        continue;
                    }
                    var opt = track.Options[((StrategyValueTrack)entry.Value).Option];
                    if (opt.MinLevel > plan.Level)
                        issues.Add(new("error",
                            $"{track.InternalName}: {opt.InternalName} needs level {opt.MinLevel}, plan is {plan.Level}"));
                    var stateEnter = tree.Phases[node.PhaseID].StartTime
                        + (node.Predecessor?.Time ?? 0);
                    timed.Add((stateEnter + entry.TimeSinceActivation, entry));
                }
                timed.Sort((a, b) => a.At.CompareTo(b.At));
                for (var i = 1; i < timed.Count; ++i)
                {
                    var opt = track.Options[((StrategyValueTrack)timed[i].E.Value).Option];
                    if (opt.Cooldown > 0 && timed[i].At - timed[i - 1].At < opt.Cooldown)
                        issues.Add(new("error",
                            $"{track.InternalName}: entries at {timed[i - 1].At:f0}s and {timed[i].At:f0}s violate {opt.Cooldown:f0}s cooldown"));
                }
            }
        }
        return issues;
    }

    // cross-plan: party mits from different jobs landing within OverlapWindow of each other -
    // top logs stagger these, tight overlap usually means fill-in fights disagree on coverage
    public const float OverlapWindowSeconds = 5f;

    public static List<PlanIssue> ValidateParty(
        IReadOnlyList<(Class Class, Plan Plan)> plans, StateMachineTree tree)
    {
        List<(Class Cls, string Track, float At)> mits = [];
        foreach (var (cls, plan) in plans)
        {
            foreach (var module in plan.Modules)
            {
                var isUtility = module.Definition.DisplayName.StartsWith("Utility:", StringComparison.Ordinal)
                    || module.Definition.Category.Contains("Utility", StringComparison.OrdinalIgnoreCase);
                if (!isUtility)
                    continue;
                for (var ti = 0; ti < module.Tracks.Count; ++ti)
                {
                    if (module.Definition.Configs[ti] is not StrategyConfigTrack track)
                        continue;
                    foreach (var entry in module.Tracks[ti])
                    {
                        var node = entry.Disabled ? null : tree.Nodes.GetValueOrDefault(entry.StateID);
                        if (node == null)
                            continue;
                        var opt = track.Options[((StrategyValueTrack)entry.Value).Option];
                        if (opt.Effect <= 0)
                            continue;
                        var at = tree.Phases[node.PhaseID].StartTime + (node.Predecessor?.Time ?? 0)
                            + entry.TimeSinceActivation;
                        mits.Add((cls, track.InternalName, at));
                    }
                }
            }
        }
        mits.Sort((a, b) => a.At.CompareTo(b.At));
        List<PlanIssue> issues = [];
        for (var i = 1; i < mits.Count; ++i)
        {
            if (mits[i].Cls != mits[i - 1].Cls && mits[i].At - mits[i - 1].At < OverlapWindowSeconds)
                issues.Add(new("warning",
                    $"party mit overlap at {mits[i].At:f0}s: {mits[i - 1].Cls} {mits[i - 1].Track} + {mits[i].Cls} {mits[i].Track}"));
        }
        return issues;
    }
}
```

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- validator`
Expected: 3 PASS, 0 failed.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/LogPlanValidator.cs Tools/LogPlannerTests
git commit -m "feat: static feasibility validation for generated plans"
```

---

### Task 11: LogPlanBatchSync — batch envelope serialize/apply

**Files:**
- Create: `BossMod/LogPlanner/LogPlanBatchSync.cs`
- Create: `Tools/LogPlannerTests/Checks/BatchSyncChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `BatchSyncChecks.Register();`)

**Interfaces:**
- Consumes: `Plan` (has `[JsonConverter]`, round-trips through `Serialization.BuildSerializationOptions()`), `PlanDatabase { GetPlans(Type, Class), ModifyPlan(Plan?, Plan?), ModifyManifest(Type, Class) }`.
- Produces:
  - `static class LogPlanBatchSync { static string Serialize(long batchId, Type encounter, IEnumerable<Plan> plans); static (long BatchId, string? PlanName)? Apply(string json, PlanDatabase db, Class myClass); }`
  - Envelope: `{"batchId": <long>, "encounter": "<Type.FullName>", "plans": [{"class": "WAR", "guid": "...", "plan": {...}}]}`. `Apply` upserts + selects only entries matching `myClass`; returns `(batchId, null)` when the batch contains no plan for `myClass` (class-mismatch ack), `null` on parse failure.
- Mirrors `CoordinationPlanSync` (`BossMod/Coordination/CoordinationPlanSync.cs`) — guid carried in the envelope because the converter stores it as the filename.

- [ ] **Step 1: Write failing checks**

`Tools/LogPlannerTests/Checks/BatchSyncChecks.cs`:
```csharp
using BossMod;
using BossMod.Autorotation;
using BossMod.LogPlanner;

static class BatchSyncChecks
{
    private static Plan MakePlan(Type enc, Class cls, string guid)
    {
        var util = RotationModuleRegistry.Modules.First(kv =>
            kv.Value.Definition.Classes[(int)cls]
            && kv.Value.Definition.DisplayName.StartsWith("Utility:", StringComparison.Ordinal));
        var plan = new Plan($"raalm test {cls}", enc) { Guid = guid, Class = cls, Level = 100 };
        plan.AddModule(util.Key, util.Value.Definition, util.Value.Builder);
        return plan;
    }

    public static void Register()
    {
        Tests.Add("batchsync_roundtrip_upsert_select", () =>
        {
            var enc = BossModuleRegistry.RegisteredModules.Values
                .First(i => i.PlanLevel > 0).ModuleType;
            var dir = Path.Combine(Path.GetTempPath(), "logplanner-tests", Guid.NewGuid().ToString("N"), "autorot");
            var db = new PlanDatabase(dir);
            var json = LogPlanBatchSync.Serialize(42, enc,
                [MakePlan(enc, Class.WAR, "guid-war"), MakePlan(enc, Class.SGE, "guid-sge")]);
            var applied = LogPlanBatchSync.Apply(json, db, Class.WAR);
            Check.That(applied != null, "apply ok");
            Check.Eq(42L, applied!.Value.BatchId, "batch id");
            Check.That(applied.Value.PlanName != null, "war plan applied");
            var list = db.GetPlans(enc, Class.WAR);
            Check.Eq(1, list.Plans.Count, "one plan in db");
            Check.Eq("guid-war", list.Plans[0].Guid, "guid preserved");
            Check.Eq(0, list.SelectedIndex, "plan selected");
            Check.Eq(0, db.GetPlans(enc, Class.SGE).Plans.Count, "sge plan not applied on war client");
        });
        Tests.Add("batchsync_repush_overwrites", () =>
        {
            var enc = BossModuleRegistry.RegisteredModules.Values
                .First(i => i.PlanLevel > 0).ModuleType;
            var dir = Path.Combine(Path.GetTempPath(), "logplanner-tests", Guid.NewGuid().ToString("N"), "autorot");
            var db = new PlanDatabase(dir);
            LogPlanBatchSync.Apply(LogPlanBatchSync.Serialize(1, enc, [MakePlan(enc, Class.WAR, "g1")]), db, Class.WAR);
            LogPlanBatchSync.Apply(LogPlanBatchSync.Serialize(2, enc, [MakePlan(enc, Class.WAR, "g1")]), db, Class.WAR);
            Check.Eq(1, db.GetPlans(enc, Class.WAR).Plans.Count, "same guid re-push does not duplicate");
        });
        Tests.Add("batchsync_class_mismatch", () =>
        {
            var enc = BossModuleRegistry.RegisteredModules.Values
                .First(i => i.PlanLevel > 0).ModuleType;
            var dir = Path.Combine(Path.GetTempPath(), "logplanner-tests", Guid.NewGuid().ToString("N"), "autorot");
            var db = new PlanDatabase(dir);
            var r = LogPlanBatchSync.Apply(LogPlanBatchSync.Serialize(7, enc, [MakePlan(enc, Class.WAR, "g1")]), db, Class.BRD);
            Check.That(r != null && r.Value.PlanName == null, "mismatch ack with no plan");
        });
        Tests.Add("batchsync_garbage_null", () =>
        {
            var db = new PlanDatabase(Path.Combine(Path.GetTempPath(), "logplanner-tests", Guid.NewGuid().ToString("N"), "autorot"));
            Check.That(LogPlanBatchSync.Apply("not json", db, Class.WAR) == null, "garbage → null");
        });
    }
}
```
Note `PlanDatabase(dir)` creates the directory; if its ctor requires the parent to exist, `Directory.CreateDirectory` first (check `PlanDatabase.cs:22`).

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- batchsync`
Expected: compile error — `LogPlanBatchSync` does not exist.

- [ ] **Step 3: Implement**

`BossMod/LogPlanner/LogPlanBatchSync.cs`:
```csharp
using BossMod.Autorotation;
using System.IO;
using System.Text.Json;

namespace BossMod.LogPlanner;

// Serialization for pushing a whole batch of generated cooldown plans over the multibox
// transport in ONE message (the plan/cmd channels are latest-wins mailboxes - per-job messages
// would drop all but the last). Mirrors CoordinationPlanSync: guid travels in the envelope
// because the plan converter keeps it as the filename.
public static class LogPlanBatchSync
{
    public static string Serialize(long batchId, Type encounter, IEnumerable<Plan> plans)
    {
        using var stream = new MemoryStream();
        using (var writer = Serialization.WriteJson(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("batchId", batchId);
            writer.WriteString("encounter", encounter.FullName);
            writer.WriteStartArray("plans");
            foreach (var plan in plans)
            {
                writer.WriteStartObject();
                writer.WriteString("class", plan.Class.ToString());
                writer.WriteString("guid", plan.Guid);
                writer.WritePropertyName("plan");
                JsonSerializer.Serialize(writer, plan, Serialization.BuildSerializationOptions());
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static (long BatchId, string? PlanName)? Apply(string json, PlanDatabase db, Class myClass)
    {
        try
        {
            using var jdoc = JsonDocument.Parse(json);
            var batchId = jdoc.RootElement.GetProperty("batchId").GetInt64();
            string? appliedName = null;
            foreach (var item in jdoc.RootElement.GetProperty("plans").EnumerateArray())
            {
                if (!Enum.TryParse<Class>(item.GetProperty("class").GetString(), out var cls) || cls != myClass)
                    continue;
                var guid = item.GetProperty("guid").GetString();
                var plan = item.GetProperty("plan").Deserialize<Plan>(Serialization.BuildSerializationOptions());
                if (plan == null || string.IsNullOrEmpty(guid))
                    continue;
                plan.Guid = guid;
                var list = db.GetPlans(plan.Encounter, cls);
                var existing = list.Plans.Find(p => p.Guid == guid);
                db.ModifyPlan(existing, plan);
                var index = list.Plans.FindIndex(p => p.Guid == guid);
                if (index >= 0 && list.SelectedIndex != index)
                {
                    list.SelectedIndex = index;
                    db.ModifyManifest(plan.Encounter, cls);
                }
                appliedName = plan.Name;
            }
            return (batchId, appliedName);
        }
        catch (Exception ex)
        {
            Service.Log($"[LogPlanner] failed to apply plan batch: {ex}");
            return null;
        }
    }
}
```
`Serialization.WriteJson`/`BuildSerializationOptions` are the same helpers `CoordinationPlanSync` uses — check their exact namespace/signatures there. `ModifyManifest` signature is `(Type, Class)` per `PlanDatabase.cs:120`.

- [ ] **Step 4: Run to verify pass**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests -- batchsync`
Expected: 4 PASS, 0 failed. Watch for `Plan` deserialization requiring the encounter type registered — the checks use a real registered module type, so `BossModuleRegistry.FindByType` succeeds.

- [ ] **Step 5: Commit**

```bash
git add BossMod/LogPlanner/LogPlanBatchSync.cs Tools/LogPlannerTests
git commit -m "feat: batched cd-plan sync envelope with per-class apply"
```

---

### Task 12: Transport — 0x03 channel (MMF + TCP) and batch acks

**Files:**
- Modify: `BossMod/Multibox/IMultiboxSyncTransport.cs` (new interfaces + type byte)
- Create: `BossMod/Multibox/MultiboxCdPlanSyncMMF.cs`
- Modify: `BossMod/Multibox/TcpSyncServer.cs` (versioned cd-plan broadcast)
- Modify: `BossMod/Multibox/TcpSyncClient.cs` (0x03 receive)
- Modify: `BossMod/Multibox/MultiboxSyncState.cs` (ack fields on `MultiboxAltReportSlot`)
- Create: `Tools/LogPlannerTests/Checks/TransportChecks.cs`
- Modify: `Tools/LogPlannerTests/Program.cs` (`RegisterAll` += `TransportChecks.Register();`)

**Interfaces:**
- Produces:
  - `interface IMultiboxCdPlanSyncWriter : IDisposable { void WriteCdPlanBatch(string batchJson); }`
  - `interface IMultiboxCdPlanSyncReader : IDisposable { bool TryReadCdPlanBatch(out string batchJson); }`
  - `MultiboxMessageType.CdPlanBatch = 0x03`
  - `MultiboxAltReportSlot` gains `long CdPlanBatchId; byte CdPlanStatus;` with `const byte CdPlanNone = 0, CdPlanApplied = 1, CdPlanClassMismatch = 2, CdPlanError = 3;`
  - `TcpSyncServer : IMultiboxCdPlanSyncWriter`, `TcpSyncClient : IMultiboxCdPlanSyncReader`, `MultiboxCdPlanSyncMMF.Writer/.Reader` implement the same pair.

- [ ] **Step 1: Write failing checks** (what the harness *can* verify: struct budget + type-byte uniqueness)

`Tools/LogPlannerTests/Checks/TransportChecks.cs`:
```csharp
using BossMod;
using System.Runtime.InteropServices;

static class TransportChecks
{
    public static void Register()
    {
        Tests.Add("transport_altreport_fits_budget", () =>
        {
            var slot = Marshal.SizeOf<MultiboxAltReportSlot>();
            Check.That(slot * 8 <= 1024, $"8 slots ({slot}B each) fit MultiboxAltReport TotalSize 1024");
            // new ack fields exist
            var s = new MultiboxAltReportSlot { CdPlanBatchId = 42, CdPlanStatus = MultiboxAltReportSlot.CdPlanApplied };
            Check.Eq(42L, s.CdPlanBatchId, "batch id field");
        });
        Tests.Add("transport_type_byte", () =>
            Check.Eq((byte)0x03, MultiboxMessageType.CdPlanBatch, "cd plan batch type byte"));
    }
}
```
(If `MultiboxAltReportSlot`/`MultiboxMessageType` are internal, they are in the same assembly — the harness references the DLL, so `public` visibility is required; make the touched types public if they aren't already, matching the existing ones which are public.)

- [ ] **Step 2: Run to verify failure**

Run: `dotnet run --project Tools/LogPlannerTests -- transport`
Expected: compile error — `CdPlanBatchId` / `CdPlanBatch` do not exist.

- [ ] **Step 3: Implement — interfaces + type byte**

In `BossMod/Multibox/IMultiboxSyncTransport.cs` add after the cmd interfaces (keep existing comment style):
```csharp
// cd-plan batches: latest-wins like plans, delivered to late joiners (SentCdPlanVersion starts 0)
public interface IMultiboxCdPlanSyncWriter : IDisposable
{
    void WriteCdPlanBatch(string batchJson);
}

public interface IMultiboxCdPlanSyncReader : IDisposable
{
    bool TryReadCdPlanBatch(out string batchJson);
}
```
and in `MultiboxMessageType`: `public const byte CdPlanBatch = 0x03;`

- [ ] **Step 4: Implement — ack fields**

In `BossMod/Multibox/MultiboxSyncState.cs`, `MultiboxAltReportSlot`: append after `LastSyncSequence` (before the fixed buffers, keeping Pack=1 layout deliberate):
```csharp
    public const byte CdPlanNone = 0;
    public const byte CdPlanApplied = 1;
    public const byte CdPlanClassMismatch = 2;
    public const byte CdPlanError = 3;

    public long CdPlanBatchId;  // last cd-plan batch this alt processed
    public byte CdPlanStatus;   // CdPlan* constant
```
Current slot is 114 B; +9 B → 123 B × 8 = 984 ≤ 1024, so `MultiboxAltReport.TotalSize` stays 1024. Do not reorder existing fields — both sides must run the same build anyway (BuildNumber field exists for that), but keeping prefix-compatibility costs nothing.

- [ ] **Step 5: Implement — MMF channel**

`BossMod/Multibox/MultiboxCdPlanSyncMMF.cs`: copy `MultiboxPlanSyncMMF.cs` wholesale and adapt — layout `TotalSize = 512 * 1024`, `HeaderSize = 12` (`long seq` + `int len`), MMF name `Global\BossModReborn_CdPlan_{groupName}`, same seq-written-last torn-read protocol, same 2s retry-open, writer seeds `_sequence` from the existing MMF, reader does NOT skip pre-existing content (plan semantics: late joiner gets current batch — copy the *plan* reader, not the cmd reader). Class names `MultiboxCdPlanSyncMMFWriter : IMultiboxCdPlanSyncWriter` / `MultiboxCdPlanSyncMMFReader : IMultiboxCdPlanSyncReader`, methods `WriteCdPlanBatch`/`TryReadCdPlanBatch`.

- [ ] **Step 6: Implement — TCP**

`TcpSyncServer.cs`, mirroring the existing plan message plumbing exactly (fields near `_latestPlanMessage`/`_planVersion` at :38-45, sender delivery at :191-200, ClientEntry at :15-20):
- Add `private string? _latestCdPlanMessage;` + `private long _cdPlanVersion;`
- `ClientEntry`: add `public long SentCdPlanVersion;` — initialize to **0** at accept (late joiner receives the current batch; this is the plan channel's semantics, not the cmd channel's).
- Public API: implement `IMultiboxCdPlanSyncWriter.WriteCdPlanBatch(string batchJson)` — under the same lock as the plan setter: store message, `++_cdPlanVersion`, `_latestReady.Set()`.
- SenderLoop: after the plan delivery block, same pattern for cd-plan with type byte `MultiboxMessageType.CdPlanBatch`; apply the **512-byte padding guard** exactly as at :88-107 (`if (1 + byteCount == MultiboxSyncState.TotalSize) text += " ";`).

`TcpSyncClient.cs`: implement `IMultiboxCdPlanSyncReader`; add `private string? _pendingCdPlanJson;`; in the ReadLoop type switch (:141-169) add `case MultiboxMessageType.CdPlanBatch:` storing latest-wins; `TryReadCdPlanBatch` drains it (copy `TryRead` for plans).

Payload budget: a full 8-plan batch is roughly 100–300 KB — under the 512 KB MMF payload and the client's 1 MB typed-frame cap, so no chunking. Both writers must reject oversize payloads with a `Service.Log` error (the MMF pattern already does; add the same guard before TCP framing) — never a silent truncation or a throw on the send path.

- [ ] **Step 7: Build + run checks**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests`
Expected: all previous checks still pass + 2 new transport checks PASS, 0 failed, zero build warnings.

- [ ] **Step 8: Commit**

```bash
git add BossMod/Multibox Tools/LogPlannerTests
git commit -m "feat: multibox cd-plan batch channel (0x03) with batch acks"
```

---

### Task 13: Plugin wiring + preset gate

**Files:**
- Modify: `BossMod/Framework/Plugin.cs` (transport init ~:935-994, alt receive ~:1007-1154, alt report fill ~:1132-1149)
- Modify: `BossMod/Multibox/MultiboxConfig.cs` (new option)
- Modify: `BossMod/AI/AIBehaviour.cs` (~:114 preset gate)
- Modify: `BossMod/Autorotation/RotationModuleManager.cs` (expose plan-active check)

**Interfaces:**
- Consumes: `LogPlanBatchSync.Apply`, `IMultiboxCdPlanSync*`, `MultiboxAltReportSlot` ack fields, `RotationModuleManager.Planner`.
- Produces:
  - `RotationModuleManager.PlannerPlanActive => Planner?.Plan != null` (public bool property)
  - `MultiboxConfig.PreferPlanOverPreset` (bool, default true)
  - Plugin fields `_mboxCdPlanWriter` (main) / `_mboxCdPlanReader` (alt) and alt-side state `_mboxLastCdPlanBatchId` (long) / `_mboxLastCdPlanStatus` (byte), consumed by Task 14's UI via `Plugin` accessors: `public IMultiboxCdPlanSyncWriter? MboxCdPlanWriter => _mboxCdPlanWriter;` and `public ref MultiboxAltReport MboxAltReport` (or reuse however `MultiboxPositionEditor` already reaches `_altReport` — follow that exact pattern).

- [ ] **Step 1: Config option**

`MultiboxConfig.cs`, after the existing sync toggles:
```csharp
[PropertyDisplay("Alts: prefer pushed cooldown plan over AI preset", tooltip: "While a boss module with a selected cooldown plan is active, the AI stops forcing its rotation preset so the plan (which carries its own rotation modules) executes instead.")]
public bool PreferPlanOverPreset = true;
```

- [ ] **Step 2: Plan-active accessor**

`RotationModuleManager.cs`, near the `Planner` property:
```csharp
public bool PlannerPlanActive => Planner?.Plan != null;
```

- [ ] **Step 3: Preset gate**

`AIBehaviour.cs` line ~114 currently: `autorot.Preset = target.Target != null ? AIPreset : null;`
Replace with:
```csharp
var planWins = Service.Config.Get<MultiboxConfig>().PreferPlanOverPreset && autorot.PlannerPlanActive;
autorot.Preset = target.Target != null && !planWins ? AIPreset : null;
```
`Planner` is rebuilt in `RotationModuleManager.Update` regardless of preset (RotationModuleManager.cs:138-144), so this gate flips as soon as a module with a selected plan activates and reverts when the module deactivates — no explicit save/restore needed.

- [ ] **Step 4: Transport init**

`Plugin.cs` `InitMultiboxSync()`: add fields `IMultiboxCdPlanSyncWriter? _mboxCdPlanWriter; IMultiboxCdPlanSyncReader? _mboxCdPlanReader; long _mboxLastCdPlanBatchId; byte _mboxLastCdPlanStatus;` next to the existing plan sync fields (:46-72). In each of the four init branches mirror the plan channel: Main+TCP → `_mboxCdPlanWriter = server;` (TcpSyncServer now implements the interface); Main+MMF → `new MultiboxCdPlanSyncMMFWriter(group)`; Alt+TCP → `_mboxCdPlanReader = client;`; Alt+MMF → `new MultiboxCdPlanSyncMMFReader(group)`. Dispose alongside the others.

- [ ] **Step 5: Alt receive + ack**

In `UpdateMultiboxSyncAlt()` (:1007), after the coordination-plan receive block (:1013-1019):
```csharp
if (_mboxCdPlanReader != null && _mboxCdPlanReader.TryReadCdPlanBatch(out var cdBatchJson))
{
    var player = _ws.Party.Player();
    var applied = player != null
        ? LogPlanner.LogPlanBatchSync.Apply(cdBatchJson, _rotationDatabase.Plans, player.Class)
        : null;
    if (applied != null)
    {
        _mboxLastCdPlanBatchId = applied.Value.BatchId;
        _mboxLastCdPlanStatus = applied.Value.PlanName != null
            ? MultiboxAltReportSlot.CdPlanApplied
            : MultiboxAltReportSlot.CdPlanClassMismatch;
        Service.Log($"[Multibox] applied cd-plan batch {applied.Value.BatchId}: {applied.Value.PlanName ?? "no plan for my class"}");
    }
    else
        _mboxLastCdPlanStatus = MultiboxAltReportSlot.CdPlanError;
}
```
(`_rotationDatabase.Plans` — use whatever field Plugin already holds for the autorot `PlanDatabase`; it is created with the `/autorot` dir at Plugin.cs:125. Follow the existing name.)

In the alt-report fill block (:1132-1149) add:
```csharp
slot.CdPlanBatchId = _mboxLastCdPlanBatchId;
slot.CdPlanStatus = _mboxLastCdPlanStatus;
```

- [ ] **Step 6: Main-side apply for its own character**

No sync needed — Task 14's UI applies the main's own plan directly through `LogPlanBatchSync.Apply(json, db, mainClass)` before pushing. Nothing to add here; just confirm main does NOT also consume the cd-plan channel (main has no reader — correct by construction).

- [ ] **Step 7: Build + full check run**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests`
Expected: builds with zero warnings; all checks pass.

- [ ] **Step 8: Commit**

```bash
git add BossMod/Framework/Plugin.cs BossMod/Multibox/MultiboxConfig.cs BossMod/AI/AIBehaviour.cs BossMod/Autorotation/RotationModuleManager.cs
git commit -m "feat: wire cd-plan batch sync into plugin and gate AI preset behind active plan"
```

---

### Task 14: UILogPlannerWindow + `/bmr logplan`

**Files:**
- Create: `BossMod/LogPlanner/UILogPlannerWindow.cs`
- Modify: `BossMod/Framework/Plugin.cs` (`OnCommand` switch ~:259-305 + handler; window construction passes deps)

**Interfaces:**
- Consumes: everything from Tasks 2–13, `UIWindow(string, bool detached, Vector2)`, `BossModuleRegistry.RegisteredModules` (`Info { ModuleType, PlanLevel, Expansion, Category }`), `BossModuleRegistry.CreateModuleForConfigPlanning(Type)`, `UIPlanDatabaseEditor.StartPlanEditor(PlanDatabase, Plan, StateMachine)`, party enumeration (`_ws.Party.Members` + alt-report `ClassJob`, pattern from `MultiboxPositionEditor.cs:285-319`).
- Produces: `sealed class UILogPlannerWindow : UIWindow` — detached window, constructed from the command handler.

UI is manual-verification territory (no harness checks); keep ALL non-ImGui logic in the classes already tested. The window is a thin orchestrator with explicit state machine:

- [ ] **Step 1: Implement the window**

`BossMod/LogPlanner/UILogPlannerWindow.cs` (structure; adapt ImGui calls to the codebase's `ImGuiEx`/raw-ImGui idiom as seen in `MultiboxPositionEditor.cs`):
```csharp
using BossMod.Autorotation;
using ImGuiNET;
using System.Threading.Tasks;

namespace BossMod.LogPlanner;

// Main-side window: pick encounter -> fetch raalm files for the party's jobs -> pick a candidate
// kill -> generate one plan per job -> review/edit -> apply locally + push batch to alts.
public sealed class UILogPlannerWindow : UIWindow
{
    private readonly PlanDatabase _planDB;
    private readonly WorldState _ws;
    private readonly IMultiboxCdPlanSyncWriter? _pushWriter;
    private readonly Func<MultiboxAltReport> _altReport;
    private readonly RaalmClient _client;

    private BossModuleRegistry.Info? _encounter;
    private string _bossSlug = "";
    private List<(int Slot, string Name, Class Class, Type StandardModule)> _party = [];
    private Task<Dictionary<Class, RaalmFetchResult>>? _fetchTask;
    private Dictionary<Class, RaalmSpecRanking> _files = [];
    private List<string> _fetchErrors = [];
    private DateTime? _cacheAge;
    private List<LogCandidate> _candidates = [];
    private int _selectedCandidate = -1;
    private readonly List<(Class Class, GeneratedPlan Gen, List<PlanIssue> Issues, bool FillIn)> _generated = [];
    private long _pushedBatchId;

    public UILogPlannerWindow(PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Func<MultiboxAltReport> altReport, string cacheDir)
        : base("Log cooldown planner", true, new(1000, 800))
    {
        _planDB = planDB;
        _ws = ws;
        _pushWriter = pushWriter;
        _altReport = altReport;
        _client = new(cacheDir);
    }

    protected override void Dispose(bool disposing)
    {
        _client.Dispose();
        base.Dispose(disposing);
    }

    public override void Draw()
    {
        DrawEncounterPicker();   // combo over RegisteredModules where PlanLevel > 0, grouped by
                                 // Expansion/Category; on change: _bossSlug = RaalmSlugs.BossSlug(type) ?? ""
        ImGui.InputText("raalm boss slug", ref _bossSlug, 64); // manual override for unmapped bosses
        DrawPartyTable();        // slot/name/class from Party.Members + alt report ClassJob fallback;
                                 // per-row combo of standard modules for that class
                                 // (RotationModuleRegistry.Modules filtered by Classes bit, non-Utility)
        DrawFetchControls();     // Fetch / Force refresh buttons -> StartFetch(force); cache age badge;
                                 // _fetchErrors listed in red
        DrawCandidateTable();    // rank | report | coverage (n/8) | comp match | duration | radio select
        DrawGenerateButton();    // enabled when candidate selected -> Generate()
        DrawResults();           // per job: plan name, warnings, unmapped list, issues (errors red),
                                 // fill-in badge, [Edit] -> UIPlanDatabaseEditor.StartPlanEditor(
                                 //   _planDB, gen.Plan, CreateModuleForConfigPlanning(enc).StateMachine)
        DrawPushControls();      // [Apply locally + push to alts] -> Push(); then per-alt ack table:
                                 // for each party slot, altReport slot CdPlanBatchId == _pushedBatchId
                                 //   ? status glyph (applied/mismatch/error) : "pending"
    }

    private void StartFetch(bool force)
    {
        var jobs = _party.Select(p => p.Class).Distinct().ToList();
        var slug = _bossSlug;
        _fetchTask = Task.Run(async () =>
        {
            Dictionary<Class, RaalmFetchResult> results = [];
            foreach (var cls in jobs) // sequential: be polite, files are 3.4MB
                if (RaalmSlugs.SpecSlug(cls) is { } spec)
                    results[cls] = await _client.GetRankingAsync(spec, slug, force).ConfigureAwait(false);
            return results;
        });
    }
    // poll _fetchTask.IsCompleted in Draw(); on completion move Data into _files, Error into
    // _fetchErrors, min(FetchedAtUtc) into _cacheAge, then _candidates =
    // LogCandidateSelector.Rank(_files, [.. _party.Select(p => p.Class)]) and log
    // $"[LogPlanner] join rate: top candidate covers {c.Coverage}/{jobs} jobs" (spec: measure sparsity)

    private void Generate()
    {
        _generated.Clear();
        var enc = _encounter!;
        var module = BossModuleRegistry.CreateModuleForConfigPlanning(enc.ModuleType);
        var sm = module.StateMachine;
        var chosen = _candidates[_selectedCandidate];
        var fillins = LogCandidateSelector.FillIns(_files, [.. _party.Select(p => p.Class)], chosen);
        var tree = new StateMachineTree(sm);
        foreach (var (cls, std) in _party.Select(p => (p.Class, p.StandardModule)).Distinct())
        {
            var (reportId, fight, isFill) = chosen.FightByClass.TryGetValue(cls, out var f)
                ? (chosen.ReportId, f, false)
                : fillins.TryGetValue(cls, out var fi) ? (fi.ReportId, fi.Fight, true) : default;
            if (fight == null)
                continue; // job has no raalm data at all - surfaced as a missing row in DrawResults
            var gen = LogPlanGenerator.Generate(enc.ModuleType, enc.PlanLevel, cls, std, fight, reportId, sm);
            _generated.Add((cls, gen, LogPlanValidator.Validate(gen.Plan, tree), isFill));
        }
        _partyIssues = LogPlanValidator.ValidateParty(
            [.. _generated.Select(g => (g.Class, g.Gen.Plan))], tree);
    }
    // add field: private List<PlanIssue> _partyIssues = []; rendered by DrawResults below the
    // per-job sections (overlap warnings are cross-job, they belong to the batch, not one plan)

    private void Push()
    {
        var enc = _encounter!.ModuleType;
        _pushedBatchId = DateTime.UtcNow.Ticks;
        var json = LogPlanBatchSync.Serialize(_pushedBatchId, enc, _generated.Select(g => g.Gen.Plan));
        var mainClass = _ws.Party.Player()?.Class ?? Class.None;
        LogPlanBatchSync.Apply(json, _planDB, mainClass); // main applies its own locally
        _pushWriter?.WriteCdPlanBatch(json);
    }
}
```
Implement the `Draw*` bodies fully (tables via `ImGui.BeginTable` following `MultiboxPositionEditor`); they render the state above and nothing else — no logic beyond what's shown. `CreateModuleForConfigPlanning` allocates a throwaway module each Generate; cache the `(sm, tree)` pair per encounter selection.

- [ ] **Step 2: Command wiring**

`Plugin.cs` `OnCommand` switch: add
```csharp
case "LOGPLAN":
    HandleLogPlanCommand();
    break;
```
and:
```csharp
private void HandleLogPlanCommand()
{
    if (Service.Config.Get<MultiboxConfig>().Role != MultiboxRole.Main && _mboxCdPlanWriter == null)
        Service.Log("[LogPlanner] note: no multibox main transport - plans will only apply locally");
    var cacheDir = Path.Combine(_dalamud.ConfigDirectory.FullName, "raalm");
    _ = new LogPlanner.UILogPlannerWindow(_rotationDatabase.Plans, _ws, _mboxCdPlanWriter,
        () => _altReport, cacheDir);
}
```
Match the actual enum/field names in `MultiboxConfig` (`Role`, values per `MultiboxConfig.cs`) and Plugin's alt-report field; detached `UIWindow` construction shows the window (existing pattern at Plugin.cs:352). Also register the subcommand in the `/bmr` help text where the other subcommands are listed.

- [ ] **Step 3: Build + full check run**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests`
Expected: zero warnings, all checks pass.

- [ ] **Step 4: Commit**

```bash
git add BossMod/LogPlanner/UILogPlannerWindow.cs BossMod/Framework/Plugin.cs
git commit -m "feat: log cooldown planner window and /bmr logplan command"
```

---

### Task 15: Final verification + docs

**Files:**
- Modify: `docs/superpowers/plans/2026-07-17-log-driven-cooldown-planning.md` (tick boxes)
- Create: `BossMod/LogPlanner/README.md`

- [ ] **Step 1: Full build + full harness run**

Run: `dotnet build BossMod/BossModReborn.csproj -c Debug && dotnet run --project Tools/LogPlannerTests`
Expected: zero warnings, every registered check passes.

- [ ] **Step 2: Write module README**

`BossMod/LogPlanner/README.md` — one page: what the feature does, data source + slug conventions, the four-step generation pipeline, the 0x03 batch channel and ack semantics, the preset gate, and the v1.1 upgrade path (FFLogs full-report fetch for whole-party coherence, boss-event landmark anchoring, mit targets). Link the spec.

- [ ] **Step 3: In-game manual checklist** (requires Windows game clients; record outcomes in the PR description)

1. Main: `/bmr logplan`, pick an encounter with a raalm-covered boss slug, Fetch → candidates appear with coverage/comp columns; join-rate line appears in `/xllog`.
2. Generate → per-job plans listed with warnings; Edit opens the timeline editor showing entries at sane times.
3. Push → alts log `applied cd-plan batch`; ack table shows all applied; alts' `PlanDatabase` dirs contain the guid files; plan selected in each alt's rotation UI.
4. Pull the boss on alts with AI + preset active: preset suspends (rotation still runs from the plan's standard module), mits/pots fire at planned times; wipe → preset resumes.
5. Re-push after editing → same guids overwrite, no duplicates.

- [ ] **Step 4: Commit**

```bash
git add BossMod/LogPlanner/README.md docs/superpowers/plans/2026-07-17-log-driven-cooldown-planning.md
git commit -m "docs: log planner module readme and plan checklist"
```
