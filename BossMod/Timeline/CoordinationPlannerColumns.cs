using BossMod.Autorotation;
using BossMod.Coordination;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Text.Json;

namespace BossMod;

// column group for one coordination plan: 8 role movement lanes; works on a private copy
// and reports modifications to the owning window, mirroring CooldownPlannerColumns
public sealed class CoordinationPlannerColumns : Timeline.ColumnGroup
{
    public bool Modified;
    public int ModCount { get; private set; } // bumped on every edit so the editor can detect in-place mutations
    public CoordinationPlan Plan; // private copy of the database plan
    private readonly StateMachineTree _tree;
    private readonly List<int> _phaseBranches;
    private readonly ColumnPlannerTrackCoordination[] _colsMovement = new ColumnPlannerTrackCoordination[CoordinationPlan.NumRoles];
    private readonly ColumnPlannerTrackCoordination[] _colsConstraint = new ColumnPlannerTrackCoordination[CoordinationPlan.NumRoles];
    private readonly ColumnPlannerTrackCoordination _colUtility;
    private readonly ColumnPlannerTrackCoordination _colBoss;
    private readonly ColumnPlannerTrackRoleRemap _colRemap;
    private readonly float _trackWidth = 50f * ImGuiHelpers.GlobalScale;

    public CoordinationPlannerColumns(CoordinationPlan plan, Timeline timeline, StateMachineTree tree, List<int> phaseBranches) : base(timeline)
    {
        Plan = plan;
        _tree = tree;
        _phaseBranches = phaseBranches;
        var moduleInfo = BossModuleRegistry.FindByType(plan.Encounter);
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            var lane = i;
            var mcol = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, role.ToString(), CoordinationLane.Movement, moduleInfo));
            mcol.Width = _trackWidth;
            mcol.NotifyModified = () => OnModified(CoordinationLane.Movement, lane);
            mcol.StampRoles = (elem, mask) => Stamp(CoordinationLane.Movement, lane, elem, mask);
            _colsMovement[i] = mcol;
        }
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            var lane = i;
            var ccol = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, $"{role}*", CoordinationLane.Constraint, moduleInfo));
            ccol.Width = 0; // constraint columns hidden until used (spec par.6)
            ccol.NotifyModified = () => OnModified(CoordinationLane.Constraint, lane);
            ccol.StampRoles = (elem, mask) => Stamp(CoordinationLane.Constraint, lane, elem, mask);
            _colsConstraint[i] = ccol;
        }
        _colUtility = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, "Invuln", CoordinationLane.Utility, moduleInfo));
        _colUtility.Width = _trackWidth;
        _colUtility.NotifyModified = OnUtilityModified;
        _colBoss = Add(new ColumnPlannerTrackCoordination(timeline, tree, phaseBranches, "Boss", CoordinationLane.Boss, moduleInfo));
        _colBoss.Width = _trackWidth;
        _colBoss.NotifyModified = OnBossModified;
        // no StampRoles on the utility/boss/remap lanes: they are shared, copying to role lanes makes no sense
        _colRemap = Add(new ColumnPlannerTrackRoleRemap(timeline, tree, phaseBranches, "Remap"));
        _colRemap.Width = _trackWidth;
        _colRemap.NotifyModified = OnRemapModified;
        SyncCreateImport();
    }

    public void DrawCommonControls()
    {
        if (ImGui.Button("Column visibility"))
            ImGui.OpenPopup("columns");
        ImGui.SameLine();
        if (ImGui.Button("Export to clipboard"))
            ExportToClipboard();
        ImGui.SameLine();
        if (ImGui.Button("Import from clipboard"))
            ImportFromClipboard();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        if (ImGui.InputText("Name", ref Plan.Name, 255))
        {
            Modified = true;
            ++ModCount;
        }

        using (var popup = ImRaii.Popup("columns"))
        {
            if (popup)
            {
                for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
                {
                    var role = (PartyRolesConfig.Assignment)i;
                    var mv = _colsMovement[i].Width > 0;
                    if (ImGui.Checkbox($"{role} move", ref mv))
                        _colsMovement[i].Width = mv ? _trackWidth : 0;
                    ImGui.SameLine();
                    var cv = _colsConstraint[i].Width > 0;
                    if (ImGui.Checkbox($"{role} zone", ref cv))
                        _colsConstraint[i].Width = cv ? _trackWidth : 0;
                }
                var uv = _colUtility.Width > 0;
                if (ImGui.Checkbox("Invuln (party)", ref uv))
                    _colUtility.Width = uv ? _trackWidth : 0;
                ImGui.SameLine();
                var bv = _colBoss.Width > 0;
                if (ImGui.Checkbox("Boss", ref bv))
                    _colBoss.Width = bv ? _trackWidth : 0;
                ImGui.SameLine();
                var rv2 = _colRemap.Width > 0;
                if (ImGui.Checkbox("Role remap", ref rv2))
                    _colRemap.Width = rv2 ? _trackWidth : 0;
            }
        }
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
            foreach (var col in _colsConstraint)
                col.UpdateAllElements();
            _colUtility.UpdateAllElements();
            _colBoss.UpdateAllElements();
            _colRemap.UpdateAllElements();
            Modified = true;
            ++ModCount;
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
            ++ModCount;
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
            SyncLane(Plan.Movement[i], _colsMovement[i]);
            SyncLane(Plan.Constraint[i], _colsConstraint[i]);
            if (Plan.Constraint[i].Count > 0 && _colsConstraint[i].Width == 0)
                _colsConstraint[i].Width = _trackWidth; // reveal constraint columns that have entries
        }
        SyncLane(Plan.Utility, _colUtility);
        SyncLane(Plan.BossLane, _colBoss);
        SyncLane(Plan.RoleRemap, _colRemap);
    }

    private void SyncLane(List<Plan.Entry> laneEntries, ColumnPlannerTrack col)
    {
        // snapshot first: RemoveElement fires NotifyModified, which rewrites the lane from
        // the shrinking element list and would otherwise clear the freshly imported entries
        var entries = new List<Plan.Entry>(laneEntries);
        while (col.Elements.Count > 0)
            col.RemoveElement(0);
        laneEntries.Clear();
        laneEntries.AddRange(entries);
        foreach (var e in entries)
        {
            var state = _tree.Nodes.GetValueOrDefault(e.StateID);
            if (state != null)
                col.AddElement(state, e.TimeSinceActivation, e.WindowLength, e.Disabled, e.Value, default, 0);
        }
    }

    private void Stamp(CoordinationLane kind, int sourceRole, ColumnPlannerTrack.Element elem, BitMask targetRoles)
    {
        if (elem.Value is not CoordinationValue v)
            return;

        var cols = kind == CoordinationLane.Movement ? _colsMovement : _colsConstraint;
        for (var role = 0; role < CoordinationPlan.NumRoles; ++role)
        {
            if (role == sourceRole || !targetRoles[role])
                continue;
            var copy = v with { }; // record shallow clone: all fields are value types or strings - independent copy
            cols[role].AddElement(elem.Window.AttachNode, elem.Window.Delay, elem.WindowLength, elem.Disabled, copy, default, 0);
            if (cols[role].Width == 0)
                cols[role].Width = _trackWidth; // reveal the column the stamp landed in
            OnModified(kind, role);
        }
        Modified = true;
        ++ModCount;
    }

    private void OnModified(CoordinationLane kind, int lane)
    {
        Modified = true;
        ++ModCount;
        var entries = kind == CoordinationLane.Movement ? Plan.Movement[lane] : Plan.Constraint[lane];
        var col = kind == CoordinationLane.Movement ? _colsMovement[lane] : _colsConstraint[lane];
        entries.Clear();
        foreach (var e in col.Elements)
            entries.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }

    private void OnBossModified()
    {
        Modified = true;
        ++ModCount;
        Plan.BossLane.Clear();
        foreach (var e in _colBoss.Elements)
            Plan.BossLane.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }

    private void OnUtilityModified()
    {
        Modified = true;
        ++ModCount;
        Plan.Utility.Clear();
        foreach (var e in _colUtility.Elements)
            Plan.Utility.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }

    private void OnRemapModified()
    {
        Modified = true;
        ++ModCount;
        Plan.RoleRemap.Clear();
        foreach (var e in _colRemap.Elements)
            Plan.RoleRemap.Add(new(e.Value) { StateID = e.Window.AttachNode.State.ID, TimeSinceActivation = e.Window.Delay, WindowLength = e.WindowLength, Disabled = e.Disabled });
    }
}
