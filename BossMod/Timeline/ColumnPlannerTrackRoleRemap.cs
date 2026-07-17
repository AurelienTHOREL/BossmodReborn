using BossMod.Autorotation;
using BossMod.Coordination;

namespace BossMod;

// timeline column for the coordination plan's shared role-remap lane
public sealed class ColumnPlannerTrackRoleRemap(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name)
    : ColumnPlannerTrack(timeline, tree, phaseBranches, name)
{
    protected override StrategyValue GetDefaultValue() => new RoleRemapValue();

    protected override void RefreshElement(Element e)
    {
        e.Window.Color = Timeline.Colors.PlannerWindow[7 % Timeline.Colors.PlannerWindow.Length];
        e.EffectLength = 0;
        e.CooldownLength = 0;
    }

    protected override List<string> DescribeElement(Element e)
        => e.Value is RoleRemapValue v ? UIRoleRemapValue.Preview(v.Map) : [];

    protected override bool EditElement(Element e)
    {
        var modified = e.Value is RoleRemapValue v && UIRoleRemapValue.DrawEditor(v);
        var windowModified = EditElementWindow(e);
        return modified || windowModified;
    }
}
