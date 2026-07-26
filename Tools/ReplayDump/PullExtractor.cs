using System.Reflection;
using System.Runtime.CompilerServices;
using BossMod;

// StateAt/ExtractorSha are exercised directly from BossMod.Tests; scoped to the test project only.
[assembly: InternalsVisibleTo("BossMod.Tests")]

namespace ReplayDump;

public sealed partial class PullExtractor(Replay replay)
{
    private const string SchemaVersion = "3";
    private const float TrackSampleInterval = 0.25f;

    public PullData Extract(int encounterIndex)
    {
        var enc = replay.Encounters[encounterIndex];
        var timeline = BuildTimeline(enc);
        return new(
            BuildMeta(enc, encounterIndex, timeline),
            timeline,
            BuildTracks(enc, timeline),
            BuildCasts(enc, timeline),
            BuildDamageEvents(enc, timeline),
            BuildDeaths(enc, timeline),
            BuildIcons(enc, timeline));
    }

    private static float Rel(DateTime t, Replay.Encounter enc) => (float)(t - enc.Time.Start).TotalSeconds;

    // last state whose enter <= t; 0 if timeline is empty, t precedes it, or t is past the last
    // state's exit — post-timeline tails (desync, module shutdown) must stay unanchored rather
    // than contaminate the final mechanic ("truncate at the last clean state" per spec)
    internal static uint StateAt(IReadOnlyList<StateEntry> timeline, float t)
    {
        if (timeline.Count == 0 || t > timeline[^1].Exit)
        {
            return 0u;
        }

        var result = 0u;
        foreach (var s in timeline)
        {
            if (s.Enter > t)
            {
                break;
            }
            result = s.Id;
        }
        return result;
    }

    internal static string ExtractorSha()
    {
        var ver = typeof(Replay).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = ver.IndexOf('+');
        return plus >= 0 ? ver[(plus + 1)..] : "unknown";
    }

    private static List<StateEntry> BuildTimeline(Replay.Encounter enc)
    {
        var result = new List<StateEntry>(enc.States.Count);
        var enter = 0f;
        foreach (var s in enc.States)
        {
            var exit = Rel(s.Exit, enc);
            var phase = enc.Phases.FindIndex(p => s.Exit <= p.Exit);
            result.Add(new(s.ID, s.Name, s.Comment, enter, exit, phase < 0 ? Math.Max(0, enc.Phases.Count - 1) : phase));
            enter = exit;
        }
        return result;
    }

    private PullMeta BuildMeta(Replay.Encounter enc, int index, IReadOnlyList<StateEntry> timeline)
    {
        var info = BossModuleRegistry.FindByOID(enc.OID);
        var comp = new List<CompMember>();
        for (var i = 0; i < enc.PartyMembers.Count; ++i)
        {
            var (p, cls, level) = enc.PartyMembers[i];
            comp.Add(new(p.InstanceID, p.NameAt(enc.Time.Start).name ?? "", cls.ToString(), cls.GetRole().ToString(), level, i));
        }

        var outcome = DetermineOutcome(enc);
        var wipeStateId = outcome == "wipe" && timeline.Count > 0 ? timeline[^1].Id : (uint?)null;
        return new(
            SchemaVersion, "bmr", replay.Path, index, enc.OID, info?.ModuleType.FullName, enc.Zone,
            replay.GameVersion, ExtractorSha(), enc.Time.Duration, outcome, wipeStateId, enc.CountdownOnPull,
            comp, BuildArena(enc), BuildWaymarks(enc));
    }

    private static string DetermineOutcome(Replay.Encounter enc)
    {
        var bosses = enc.ParticipantsByOID.GetValueOrDefault(enc.OID);
        if (bosses != null && bosses.Any(b => b.DeadHistory.Any(kv => kv.Value && enc.Time.Contains(kv.Key))))
        {
            return "kill";
        }

        return enc.PartyMembers.Count > 0 && enc.PartyMembers.All(m => m.p.DeadAt(enc.Time.End)) ? "wipe" : "unknown";
    }

