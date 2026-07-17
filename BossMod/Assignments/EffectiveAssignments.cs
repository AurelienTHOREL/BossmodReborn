namespace BossMod.Assignments;

// single source of truth for "who holds which role right now": global PartyRolesConfig
// -> per-fight override (PartyRolesPerFightConfig, per-player merge) -> active coordination
// role remap (RolePermutation). Multibox alts short-circuit to the authoritative snapshot
// broadcast by the main. Pure function of its inputs - identical on every client with the
// same configs + plan (the IMechanicResolver determinism argument).
public static class EffectiveAssignments
{
    // active remap for a module (identity when none); registered by CoordinationManager at
    // startup so this class never references Coordination types
    public static Func<BossModule, RolePermutation>? RemapProvider;

    // module whose encounter is currently running (null outside); registered by Plugin.
    // backs the module-less overloads used by GroupAssignment and autorotation
    public static Func<BossModule?>? ActiveModuleProvider;

    // authoritative contentId->role snapshot from the multibox main's state frame; transient,
    // never persisted - cleared when frames stop arriving. written/read on the framework update
    // thread only
    private static Dictionary<ulong, PartyRolesConfig.Assignment>? _altSnapshot;

    public static void SetAltSnapshot(ReadOnlySpan<(ulong ContentId, PartyRolesConfig.Assignment Role)> entries)
    {
        Dictionary<ulong, PartyRolesConfig.Assignment> snap = [];
        foreach (ref readonly var e in entries)
            snap[e.ContentId] = e.Role;
        _altSnapshot = snap;
    }

    public static void ClearAltSnapshot() => _altSnapshot = null;

    // pure kernel shared by all queries: per-player override merge, then role permutation.
    // Unassigned never remaps - permutations only move real roles between real players.
    public static PartyRolesConfig.Assignment ResolveRole(PartyRolesConfig.Assignment baseline, ulong contentId,
        Dictionary<ulong, PartyRolesConfig.Assignment>? ov, RolePermutation remap)
    {
        var r = ov != null && ov.TryGetValue(contentId, out var o) ? o : baseline;
        return r == PartyRolesConfig.Assignment.Unassigned ? r : remap[r];
    }

    public static PartyRolesConfig.Assignment For(ulong contentId, BossModule? module)
    {
        if (_altSnapshot != null)
            return _altSnapshot.GetValueOrDefault(contentId, PartyRolesConfig.Assignment.Unassigned);
        var (ov, remap) = LayersFor(module);
        return ResolveRole(Service.Config.Get<PartyRolesConfig>()[contentId], contentId, ov, remap);
    }

    // strict: [] unless every valid party member holds a unique role (PartyRolesConfig.AssignmentsPerSlot contract)
    public static PartyRolesConfig.Assignment[] PerSlot(PartyState party, BossModule? module)
        => Compute(party, module, relaxed: false);

    // relaxed for partial parties (PartyRolesConfig.AssignmentsPerSlotPartial contract)
    public static PartyRolesConfig.Assignment[] PerSlotPartial(PartyState party, BossModule? module)
        => Compute(party, module, relaxed: true);

    public static int[] SlotsPerAssignment(PartyState party, BossModule? module)
        => SlotsFrom(PerSlot(party, module), missing: PartyState.MaxPartySize);

    public static int[] SlotsPerAssignmentPartial(PartyState party, BossModule? module)
        => SlotsFrom(PerSlotPartial(party, module), missing: -1);

