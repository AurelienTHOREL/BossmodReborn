namespace BossMod.Assignments;

// validated role->role permutation over MT..R2 (PartyRolesConfig.Assignment 0..7).
// fail-closed: every factory yields identity when the input is not a valid permutation, so a
// malformed table can never exist at runtime. Immutable: the backing array is allocated by the
// factory and never exposed or mutated afterwards - copying the struct is always safe.
public readonly struct RolePermutation
{
    public const int NumRoles = (int)PartyRolesConfig.Assignment.Unassigned;

    private readonly byte[]? _map; // null = identity (the default instance)

    public static readonly RolePermutation Identity;

    private RolePermutation(byte[] map) => _map = map;

    // Unassigned (and any out-of-range value) passes through untouched
    public PartyRolesConfig.Assignment this[PartyRolesConfig.Assignment role]
        => _map != null && (uint)role < NumRoles ? (PartyRolesConfig.Assignment)_map[(int)role] : role;

    public bool IsIdentity
    {
        get
        {
            if (_map == null)
                return true;
            for (var i = 0; i < NumRoles; ++i)
                if (_map[i] != i)
                    return false;
            return true;
        }
    }

    public static bool TryCreate(ReadOnlySpan<PartyRolesConfig.Assignment> map, out RolePermutation result)
    {
        result = Identity;
        if (map.Length != NumRoles)
            return false;
        var seen = 0;
        var m = new byte[NumRoles];
        for (var i = 0; i < NumRoles; ++i)
        {
            var v = (int)map[i];
            if ((uint)v >= NumRoles || (seen & (1 << v)) != 0)
                return false;
            seen |= 1 << v;
            m[i] = (byte)v;
        }
        result = new(m);
        return true;
    }

    // sparse form: listed roles get the given target, every other role keeps itself;
    // the combined table must still be a permutation (a one-sided "half swap" fails closed)
    public static bool TryCreate(IReadOnlyList<(PartyRolesConfig.Assignment From, PartyRolesConfig.Assignment To)> pairs, out RolePermutation result)
    {
        result = Identity;
        Span<PartyRolesConfig.Assignment> map = stackalloc PartyRolesConfig.Assignment[NumRoles];
        for (var i = 0; i < NumRoles; ++i)
            map[i] = (PartyRolesConfig.Assignment)i;
        var count = pairs.Count;
        for (var i = 0; i < count; ++i)
        {
            var (from, to) = pairs[i];
            if ((uint)from >= NumRoles || (uint)to >= NumRoles)
                return false;
            map[(int)from] = to;
        }
        return TryCreate(map, out result);
    }
}
