using System;
using System.Collections.Generic;
using System.Text.Json;
using BossMod.Assignments;
using BossMod.Autorotation;

namespace BossMod.Coordination;

// payload of one role-remap plan entry: while its (half-open) window is active the party acts
// under Map-permuted roles. No condition support (v1) - conditions evaluate through
// CoordinationResolve, which itself queries effective assignments; keeping remaps unconditional
// keeps that resolution non-recursive.
public sealed record class RoleRemapValue : StrategyValue
{
    public RolePermutation Map;

    public override void DeserializeFields(JsonElement js)
    {
        if (!js.TryGetProperty(nameof(Map), out var jmap))
            return;
        List<(PartyRolesConfig.Assignment From, PartyRolesConfig.Assignment To)> pairs = [];
        var ok = jmap.ValueKind == JsonValueKind.Object;
        if (ok)
        {
            foreach (var jpair in jmap.EnumerateObject())
            {
                if (jpair.Value.ValueKind == JsonValueKind.String
                    && Enum.TryParse<PartyRolesConfig.Assignment>(jpair.Name, out var from) && from < PartyRolesConfig.Assignment.Unassigned
                    && Enum.TryParse<PartyRolesConfig.Assignment>(jpair.Value.GetString(), out var to) && to < PartyRolesConfig.Assignment.Unassigned)
                {
                    pairs.Add((from, to));
                }
                else
                {
                    ok = false;
                }
            }
        }
        if (!ok || !RolePermutation.TryCreate(pairs, out Map))
        {
            Map = RolePermutation.Identity;
            Service.Log("[Coordination] invalid role remap table in plan entry - falling back to identity");
        }
    }

    public override void SerializeFields(Utf8JsonWriter writer)
    {
        if (Map.IsIdentity)
            return;
        writer.WriteStartObject(nameof(Map));
        for (var i = 0; i < RolePermutation.NumRoles; ++i)
        {
            var from = (PartyRolesConfig.Assignment)i;
            var to = Map[from];
            if (to != from)
                writer.WriteString(from.ToString(), to.ToString());
        }
        writer.WriteEndObject();
    }
}
