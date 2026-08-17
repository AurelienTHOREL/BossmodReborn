using BossMod.Assignments;
using Xunit;

namespace BossMod.Tests;

// M10S feeds its config-gated strat spots to the AI as hard PlayerPlans, which become inverted
// forbidden zones ("everywhere outside this circle is forbidden"). If the acceptance circle is
// smaller than the gap between pathfinder cell centers, no cell is reachable and the movement AI
// freezes inside the mechanic instead of walking to the spot. These tests pin the radii M10S uses
// against the arenas M10S actually runs on.
public class M10SAssignmentHintTests
{
    // AIHints' static ctor reads Service.Config, which the test host never populates on its own
    static M10SAssignmentHintTests() => TestInfra.TestConfigBootstrap.EnsureInitialized();

    // radii passed by FlameFloater (_baitRadius), AlleyOopWater and AlleyOopInferno respectively
    private static readonly float[] _m10sHardRadii = [1f, 1.5f, 2f];

    // square 20 is the pull arena, circle 20 is what ArenaChanges swaps to for the donut kill zone
    private static ArenaBounds[] M10SBounds() => [new ArenaBoundsSquare(20f), new ArenaBoundsCircle(20f)];

    private static AIHints HintsFor(ArenaBounds bounds, WPos center)
    {
        var hints = new AIHints
        {
            PathfindMapCenter = center,
            PathfindMapBounds = bounds
        };
        return hints;
    }

    [Fact]
    public void HardPlanLeavesTargetSpotAllowed()
    {
        var center = new WPos(100f, 100f);
        foreach (var bounds in M10SBounds())
        {
            foreach (var radius in _m10sHardRadii)
            {
                var target = new WPos(113f, 97f);
                var hints = HintsFor(bounds, center);
                AssignmentHintBridge.Apply(new PlayerPlan(targetPos: target, radius: radius, hard: true), hints);

                Assert.Single(hints.ForbiddenZones);
                // > 0 means "outside the forbidden region", i.e. the AI is allowed to stand here
                Assert.True(hints.ForbiddenZones[0].shapeDistance.Distance(target) > 0f,
                    $"target spot itself was forbidden at radius {radius} on {bounds}");
            }
        }
    }

    [Fact]
    public void HardPlanAlwaysLeavesAtLeastOneReachableCell()
    {
        var center = new WPos(100f, 100f);
        foreach (var bounds in M10SBounds())
        {
            foreach (var radius in _m10sHardRadii)
            {
                // worst case: the spot lands exactly between four cell centers, so the closest cell
                // center sits resolution/2 away on both axes
                var res = bounds.MapResolution;
                var target = new WPos(100f + res * 0.5f, 100f + res * 0.5f);
                var worstCaseCell = new WPos(100f, 100f);

                var hints = HintsFor(bounds, center);
                AssignmentHintBridge.Apply(new PlayerPlan(targetPos: target, radius: radius, hard: true), hints);

                Assert.True(hints.ForbiddenZones[0].shapeDistance.Distance(worstCaseCell) > 0f,
                    $"radius {radius} forbids every cell on {bounds} - movement AI would freeze");
            }
        }
    }

    [Fact]
    public void SubCellRadiusIsFlooredToKeepACellReachable()
    {
        var bounds = new ArenaBoundsSquare(20f);
        var center = new WPos(100f, 100f);
        var res = bounds.MapResolution;

        // a caller asking for a radius smaller than a pathfinder cell must still get a usable zone
        var target = new WPos(100f + res * 0.5f, 100f + res * 0.5f);
        var hints = HintsFor(bounds, center);
        AssignmentHintBridge.Apply(new PlayerPlan(targetPos: target, radius: 0.01f, hard: true), hints);

        Assert.True(hints.ForbiddenZones[0].shapeDistance.Distance(new WPos(100f, 100f)) > 0f);
    }

    // Xtreme Spectacular parks the party on the north wall while the cleave rect is a forbidden zone
    // covering part of that wall. The hint is deliberately soft so the cleave always wins; a soft plan
    // must therefore never contribute a forbidden zone of its own, or the two could combine into a
    // fully-forbidden map and strand the AI in the raidwide.
    [Fact]
    public void SoftPlanOnlyAttractsAndNeverForbids()
    {
        var hints = HintsFor(new ArenaBoundsSquare(20f), new WPos(100f, 100f));
        AssignmentHintBridge.Apply(new PlayerPlan(targetPos: new WPos(100f, 81f), radius: 2f), hints);

        Assert.Empty(hints.ForbiddenZones);
        Assert.Single(hints.GoalZones);
    }

    [Fact]
    public void NoTargetPositionEmitsNoZone()
    {
        var hints = HintsFor(new ArenaBoundsSquare(20f), new WPos(100f, 100f));
        AssignmentHintBridge.Apply(PlayerPlan.None, hints);

        Assert.Empty(hints.ForbiddenZones);
        Assert.Empty(hints.GoalZones);
    }
}
