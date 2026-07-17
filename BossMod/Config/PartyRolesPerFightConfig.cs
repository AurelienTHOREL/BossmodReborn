using System.Text.Json.Serialization;
using BossMod.Coordination;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod;

[ConfigDisplay(Name = "Party roles per fight", Order = 3, Parent = typeof(PartyRolesConfig))]
public sealed class PartyRolesPerFightConfig : ConfigNode
{
    // module full type name -> (contentId -> role); players absent from an override inherit
    // their global PartyRolesConfig role. Only deviations are stored.
    public Dictionary<string, Dictionary<ulong, PartyRolesConfig.Assignment>> Overrides = [];

    public Dictionary<ulong, PartyRolesConfig.Assignment>? For(Type? moduleType)
        => moduleType?.FullName is { } key ? Overrides.GetValueOrDefault(key) : null;

    // ephemeral UI state, not persisted
    [JsonIgnore]
    private string _search = "";
    [JsonIgnore]
    private string? _selectedKey; // module full type name currently being edited

    public override void DrawCustom(UITree tree, WorldState ws)
    {
        ImGui.TextUnformatted("Per-fight overrides replace a player's global role while that encounter is active.");
        ImGui.TextUnformatted("Players without an override inherit their global role; the Unassigned column removes an override (= inherit).");

        // default to the live encounter when nothing is selected yet
        var live = CoordinationManager.LiveModule?.GetType();
        _selectedKey ??= live?.FullName;

        if (live != null && _selectedKey != live.FullName && ImGui.Button($"Edit current encounter ({live.Name})"))
            _selectedKey = live.FullName;

        // encounters that already have overrides
        foreach (var key in Overrides.Keys.ToList())
        {
            if (ImGui.RadioButton($"{key.Substring(key.LastIndexOf('.') + 1)} ({Overrides[key].Count} overridden)###ov{key}", _selectedKey == key))
                _selectedKey = key;
        }

        // registry search for any other encounter
        ImGui.SetNextItemWidth(300);
        ImGui.InputTextWithHint("###modsearch", "search encounters...", ref _search, 256);
        if (_search.Length >= 3)
        {
            var shown = 0;
            foreach (var info in BossModuleRegistry.RegisteredModules.Values)
            {
                var fn = info.ModuleType.FullName ?? "";
                if (!fn.Contains(_search, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ImGui.Selectable(fn, _selectedKey == fn))
                    _selectedKey = fn;
                if (++shown >= 20)
                {
                    ImGui.TextUnformatted("...");
                    break;
                }
            }
        }

        if (_selectedKey == null)
        {
            ImGui.TextUnformatted("Select an encounter to edit its role override.");
            return;
        }

        ImGui.Separator();
        ImGui.TextUnformatted($"Override for: {_selectedKey}");
        if (Overrides.ContainsKey(_selectedKey) && ImGui.Button("Clear this encounter's override"))
        {
            Overrides.Remove(_selectedKey);
            Modified.Fire();
            return;
        }

        var global = Service.Config.Get<PartyRolesConfig>();
        var ov = Overrides.GetValueOrDefault(_selectedKey);
        if (PartyRolesConfig.DrawAssignmentsGrid("perfight", ws,
            get: cid => ov != null && ov.TryGetValue(cid, out var o) ? o : global[cid],
            set: (cid, r) =>
            {
                var dict = Overrides.TryGetValue(_selectedKey, out var d) ? d : Overrides[_selectedKey] = [];
                if (r != PartyRolesConfig.Assignment.Unassigned)
                    dict[cid] = r;
                else
                    dict.Remove(cid);
                if (dict.Count == 0)
                    Overrides.Remove(_selectedKey);
            },
            isOverridden: cid => ov != null && ov.ContainsKey(cid)))
        {
            Modified.Fire();
        }

        ImGui.TextUnformatted("* = overridden for this fight; other players inherit their global role.");

        if (IsMergedAssignmentValid(ws, global, ov))
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, Colors.TextColor4);
            ImGui.TextUnformatted("All good!");
        }
        else
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, Colors.TextColor2);
            ImGui.TextUnformatted("Invalid assignments: there should be exactly one raid member per role");
        }
    }

    // mirrors PartyRolesConfig.AssignmentsPerSlot, but over the MERGED per-fight value (override
    // else global) instead of the raw global assignment
    private static bool IsMergedAssignmentValid(WorldState ws, PartyRolesConfig global,
        Dictionary<ulong, PartyRolesConfig.Assignment>? ov)
    {
        var counts = new int[(int)PartyRolesConfig.Assignment.Unassigned];
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            ref var m = ref ws.Party.Members[i];
            if (!m.IsValid())
                continue;

            var r = ov != null && ov.TryGetValue(m.ContentId, out var o) ? o : global[m.ContentId];
            if (r == PartyRolesConfig.Assignment.Unassigned || counts[(int)r]++ > 0)
                return false;
        }
        return true;
    }
}
