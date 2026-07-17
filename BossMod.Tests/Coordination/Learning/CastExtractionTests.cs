using System.Linq;
using BossMod.Coordination.Learning;
using BossMod.Tests.TestInfra;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class CastExtractionTests
{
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
