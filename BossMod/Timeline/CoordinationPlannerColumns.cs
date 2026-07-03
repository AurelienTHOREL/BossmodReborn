using BossMod.Autorotation;
using BossMod.Coordination;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Text.Json;

namespace BossMod;

// column group for one coordination plan: 8 role movement lanes; works on a private copy
// and reports modifications to the owning window, mirroring CooldownPlannerColumns
public sealed class CoordinationPlannerColumns : Timeline.ColumnGroup
{
    public bool Modified;
    public CoordinationPlan Plan; // private copy of the database plan
    private readonly StateMachineTree _tree;
    private readonly List<int> _phaseBranches;
    private readonly ColumnPlannerTrackCoordination[] _colsMovement = new ColumnPlannerTrackCoordination[CoordinationPlan.NumRoles];
    private readonly float _trackWidth = 50f * ImGuiHelpers.GlobalScale;

    public CoordinationPlannerColumns(CoordinationPlan plan, Timeline timeline, StateMachineTree tree, List<int> phaseBranches) : base(timeline)
    {
        Plan = plan;
        _tree = tree;
        _phaseBranches = phaseBranches;
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            var col = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, role.ToString()));
            col.Width = _trackWidth;
            var lane = i;
            col.NotifyModified = () => OnModified(lane);
            _colsMovement[i] = col;
        }
        SyncCreateImport();
    }

    public void DrawCommonControls()
    {
        if (ImGui.Button("Export to clipboard"))
            ExportToClipboard();
        ImGui.SameLine();
        if (ImGui.Button("Import from clipboard"))
            ImportFromClipboard();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        Modified |= ImGui.InputText("Name", ref Plan.Name, 255);
    }

    public int DrawPhaseControls(int selectedPhase)
    {
        if (ImGui.Button("<##Phase") && selectedPhase > 0)
            --selectedPhase;
        ImGui.SameLine();
        ImGui.TextUnformatted($"Current phase: {selectedPhase + 1}/{_tree.Phases.Count}");
        ImGui.SameLine();
        if (ImGui.Button(">##Phase") && selectedPhase < _tree.Phases.Count - 1)
            ++selectedPhase;

        var selPhase = _tree.Phases[selectedPhase];
        ImGui.SameLine();
        if (ImGui.SliderFloat("###phase-duration", ref selPhase.Duration, 0, selPhase.MaxTime, $"{selPhase.Name.Replace("%", "%%", StringComparison.Ordinal)}: %.1f"))
        {
            Plan.PhaseDurations[selectedPhase] = selPhase.Duration;
            _tree.ApplyTimings(Plan.PhaseDurations);
            foreach (var col in _colsMovement)
                col.UpdateAllElements();
            Modified = true;
        }

        ImGui.SameLine();
        if (ImGui.Button("<##Branch") && _phaseBranches[selectedPhase] > 0)
            --_phaseBranches[selectedPhase];
        ImGui.SameLine();
        ImGui.TextUnformatted($"Current branch: {_phaseBranches[selectedPhase] + 1}/{selPhase.StartingNode.NumBranches}");
        ImGui.SameLine();
        if (ImGui.Button(">##Branch") && _phaseBranches[selectedPhase] < selPhase.StartingNode.NumBranches - 1)
            ++_phaseBranches[selectedPhase];

        return selectedPhase;
    }

    public void ExportToClipboard() => ImGui.SetClipboardText(JsonSerializer.Serialize(Plan, Serialization.BuildSerializationOptions()));

    public void ImportFromClipboard()
    {
        try
        {
            var plan = JsonSerializer.Deserialize<CoordinationPlan>(ImGui.GetClipboardText(), Serialization.BuildSerializationOptions())!;
            if (plan.Encounter != Plan.Encounter)
            {
                Service.Log($"Failed to import: coordination plan belongs to {plan.Encounter} instead of {Plan.Encounter}");
                return;
            }
            plan.Guid = Plan.Guid;
            Modified = true;
            Plan = plan;
            SyncCreateImport();
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to import: {ex}");
        }
    }

    private void SyncCreateImport()
    {
        for (var i = Plan.PhaseDurations.Count; i < _tree.Phases.Count; ++i)
            Plan.PhaseDurations.Add(_tree.Phases[i].Duration);
        _tree.ApplyTimings(Plan.PhaseDurations);

        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            // snapshot first: RemoveElement fires NotifyModified, which rewrites the lane from
            // the shrinking element list and would otherwise clear the freshly imported entries
            var entries = new List<Plan.Entry>(Plan.Movement[i]);
            var col = _colsMovement[i];
            while (col.Elements.Count > 0)
                col.RemoveElement(0);
            Plan.Movement[i].Clear();
            Plan.Movement[i].AddRange(entries);
            foreach (var e in entries)
            {
                var state = _tree.Nodes.GetValueOrDefault(e.StateID);
                if (state != null)
                    col.AddElement(state, e.TimeSinceActivation, e.WindowLength, e.Disabled, e.Value);
            }
        }
    }

    private void OnModified(int lane)
    {
        Modified = true;
        var entries = Plan.Movement[lane];
        entries.Clear();
        foreach (var e in _colsMovement[lane].Elements)
            entries.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }
}
