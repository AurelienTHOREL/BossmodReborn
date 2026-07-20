using System;
using System.Collections.Generic;
using System.Linq;
using ReplayDump;
using Xunit;

namespace BossMod.Tests;

public class PullExtractorTests
{
    private static readonly DateTime T0 = new(2026, 7, 19, 20, 0, 0, DateTimeKind.Utc);

    internal static (Replay replay, Replay.Encounter enc) SyntheticEncounter()
    {
        var replay = new Replay { Path = "/replays/synth.log", GameVersion = "2026.07.01.0000.0000" };
        var enc = new Replay.Encounter(0x4000_0001ul, 0x4640u, 1234) { Time = new(T0, T0.AddSeconds(100)) };
        enc.States.Add(new(0x10u, "Intro", "", 10f, [0x20u], T0.AddSeconds(10)));
        enc.States.Add(new(0x20u, "Raidwide", "", 30f, [], T0.AddSeconds(40)));
        enc.Phases.Add(new(0, 0x20u, T0.AddSeconds(100)));

        var tank = new Replay.Participant(0x1000_0001ul) { OID = 0, Type = ActorType.Player, EffectiveExistence = new(T0, T0.AddSeconds(100)) };
        tank.WorldExistence.Add(new(T0, T0.AddSeconds(100)));
        tank.NameHistory[T0] = ("Tank One", 0u);
        tank.PosRotHistory[T0] = new(100f, 0f, 95f, 1.5f);
        tank.DeadHistory[T0.AddSeconds(50)] = true;
        replay.Participants.Add(tank);
        enc.PartyMembers.Add((tank, Class.WAR, 100));

        var boss = new Replay.Participant(0x4000_0001ul) { OID = 0x4640u, Type = ActorType.Enemy, EffectiveExistence = new(T0, T0.AddSeconds(100)) };
        boss.WorldExistence.Add(new(T0, T0.AddSeconds(100)));
        boss.PosRotHistory[T0] = new(100f, 0f, 100f, 0f);
        replay.Participants.Add(boss);
        enc.ParticipantsByOID[0x4640u] = [boss];

        var bossCast = new Replay.Cast(new(ActionType.Spell, 40001u), 5f, null, new(100f, 0f, 100f), default, false) { Time = new(T0.AddSeconds(15), T0.AddSeconds(20)) };
        boss.Casts.Add(bossCast);

        var fx = new ActionEffects();
        var playerAction = new Replay.Action(new(ActionType.Spell, 7535u), T0.AddSeconds(18), tank, boss, new(100f, 0f, 100f), 0.6f, 1u, 1u, default);
        playerAction.Targets.Add(new(boss, fx));
        replay.Actions.Add(playerAction);

        // player cast-bar cast + its resolution action: must emit ONE entry with real start/resolve
        var tankCast = new Replay.Cast(new(ActionType.Spell, 16552u), 2.5f, boss, new(100f, 0f, 100f), default, false) { Time = new(T0.AddSeconds(30), T0.AddSeconds(32.5)) };
        tank.Casts.Add(tankCast);
        var tankCastResolve = new Replay.Action(new(ActionType.Spell, 16552u), T0.AddSeconds(32.6), tank, boss, new(100f, 0f, 100f), 0.6f, 3u, 3u, default);
        tankCastResolve.Targets.Add(new(boss, fx));
        replay.Actions.Add(tankCastResolve);

        var dmgFx = new ActionEffects();
        dmgFx[0] = PackDamageEffect(85000);
        var bossHit = new Replay.Action(new(ActionType.Spell, 40001u), T0.AddSeconds(20), boss, tank, new(100f, 0f, 95f), 0f, 2u, 2u, default);
        bossHit.Targets.Add(new(tank, dmgFx));
        replay.Actions.Add(bossHit);

        replay.Statuses.Add(new(1193u, 0, tank, tank, 15f, 0) { Time = new(T0.AddSeconds(14), T0.AddSeconds(29)) }); // reprisal-style mit active at the hit
        replay.Statuses.Add(new(2707u, 1, tank, tank, 5f, 0) { Time = new(T0.AddSeconds(30), T0.AddSeconds(35)) }); // not active at the hit
        tank.HPMPHistory[T0] = new(143000u, 168000u, 12000u, 10000u, 10000u);

        replay.Encounters.Add(enc);
        return (replay, enc);
    }

    // amounts > 0xFFFF need the high byte (Param3, shift 32) and the 0x40 flag (Param4, shift 40)
    private static ulong PackDamageEffect(int amount) =>
        (ulong)ActionEffectType.Damage
        | ((ulong)((amount >> 16) & 0xFF) << 32)
        | (amount > 0xFFFF ? (ulong)0x40 << 40 : 0)
        | ((ulong)(amount & 0xFFFF) << 48);

