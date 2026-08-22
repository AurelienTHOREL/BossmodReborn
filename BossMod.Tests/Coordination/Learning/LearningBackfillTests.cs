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

    [Fact]
    public void FirstCallProcessesAndPopulatesStoreSecondCallIsANoOp()
    {
        var (replay, moduleType) = BuildDeathReplay("x.log");
        var store = new LearningStore();
        var shapes = new StubShapes(UntargetedCircle);

        var first = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, new WPos(100f, 100f), 20f);

        Assert.Equal(1, first.Processed);
        Assert.NotEmpty(store.Records);
        Assert.Contains($"x.log|{moduleType.FullName}", store.ProcessedLogs);
        var recordedPulls = store.Records.Values.Sum(r => r.Pulls.Count);

        var second = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, new WPos(100f, 100f), 20f);

        Assert.Equal(0, second.Processed);
        Assert.Equal(recordedPulls, store.Records.Values.Sum(r => r.Pulls.Count)); // store unchanged
    }

    [Fact]
    public void SameLogDifferentEncounterTypesAreIndependentlyKeyed()
    {
        var (replay, moduleType) = BuildDeathReplay("z.log");
        var store = new LearningStore();
        var shapes = new StubShapes(UntargetedCircle);
        var nonMatching = typeof(LearningBackfillTests);

        // non-matching type first: 0 processed, but it must NOT block the matching type below
        var first = LearningBackfill.ProcessReplay(replay, nonMatching, store, shapes, new WPos(100f, 100f), 20f);
        Assert.Equal(0, first.Processed);
        Assert.Empty(store.Records);

        var second = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, new WPos(100f, 100f), 20f);
        Assert.Equal(1, second.Processed);
        Assert.NotEmpty(store.Records);

        Assert.Contains($"z.log|{nonMatching.FullName}", store.ProcessedLogs);
        Assert.Contains($"z.log|{moduleType.FullName}", store.ProcessedLogs);
        Assert.Equal(2, store.ProcessedLogs.Count); // distinct per-type keys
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

        Assert.Equal(0, processed.Processed);
        Assert.Empty(store.Records);
        Assert.Contains($"y.log|{typeof(LearningBackfillTests).FullName}", store.ProcessedLogs);
    }

    [Fact]
    public void OversizedPartyIsSkippedNotMisattributed()
    {
        // 9 members = alliance/cross-party layout; slot order no longer maps to MT..R2 roles
        var (replay, moduleType) = BuildDeathReplay("big.log", partyCount: 9);
        var store = new LearningStore();

        var processed = LearningBackfill.ProcessReplay(replay, moduleType, store,
            new StubShapes(UntargetedCircle), new WPos(100f, 100f), 20f);

        Assert.Equal(0, processed.Processed);
        Assert.Empty(store.Records);
    }

    [Fact]
    public void UndersizedPartyIsSkippedNotMisattributed()
    {
        // 7 members = a missing middle slot compacted away; every later index shifts one role
        var (replay, moduleType) = BuildDeathReplay("small.log", partyCount: 7);
        var store = new LearningStore();

        var processed = LearningBackfill.ProcessReplay(replay, moduleType, store,
            new StubShapes(UntargetedCircle), new WPos(100f, 100f), 20f);

        Assert.Equal(0, processed.Processed);
        Assert.Empty(store.Records);
    }

    [Fact]
    public void NonPlayerPartyMemberIsSkippedNotMisattributed()
    {
        // an NPC ally (trust/duty-support) in the party list breaks the slot->role assumption
        var (replay, moduleType) = BuildDeathReplay("npc.log");
        replay.Encounters[0].PartyMembers[0].p.Type = ActorType.Buddy;
        var store = new LearningStore();

        var processed = LearningBackfill.ProcessReplay(replay, moduleType, store,
            new StubShapes(UntargetedCircle), new WPos(100f, 100f), 20f);

        Assert.Equal(0, processed.Processed);
        Assert.Empty(store.Records);
    }

    [Fact]
    public void EmptyPathSkipsIdempotenceBookkeepingButStillProcesses()
    {
        var (replay, moduleType) = BuildDeathReplay("");
        var store = new LearningStore();
        var shapes = new StubShapes(UntargetedCircle);

        var first = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, new WPos(100f, 100f), 20f);
        var second = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, new WPos(100f, 100f), 20f);

        Assert.Equal(1, first.Processed);
        Assert.Equal(1, second.Processed); // no stable identity -> never deduped
        Assert.Empty(store.ProcessedLogs);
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

        Assert.True(processed.Processed > 0);
        Assert.NotEmpty(store.Records);
        foreach (var key in store.Records.Keys)
        {
            Assert.True(MechanicFingerprint.TryParse(key, out _), $"fingerprint '{key}' failed to round-trip");
        }
    }
}
