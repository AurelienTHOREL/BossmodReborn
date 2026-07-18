using Dalamud.Bindings.ImGui;

namespace BossMod.Coordination;

public sealed class UICoordinationPlanEditorWindow : UIWindow
{
    private readonly CoordinationPlanDatabase _db;
    private CoordinationPlan _original;
    private readonly Timeline _timeline = new();
    private readonly ColumnStateMachineBranch _colStates;
    private readonly CoordinationPlannerColumns _planner;
    private int _selectedPhase;
    private readonly WorldState? _ws;
    private readonly BossModule? _liveModule;
    private bool _previewEnabled;
    private bool _ownsPreview;
    private int _pushedModCount = -1;

    public UICoordinationPlanEditorWindow(CoordinationPlanDatabase db, CoordinationPlan plan, StateMachine sm, WorldState? ws = null, BossModule? liveModule = null)
        : base($"Coordination planner: {plan.Guid}", true, new(1200, 900))
    {
        _db = db;
        _original = plan;
        _ws = ws;
        _liveModule = liveModule;

        var tree = new StateMachineTree(sm);
        var phaseBranches = Enumerable.Repeat(0, tree.Phases.Count).ToList();
        _colStates = _timeline.Columns.Add(new ColumnStateMachineBranch(_timeline, tree, phaseBranches));
        _planner = _timeline.Columns.Add(new CoordinationPlannerColumns(plan.MakeClone(), _timeline, tree, phaseBranches));

        _timeline.MinTime = -30;
        _timeline.MaxTime = tree.TotalMaxTime;
        _timeline.CurrentTime = 0; // seed so the click-to-seek marker on the time axis is active
    }

    public override void PreOpenCheck() => RespectCloseHotkey = !_planner.Modified;

    public override void Draw()
    {
        if (UIMisc.Button("Save", !_planner.Modified, "No changes"))
            Save();
        ImGui.SameLine();
        if (UIMisc.Button("Delete", !ImGui.GetIO().KeyShift, "Hold shift to delete"))
            Delete();
        ImGui.SameLine();
        _planner.DrawCommonControls();

        _selectedPhase = _planner.DrawPhaseControls(_selectedPhase);

        foreach (var warning in CoordinationValidator.Validate(_planner.Plan, _ws))
            ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), warning);

        ImGui.Checkbox("Preview at timeline cursor (drag the marker on the time axis)", ref _previewEnabled);
        if (_previewEnabled && _liveModule != null)
        {
            if (CoordinationOverlay.PreviewPlan == null || _pushedModCount != _planner.ModCount)
            {
                CoordinationOverlay.PreviewPlan = _planner.Plan.MakeClone();
                _pushedModCount = _planner.ModCount;
            }
            CoordinationOverlay.PreviewTime = _timeline.CurrentTime;
            _ownsPreview = true;
        }
        else if (_ownsPreview)
        {
            ClearPreview();
        }

        _timeline.MaxTime = _colStates.Tree.TotalMaxTime;
        _timeline.Draw();
    }

    private void ClearPreview()
    {
        CoordinationOverlay.PreviewTime = null;
        CoordinationOverlay.PreviewPlan = null;
        _ownsPreview = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (_ownsPreview)
            ClearPreview();
        base.Dispose(disposing);
    }

    private void Save()
    {
        var newPlan = _planner.Plan.MakeClone();
        _db.ModifyPlan(_original, newPlan);
        _original = newPlan;
        _planner.Modified = false;
    }

    private void Delete()
    {
        _db.ModifyPlan(_original, null);
        IsOpen = false;
    }
}
