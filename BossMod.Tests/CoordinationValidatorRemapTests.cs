using System.Collections.Generic;
using System.Linq;
using BossMod;
using BossMod.Assignments;
using BossMod.Autorotation;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests;

public class CoordinationValidatorRemapTests
{
    private const string OverlapError = "ERROR: overlapping role remap windows - at most one remap may be active at a time";
    private const string NonPositiveWindowWarning = "Role remap entry has a non-positive window - it can never fire";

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

    private static CoordinationPlan MakePlan() => new("test", typeof(object));

    [Fact]
    public void AdjacentSameStateWindowsDoNotError()
    {
        var plan = MakePlan();
        plan.RoleRemap.Add(new Plan.Entry(new RoleRemapValue { Map = SwapM1M2() }) { StateID = 1, TimeSinceActivation = 0, WindowLength = 5 });
        plan.RoleRemap.Add(new Plan.Entry(new RoleRemapValue { Map = SwapM1M2() }) { StateID = 1, TimeSinceActivation = 5, WindowLength = 5 });

        var res = CoordinationValidator.Validate(plan, null);

        Assert.DoesNotContain(res, m => m.StartsWith("ERROR:"));
    }

    [Fact]
    public void OverlappingSameStateWindowsError()
    {
        var plan = MakePlan();
        plan.RoleRemap.Add(new Plan.Entry(new RoleRemapValue { Map = SwapM1M2() }) { StateID = 1, TimeSinceActivation = 0, WindowLength = 5 });
        plan.RoleRemap.Add(new Plan.Entry(new RoleRemapValue { Map = SwapM1M2() }) { StateID = 1, TimeSinceActivation = 3, WindowLength = 5 });

        var res = CoordinationValidator.Validate(plan, null);

        Assert.Contains(OverlapError, res);
    }

    [Fact]
    public void NonPositiveWindowWarns()
    {
        var plan = MakePlan();
        plan.RoleRemap.Add(new Plan.Entry(new RoleRemapValue { Map = SwapM1M2() }) { StateID = 1, TimeSinceActivation = 0, WindowLength = 0 });

        var res = CoordinationValidator.Validate(plan, null);

        Assert.Contains(NonPositiveWindowWarning, res);
    }
}
