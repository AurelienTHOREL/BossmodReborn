using System.Linq;
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

// a long telegraph routinely starts in one state and resolves in the next. Both times land in one
// PullSample and are consumed as a single window on the CAST's state timeline (WipeAnalyzer.Window,
// HasHandAuthoredDirective), so reading the resolve off its own state's clock produced
// ResolveStateTime < CastStateTime and collapsed the learned window to zero length.
public class CastExtractionStateWindowTests
{
    private const uint BossOid = 0x3000;

    private static CastObservation ExtractSingle(float castStart, float castEnd, params (uint id, float enter, float exit)[] states)
    {
        var builder = new ReplayTestBuilder();
        foreach (var (id, enter, exit) in states)
            builder.AddState(id, enter, exit);
        var (replay, enc, roles) = builder
            .AddBoss(BossOid, 100f, 100f)
            .MovePlayer(0, 0.5f, 100f, 100f)
            .MovePlayer(1, 0.5f, 118f, 100f)
            .AddCast(BossOid, 4242, castStart, castEnd, 100f, 100f, (0, true))
            .Build();

        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);
        return CastExtraction.Extract(replay, enc, roles, deaths, new WPos(100f, 100f)).Single();
    }

    [Fact]
    public void ResolveIsRebasedOntoTheCastsStateSoTheWindowNeverInverts()
    {
        // cast 8s..12s: starts in state 0x10 (entry 0s), resolves in state 0x20 (entry 10s)
        var obs = ExtractSingle(8f, 12f, (0x10, 0f, 10f), (0x20, 10f, 25f));

        Assert.Equal(0x10u, obs.Fingerprint.StateID);
        Assert.Equal(8f, obs.Sample.CastStateTime, 3);
        Assert.Equal(12f, obs.Sample.ResolveStateTime, 3); // NOT 2f, which is where it sits on state 0x20's clock
        Assert.True(obs.Sample.ResolveStateTime > obs.Sample.CastStateTime);
    }

    [Fact]
    public void SingleStateCastKeepsItsStateRelativeTimes()
    {
        var obs = ExtractSingle(4f, 7f, (0x10, 0f, 25f));

        Assert.Equal(4f, obs.Sample.CastStateTime, 3);
        Assert.Equal(7f, obs.Sample.ResolveStateTime, 3);
    }

    [Fact]
    public void CastStartingMidEncounterIsRelativeToItsOwnStateEntry()
    {
        // cast 14s..16s, wholly inside state 0x20 which starts at 10s
        var obs = ExtractSingle(14f, 16f, (0x10, 0f, 10f), (0x20, 10f, 25f));

        Assert.Equal(0x20u, obs.Fingerprint.StateID);
        Assert.Equal(4f, obs.Sample.CastStateTime, 3);
        Assert.Equal(6f, obs.Sample.ResolveStateTime, 3);
    }
}
