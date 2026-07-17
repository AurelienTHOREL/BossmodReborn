using BossMod.Assignments;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod.Coordination;

// permutation editor + tooltip preview for the shared role-remap lane
public static class UIRoleRemapValue
{
    public static List<string> Preview(RolePermutation map)
    {
        if (map.IsIdentity)
            return ["remap: identity (does nothing)"];
        List<string> res = [];
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
        {
            var from = (PartyRolesConfig.Assignment)i;
            var to = map[from];
            if (to != from)
                res.Add($"{from} → {to}");
        }
        return res;
    }

    // permutation editor with SWAP semantics: assigning a new target to a role exchanges targets
    // with the role that previously held it, so the table is a valid permutation at every moment
    // and no invalid intermediate state can be committed.
    public static bool DrawEditor(RoleRemapValue v)
    {
        var modified = false;
        Span<PartyRolesConfig.Assignment> cur = stackalloc PartyRolesConfig.Assignment[RolePermutation.NumRoles];
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
            cur[i] = v.Map[(PartyRolesConfig.Assignment)i];

        ImGui.TextUnformatted("While this window is active, each role acts as:");
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
        {
            var from = (PartyRolesConfig.Assignment)i;
            ImGui.SetNextItemWidth(80);
            using var combo = ImRaii.Combo($"{from}###remap{i}", cur[i].ToString());
            if (!combo)
                continue;
            for (var j = 0; j < RolePermutation.NumRoles; ++j)
            {
                var target = (PartyRolesConfig.Assignment)j;
                if (!ImGui.Selectable(target.ToString(), cur[i] == target) || cur[i] == target)
                    continue;
                // swap: the role currently mapping to 'target' takes our old target
                for (var k = 0; k < RolePermutation.NumRoles; ++k)
                {
                    if (cur[k] == target)
                    {
                        cur[k] = cur[i];
                        break;
                    }
                }
                cur[i] = target;
                if (RolePermutation.TryCreate(cur, out var map))
                {
                    v.Map = map;
                    modified = true;
                }
            }
        }

        if (ImGui.Button("Reset to identity") && !v.Map.IsIdentity)
        {
            v.Map = RolePermutation.Identity;
            modified = true;
        }
        return modified;
    }
}
