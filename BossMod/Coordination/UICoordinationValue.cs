using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod.Coordination;

// entry properties popup + tooltip preview for coordination directives
public static class UICoordinationValue
{
    public static List<string> Preview(CoordinationValue v)
    {
        List<string> res = v.Option.IsUtility()
            ? [
                $"Directive: {v.Option}",
                "Effect: DiveEnd invuln while the window is active",
                $"Comment: {v.Comment}"
            ]
            : [
                $"Directive: {v.Option}",
                $"Position: {DescribeRef(v)}",
                v.Option.IsConstraint()
                    ? $"Zone: {DescribeZone(v)}"
                    : v.Option.IsBoss()
                        ? $"Boss: tolerance {v.Radius:f1}, facing {(float.IsNaN(v.FacingDeg) ? "keep current" : $"{v.FacingDeg:f0}°")}"
                        : $"Mode: {(v.Hard ? "hard" : $"soft, weight {v.Weight:f1}")}, radius {v.Radius:f2}{(v.Teleport ? ", teleport" : "")}{(v.Randomize ? $", random ±{v.RandomRadius:f2}" : "")}",
                $"Comment: {v.Comment}"
            ];
        if (v.Condition != CoordinationCondition.None)
            res.Insert(1, $"Condition: {DescribeCondition(v)}");
        return res;
    }

    public static string DescribeCondition(CoordinationValue v)
    {
        var subject = v.Condition == CoordinationCondition.SelfHasStatus
            ? "self"
            : ((PartyRolesConfig.Assignment)Math.Clamp(v.CondRole, 0, (int)PartyRolesConfig.Assignment.Unassigned - 1)).ToString();
        return $"{subject} {(v.CondInvert ? "does NOT have" : "has")} status {v.CondStatus}";
    }

    public static string DescribeZone(CoordinationValue v) => v.Shape switch
    {
        ZoneShape.Circle => $"circle, radius {DescribeOuter(v, 0)}",
        ZoneShape.Donut => $"donut {v.RangeMin:f1}-{DescribeOuter(v, v.RangeMin)}",
        ZoneShape.Cone => $"cone {v.SectorWidth:f0}° facing {v.SectorDir:f0}°, radius {DescribeOuter(v, 0)}",
        ZoneShape.DonutSector => $"donut sector {v.RangeMin:f1}-{DescribeOuter(v, v.RangeMin)}, {v.SectorDir:f0}° ±{v.SectorWidth * 0.5f:f0}°",
        ZoneShape.Rect => $"rect {v.RectLenFront:f1} fwd / {v.RectLenBack:f1} back × ±{v.RectHalfWidth:f1}, rotated {v.SectorDir:f0}°",
        _ => "?"
    };

    // mirror resolve: outer <= effective inner falls back to DefaultZoneOuter
    private static string DescribeOuter(CoordinationValue v, float min) => v.RangeMax > min ? $"{v.RangeMax:f1}" : "unbounded";

    public static string DescribeRef(CoordinationValue v) => v.Ref switch
    {
        PositionRef.Absolute => $"absolute ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.ArenaCenter => $"arena center + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.Waymark => $"waymark {(Waymark)v.RefParam} + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.Boss => $"boss + (right {v.Offset1:f1}, forward {v.Offset2:f1})",
        PositionRef.BossFixed => $"boss (fixed) + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.PartyRole => $"{(PartyRolesConfig.Assignment)Math.Clamp(v.RefParam, 0, 8)} + ({v.Offset1:f1}, {v.Offset2:f1})",
        PositionRef.EnemyByOID => $"enemy 0x{(uint)v.RefParam:X} + ({v.Offset1:f1}, {v.Offset2:f1})",
        _ => "?"
    };

