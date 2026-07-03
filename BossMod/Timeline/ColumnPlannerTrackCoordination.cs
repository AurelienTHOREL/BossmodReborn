using BossMod.Autorotation;
using BossMod.Coordination;

namespace BossMod;

// one timeline column = one role's movement lane in a coordination plan
public sealed class ColumnPlannerTrackCoordination(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name)
    : ColumnPlannerTrack(timeline, tree, phaseBranches, name)
{
    protected override StrategyValue GetDefaultValue() => new CoordinationValue() { Option = CoordinationDirective.GoTo };

    protected override void RefreshElement(Element e)
    {
        if (e.Value is CoordinationValue v)
        {
            e.Window.Color = v.Option != CoordinationDirective.Disabled ? Timeline.Colors.PlannerWindow[0] : Timeline.Colors.PlannerFallback;
            e.EffectLength = 0;
            e.CooldownLength = 0;
        }
    }

    protected override List<string> DescribeElement(Element e) => e.Value is CoordinationValue v ? UICoordinationValue.Preview(v) : [];

    protected override bool EditElement(Element e) => (e.Value is CoordinationValue v && UICoordinationValue.DrawEditor(v)) | EditElementWindow(e);
}