    [Fact]
    public void Timeline_EnterExitAreRelativeAndContiguous()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal(2, pull.Timeline.Count);
        Assert.Equal(0f, pull.Timeline[0].Enter);
        Assert.Equal(10f, pull.Timeline[0].Exit, 0.01f);
        Assert.Equal(10f, pull.Timeline[1].Enter, 0.01f);
        Assert.Equal(40f, pull.Timeline[1].Exit, 0.01f);
        Assert.Equal(0, pull.Timeline[1].Phase);
    }

    [Fact]
    public void Meta_OutcomeIsWipe_WhenAllPartyDeadAtEnd()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal("wipe", pull.Meta.Outcome);
        Assert.Equal(0x20u, pull.Meta.WipeStateId); // last reached state
        Assert.Equal(0x4640u, pull.Meta.Oid);
        Assert.Single(pull.Meta.Comp);
        Assert.Equal("WAR", pull.Meta.Comp[0].Class);
        Assert.Equal("Tank", pull.Meta.Comp[0].Role);
        Assert.Equal(100f, pull.Meta.Duration, 0.01f);
    }

    [Fact]
    public void Meta_OutcomeIsKill_WhenBossDies()
    {
        var (replay, enc) = SyntheticEncounter();
        enc.ParticipantsByOID[0x4640u][0].DeadHistory[T0.AddSeconds(99)] = true;
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal("kill", pull.Meta.Outcome);
        Assert.Null(pull.Meta.WipeStateId);
    }

    [Fact]
    public void StateAt_MapsTimesToStates()
    {
        var timeline = new List<StateEntry> { new(0x10u, "a", "", 0f, 10f, 0), new(0x20u, "b", "", 10f, 40f, 0) };
        Assert.Equal(0x10u, PullExtractor.StateAt(timeline, 5f));
        Assert.Equal(0x20u, PullExtractor.StateAt(timeline, 10f));
        Assert.Equal(0x20u, PullExtractor.StateAt(timeline, 40f));
        // past the last state's exit (desync/shutdown tail): unanchored, NOT the last mechanic
        Assert.Equal(0u, PullExtractor.StateAt(timeline, 40.1f));
        Assert.Equal(0u, PullExtractor.StateAt(timeline, 99f));
    }

    [Fact]
    public void Tracks_SamplePartyAndBossWithStateTags()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal(2, pull.Tracks.Count);
        var tank = pull.Tracks.Single(t => t.Player);
        Assert.True(tank.Samples.Count > 300); // 100s at 4 Hz
        Assert.Equal(0x10u, tank.Samples[0].StateId);
        Assert.Equal([100f, 0f, 95f], tank.Samples[0].Pos);
        Assert.Equal(0x20u, tank.Samples.First(s => s.T >= 10f).StateId);
    }

    [Fact]
    public void Casts_EnemyCastBarPlayerCastBarAndInstantAction()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        var enemy = pull.Casts.Single(c => !c.Player);
        Assert.Equal(40001u, enemy.Aid);
        Assert.Equal(15f, enemy.Start, 0.01f);
        Assert.Equal(20f, enemy.Resolve, 0.01f);
        Assert.Equal(0x20u, enemy.StateId);
        Assert.NotNull(enemy.TargetLoc);

        var instant = pull.Casts.Single(c => c.Player && c.Aid == 7535u);
        Assert.Equal(instant.Start, instant.Resolve);
        Assert.Equal(0x4000_0001ul, instant.TargetId);

        // cast-bar cast keeps real timings; its resolution action must NOT emit a duplicate
        var hardcast = Assert.Single(pull.Casts, c => c.Player && c.Aid == 16552u);
        Assert.Equal(30f, hardcast.Start, 0.01f);
        Assert.Equal(32.5f, hardcast.Resolve, 0.01f);
    }

    [Fact]
    public void DamageEvents_CaptureTakenAbsorbedHpStatusesAndPositions()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        var ev = Assert.Single(pull.DamageEvents);
        Assert.Equal(20f, ev.T, 0.01f);
        Assert.Equal(0x20u, ev.StateId);
        Assert.Equal(40001u, ev.Aid);

        var tgt = Assert.Single(ev.Targets);
        Assert.Equal(85000, tgt.Taken); // > 0xFFFF: exercises the high-damage encoding
        Assert.Equal(12000, tgt.Absorbed); // min(taken, shield before the hit)
        Assert.Equal(143000u, tgt.CurHp);
        Assert.Equal(12000u, tgt.Shield);
        Assert.Equal([100f, 0f, 95f], tgt.Pos);
        Assert.Equal(1193u, Assert.Single(tgt.Statuses).Id); // only the status active at snapshot
    }

    [Fact]
    public void DamageEvents_ExcludePlayerSourcedDamage()
    {
        var (replay, enc) = SyntheticEncounter();
        var boss = enc.ParticipantsByOID[0x4640u][0];
        var fx = new ActionEffects();
        fx[0] = PackDamageEffect(50000);
        var playerHit = new Replay.Action(new(ActionType.Spell, 7536u), T0.AddSeconds(22), enc.PartyMembers[0].p, boss, new(100f, 0f, 100f), 0.6f, 4u, 4u, default);
        playerHit.Targets.Add(new(boss, fx));
        replay.Actions.Add(playerHit);

        var pull = new PullExtractor(replay).Extract(0);
        Assert.Single(pull.DamageEvents); // still only the boss raidwide — party GCDs are not mitigation data
    }

    [Fact]
    public void Deaths_CarryPositionStateAndKillingBlow()
    {
        var (replay, _) = SyntheticEncounter();
        var pull = new PullExtractor(replay).Extract(0);

        var death = Assert.Single(pull.Deaths);
        Assert.Equal(0x1000_0001ul, death.Id);
        Assert.Equal(50f, death.T, 0.01f);
        Assert.Equal(0u, death.StateId); // t=50 is past the last state's exit (40s) — unanchored tail
        Assert.Null(death.KillingAid); // only damage was at t=20, outside the 10s killing-blow window
    }

    [Fact]
    public void Deaths_KillingBlowFoundWithinWindow()
    {
        var (replay, enc) = SyntheticEncounter();
        var tank = enc.PartyMembers[0].p;
        tank.DeadHistory.Clear();
        tank.DeadHistory[T0.AddSeconds(25)] = true;
        var pull = new PullExtractor(replay).Extract(0);

        Assert.Equal(40001u, Assert.Single(pull.Deaths).KillingAid);
    }
}
