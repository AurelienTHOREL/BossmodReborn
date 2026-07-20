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

        replay.Encounters.Add(enc);
        return (replay, enc);
    }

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
}
