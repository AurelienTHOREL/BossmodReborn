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
    // resolve-action match window around cast end: slack absorbs replay jitter between the cast
    // event and its damage event
    public const float ResolveMatchEarlySec = 1f;
    public const float ResolveMatchLateSec = 3f;

    // invariant inputs shared by every cast considered in one Extract() call
    private sealed record ExtractionContext(Replay.Encounter Enc, List<Replay.Action> EncounterActions,
        IReadOnlyDictionary<ulong, int> RoleByInstance, List<DeathEvent> Deaths,
        HashSet<Replay.Action> DeadlyActions, WPos ArenaCenter);

    // mutable state threaded through the chronological extraction pass: occurrence counters per
    // (state, source OID, action) and resolve actions already claimed by an earlier cast
    private sealed class PassState
    {
        public readonly Dictionary<(uint State, uint Oid, uint Aid), int> Occurrences = [];

        // Replay.Action's synthesized equality/hashcode walks every instance field, including the
        // ClientAction back-reference ReplayBuilder links for the local player's tracked actions;
        // once that cycle exists, default hashing recurses forever (native StackOverflowException).
        // Actions are identity objects here, so reference equality is both correct and safe.
        public readonly HashSet<Replay.Action> ClaimedResolves = new(ReferenceEqualityComparer.Instance);
    }

    public static List<CastObservation> Extract(Replay replay, Replay.Encounter enc,
        IReadOnlyDictionary<ulong, int> roleByInstance, List<DeathEvent> deaths, WPos arenaCenter)
    {
        // see PassState.ClaimedResolves: must use reference equality to avoid recursing into a
        // cyclic ClientAction/Cast/Action link when hashing
        var deadlyActions = deaths.SelectMany(d => d.Hits.Select(h => h.Action))
            .ToHashSet<Replay.Action>(ReferenceEqualityComparer.Instance);
        var ctx = new ExtractionContext(enc, replay.EncounterActions(enc).ToList(), roleByInstance, deaths, deadlyActions, arenaCenter);

        // occurrence indices must follow cast-start order globally, not participant enumeration
        // order - two same-OID adds casting the same action would otherwise get occurrence numbers
        // by spawn order and corrupt cross-pull fingerprint correlation
        var candidates = new List<(uint Oid, Replay.Participant Src, Replay.Cast Cast)>();
        foreach (var (oid, participants) in enc.ParticipantsByOID)
        {
            foreach (var src in participants)
            {
                if (IsPartyMember(src, roleByInstance))
                    continue;
                foreach (var cast in src.Casts)
                    candidates.Add((oid, src, cast));
            }
        }
        candidates.Sort((a, b) => a.Cast.Time.Start.CompareTo(b.Cast.Time.Start));

        var res = new List<CastObservation>();
        var state = new PassState();
        foreach (var (oid, src, cast) in candidates)
        {
            var obs = ExtractCast(ctx, state, oid, src, cast);
            if (obs != null)
                res.Add(obs);
        }
        return res;
    }

    // party members never have damaging enemy casts, but the replay builder (and some live
    // encounters) file players under OID 0 alongside enemies with no OID assigned; excluding
    // anyone identified as a party role (or flagged an ally) keeps the enemy-only contract even
    // when WasAlly wasn't recorded for them
    private static bool IsPartyMember(Replay.Participant src, IReadOnlyDictionary<ulong, int> roleByInstance)
        => src.WasAlly || src.Type == ActorType.Player || roleByInstance.ContainsKey(src.InstanceID);

    private static CastObservation? ExtractCast(ExtractionContext ctx, PassState state,
        uint oid, Replay.Participant src, Replay.Cast cast)
    {
        if (!ctx.Enc.Time.Contains(cast.Time.Start))
            return null;
        var resolve = FindResolveAction(ctx.EncounterActions, state.ClaimedResolves, src, cast);
        if (resolve == null)
            return null;
        // claim before any further filtering: this action IS this cast's resolve, so a later cast
        // must never pair with it even if this cast produces no observation
        state.ClaimedResolves.Add(resolve);
        if (!HitsParty(resolve, ctx.RoleByInstance))
            return null;
        if (StateAnchor.Map(ctx.Enc, cast.Time.Start) is not { } start || StateAnchor.Map(ctx.Enc, resolve.Timestamp) is null)
            return null;
        // the resolve routinely lands in a LATER state than the cast (long telegraphs cross state
        // boundaries). Both times end up in one PullSample and are consumed as a single window on
        // the CAST's state timeline (WipeAnalyzer.Window, HasHandAuthoredDirective), so the resolve
        // must be rebased onto the cast's state entry - reading it off its own state's clock made
        // ResolveStateTime < CastStateTime and collapsed the learned window to zero length.
        var resolveTime = start.Rebase(resolve.Timestamp);

        var key = (start.StateID, oid, cast.ID.ID);
        var occ = state.Occurrences.GetValueOrDefault(key);
        state.Occurrences[key] = occ + 1;

        var srcPosRot = src.PosRotAt(resolve.Timestamp);
        var srcPos = new WPos(srcPosRot.X, srcPosRot.Z);
        var srcRot = new Angle(srcPosRot.W);
        var impact = new WPos(cast.Location.X, cast.Location.Z);
        var impactBoss = ToFrame(impact - srcPos, srcRot);
        var impactArena = impact - ctx.ArenaCenter;

        var roles = BuildRoleSamples(ctx, resolve, srcPos, srcRot);
        var fp = new MechanicFingerprint(start.StateID, oid, cast.ID.ID, occ);
        var pull = new PullSample(start.TimeSinceActivation, resolveTime,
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
    // near the cast's end, not yet claimed by an earlier cast (overlapping same-action casts must
    // each pair with their own resolve); null for casts that never resolved (e.g. a wipe
    // interrupted them)
    private static Replay.Action? FindResolveAction(List<Replay.Action> encounterActions,
        HashSet<Replay.Action> claimed, Replay.Participant src, Replay.Cast cast)
        => encounterActions.FirstOrDefault(a =>
            !claimed.Contains(a) && a.Source == src && a.ID == cast.ID
            && a.Timestamp >= cast.Time.End.AddSeconds(-ResolveMatchEarlySec)
            && a.Timestamp <= cast.Time.End.AddSeconds(ResolveMatchLateSec));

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
            // ReferenceEquals: h.Action's == would invoke Replay.Action's recursive record equality
            // (see PassState.ClaimedResolves) once a ClientAction cycle is linked
            var died = ctx.Deaths.Any(d => d.VictimInstanceId == p.InstanceID
                && d.Hits.Any(h => ReferenceEquals(h.Action, resolve)));
            res.Add(new(role, boss.X, boss.Z, arena.X, arena.Z, hit, died));
        }
        return res;
    }
}
