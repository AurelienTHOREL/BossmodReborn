using System;
using System.Collections.Generic;
using BossMod;
using BossMod.Assignments;
using Xunit;

namespace BossMod.Tests;

public class RolePermutationTests
{
    private static PartyRolesConfig.Assignment A(int i) => (PartyRolesConfig.Assignment)i;

    [Fact]
    public void DefaultInstanceIsIdentity()
    {
        RolePermutation p = default;
        Assert.True(p.IsIdentity);
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
            Assert.Equal(A(i), p[A(i)]);
    }

    [Fact]
    public void UnassignedPassesThrough()
    {
        Assert.Equal(PartyRolesConfig.Assignment.Unassigned, RolePermutation.Identity[PartyRolesConfig.Assignment.Unassigned]);
    }

    [Fact]
    public void ValidPermutationMapsRoles()
    {
        // swap M1<->M2 (indices 4,5)
        var map = new PartyRolesConfig.Assignment[] { A(0), A(1), A(2), A(3), A(5), A(4), A(6), A(7) };
        Assert.True(RolePermutation.TryCreate(map, out var p));
        Assert.False(p.IsIdentity);
        Assert.Equal(PartyRolesConfig.Assignment.M2, p[PartyRolesConfig.Assignment.M1]);
        Assert.Equal(PartyRolesConfig.Assignment.M1, p[PartyRolesConfig.Assignment.M2]);
        Assert.Equal(PartyRolesConfig.Assignment.MT, p[PartyRolesConfig.Assignment.MT]);
    }

    [Fact]
    public void DuplicateTargetFailsClosed()
    {
        var map = new PartyRolesConfig.Assignment[] { A(0), A(0), A(2), A(3), A(4), A(5), A(6), A(7) };
        Assert.False(RolePermutation.TryCreate(map, out var p));
        Assert.True(p.IsIdentity);
    }

    [Fact]
    public void WrongLengthFailsClosed()
    {
        Assert.False(RolePermutation.TryCreate(new PartyRolesConfig.Assignment[] { A(0), A(1) }, out var p));
        Assert.True(p.IsIdentity);
    }

    [Fact]
    public void OutOfRangeTargetFailsClosed()
    {
        var map = new PartyRolesConfig.Assignment[] { PartyRolesConfig.Assignment.Unassigned, A(1), A(2), A(3), A(4), A(5), A(6), A(7) };
        Assert.False(RolePermutation.TryCreate(map, out var p));
        Assert.True(p.IsIdentity);
    }

    [Fact]
    public void SparsePairsBuildPermutation()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.H1, PartyRolesConfig.Assignment.H2),
            (PartyRolesConfig.Assignment.H2, PartyRolesConfig.Assignment.H1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var p));
        Assert.Equal(PartyRolesConfig.Assignment.H2, p[PartyRolesConfig.Assignment.H1]);
        Assert.Equal(PartyRolesConfig.Assignment.MT, p[PartyRolesConfig.Assignment.MT]);
    }

    [Fact]
    public void SparsePairsCollidingTargetsFailClosed()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.H1, PartyRolesConfig.Assignment.H2),
            // H2 still maps to H2 -> duplicate target H2
        };
        Assert.False(RolePermutation.TryCreate(pairs, out var p));
        Assert.True(p.IsIdentity);
    }
}
