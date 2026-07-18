using BossMod.Autorotation;
using BossMod.Coordination;
using Dalamud.Bindings.ImGui;

namespace BossMod;

// one timeline column = one role's movement OR constraint lane in a coordination plan
public sealed class ColumnPlannerTrackCoordination(Timeline timeline, StateMachineTree tree, List<int> phaseBranches, string name, CoordinationLane lane, BossModuleRegistry.Info? moduleInfo)
    : ColumnPlannerTrack(timeline, tree, phaseBranches, name)
{
    public readonly CoordinationLane Lane = lane;

    // fixed cyan tint (not user-configurable, unlike the palette in ColorConfig) so learned entries
    // are visually distinct from any hand-authored directive color at a glance
    private static readonly Color LearnedColor = new(0x80ffcc66);

    protected override StrategyValue GetDefaultValue() => Lane switch
    {
        CoordinationLane.Movement => new CoordinationValue() { Option = CoordinationDirective.GoTo },
        CoordinationLane.Constraint => new CoordinationValue() { Option = CoordinationDirective.KeepIn },
        CoordinationLane.Utility => new CoordinationValue() { Option = CoordinationDirective.DiveEnd },
        // HoldAt tolerance is floored to 1 at resolve time; the tight movement default (0.01) would just trip the validator
        _ => new CoordinationValue() { Option = CoordinationDirective.HoldAt, Radius = 2f },
    };

    protected override void RefreshElement(Element e)
    {
        if (e.Value is CoordinationValue v)
        {
            e.Window.Color = v.IsLearned
                ? LearnedColor // distinct cyan tint marks machine-authored entries at a glance
                : v.Option switch
                {
                    CoordinationDirective.GoTo => Timeline.Colors.PlannerWindow[0],
                    CoordinationDirective.Drop => Timeline.Colors.PlannerWindow[1 % Timeline.Colors.PlannerWindow.Length],
                    CoordinationDirective.KnockbackSpot => Timeline.Colors.PlannerWindow[2 % Timeline.Colors.PlannerWindow.Length],
                    CoordinationDirective.KeepIn => Timeline.Colors.PlannerWindow[3 % Timeline.Colors.PlannerWindow.Length],
                    CoordinationDirective.KeepOut => Timeline.Colors.PlannerWindow[4 % Timeline.Colors.PlannerWindow.Length],
                    CoordinationDirective.HoldAt => Timeline.Colors.PlannerWindow[5 % Timeline.Colors.PlannerWindow.Length],
                    CoordinationDirective.DiveEnd => Timeline.Colors.PlannerWindow[6 % Timeline.Colors.PlannerWindow.Length],
                    _ => Timeline.Colors.PlannerFallback
                };
            e.EffectLength = 0;
            e.CooldownLength = 0;
        }
    }

    protected override List<string> DescribeElement(Element e) => e.Value is CoordinationValue v ? UICoordinationValue.Preview(v) : [];

    public Action<Element, BitMask>? StampRoles; // bit i = copy this element to role i's same-kind lane

    protected override bool EditElement(Element e)
    {
        var modified = false;
        if (e.Value is CoordinationValue v)
        {
            modified = UICoordinationValue.DrawEditor(v, Lane, moduleInfo);
            CoordinationOverlay.ShowEditedValue(v, moduleInfo?.ModuleType); // live radar + in-world preview while the popup is open
        }
        modified |= EditElementWindow(e);
        if (StampRoles != null)
        {
            ImGui.Separator();
            ImGui.TextUnformatted("Copy to roles:");
            for (var i = 0; i < 8; ++i)
            {
                if (i > 0)
                    ImGui.SameLine();
                if (ImGui.SmallButton(((PartyRolesConfig.Assignment)i).ToString()))
                    StampRoles(e, new BitMask(1ul << i));
            }
            if (ImGui.SmallButton("All"))
                StampRoles(e, new BitMask(0xfful));
            ImGui.SameLine();
            if (ImGui.SmallButton("Light party 1"))
                StampRoles(e, GroupMask(GroupAssignmentLightParties.DefaultLightParties().Assignments, 0));
            ImGui.SameLine();
            if (ImGui.SmallButton("Light party 2"))
                StampRoles(e, GroupMask(GroupAssignmentLightParties.DefaultLightParties().Assignments, 1));
            ImGui.SameLine();
            if (ImGui.SmallButton("Supports"))
                StampRoles(e, new BitMask(0x0ful)); // MT,OT,H1,H2
            ImGui.SameLine();
            if (ImGui.SmallButton("DDs"))
                StampRoles(e, new BitMask(0xf0ul)); // M1,M2,R1,R2
        }
        return modified;
    }

    private static BitMask GroupMask(int[] roleToGroup, int group)
    {
        BitMask mask = default;
        for (var i = 0; i < roleToGroup.Length; ++i)
            if (roleToGroup[i] == group)
                mask.Set(i);
        return mask;
    }
}
