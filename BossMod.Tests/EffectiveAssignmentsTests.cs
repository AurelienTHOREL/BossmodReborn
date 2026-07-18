using System.Collections.Generic;
using BossMod;
using BossMod.Assignments;
using Xunit;

namespace BossMod.Tests;

public class EffectiveAssignmentsTests
{
    private static RolePermutation SwapM1M2()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.M1, PartyRolesConfig.Assignment.M2),
            (PartyRolesConfig.Assignment.M2, PartyRolesConfig.Assignment.M1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var p));
        return p;
    }

    [Fact]
    public void BaselinePassesThroughWithoutLayers()
    {
        Assert.Equal(PartyRolesConfig.Assignment.H1,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.H1, 42, null, RolePermutation.Identity));
    }

    [Fact]
    public void OverrideReplacesBaselineForListedPlayer()
    {
        var ov = new Dictionary<ulong, PartyRolesConfig.Assignment> { [42] = PartyRolesConfig.Assignment.H2 };
        Assert.Equal(PartyRolesConfig.Assignment.H2,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.H1, 42, ov, RolePermutation.Identity));
        // unlisted player inherits baseline
        Assert.Equal(PartyRolesConfig.Assignment.H1,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.H1, 7, ov, RolePermutation.Identity));
    }

    [Fact]
    public void RemapAppliesOnTopOfOverride()
    {
        var ov = new Dictionary<ulong, PartyRolesConfig.Assignment> { [42] = PartyRolesConfig.Assignment.M1 };
        Assert.Equal(PartyRolesConfig.Assignment.M2,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.R1, 42, ov, SwapM1M2()));
    }

    [Fact]
    public void UnassignedNeverRemaps()
    {
        Assert.Equal(PartyRolesConfig.Assignment.Unassigned,
            EffectiveAssignments.ResolveRole(PartyRolesConfig.Assignment.Unassigned, 42, null, SwapM1M2()));
    }
}
