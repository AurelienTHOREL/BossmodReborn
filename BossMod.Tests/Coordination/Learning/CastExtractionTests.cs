using System.Linq;
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class CastExtractionTests
{
    // Replay.Action/Cast/ClientAction are records whose synthesized Equals/GetHashCode walk every
    // instance field, including the mutual back-references ReplayBuilder links for the local
    // player's tracked actions (Action.ClientAction <-> ClientAction.Action, Cast.ClientAction <->
    // ClientAction.Cast). Once that cycle exists, any hash-container or == use on the linked
    // Action/Cast recurses forever - a native, uncatchable StackOverflowException that killed
    // ReplayDump's "learn" subcommand (and would kill the live plugin via PullObserver). This test
    // retrofits that cycle onto an otherwise-ordinary cast/resolve pair and exercises every
    // Action-hashing/equality site CastExtraction touches (ClaimedResolves.Add/Contains,
    // DeadlyActions ToHashSet/Contains, and the direct == against a ContributingHit.Action) to
    // prove they're all reference-based now.
    [Fact]
    public void Extract_ResolvesCyclicClientActionLinkedCast_WithoutRecursingIntoClientAction()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 20f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 5f, 8f, 100f, 100f, (0, true))
            .KillPlayer(0, 8.1f)
            .Build();

        var boss = enc.ParticipantsByOID[0x4501][0];
        var cast = boss.Casts.Single();
        var resolve = replay.Actions.Single(a => a.ID == cast.ID && a.Source == boss);
        var clientAction = new Replay.ClientAction(cast.ID, 0, null, default, cast.Time.Start)
        {
            Action = resolve,
            Cast = cast,
        };
        resolve.ClientAction = clientAction;
        cast.ClientAction = clientAction;

        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);

        var obs = Assert.Single(CastExtraction.Extract(replay, enc, roles, deaths, new(100f, 100f)));
        Assert.True(obs.AnyDeath);
        Assert.True(obs.Sample.Roles.Single(r => r.Role == 0).Died);
    }

    [Fact]
    public void RepeatedCastsGetDistinctOccurrences()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 2f, 5f, 100f, 100f, (0, true))
            .AddCast(0x4501, 111, 8f, 11f, 100f, 100f, (1, true))
            .Build();

        var obs = CastExtraction.Extract(replay, enc, roles, [], new(100f, 100f));
        Assert.Equal(2, obs.Count);
        Assert.Equal(0, obs[0].Fingerprint.Occurrence);
        Assert.Equal(1, obs[1].Fingerprint.Occurrence);
        Assert.Equal(obs[0].Fingerprint with { Occurrence = 1 }, obs[1].Fingerprint);
    }

    [Fact]
    public void SamplesRecordHitAndFrames()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .MovePlayer(0, 1f, 105f, 100f)   // 5 east of boss/arena center
            .AddCast(0x4501, 111, 2f, 5f, 100f, 100f, (0, true))
            .KillPlayer(0, 5.1f)
            .Build();
        var deaths = DeathAnalysis.FindDeaths(replay, enc, roles);

        var o = Assert.Single(CastExtraction.Extract(replay, enc, roles, deaths, new(100f, 100f)));
        Assert.True(o.AnyDeath);
        var s0 = o.Sample.Roles.Single(r => r.Role == 0);
        Assert.True(s0.Hit);
        Assert.True(s0.Died);
        Assert.Equal(5f, s0.ArenaX, 1);
        Assert.Equal(0f, s0.ArenaZ, 1);
    }

    [Fact]
    public void OccurrencesFollowCastStartOrderAcrossSameOidParticipants()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)            // boss index 0, spawned first
            .AddBoss(0x4501, 110f, 100f)            // boss index 1, spawned later
            .AddCastFromBoss(1, 111, 2f, 5f, 110f, 100f, (0, true))   // later spawn casts FIRST
            .AddCastFromBoss(0, 111, 8f, 11f, 100f, 100f, (1, true))
            .Build();

        var obs = CastExtraction.Extract(replay, enc, roles, [], new(100f, 100f));
        Assert.Equal(2, obs.Count);
        Assert.Equal(ReplayTestBuilder.T0.AddSeconds(2), obs[0].Cast.Time.Start);
        Assert.Equal(0, obs[0].Fingerprint.Occurrence);
        Assert.Equal(1, obs[1].Fingerprint.Occurrence);
    }

    [Fact]
    public void OverlappingCastsClaimDistinctResolveActions()
    {
        var (replay, enc, roles) = new ReplayTestBuilder()
            .AddState(0x10, 0f, 30f)
            .AddBoss(0x4501, 100f, 100f)
            .AddCast(0x4501, 111, 2f, 5f, 100f, 100f, (0, true))   // resolves at t=5, hits role 0
            .AddCast(0x4501, 111, 3f, 6f, 100f, 100f, (1, true))   // resolves at t=6, hits role 1
            .Build();

        // both actions fall inside the first cast's match window; without exclusive claiming the
        // second cast would re-match the t=5 action and report role 0 hit instead of role 1
        var obs = CastExtraction.Extract(replay, enc, roles, [], new(100f, 100f));
        Assert.Equal(2, obs.Count);
        Assert.True(obs[0].Sample.Roles.Single(r => r.Role == 0).Hit);
        Assert.False(obs[0].Sample.Roles.Single(r => r.Role == 1).Hit);
        Assert.False(obs[1].Sample.Roles.Single(r => r.Role == 0).Hit);
        Assert.True(obs[1].Sample.Roles.Single(r => r.Role == 1).Hit);
    }
}
