using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using BossMod.Coordination;
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

// ReplayIngest parses replays on worker threads and analyses them one at a time in log order. The
// split matters: parsing is the wall-clock cost and is per-log independent, while the analysis stage
// mutates a store whose contents decide every later verdict (frame election, cross-pull shape
// bracketing, refinement counters). These tests pin both halves of that contract.
public class ReplayIngestParallelTests : IDisposable
{
    private sealed class StubShapes : IActionShapeProvider
    {
        public ActionShapeInfo? GetShape(ActionID id) => null; // force the cross-pull geometry path
    }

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

    // each log gets a distinct geometry so the analysis genuinely accumulates across them and an
    // out-of-order run would produce a different store
    private static Replay BuildReplay(string path, int seed)
    {
        var (_, oid) = PickRegisteredModule();
        var (replay, _, _) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(oid, 100f, 100f)
            .MovePlayer(0, 1f, 100f + seed, 100f)
            .MovePlayer(1, 1f, 112f + seed, 100f)
            .MovePlayer(2, 1f, 118f, 100f)
            .AddCast(oid, 111, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        replay.Path = path;
        return replay;
    }

    private IngestOptions Options(string path, string dir, Func<string, Replay> load, int maxParallelism)
        => new(path, dir, new StubShapes(), FixedArena, load, Stamp) { MaxParallelism = maxParallelism };

    private (string dir, List<string> logs) MakeLogDir(int count)
    {
        var logDir = NewDir("logs");
        Directory.CreateDirectory(logDir);
        var logs = new List<string>();
        for (var i = 0; i < count; ++i)
        {
            var log = Path.Combine(logDir, $"{i:D2}.log");
            File.WriteAllText(log, "");
            logs.Add(log);
        }
        return (logDir, logs);
    }

    // proves the parse stage really runs wide. Every worker signals, then waits for the others: if
    // parsing were serialised only the last caller would ever see the countdown reach zero.
    [Fact]
    public void ParsesReplaysConcurrently()
    {
        const int Count = 3;
        var (logDir, logs) = MakeLogDir(Count);
        var replays = logs.Select((l, i) => BuildReplay(l, i)).ToList();
        var gate = new CountdownEvent(Count);
        var sawEveryoneElse = new bool[Count];

        var result = ReplayIngest.Run(Options(logDir, NewDir("ingest"), log =>
        {
            var index = logs.IndexOf(log);
            gate.Signal();
            sawEveryoneElse[index] = gate.Wait(TimeSpan.FromSeconds(10));
            return replays[index];
        }, maxParallelism: Count));

        Assert.Equal(Count, result.Scanned);
        Assert.All(sawEveryoneElse, Assert.True);
    }

    [Fact]
    public void SingleParallelismKeepsParsingSequential()
    {
        const int Count = 3;
        var (logDir, logs) = MakeLogDir(Count);
        var replays = logs.Select((l, i) => BuildReplay(l, i)).ToList();
        var active = 0;
        var maxActive = 0;

        ReplayIngest.Run(Options(logDir, NewDir("ingest"), log =>
        {
            var now = Interlocked.Increment(ref active);
            maxActive = Math.Max(maxActive, now);
            Interlocked.Decrement(ref active);
            return replays[logs.IndexOf(log)];
        }, maxParallelism: 1));

        Assert.Equal(1, maxActive);
    }

    // the store decides every later verdict, so a parallel run must land on byte-identical state.
    // If analysis ever gets parallelised this fails, which is the point.
    [Fact]
    public void ParallelAndSequentialRunsProduceIdenticalStores()
    {
        const int Count = 6;
        var (logDir, logs) = MakeLogDir(Count);
        var moduleType = PickRegisteredModule().moduleType;

        var sequentialDir = NewDir("seq");
        var parallelDir = NewDir("par");
        // fresh Replay objects per run so neither run can observe the other's leftovers
        ReplayIngest.Run(Options(logDir, sequentialDir, log => BuildReplay(log, logs.IndexOf(log)), maxParallelism: 1));
        ReplayIngest.Run(Options(logDir, parallelDir, log => BuildReplay(log, logs.IndexOf(log)), maxParallelism: 4));

        // learned ids are fresh GUIDs per entry, so they differ between ANY two runs, sequential
        // ones included; everything else - observed pulls, inferred radii, refinement counters,
        // record ordering - must match exactly
        var sequential = NormalizeLearnedIds(File.ReadAllText(LearningPaths.StoreFor(sequentialDir, moduleType)));
        var parallel = NormalizeLearnedIds(File.ReadAllText(LearningPaths.StoreFor(parallelDir, moduleType)));
        Assert.Equal(sequential, parallel);
    }

    private static string NormalizeLearnedIds(string json)
        => System.Text.RegularExpressions.Regex.Replace(json,
            "\"(LearnedEntryId|LearnedGoToId|LearnedId)\": \"[0-9a-f]*\"", "\"$1\": \"<id>\"");

    [Fact]
    public void ResultsStayInLogOrderRegardlessOfParseCompletionOrder()
    {
        const int Count = 4;
        var (logDir, logs) = MakeLogDir(Count);
        var replays = logs.Select((l, i) => BuildReplay(l, i)).ToList();

        // finish the parses in reverse: the first log sleeps longest, so completion order is the
        // opposite of log order and only explicit ordering can save the result sequence
        var result = ReplayIngest.Run(Options(logDir, NewDir("ingest"), log =>
        {
            var index = logs.IndexOf(log);
            Thread.Sleep(20 * (Count - index));
            return replays[index];
        }, maxParallelism: Count));

        Assert.Equal(logs, result.Results.Select(r => r.Log).ToList());
    }

    [Fact]
    public void OneUnparseableLogFailsAloneAndTheChunkStillCompletes()
    {
        const int Count = 4;
        var (logDir, logs) = MakeLogDir(Count);
        var replays = logs.Select((l, i) => BuildReplay(l, i)).ToList();
        var stderr = new StringWriter();

        var result = ReplayIngest.Run(Options(logDir, NewDir("ingest"), log =>
        {
            var index = logs.IndexOf(log);
            return index == 1 ? throw new InvalidOperationException("corrupt replay") : replays[index];
        }, maxParallelism: Count), null, stderr);

        Assert.Equal(1, result.Failed);
        Assert.Equal(Count - 1, result.Learned);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"FAIL {logs[1]}: corrupt replay", stderr.ToString());
    }