    public static bool DrawEditor(CoordinationValue v, CoordinationLane lane, BossModuleRegistry.Info? moduleInfo)
    {
        var modified = false;
        if (v.IsLearned)
        {
            ImGui.TextColored(new Vector4(0.4f, 0.8f, 1f, 1f), $"Learned entry ({v.LearnedId[..8]})");
            ImGui.SameLine();
            if (ImGui.Button("Promote to hand-authored"))
            {
                v.LearnedId = ""; // freezes it from machine edits; goes through the editor's normal modified-flag path
                modified = true;
            }
        }

        modified |= UICombo.Enum("Directive", ref v.Option, filter: d => d == CoordinationDirective.Disabled || d.IsValidFor(lane));
        if (v.Option == CoordinationDirective.Disabled)
            return modified;

        if (v.Option.IsUtility()) // no position/zone: invuln is asserted for the window, only the condition gate and comment apply
        {
            ImGui.TextUnformatted("DiveEnd invuln: enabled when the window starts, released when it ends");
            return modified | DrawConditionAndComment(v, moduleInfo);
        }

        modified |= UICombo.Enum("Position reference", ref v.Ref);
        using (ImRaii.PushIndent())
        {
            switch (v.Ref)
            {
                case PositionRef.Waymark:
                    var wm = (Waymark)v.RefParam;
                    if (UICombo.Enum("Waymark", ref wm, filter: w => w != Waymark.Count))
                    {
                        v.RefParam = (int)wm;
                        modified = true;
                    }
                    break;
                case PositionRef.PartyRole:
                    var role = (PartyRolesConfig.Assignment)Math.Clamp(v.RefParam, 0, (int)PartyRolesConfig.Assignment.Unassigned - 1);
                    if (UICombo.Enum("Anchor role", ref role, filter: r => r != PartyRolesConfig.Assignment.Unassigned))
                    {
                        v.RefParam = (int)role;
                        modified = true;
                    }
                    break;
                case PositionRef.EnemyByOID:
                    if (moduleInfo?.ObjectIDType != null)
                    {
                        var oid = (Enum)Enum.ToObject(moduleInfo.ObjectIDType, (uint)v.RefParam);
                        if (UICombo.Enum("OID", ref oid))
                        {
                            v.RefParam = (int)(uint)(object)oid;
                            modified = true;
                        }
                    }
                    else
                    {
                        modified |= ImGui.InputInt("Enemy OID", ref v.RefParam);
                    }
                    break;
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

        if (v.Option.IsConstraint())
        {
            modified |= UICombo.Enum("Shape", ref v.Shape);
            using (ImRaii.PushIndent())
            {
                switch (v.Shape)
                {
                    case ZoneShape.Circle:
                        modified |= ImGui.DragFloat("Radius (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.Donut:
                        modified |= ImGui.DragFloat("Inner radius", ref v.RangeMin, 0.5f, 0, 50);
                        modified |= ImGui.DragFloat("Outer radius", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.Cone:
                        modified |= ImGui.DragFloat("Direction (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
                        modified |= ImGui.DragFloat("Width (deg)", ref v.SectorWidth, 1f, 1, 360);
                        modified |= ImGui.DragFloat("Radius (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.DonutSector:
                        modified |= ImGui.DragFloat("Direction (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
                        modified |= ImGui.DragFloat("Width (deg)", ref v.SectorWidth, 1f, 1, 360);
                        modified |= ImGui.DragFloat("Inner radius", ref v.RangeMin, 0.5f, 0, 50);
                        modified |= ImGui.DragFloat("Outer radius (0 = unbounded)", ref v.RangeMax, 0.5f, 0, 50);
                        break;
                    case ZoneShape.Rect:
                        modified |= ImGui.DragFloat("Rotation (deg, 0=S, CCW+)", ref v.SectorDir, 1f, -180, 180);
                        modified |= ImGui.DragFloat("Length forward", ref v.RectLenFront, 0.5f, 0, 60);
                        modified |= ImGui.DragFloat("Length backward", ref v.RectLenBack, 0.5f, 0, 60);
                        modified |= ImGui.DragFloat("Half-width", ref v.RectHalfWidth, 0.5f, 0, 30);
                        break;
                }
            }
        }
        else if (v.Option.IsBoss())
        {
            modified |= ImGui.DragFloat("Position tolerance (drag until boss is this close)", ref v.Radius, 0.1f, 1f, 10f);
            var hasFacing = !float.IsNaN(v.FacingDeg);
            if (ImGui.Checkbox("Set boss facing", ref hasFacing))
            {
                v.FacingDeg = hasFacing ? 0f : float.NaN;
                modified = true;
            }
            if (hasFacing)
                modified |= ImGui.DragFloat("Facing (deg, 0=S, CCW+)", ref v.FacingDeg, 1f, -180, 180);
        }
        else
        {
            modified |= ImGui.DragFloat("Acceptance radius", ref v.Radius, 0.05f, 0.01f, 10f);
            modified |= ImGui.Checkbox("Hard (must reach, costs uptime)", ref v.Hard);
            if (!v.Hard)
                modified |= ImGui.DragFloat("Attraction weight", ref v.Weight, 0.1f, 0.1f, 20f);
            modified |= ImGui.Checkbox("Teleport (snap to the spot instead of walking)", ref v.Teleport);
            modified |= ImGui.Checkbox("Randomize destination (random offset, rolled once per activation)", ref v.Randomize);
            if (v.Randomize)
                modified |= ImGui.DragFloat("Max random offset", ref v.RandomRadius, 0.05f, 0.05f, 2f);
        }

        return modified | DrawConditionAndComment(v, moduleInfo);
    }

    private static bool DrawConditionAndComment(CoordinationValue v, BossModuleRegistry.Info? moduleInfo)
    {
        // condition gate: while false the entry is inert, and an overlapping unconditioned entry
        // in the same lane (considered after conditioned ones) acts as the "else" branch
        var modified = UICombo.Enum("Condition", ref v.Condition);
        if (v.Condition != CoordinationCondition.None)
        {
            using (ImRaii.PushIndent())
            {
                if (v.Condition == CoordinationCondition.RoleHasStatus)
                {
                    var condRole = (PartyRolesConfig.Assignment)Math.Clamp(v.CondRole, 0, (int)PartyRolesConfig.Assignment.Unassigned - 1);
                    if (UICombo.Enum("Subject role", ref condRole, filter: r => r != PartyRolesConfig.Assignment.Unassigned))
                    {
                        v.CondRole = (int)condRole;
                        modified = true;
                    }
                }

                if (moduleInfo?.StatusIDType != null)
                {
                    var sid = (Enum)Enum.ToObject(moduleInfo.StatusIDType, v.CondStatus);
                    if (UICombo.Enum("Status", ref sid))
                    {
                        v.CondStatus = (uint)(object)sid;
                        modified = true;
                    }
                }
                else
                {
                    var rawSid = (int)v.CondStatus;
                    if (ImGui.InputInt("Status ID", ref rawSid))
                    {
                        v.CondStatus = (uint)Math.Max(0, rawSid);
                        modified = true;
                    }
                }

                modified |= ImGui.Checkbox("Invert (activate while the status is ABSENT)", ref v.CondInvert);
            }
        }

        modified |= ImGui.InputText("Comment", ref v.Comment, 256);
        return modified;
    }
}
