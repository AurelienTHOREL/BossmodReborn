using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BossMod.Coordination;
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

// covers ReplayIngest.Run - the seam both `/bmr learn` and `ReplayDump learn` sit on: the batch loop,
// LEARNED/SKIP reporting, per-log failure isolation, the summary/exit-code contract, the dry-run vs
// apply decision, and the changelog written for every ingested log. LearningBackfill.ProcessReplay's
// own analysis correctness is covered by LearningBackfillTests; this file injects fakes for shape
// lookup, arena resolution and replay loading so no log parsing or Lumina access is needed.
public class ReplayIngestTests : IDisposable
{
    private sealed class StubShapes(ActionShapeInfo? shape) : IActionShapeProvider
    {
        public ActionShapeInfo? GetShape(ActionID id) => shape;
    }

    private static readonly ActionShapeInfo UntargetedCircle = new(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false);
    private static readonly Func<uint, (WPos Center, float Radius)> FixedArena = _ => (new WPos(100f, 100f), 20f);
    private static readonly DateTime Stamp = new(2026, 8, 22, 12, 0, 0, DateTimeKind.Utc);

    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var d in _tempDirs.Where(Directory.Exists))
            Directory.Delete(d, true);
        GC.SuppressFinalize(this);
    }

    private string NewDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"bmr-{prefix}-{Guid.NewGuid()}");
        _tempDirs.Add(dir);
        return dir;
    }

    private static (Type moduleType, uint oid) PickRegisteredModule()
        => BossModuleRegistry.RegisteredModules.Select(kv => (kv.Value.ModuleType, kv.Key)).First();

    private static (Replay replay, Type moduleType) BuildDeathReplay(string path, int partyCount = 8)
    {
        var (moduleType, oid) = PickRegisteredModule();
        var (replay, _, _) = new ReplayTestBuilder(partyCount)
            .AddState(0x10, 0f, 30f)
            .AddBoss(oid, 100f, 100f)
            .MovePlayer(0, 1f, 103f, 100f)
            .MovePlayer(1, 1f, 115f, 100f)
            .AddCast(oid, 111, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        replay.Path = path;
        return (replay, moduleType);
    }

    private IngestOptions Options(string path, string learningDir, Func<string, Replay> load, bool apply = false,
        Func<Type, IReadOnlyList<PlanAdjustment>, List<string>, bool>? applyAdjustments = null, Type? onlyModule = null,
        int maxParallelism = 1)
        => new(path, learningDir, new StubShapes(UntargetedCircle), FixedArena, load, Stamp)
        {
            Apply = apply,
            ApplyAdjustments = applyAdjustments,
            OnlyModule = onlyModule,
            MaxParallelism = maxParallelism,
        };

    private static Func<string, Replay> Loader(string expected, Replay replay)
        => log => log == expected ? replay : throw new InvalidOperationException($"unexpected log '{log}'");

    [Fact]
    public void ProcessesMatchingLogAndPrintsLearnedAndSummary()
    {
        var (replay, moduleType) = BuildDeathReplay("single.log");
        var dir = NewDir("ingest");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var result = ReplayIngest.Run(Options("single.log", dir, Loader("single.log", replay)), stdout, stderr);

        Assert.Equal(1, result.Learned);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"LEARNED {moduleType.Name} (1 encounter(s))", stdout.ToString());
        Assert.Contains("learned 1, skipped 0, failed 0", stdout.ToString());
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public void WritesAChangelogForEveryIngestedLog()
    {
        var (replay, moduleType) = BuildDeathReplay("changelog.log");
        var dir = NewDir("ingest");

        ReplayIngest.Run(Options("changelog.log", dir, Loader("changelog.log", replay)));

        var changelog = LearningPaths.ChangelogFor(dir, moduleType);
        Assert.True(File.Exists(changelog));
        var text = File.ReadAllText(changelog);
        Assert.Contains("# Coordination learning changelog", text);
        Assert.Contains("2026-08-22 12:00:00", text);
        Assert.Contains("changelog.log", text);
        Assert.Contains("- deaths: 1 observed", text);
    }

    // the reported gap: replay-derived learning could never patch a plan, because the backfill
    // discarded its own analysis result. The adjustments must reach the host's apply seam.
    [Fact]
    public void ApplyHandsDerivedAdjustmentsToTheHost()
    {
        var (replay, moduleType) = BuildDeathReplay("apply.log");
        var dir = NewDir("ingest");
        var seen = new List<PlanAdjustment>();

        var result = ReplayIngest.Run(Options("apply.log", dir, Loader("apply.log", replay), apply: true,
            applyAdjustments: (_, adjustments, _) => { seen.AddRange(adjustments); return true; }));

        Assert.NotEmpty(seen);
        Assert.Contains(seen, a => a.Kind == AdjustmentKind.AddConstraint);
        Assert.True(result.Results.Single().Applied);
        Assert.Contains("applied", File.ReadAllText(LearningPaths.ChangelogFor(dir, moduleType)));
    }

    [Fact]
    public void DryRunDerivesAdjustmentsButNeverCallsTheHost()
    {
        var (replay, moduleType) = BuildDeathReplay("dry.log");
        var dir = NewDir("ingest");
        var called = false;

        var result = ReplayIngest.Run(Options("dry.log", dir, Loader("dry.log", replay),
            applyAdjustments: (_, _, _) => { called = true; return true; }));

        Assert.False(called);
        Assert.False(result.Results.Single().Applied);
        var text = File.ReadAllText(LearningPaths.ChangelogFor(dir, moduleType));
        Assert.Contains("dry run", text);
        Assert.Contains("re-run with 'apply' to commit them", text);
    }

    [Fact]
    public void ApplyWithoutAHostSeamIsReportedRatherThanSilentlyDropped()
    {
        var (replay, moduleType) = BuildDeathReplay("nohost.log");
        var dir = NewDir("ingest");

        var result = ReplayIngest.Run(Options("nohost.log", dir, Loader("nohost.log", replay), apply: true));

        Assert.False(result.Results.Single().Applied);
        Assert.Contains("no plan database is available", File.ReadAllText(LearningPaths.ChangelogFor(dir, moduleType)));
    }

    [Fact]
    public void NonStandardPartyEncounterIsRecordedAsSkippedInTheChangelog()
    {
        // 9 members = alliance/cross-party layout; LearningBackfill.IsCleanEightMan skips the
        // encounter, but the log itself is still handled - previously that left no trace at all
        var (replay, moduleType) = BuildDeathReplay("oversized.log", partyCount: 9);
        var dir = NewDir("ingest");
        var stdout = new StringWriter();

        var result = ReplayIngest.Run(Options("oversized.log", dir, Loader("oversized.log", replay)), stdout);

        Assert.Equal(1, result.Learned);
        Assert.Equal(0, result.Failed);
        Assert.Contains($"LEARNED {moduleType.Name} (0 encounter(s))", stdout.ToString());
        Assert.Contains("not a clean 8-man", File.ReadAllText(LearningPaths.ChangelogFor(dir, moduleType)));
    }

    [Fact]
    public void SecondRunOnSameInputReportsSkip()
    {
        var (replay, moduleType) = BuildDeathReplay("rerun.log");
        var dir = NewDir("ingest");
        var load = Loader("rerun.log", replay);

        var first = ReplayIngest.Run(Options("rerun.log", dir, load));
        Assert.Equal(1, first.Learned);

        var stdout = new StringWriter();
        var second = ReplayIngest.Run(Options("rerun.log", dir, load), stdout);

        Assert.Equal(0, second.Learned);
        Assert.Equal(1, second.Skipped);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains($"SKIP {moduleType.Name} (already processed)", stdout.ToString());
    }

    [Fact]
    public void DirectoryBatchIsolatesPerLogFailureAndReportsCounts()
    {
        var (replay, moduleType) = BuildDeathReplay("");
        var logDir = NewDir("logs");
        var dir = NewDir("ingest");
        Directory.CreateDirectory(logDir);
        var goodLog = Path.Combine(logDir, "a.log");
        var badLog = Path.Combine(logDir, "b.log");
        File.WriteAllText(goodLog, "");
        File.WriteAllText(badLog, "");
        replay.Path = goodLog;

        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var result = ReplayIngest.Run(Options(logDir, dir,
            log => log == goodLog ? replay : throw new InvalidOperationException("corrupt replay")), stdout, stderr);

        Assert.Equal(1, result.Learned);
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"LEARNED {moduleType.Name} (1 encounter(s))", stdout.ToString());
        Assert.Contains("learned 1, skipped 0, failed 1", stdout.ToString());
        Assert.Contains($"FAIL {badLog}: corrupt replay", stderr.ToString());
    }

    // `/bmr learn` always scopes to the active module: the replay folder holds every fight ever
    // recorded, and folding all of them in from one command would rewrite unrelated plans
    [Fact]
    public void OnlyModuleIgnoresEncountersBelongingToOtherModules()
    {
        var (replay, moduleType) = BuildDeathReplay("other.log");
        var someoneElse = BossModuleRegistry.RegisteredModules.Values
            .Select(v => v.ModuleType).First(t => t != moduleType);
        var dir = NewDir("ingest");
        var stdout = new StringWriter();

        var result = ReplayIngest.Run(Options("other.log", dir, Loader("other.log", replay), onlyModule: someoneElse), stdout);

        Assert.Empty(result.Results);
        Assert.Equal(0, result.Learned);
        Assert.Equal(0, result.Failed);
        Assert.Equal(1, result.Scanned); // the log was read, it simply held nothing for this module
        Assert.DoesNotContain("LEARNED", stdout.ToString());
        Assert.False(File.Exists(LearningPaths.ChangelogFor(dir, moduleType)));
    }

    [Fact]
    public void OnlyModuleStillLearnsFromItsOwnEncounters()
    {
        var (replay, moduleType) = BuildDeathReplay("mine.log");
        var dir = NewDir("ingest");

        var result = ReplayIngest.Run(Options("mine.log", dir, Loader("mine.log", replay), onlyModule: moduleType));

        Assert.Equal(1, result.Learned);
        Assert.True(File.Exists(LearningPaths.ChangelogFor(dir, moduleType)));
    }

    // knowing the module up front means the idempotence check can run before the parse, which is
    // what makes re-running over a folder of multi-hundred-megabyte logs cheap
    [Fact]
    public void OnlyModuleSkipsAnAlreadyProcessedLogWithoutParsingIt()
    {
        var (replay, moduleType) = BuildDeathReplay("cached.log");
        var dir = NewDir("ingest");
        var parses = 0;
        Func<string, Replay> counting = log =>
        {
            ++parses;
            return log == "cached.log" ? replay : throw new InvalidOperationException($"unexpected log '{log}'");
        };

        Assert.Equal(1, ReplayIngest.Run(Options("cached.log", dir, counting, onlyModule: moduleType)).Learned);
        Assert.Equal(1, parses);

        var stdout = new StringWriter();
        var second = ReplayIngest.Run(Options("cached.log", dir, counting, onlyModule: moduleType), stdout);

        Assert.Equal(1, parses); // not re-read
        Assert.Equal(1, second.Skipped);
        Assert.Contains($"SKIP {moduleType.Name} (already processed)", stdout.ToString());
    }

    [Fact]
    public void SummaryCountsEveryLogScannedNotJustTheMatchingOnes()
    {
        var (replay, moduleType) = BuildDeathReplay("");
        var logDir = NewDir("logs");
        var dir = NewDir("ingest");
        Directory.CreateDirectory(logDir);
        var mine = Path.Combine(logDir, "a.log");
        var theirs = Path.Combine(logDir, "b.log");
        File.WriteAllText(mine, "");
        File.WriteAllText(theirs, "");
        replay.Path = mine;

        var (otherReplay, _) = BuildDeathReplay(theirs);
        otherReplay.Encounters.Clear(); // a log with nothing this module can learn from

        var stdout = new StringWriter();
        var result = ReplayIngest.Run(Options(logDir, dir,
            log => log == mine ? replay : otherReplay, onlyModule: moduleType), stdout);

        Assert.Equal(2, result.Scanned);
        Assert.Equal(1, result.Learned);
        Assert.Contains("scanned 2 log(s); learned 1, skipped 0, failed 0", stdout.ToString());
    }
}
