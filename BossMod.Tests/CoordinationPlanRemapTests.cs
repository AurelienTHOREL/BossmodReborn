using System.Collections.Generic;
using BossMod;
using BossMod.Assignments;
using BossMod.Autorotation;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests;

public class CoordinationPlanRemapTests
{
    [Fact]
    public void MakeCloneIsolatesRemapEntries()
    {
        var plan = new CoordinationPlan("test", typeof(object));
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.M1, PartyRolesConfig.Assignment.M2),
            (PartyRolesConfig.Assignment.M2, PartyRolesConfig.Assignment.M1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var map));
        plan.RoleRemap.Add(new Plan.Entry(new RoleRemapValue { Map = map }) { StateID = 0x1234, WindowLength = 5f });

        var clone = plan.MakeClone();
        Assert.Single(clone.RoleRemap);
        Assert.NotSame(plan.RoleRemap, clone.RoleRemap);
        Assert.NotSame(plan.RoleRemap[0].Value, clone.RoleRemap[0].Value);

        // editing the clone's value must not leak into the original
        ((RoleRemapValue)clone.RoleRemap[0].Value).Map = RolePermutation.Identity;
        Assert.Equal(PartyRolesConfig.Assignment.M2,
            ((RoleRemapValue)plan.RoleRemap[0].Value).Map[PartyRolesConfig.Assignment.M1]);
    }
}
