using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod.Coordination;

// entry properties popup + tooltip preview for coordination directives
public static class UICoordinationValue
{
    public static List<string> Preview(CoordinationValue v) => [
        $"Directive: {v.Option}",
        $"Position: {DescribeRef(v)}",
        $"Mode: {(v.Hard ? $"hard, radius {v.Radius:f1}" : $"soft, weight {v.Weight:f1}")}",
        $"Comment: {v.Comment}"
    ];

    public static string DescribeRef(CoordinationValue v) => v.Ref switch
    {
        PositionRef.Absolute => $"absolute ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.ArenaCenter => $"arena center + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.Waymark => $"waymark {(Waymark)v.RefParam} + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.Boss => $"boss + (right {v.Offset1:f1}, forward {v.Offset2:f1})",
        _ => "?"
    };

    public static bool DrawEditor(CoordinationValue v)
    {
        var modified = UICombo.Enum("Directive", ref v.Option);
        if (v.Option == CoordinationDirective.Disabled)
            return modified;

        modified |= UICombo.Enum("Position reference", ref v.Ref);
        using (ImRaii.PushIndent())
        {
            if (v.Ref == PositionRef.Waymark)
            {
                var wm = (Waymark)v.RefParam;
                if (UICombo.Enum("Waymark", ref wm, filter: w => w != Waymark.Count))
                {
                    v.RefParam = (int)wm;
                    modified = true;
                }
            }

            switch (v.Ref)
            {
                case PositionRef.Absolute:
                    modified |= ImGui.InputFloat("X", ref v.Offset1);
                    modified |= ImGui.InputFloat("Z", ref v.Offset2);
                    break;
                case PositionRef.Boss:
                    modified |= ImGui.DragFloat("Right offset", ref v.Offset1, 0.1f, -30, 30);
                    modified |= ImGui.DragFloat("Forward offset", ref v.Offset2, 0.1f, -30, 30);
                    break;
                default:
                    modified |= ImGui.DragFloat("X offset", ref v.Offset1, 0.1f, -30, 30);
                    modified |= ImGui.DragFloat("Z offset", ref v.Offset2, 0.1f, -30, 30);
                    break;
            }
        }

        modified |= ImGui.Checkbox("Hard (must reach, costs uptime)", ref v.Hard);
        if (v.Hard)
            modified |= ImGui.DragFloat("Acceptance radius", ref v.Radius, 0.1f, 0.5f, 10f);
        else
            modified |= ImGui.DragFloat("Attraction weight", ref v.Weight, 0.1f, 0.1f, 20f);

        modified |= ImGui.InputText("Comment", ref v.Comment, 256);
        return modified;
    }
}
