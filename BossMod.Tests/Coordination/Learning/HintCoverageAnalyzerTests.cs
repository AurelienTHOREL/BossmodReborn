using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using BossMod.Assignments;
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class HintCoverageAnalyzerTests
{
    // WorldState's ctor reaches ActionDefinitions.Instance, which reads Service.Config; production
    // always calls Initialize() during plugin startup (Plugin.cs:122) before any world state exists,
    // but the test host never does - so tests that construct a real WorldState must do it themselves
    static HintCoverageAnalyzerTests() => TestInfra.TestConfigBootstrap.EnsureInitialized();

    // pure unit: no ops ever ran, so no module was ever active - the victim can never be resolved,
    // and every query must classify as uncovered.
    [Fact]
    public void EmptyOpsResolveEveryQueryToFalse()
    {
        var fingerprint = new MechanicFingerprint(0x10, 0x4501, 111, 0);
        var queries = new List<CoverageQuery> { new(fingerprint, new DateTime(2026, 1, 1), 1UL) };

        var result = HintCoverageAnalyzer.Reconstruct([], TimeSpan.TicksPerSecond, "test", queries,
            new Dictionary<ulong, PartyRolesConfig.Assignment>());

        Assert.True(result.TryGetValue(fingerprint, out var covered));
        Assert.False(covered);
    }

    // C1 guard: Reconstruct runs on PullObserver's background analysis thread and must NEVER call back
    // into Assignments.EffectiveAssignments (its RemapProvider delegate mutates CoordinationManager's
    // unsynchronized _execCache, which the main/framework thread mutates every frame via Apply() -
    // final-review C1). The assignmentByInstance snapshot is the only source of truth here; pin that
    // contract by wiring a flagging resolver and asserting it is never invoked.
    [Fact]
    public void NeverInvokesEffectiveAssignmentsRemapProvider()
    {
        var fingerprint = new MechanicFingerprint(0x10, 0x4501, 111, 0);
        var queries = new List<CoverageQuery> { new(fingerprint, new DateTime(2026, 1, 1), 1UL) };

        var invoked = false;
        var previous = EffectiveAssignments.RemapProvider;
        EffectiveAssignments.RemapProvider = _ =>
        {
            invoked = true;
            return RolePermutation.Identity;
        };
        try
        {
            var result = HintCoverageAnalyzer.Reconstruct([], TimeSpan.TicksPerSecond, "test", queries,
                new Dictionary<ulong, PartyRolesConfig.Assignment>());

            Assert.False(invoked);
            Assert.True(result.TryGetValue(fingerprint, out var covered));
            Assert.False(covered);
        }
        finally
        {
            EffectiveAssignments.RemapProvider = previous;
        }
    }

    [Fact]
    public void NoQueriesProducesEmptyResult()
    {
        var result = HintCoverageAnalyzer.Reconstruct([], TimeSpan.TicksPerSecond, "test", [],
            new Dictionary<ulong, PartyRolesConfig.Assignment>());

        Assert.Empty(result);
    }

    // golden replay smoke test: skips cleanly when no local replay fixtures are configured, so CI and
    // dev machines without BMR_REPLAY_DIR stay green (no SkippableFact dependency added, see report)
    public static string? ReplayDir => Environment.GetEnvironmentVariable("BMR_REPLAY_DIR");

    [Fact]
    public void ReconstructsCoverageFromRealReplay()
    {
        if (ReplayDir == null)
        {
            Console.WriteLine("Skipping ReconstructsCoverageFromRealReplay: BMR_REPLAY_DIR not set");
            return;
        }

        var log = Directory.EnumerateFiles(ReplayDir, "*.log").First();
        float progress = 0;
        var replay = ReplayParserLog.Parse(log, ref progress, CancellationToken.None);
        Assert.NotEmpty(replay.Ops);

        var res = HintCoverageAnalyzer.Reconstruct(replay.Ops, replay.QPF, replay.GameVersion, [],
            new Dictionary<ulong, PartyRolesConfig.Assignment>());

        Assert.Empty(res);
    }
}