    // memory bound: chunks are capped by cumulative log size, not just count, because a parsed
    // Replay is roughly 11x its log on disk
    [Fact]
    public void ChunksAreBoundedByCumulativeLogSize()
    {
        var (logDir, logs) = MakeLogDir(4);
        foreach (var log in logs)
            File.WriteAllBytes(log, new byte[400]);

        var index = 0;
        var first = ReplayIngest.NextChunk(logs, ref index, degree: 4, maxBytes: 1000);
        Assert.Equal(2, first.Count); // a third would exceed the budget
        Assert.Equal(2, index);

        var second = ReplayIngest.NextChunk(logs, ref index, degree: 4, maxBytes: 1000);
        Assert.Equal(2, second.Count);
        Assert.Equal(logs, first.Concat(second).ToList());
    }

    [Fact]
    public void ALogLargerThanTheWholeBudgetStillGetsItsOwnChunk()
    {
        var (logDir, logs) = MakeLogDir(2);
        File.WriteAllBytes(logs[0], new byte[4096]);
        File.WriteAllBytes(logs[1], new byte[4096]);

        var index = 0;
        var chunk = ReplayIngest.NextChunk(logs, ref index, degree: 4, maxBytes: 16);

        Assert.Single(chunk); // never zero - that would spin forever
        Assert.Equal(1, index);
    }

    [Fact]
    public void DegreeStillCapsChunkSizeWhenLogsAreTiny()
    {
        var (logDir, logs) = MakeLogDir(5);
        var index = 0;
        var chunk = ReplayIngest.NextChunk(logs, ref index, degree: 2, maxBytes: long.MaxValue);

        Assert.Equal(2, chunk.Count);
    }
}
