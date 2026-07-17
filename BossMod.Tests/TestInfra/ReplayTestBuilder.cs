using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using BossMod;

namespace BossMod.Tests.TestInfra;

/// <summary>
/// Fluent factory that fabricates minimal but structurally valid <see cref="Replay"/> objects for
/// coordination-learning analyzer tests. All times passed to builder methods are seconds since pull
/// start (<see cref="T0"/>); the builder converts them to absolute timestamps internally.
/// </summary>
public sealed class ReplayTestBuilder
{
    public static readonly DateTime T0 = new(2026, 1, 1);

    private const uint MaxHP = 100000;
    private const float DefaultHpFraction = 0.5f;

    private readonly Replay _replay = new();
    private readonly List<Replay.Participant> _party = [];
    private readonly List<Replay.Participant> _bosses = [];
    private readonly Dictionary<uint, Replay.Participant> _bossByOid = [];
    private readonly List<Replay.EncounterState> _states = [];
    private float _lastStateExit;
    private float _lastEventTime;
    private string _lastEventLabel = "";

    public ReplayTestBuilder(int partyCount = 8)
    {
        for (var slot = 0; slot < partyCount; ++slot)
        {
            var p = MakeParticipant((ulong)(slot + 1), ActorType.Player, 0, new(0, 0, 0, 0));
            p.HPMPHistory[T0] = new(MaxHP, MaxHP, 0, 10000, 10000);
            _replay.Participants.Add(p);
            _party.Add(p);
        }
    }

    public ReplayTestBuilder AddState(uint id, float enterAt, float exitAt)
    {
        if (exitAt < _lastStateExit)
        {
            throw new InvalidOperationException($"AddState: state {id:X} exits at {exitAt}s, before the previous state's exit at {_lastStateExit}s; add states in chronological order.");
        }
        _states.Add(new(id, $"S{id:X}", "", exitAt - enterAt, [], T0.AddSeconds(exitAt)));
        _lastStateExit = exitAt;
        return this;
    }

    public ReplayTestBuilder AddBoss(uint oid, float x, float z, float rotDeg = 0)
    {
        var rot = rotDeg.Degrees().Rad;
        // duplicate-OID bosses (simultaneous adds) get distinct instance ids; the high bits keep
        // them clear of any oid-derived id
        var duplicateIndex = (ulong)_bosses.Count(b => b.OID == oid);
        var p = MakeParticipant(0x1_0000_0000UL + oid + (duplicateIndex << 40), ActorType.Enemy, oid, new(x, 0, z, rot));
        p.HPMPHistory[T0] = new(MaxHP, MaxHP, 0, 0, 0);
        _replay.Participants.Add(p);
        _bosses.Add(p);
        _bossByOid[oid] = p;
        return this;
    }

    public ReplayTestBuilder MovePlayer(int slot, float t, float x, float z)
    {
        var p = _party[slot];
        var rot = p.PosRotAt(T0.AddSeconds(t)).W;
        p.PosRotHistory[T0.AddSeconds(t)] = new(x, 0, z, rot);
        RecordEvent(t, $"MovePlayer(slot {slot})");
        return this;
    }

    public ReplayTestBuilder AddCast(uint sourceOid, uint actionId, float castStart, float castEnd,
        float locX, float locZ, params (int slot, bool damage)[] targets)
        => AddCast(sourceOid, actionId, castStart, castEnd, locX, locZ, WithDefaultFraction(targets));

    private static (int slot, bool damage, float hpFraction)[] WithDefaultFraction((int slot, bool damage)[] targets)
    {
        var withFraction = new (int slot, bool damage, float hpFraction)[targets.Length];
        for (var i = 0; i < targets.Length; ++i)
        {
            withFraction[i] = (targets[i].slot, targets[i].damage, DefaultHpFraction);
        }
        return withFraction;
    }

    public ReplayTestBuilder AddCast(uint sourceOid, uint actionId, float castStart, float castEnd,
        float locX, float locZ, params (int slot, bool damage, float hpFraction)[] targets)
    {
        if (!_bossByOid.TryGetValue(sourceOid, out var source))
        {
            throw new InvalidOperationException($"AddCast: no participant with oid {sourceOid:X8}; call AddBoss first.");
        }
        return AddCastFrom(source, actionId, castStart, castEnd, locX, locZ, targets);
    }

    // addresses a boss by AddBoss call order instead of oid - needed when several same-OID bosses exist
    public ReplayTestBuilder AddCastFromBoss(int bossIndex, uint actionId, float castStart, float castEnd,
        float locX, float locZ, params (int slot, bool damage)[] targets)
    {
        if (bossIndex < 0 || bossIndex >= _bosses.Count)
        {
            throw new InvalidOperationException($"AddCastFromBoss: boss index {bossIndex} out of range; {_bosses.Count} bosses added so far.");
        }
        return AddCastFrom(_bosses[bossIndex], actionId, castStart, castEnd, locX, locZ, WithDefaultFraction(targets));
    }