    public static Role[] EffectiveRolePerSlot(PartyState party, BossModule? module)
    {
        var res = new Role[PartyState.MaxPartySize];
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            res[i] = For(party.Members[i].ContentId, module) switch
            {
                PartyRolesConfig.Assignment.MT or PartyRolesConfig.Assignment.OT => Role.Tank,
                PartyRolesConfig.Assignment.H1 or PartyRolesConfig.Assignment.H2 => Role.Healer,
                PartyRolesConfig.Assignment.M1 or PartyRolesConfig.Assignment.M2 => Role.Melee,
                PartyRolesConfig.Assignment.R1 or PartyRolesConfig.Assignment.R2 => Role.Ranged,
                _ => party[i]?.Role ?? Role.None
            };
        }
        return res;
    }

    // module-less conveniences: resolve against the live encounter (GroupAssignment, autorotation)
    public static PartyRolesConfig.Assignment[] PerSlot(PartyState party) => PerSlot(party, ActiveModuleProvider?.Invoke());
    public static PartyRolesConfig.Assignment[] PerSlotPartial(PartyState party) => PerSlotPartial(party, ActiveModuleProvider?.Invoke());
    public static int[] SlotsPerAssignment(PartyState party) => SlotsPerAssignment(party, ActiveModuleProvider?.Invoke());
    public static int[] SlotsPerAssignmentPartial(PartyState party) => SlotsPerAssignmentPartial(party, ActiveModuleProvider?.Invoke());

    private static (Dictionary<ulong, PartyRolesConfig.Assignment>? ov, RolePermutation remap) LayersFor(BossModule? module)
        => module == null
            ? (null, RolePermutation.Identity)
            : (Service.Config.Get<PartyRolesPerFightConfig>().For(module.GetType()), RemapProvider?.Invoke(module) ?? RolePermutation.Identity);

    private static PartyRolesConfig.Assignment[] Compute(PartyState party, BossModule? module, bool relaxed)
    {
        if (_altSnapshot != null)
            return SnapshotPerSlot(party, relaxed);
        var prc = Service.Config.Get<PartyRolesConfig>();
        var (ov, remap) = LayersFor(module);
        var counts = new int[(int)PartyRolesConfig.Assignment.Unassigned];
        var res = Utils.MakeArray(PartyState.MaxPartySize, PartyRolesConfig.Assignment.Unassigned);
        var anyAssigned = false;
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            ref var m = ref party.Members[i];
            if (relaxed && (!m.IsValid() || m.ContentId == 0))
                continue;
            var r = ResolveRole(prc[m.ContentId], m.ContentId, ov, remap);
            if (r == PartyRolesConfig.Assignment.Unassigned)
                return [];
            if (counts[(int)r]++ > 0)
                return [];
            res[i] = r;
            anyAssigned = true;
        }
        return relaxed && !anyAssigned ? [] : res;
    }

    private static PartyRolesConfig.Assignment[] SnapshotPerSlot(PartyState party, bool relaxed)
    {
        var snap = _altSnapshot!;
        var counts = new int[(int)PartyRolesConfig.Assignment.Unassigned];
        var res = Utils.MakeArray(PartyState.MaxPartySize, PartyRolesConfig.Assignment.Unassigned);
        var anyAssigned = false;
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            ref var m = ref party.Members[i];
            if (!m.IsValid() || m.ContentId == 0)
            {
                if (!relaxed)
                    return [];
                continue;
            }
            var r = snap.GetValueOrDefault(m.ContentId, PartyRolesConfig.Assignment.Unassigned);
            if (r == PartyRolesConfig.Assignment.Unassigned)
            {
                if (!relaxed)
                    return [];
                continue;
            }
            if (counts[(int)r]++ > 0)
                return [];
            res[i] = r;
            anyAssigned = true;
        }
        return relaxed && !anyAssigned ? [] : res;
    }

    private static int[] SlotsFrom(PartyRolesConfig.Assignment[] perSlot, int missing)
    {
        if (perSlot.Length == 0)
            return [];
        var res = Utils.MakeArray((int)PartyRolesConfig.Assignment.Unassigned, missing);
        for (var i = 0; i < perSlot.Length; ++i)
            if (perSlot[i] != PartyRolesConfig.Assignment.Unassigned)
                res[(int)perSlot[i]] = i;
        return res;
    }
}
