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

public class LearningBackfillTests
{
    private sealed class StubShapes(ActionShapeInfo? shape) : IActionShapeProvider
    {
        public ActionShapeInfo? GetShape(ActionID id) => shape;
    }

    private static readonly ActionShapeInfo UntargetedCircle = new(ZoneShape.Circle, 8f, 0f, 0f, 0f, SelfCentered: true, Targeted: false);

    // any real (OID, ModuleType) pair from the live registry: ProcessReplay matches encounters to
    // encounterType via BossModuleRegistry.FindByOID (see report for why - a bare Replay carries no
    // module Type of its own, only the primary actor's OID, so the registry is the only correct
    // place to bridge them; this also means the pure test below exercises the exact same matching
    // path a real backfill run would).
    private static (Type moduleType, uint oid) PickRegisteredModule()
        => BossModuleRegistry.RegisteredModules.Select(kv => (kv.Value.ModuleType, kv.Key)).First();

    [Fact]
    public void FirstCallProcessesAndPopulatesStoreSecondCallIsANoOp()
    {
        var (moduleType, oid) = PickRegisteredModule();
        var (replay, _, _) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(oid, 100f, 100f)
            .MovePlayer(0, 1f, 103f, 100f)
            .MovePlayer(1, 1f, 115f, 100f)
            .AddCast(oid, 111, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();
        replay.Path = "x.log";
        var store = new LearningStore();
        var shapes = new StubShapes(UntargetedCircle);

        var first = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, new WPos(100f, 100f), 20f);

        Assert.Equal(1, first);
        Assert.NotEmpty(store.Records);
        Assert.Contains("x.log", store.ProcessedLogs);
        var recordedPulls = store.Records.Values.Sum(r => r.Pulls.Count);

        var second = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, new WPos(100f, 100f), 20f);

        Assert.Equal(0, second);
        Assert.Equal(recordedPulls, store.Records.Values.Sum(r => r.Pulls.Count)); // store unchanged
    }

    [Fact]
    public void NonMatchingEncounterTypeProcessesNothingButStillMarksThePathProcessed()
    {
        var (_, oid) = PickRegisteredModule();
        var (replay, _, _) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(oid, 100f, 100f)
            .AddCast(oid, 111, 5f, 8f, 100f, 100f, (0, true))
            .Build();
        replay.Path = "y.log";
        var store = new LearningStore();

        var processed = LearningBackfill.ProcessReplay(replay, typeof(LearningBackfillTests), store,
            new StubShapes(UntargetedCircle), new WPos(100f, 100f), 20f);

        Assert.Equal(0, processed);
        Assert.Empty(store.Records);
        Assert.Contains("y.log", store.ProcessedLogs);
    }

    // golden replay smoke test: skips cleanly when no local replay fixtures are configured, so CI and
    // dev machines without BMR_REPLAY_DIR stay green (mirrors HintCoverageAnalyzerTests' guard)
    public static string? ReplayDir => Environment.GetEnvironmentVariable("BMR_REPLAY_DIR");

    [Fact]
    public void ProcessesRealReplayAndEveryRecordedFingerprintRoundTrips()
    {
        if (ReplayDir == null)
        {
            Console.WriteLine("Skipping ProcessesRealReplayAndEveryRecordedFingerprintRoundTrips: BMR_REPLAY_DIR not set");
            return;
        }

        var log = Directory.EnumerateFiles(ReplayDir, "*.log").First();
        float progress = 0;
        var replay = ReplayParserLog.Parse(log, ref progress, CancellationToken.None);

        Type? matchType = null;
        foreach (var enc in replay.Encounters)
        {
            if (BossModuleRegistry.FindByOID(enc.OID) is { } info)
            {
                matchType = info.ModuleType;
                break;
            }
        }
        if (matchType == null)
        {
            Console.WriteLine("Skipping ProcessesRealReplayAndEveryRecordedFingerprintRoundTrips: " +
                "no registered module OID found among this replay's encounters");
            return;
        }

        var store = new LearningStore();
        var processed = LearningBackfill.ProcessReplay(replay, matchType, store, new SheetShapeProvider(), default, 30f);

        Assert.True(processed > 0);
        Assert.NotEmpty(store.Records);
        foreach (var key in store.Records.Keys)
        {
            Assert.True(MechanicFingerprint.TryParse(key, out _), $"fingerprint '{key}' failed to round-trip");
        }
    }
}