    private static ArenaInfo? BuildArena(Replay.Encounter enc)
    {
        BossModule? module = null;
        try
        {
            module = BossModuleRegistry.CreateModuleForTimeline(enc.OID);
            if (module == null)
            {
                return null;
            }

            float? halfW = null, halfH = null;
            if (module.Bounds is ABRect rect)
            {
                halfW = rect.HalfWidth;
                halfH = rect.HalfHeight;
            }
            return new([module.Center.X, module.Center.Z], module.Bounds.GetType().Name, module.Bounds.Radius, halfW, halfH);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"arena info unavailable for oid {enc.OID:X}: {e.Message}");
            return null;
        }
        finally
        {
            (module as IDisposable)?.Dispose();
        }
    }

    private Dictionary<string, float[]> BuildWaymarks(Replay.Encounter enc)
    {
        var result = new Dictionary<string, float[]>();
        if (replay.Ops.Count == 0)
        {
            return result; // synthetic replay without ops (tests)
        }

        var player = new ReplayPlayer(replay);
        player.AdvanceTo(enc.Time.Start, () => { });
        for (var wm = Waymark.A; wm < Waymark.Count; ++wm)
        {
            if (player.WorldState.Waymarks[wm] is { } pos)
            {
                result[wm.ToString()] = [pos.X, pos.Y, pos.Z];
            }
        }
        return result;
    }

    private List<ActorTrack> BuildTracks(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var result = new List<ActorTrack>();
        var end = Rel(enc.Time.End, enc);
        foreach (var (p, oid, isPlayer) in TrackedParticipants(enc))
        {
            var samples = new List<TrackSample>();
            for (var t = 0f; t <= end; t += TrackSampleInterval)
            {
                var ts = enc.Time.Start.AddSeconds(t);
                if (!p.ExistsInWorldAt(ts))
                {
                    continue;
                }

                var pr = p.PosRotAt(ts);
                samples.Add(new(t, StateAt(timeline, t), [pr.X, pr.Y, pr.Z], pr.W));
            }

            if (samples.Count > 0)
            {
                result.Add(new(p.InstanceID, oid, isPlayer, samples));
            }
        }
        return result;
    }

    private static IEnumerable<(Replay.Participant p, uint oid, bool player)> TrackedParticipants(Replay.Encounter enc)
    {
        foreach (var (p, _, _) in enc.PartyMembers)
        {
            yield return (p, p.OID, true);
        }

        foreach (var b in enc.ParticipantsByOID.GetValueOrDefault(enc.OID) ?? [])
        {
            yield return (b, enc.OID, false);
        }
    }

    private List<CastEntry> BuildCasts(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var result = new List<CastEntry>();
        var partySet = enc.PartyMembers.Select(m => m.p).ToHashSet();

        // cast-bar casts (enemy AND player): where mechanics get aimed / real hardcast timings;
        // party members are unioned in explicitly — they are not reliably in ParticipantsByOID
        var castSources = enc.ParticipantsByOID.Values.SelectMany(v => v).Concat(partySet).Distinct();
        foreach (var p in castSources)
        {
            foreach (var c in p.Casts)
            {
                if (!enc.Time.Contains(c.Time.Start))
                {
                    continue;
                }

                var start = Rel(c.Time.Start, enc);
                var resolve = Rel(c.Time.End, enc);
                var pr0 = p.PosRotAt(c.Time.Start);
                var pr1 = p.PosRotAt(c.Time.End);
                result.Add(new(c.ID.ID, p.InstanceID, partySet.Contains(p), start, resolve, StateAt(timeline, start),
                    [pr0.X, pr0.Y, pr0.Z], pr0.W, [pr1.X, pr1.Y, pr1.Z], pr1.W,
                    c.Target?.InstanceID, c.Target == null ? [c.Location.X, c.Location.Y, c.Location.Z] : null));
            }
        }

        // instant player actions — CD usage tracking; actions that resolved a cast-bar cast are
        // already covered above (same aid, resolution within 1s of cast end)
        foreach (var a in replay.EncounterActions(enc))
        {
            if (!partySet.Contains(a.Source))
            {
                continue;
            }

            if (a.Source.Casts.Any(c => c.ID == a.ID && Math.Abs((a.Timestamp - c.Time.End).TotalSeconds) < 1))
            {
                continue;
            }

            var t = Rel(a.Timestamp, enc);
            var pr = a.Source.PosRotAt(a.Timestamp);
            result.Add(new(a.ID.ID, a.Source.InstanceID, true, t, t, StateAt(timeline, t),
                [pr.X, pr.Y, pr.Z], pr.W, [pr.X, pr.Y, pr.Z], pr.W,
                a.MainTarget?.InstanceID, a.MainTarget == null ? [a.TargetPos.X, a.TargetPos.Y, a.TargetPos.Z] : null));
        }

        result.Sort((x, y) => x.Start.CompareTo(y.Start));
        return result;
    }
    // enemy→party damage only: this feeds the mitigation profile. Player damage dealt lives in
    // casts (CD tracking) and meta.duration (kill-time estimation) — including it here would
    // drown raidwides in GCD noise.
    private List<DamageEvent> BuildDamageEvents(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var partySet = enc.PartyMembers.Select(m => m.p).ToHashSet();
        var statusesByTarget = new Dictionary<Replay.Participant, List<Replay.Status>>();
        foreach (var s in replay.EncounterStatuses(enc))
        {
            if (!statusesByTarget.TryGetValue(s.Target, out var list))
            {
                statusesByTarget[s.Target] = list = [];
            }
            list.Add(s);
        }

        var result = new List<DamageEvent>();
        foreach (var a in replay.EncounterActions(enc))
        {
            if (partySet.Contains(a.Source))
            {
                continue;
            }

            var targets = new List<DamageTarget>();
            foreach (var tgt in a.Targets)
            {
                if (!partySet.Contains(tgt.Target))
                {
                    continue;
                }

                var taken = ReplayUtils.ActionDamage(tgt);
                if (taken == 0)
                {
                    continue;
                }

                var pr = tgt.Target.PosRotAt(a.Timestamp);
                var hp = tgt.Target.HPMPAt(a.Timestamp);
                var statuses = new List<StatusRef>();
                foreach (var s in statusesByTarget.GetValueOrDefault(tgt.Target) ?? [])
                {
                    if (s.Time.Contains(a.Timestamp))
                    {
                        statuses.Add(new(s.ID, s.Source?.InstanceID ?? 0, s.StartingExtra));
                    }
                }

                targets.Add(new(tgt.Target.InstanceID, [pr.X, pr.Y, pr.Z], pr.W, taken, Math.Min(taken, (int)hp.Shield), hp.CurHP, hp.MaxHP, hp.Shield, statuses));
            }

            if (targets.Count == 0)
            {
                continue;
            }

            var t = Rel(a.Timestamp, enc);
            var spr = a.Source.PosRotAt(a.Timestamp);
            result.Add(new(t, StateAt(timeline, t), a.ID.ID, a.Source.InstanceID, [spr.X, spr.Y, spr.Z], spr.W, DamageKind(a), targets));
        }
        return result;
    }

    // one damage type per event: unanimous across all damage effects, else "special" — the
    // Python side then applies the conservative min(phys, mag) mitigation for "special"
    private static string DamageKind(Replay.Action a)
    {
        string? kind = null;
        foreach (var tgt in a.Targets)
        {
            var effects = tgt.Effects.ValidEffects();
            var len = effects.Length;
            for (var i = 0; i < len; ++i)
            {
                ref readonly var eff = ref effects[i];
                if (eff.Type is not (ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage) || eff.AtSource)
                {
                    continue;
                }

                var k = eff.DamageType switch
                {
                    DamageType.Slashing or DamageType.Piercing or DamageType.Blunt or DamageType.Shot or DamageType.Physical => "phys",
                    DamageType.Magic => "mag",
                    _ => "special",
                };
                if (kind == null)
                {
                    kind = k;
                }
                else if (kind != k)
                {
                    return "special";
                }
            }
        }
        return kind ?? "special";
    }

    private List<DeathEntry> BuildDeaths(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var result = new List<DeathEntry>();
        foreach (var (p, _, _) in enc.PartyMembers)
        {
            foreach (var kv in p.DeadHistory)
            {
                if (!kv.Value || !enc.Time.Contains(kv.Key))
                {
                    continue;
                }

                var t = Rel(kv.Key, enc);
                var pr = p.PosRotAt(kv.Key);
                result.Add(new(p.InstanceID, t, StateAt(timeline, t), [pr.X, pr.Y, pr.Z], FindKillingBlow(enc, p, kv.Key)));
            }
        }
        result.Sort((x, y) => x.T.CompareTo(y.T));
        return result;
    }

    // Head markers drive role/shape assignment in several modules (e.g. DMU P2 Forsaken, where a
    // player's tower is decided by their cone/spread/stack icon), so positioning can't be read
    // without them.
    private List<IconEntry> BuildIcons(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline)
    {
        var result = new List<IconEntry>();
        foreach (var icon in replay.EncounterIcons(enc))
        {
            if (!enc.Time.Contains(icon.Timestamp))
            {
                continue;
            }

            var t = Rel(icon.Timestamp, enc);
            result.Add(new(t, StateAt(timeline, t), icon.ID, icon.Source.InstanceID, (icon.Target ?? icon.Source).InstanceID));
        }
        result.Sort((x, y) => x.T.CompareTo(y.T));
        return result;
    }

    private uint? FindKillingBlow(Replay.Encounter enc, Replay.Participant victim, DateTime death)
    {
        uint? result = null;
        foreach (var a in replay.EncounterActions(enc))
        {
            if (a.Timestamp > death)
            {
                continue;
            }

            if ((death - a.Timestamp).TotalSeconds <= 10 && a.Targets.Any(t => t.Target == victim && ReplayUtils.ActionDamage(t) > 0))
            {
                result = a.ID.ID;
            }
        }
        return result;
    }
}
