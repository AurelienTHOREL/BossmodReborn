using BossMod.Autorotation;
using BossMod.Coordination;

namespace BossMod;

// one timeline column = one role's movement OR constraint lane in a coordination plan
public sealed class ColumnPlannerTrackCoordination(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name, CoordinationLane lane, BossModuleRegistry.Info? moduleInfo)
    : ColumnPlannerTrack(timeline, tree, phaseBranches, name)
{
    public readonly CoordinationLane Lane = lane;

    protected override StrategyValue GetDefaultValue() => new CoordinationValue() { Option = Lane == CoordinationLane.Movement ? CoordinationDirective.GoTo : CoordinationDirective.KeepIn };

    protected override void RefreshElement(Element e)
    {
        if (e.Value is CoordinationValue v)
        {
            e.Window.Color = v.Option switch
            {
                CoordinationDirective.GoTo => Timeline.Colors.PlannerWindow[0],
                CoordinationDirective.Drop => Timeline.Colors.PlannerWindow[1 % Timeline.Colors.PlannerWindow.Length],
                CoordinationDirective.KnockbackSpot => Timeline.Colors.PlannerWindow[2 % Timeline.Colors.PlannerWindow.Length],
                CoordinationDirective.KeepIn => Timeline.Colors.PlannerWindow[3 % Timeline.Colors.PlannerWindow.Length],
                CoordinationDirective.KeepOut => Timeline.Colors.PlannerWindow[4 % Timeline.Colors.PlannerWindow.Length],
                _ => Timeline.Colors.PlannerFallback
            };
            e.EffectLength = 0;
            e.CooldownLength = 0;
        }
    }

    protected override List<string> DescribeElement(Element e) => e.Value is CoordinationValue v ? UICoordinationValue.Preview(v) : [];

    protected override bool EditElement(Element e) => (e.Value is CoordinationValue v && UICoordinationValue.DrawEditor(v, Lane, moduleInfo)) | EditElementWindow(e);
}
