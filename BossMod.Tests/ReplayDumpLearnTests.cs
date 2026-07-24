using System;
using System.IO;
using System.Linq;
using BossMod;
using BossMod.Coordination;
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using ReplayDump;
using Xunit;

namespace BossMod.Tests;

// covers the "learn" subcommand's seam (LearnCommand.Run): the batch loop, LEARNED/SKIP reporting,
// per-log failure isolation, and the summary/exit-code contract. LearningBackfill.ProcessReplay's own
// analysis correctness (idempotence keying, role/party validation) is covered by
// Coordination/Learning/LearningBackfillTests.cs - this file only exercises the glue Program.cs's
// "learn" subcommand wires around it, injecting fakes for shape lookup, arena resolution, and replay
// loading so no real log file parsing or Lumina/live-module access is needed.
public class ReplayDumpLearnTests
{
    private sealed class StubShapes(ActionShapeInfo? shape) : IActionShapeProvider
    {
        public ActionShapeInfo? GetShape(ActionID id) => shape;
    }

    private static readonly ActionShapeInfo UntargetedCircle = new(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false);
    private static readonly Func<uint, (WPos Center, float Radius)> FixedArena = _ => (new WPos(100f, 100f), 20f);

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

    private static string NewStoreDir() => Path.Combine(Path.GetTempPath(), $"bmr-learn-cmd-{Guid.NewGuid()}");

    [Fact]
    public void Run_ProcessesMatchingLog_PrintsLearnedAndSummary()
    {
        var (replay, moduleType) = BuildDeathReplay("single.log");
        var storeDir = NewStoreDir();
        try
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            var result = LearnCommand.Run("single.log", storeDir, new StubShapes(UntargetedCircle), FixedArena,
                log => log == "single.log" ? replay : throw new InvalidOperationException($"unexpected log '{log}'"),
                stdout, stderr);

            Assert.Equal(1, result.Learned);
            Assert.Equal(0, result.Skipped);
            Assert.Equal(0, result.Failed);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains($"LEARNED {moduleType.Name} (1 encounter(s) processed)", stdout.ToString());
            Assert.Contains("learned 1, skipped 0, failed 0", stdout.ToString());
            Assert.Empty(stderr.ToString());
        }
        finally
        {
            if (Directory.Exists(storeDir))
                Directory.Delete(storeDir, true);
        }
    }

    [Fact]
    public void Run_NonStandardPartyEncounter_PrintsZeroMatchedMessage()
    {
        // 9 members = alliance/cross-party layout; LearningBackfill.IsCleanEightMan skips the
        // encounter (processed stays 0), but the log itself is still successfully handled - the
        // "learned" counter and the zero-match message are the only observable difference.
        var (replay, moduleType) = BuildDeathReplay("oversized.log", partyCount: 9);
        var storeDir = NewStoreDir();
        try
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            var result = LearnCommand.Run("oversized.log", storeDir, new StubShapes(UntargetedCircle), FixedArena,
                log => log == "oversized.log" ? replay : throw new InvalidOperationException($"unexpected log '{log}'"),
                stdout, stderr);

            Assert.Equal(1, result.Learned);
            Assert.Equal(0, result.Skipped);
            Assert.Equal(0, result.Failed);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains($"LEARNED {moduleType.Name} (0 encounters matched filters)", stdout.ToString());
            Assert.Contains("learned 1, skipped 0, failed 0", stdout.ToString());
        }
        finally
        {
            if (Directory.Exists(storeDir))
                Directory.Delete(storeDir, true);
        }
    }

    [Fact]
    public void Run_SecondRunOnSameInput_ReportsSkip()
    {
        var (replay, moduleType) = BuildDeathReplay("rerun.log");
        var storeDir = NewStoreDir();
        try
        {
            Func<string, Replay> loadReplay = log => log == "rerun.log" ? replay : throw new InvalidOperationException($"unexpected log '{log}'");

            var first = LearnCommand.Run("rerun.log", storeDir, new StubShapes(UntargetedCircle), FixedArena,
                loadReplay, new StringWriter(), new StringWriter());
            Assert.Equal(1, first.Learned);

            var stdout = new StringWriter();
            var second = LearnCommand.Run("rerun.log", storeDir, new StubShapes(UntargetedCircle), FixedArena,
                loadReplay, stdout, new StringWriter());

            Assert.Equal(0, second.Learned);
            Assert.Equal(1, second.Skipped);
            Assert.Equal(0, second.Failed);
            Assert.Equal(0, second.ExitCode);
            Assert.Contains($"SKIP {moduleType.Name} (already processed)", stdout.ToString());
            Assert.Contains("learned 0, skipped 1, failed 0", stdout.ToString());
        }
        finally
        {
            if (Directory.Exists(storeDir))
                Directory.Delete(storeDir, true);
        }
    }

    [Fact]
    public void Run_DirectoryBatch_IsolatesPerLogFailureAndReportsCounts()
    {
        var (replay, moduleType) = BuildDeathReplay("");
        var logDir = Path.Combine(Path.GetTempPath(), $"bmr-learn-logs-{Guid.NewGuid()}");
        var storeDir = NewStoreDir();
        try
        {
            Directory.CreateDirectory(logDir);
            var goodLog = Path.Combine(logDir, "a.log");
            var badLog = Path.Combine(logDir, "b.log");
            File.WriteAllText(goodLog, "");
            File.WriteAllText(badLog, "");
            replay.Path = goodLog;

            var stdout = new StringWriter();
            var stderr = new StringWriter();

            var result = LearnCommand.Run(logDir, storeDir, new StubShapes(UntargetedCircle), FixedArena,
                log => log == goodLog ? replay : throw new InvalidOperationException("corrupt replay"),
                stdout, stderr);

            Assert.Equal(1, result.Learned);
            Assert.Equal(0, result.Skipped);
            Assert.Equal(1, result.Failed);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains($"LEARNED {moduleType.Name} (1 encounter(s) processed)", stdout.ToString());
            Assert.Contains("learned 1, skipped 0, failed 1", stdout.ToString());
            Assert.Contains($"FAIL {badLog}: corrupt replay", stderr.ToString());
        }
        finally
        {
            if (Directory.Exists(logDir))
                Directory.Delete(logDir, true);
            if (Directory.Exists(storeDir))
                Directory.Delete(storeDir, true);
        }
    }
}
