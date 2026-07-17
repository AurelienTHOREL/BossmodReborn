namespace BossMod.Coordination.Learning;

// one observed instance of a damaging enemy cast that hit or targeted the party, with its
// mechanic identity and dual-frame position sample (spec par.2.3)
public sealed record class CastObservation(MechanicFingerprint Fingerprint, PullSample Sample,
    Replay.Cast Cast, Replay.Participant Source, bool AnyDeath);

// pulls damaging enemy casts out of a replay encounter into learnable observations: one per
// cast that hit or targeted a party member, tagged with a fingerprint (state/source/action/
// occurrence) so repeated casts of the same mechanic never smear into one record, and a
// PullSample capturing all 8 roles' positions at resolve time in both candidate frames
// (boss-relative and arena-relative; spec par.2.3)
public static class CastExtraction
{
    // invariant inputs shared by every cast considered in one Extract() call
    private sealed record ExtractionContext(Replay.Encounter Enc, List<Replay.Action> EncounterActions,
        IReadOnlyDictionary<ulong, int> RoleByInstance, List<DeathEvent> Deaths,
        HashSet<Replay.Action> DeadlyActions, WPos ArenaCenter);

    public static List<CastObservation> Extract(Replay replay, Replay.Encounter enc,
        IReadOnlyDictionary<ulong, int> roleByInstance, List<DeathEvent> deaths, WPos arenaCenter)
    {
        var deadlyActions = deaths.SelectMany(d => d.Hits.Select(h => h.Action)).ToHashSet();
        var ctx = new ExtractionContext(enc, replay.EncounterActions(enc).ToList(), roleByInstance, deaths, deadlyActions, arenaCenter);
        var occurrences = new Dictionary<(uint state, uint oid, uint aid), int>();

        var res = new List<CastObservation>();
        foreach (var (oid, participants) in enc.ParticipantsByOID)
        {
            foreach (var src in participants)
            {
                if (IsPartyMember(src, roleByInstance))
                    continue;
                foreach (var cast in src.Casts)
                {
                    var obs = ExtractCast(ctx, occurrences, oid, src, cast);
                    if (obs != null)
                        res.Add(obs);
                }
            }
        }
        return [.. res.OrderBy(o => o.Cast.Time.Start)];
    }

    // party members never have damaging enemy casts, but the replay builder (and some live
    // encounters) file players under OID 0 alongside enemies with no OID assigned; excluding
    // anyone identified as a party role (or flagged an ally) keeps the enemy-only contract even
    // when WasAlly wasn't recorded for them
    private static bool IsPartyMember(Replay.Participant src, IReadOnlyDictionary<ulong, int> roleByInstance)
        => src.WasAlly || src.Type == ActorType.Player || roleByInstance.ContainsKey(src.InstanceID);

    private static CastObservation? ExtractCast(ExtractionContext ctx, Dictionary<(uint state, uint oid, uint aid), int> occurrences,
        uint oid, Replay.Participant src, Replay.Cast cast)
    {
        if (!ctx.Enc.Time.Contains(cast.Time.Start))
            return null;
        var resolve = FindResolveAction(ctx.EncounterActions, src, cast);
        if (resolve == null || !HitsParty(resolve, ctx.RoleByInstance))
            return null;
        if (StateAnchor.Map(ctx.Enc, cast.Time.Start) is not { } start || StateAnchor.Map(ctx.Enc, resolve.Timestamp) is not { } end)
            return null;

        var key = (start.StateID, oid, cast.ID.ID);
        var occ = occurrences.GetValueOrDefault(key);
        occurrences[key] = occ + 1;

        var srcPosRot = src.PosRotAt(resolve.Timestamp);
        var srcPos = new WPos(srcPosRot.X, srcPosRot.Z);
        var srcRot = new Angle(srcPosRot.W);
        var impact = new WPos(cast.Location.X, cast.Location.Z);
        var impactBoss = ToFrame(impact - srcPos, srcRot);
        var impactArena = impact - ctx.ArenaCenter;

        var roles = BuildRoleSamples(ctx, resolve, srcPos, srcRot);
        var fp = new MechanicFingerprint(start.StateID, oid, cast.ID.ID, occ);
        var pull = new PullSample(start.TimeSinceActivation, end.TimeSinceActivation,
            impactBoss.X, impactBoss.Z, impactArena.X, impactArena.Z, roles);
        return new(fp, pull, cast, src, ctx.DeadlyActions.Contains(resolve));
    }

    // rotate a world offset into the caster's facing frame (x = right, z = forward); the inverse
    // of CoordinationResolve.ResolveBossRelative, which builds a world position from that frame
    private static WDir ToFrame(WDir world, Angle rot)
    {
        var fwd = rot.ToDirection();
        var right = fwd.OrthoR();
        return new(world.Dot(right), world.Dot(fwd));
    }

    // resolve action = the damage event this cast produced: same source and action id, landing
    // shortly after the cast's expected end (a little slack either way absorbs replay jitter);
    // null for casts that never resolved (e.g. a wipe interrupted them)
    private static Replay.Action? FindResolveAction(List<Replay.Action> encounterActions, Replay.Participant src, Replay.Cast cast)
        => encounterActions.FirstOrDefault(a =>
            a.Source == src && a.ID == cast.ID
            && a.Timestamp >= cast.Time.End.AddSeconds(-1) && a.Timestamp <= cast.Time.End.AddSeconds(3));

    private static bool HitsParty(Replay.Action a, IReadOnlyDictionary<ulong, int> roleByInstance)
        => a.Targets.Any(t => roleByInstance.ContainsKey(t.Target.InstanceID));

    private static List<RoleSample> BuildRoleSamples(ExtractionContext ctx, Replay.Action resolve, WPos srcPos, Angle srcRot)
    {
        var res = new List<RoleSample>();
        foreach (var (p, _, _) in ctx.Enc.PartyMembers)
        {
            if (!ctx.RoleByInstance.TryGetValue(p.InstanceID, out var role))
                continue;
            var posRot = p.PosRotAt(resolve.Timestamp);
            var pos = new WPos(posRot.X, posRot.Z);
            var boss = ToFrame(pos - srcPos, srcRot);
            var arena = pos - ctx.ArenaCenter;
            var hit = resolve.Targets.Any(t => t.Target == p);
            var died = ctx.Deaths.Any(d => d.VictimInstanceId == p.InstanceID && d.Hits.Any(h => h.Action == resolve));
            res.Add(new(role, boss.X, boss.Z, arena.X, arena.Z, hit, died));
        }
        return res;
    }
}