    private ReplayTestBuilder AddCastFrom(Replay.Participant source, uint actionId, float castStart, float castEnd,
        float locX, float locZ, (int slot, bool damage, float hpFraction)[] targets)
    {
        var action = new ActionID(ActionType.Spell, actionId);
        var loc = new Vector3(locX, 0, locZ);
        source.Casts.Add(new(action, castEnd - castStart, null, loc, default, false)
        {
            Time = new(T0.AddSeconds(castStart), T0.AddSeconds(castEnd)),
        });

        var evt = new Replay.Action(action, T0.AddSeconds(castEnd), source, null, loc, 0, 0, 0, default);
        foreach (var (slot, damage, hpFraction) in targets)
        {
            var effects = default(ActionEffects);
            if (damage)
            {
                effects[0] = EncodeDamageEffect((uint)(hpFraction * MaxHP));
            }
            evt.Targets.Add(new(_party[slot], effects));
        }
        _replay.Actions.Add(evt);
        RecordEvent(Math.Max(castStart, castEnd), $"AddCast({actionId})");
        return this;
    }

    public ReplayTestBuilder KillPlayer(int slot, float t)
    {
        var p = _party[slot];
        var deathTime = T0.AddSeconds(t);
        p.DeadHistory[deathTime] = true;
        p.HPMPHistory[deathTime] = new(0, MaxHP, 0, 10000, 10000);
        RecordEvent(t, $"KillPlayer(slot {slot})");
        return this;
    }

    public ReplayTestBuilder RevivePlayer(int slot, float t)
    {
        var p = _party[slot];
        var reviveTime = T0.AddSeconds(t);
        p.DeadHistory[reviveTime] = false;
        p.HPMPHistory[reviveTime] = new(MaxHP, MaxHP, 0, 10000, 10000);
        RecordEvent(t, $"RevivePlayer(slot {slot})");
        return this;
    }

    public (Replay replay, Replay.Encounter enc, Dictionary<ulong, int> roleByInstance) Build()
    {
        // enc.Time.End comes from the last state exit; events past it would be silently dropped by
        // Replay.EncounterActions and friends, so fail fast instead of producing a misleading replay
        if (_states.Count == 0)
        {
            throw new InvalidOperationException("Build: no encounter states; call AddState at least once (its exit defines the encounter window).");
        }
        if (_lastEventTime > _lastStateExit)
        {
            throw new InvalidOperationException($"Build: {_lastEventLabel} at {_lastEventTime}s falls after the last state exit at {_lastStateExit}s; extend the last AddState so the encounter window covers all events.");
        }

        var primary = _bosses.FirstOrDefault();
        var enc = new Replay.Encounter(primary?.InstanceID ?? 0, primary?.OID ?? 0, 0)
        {
            Time = new(T0, T0.AddSeconds(_lastStateExit)),
        };
        enc.States.AddRange(_states);

        foreach (var p in _party)
        {
            enc.PartyMembers.Add((p, Class.None, 100));
        }
        foreach (var p in _party.Concat(_bosses))
        {
            enc.ParticipantsByOID.GetOrAdd(p.OID).Add(p);
        }
        _replay.Encounters.Add(enc);

        var roleByInstance = new Dictionary<ulong, int>();
        for (var slot = 0; slot < _party.Count; ++slot)
        {
            roleByInstance[_party[slot].InstanceID] = slot;
        }

        return (_replay, enc, roleByInstance);
    }

    private void RecordEvent(float t, string label)
    {
        if (t > _lastEventTime)
        {
            _lastEventTime = t;
            _lastEventLabel = label;
        }
    }

    private static Replay.Participant MakeParticipant(ulong instanceId, ActorType type, uint oid, Vector4 posRot)
    {
        var p = new Replay.Participant(instanceId) { Type = type, OID = oid };
        // DateTime.MaxValue = deliberate simplification vs production, which caps existence at replay end (ReplayBuilder.FinalizeParticipant)
        p.EffectiveExistence = new(T0, DateTime.MaxValue);
        p.WorldExistence.Add(new(T0, DateTime.MaxValue));
        p.PosRotHistory[T0] = posRot;
        p.DeadHistory[T0] = false;
        return p;
    }

    // mirrors the raw-ulong ActionEffect encoding used by the game-sync decoder
    // (BossMod/Framework/ActionManagerEx.cs:788-792, BossMod/Data/ActionEffect.cs:104-107)
    private static ulong EncodeDamageEffect(uint amount)
    {
        // amounts above 16 bits carry their high byte in Param3, flagged by 0x40 in Param4 -
        // mirrors the DamageHealValue decode (BossMod/Data/ActionEffect.cs:106)
        var eff = new ActionEffect { Type = ActionEffectType.Damage, Value = (ushort)(amount & 0xFFFF) };
        if (amount > 0xFFFF)
        {
            eff.Param3 = (byte)(amount >> 16);
            eff.Param4 = 0x40;
        }
        return Unsafe.As<ActionEffect, ulong>(ref eff);
    }
}
