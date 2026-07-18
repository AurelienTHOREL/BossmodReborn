using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod.FightTimeline;

// timeline window for a boss module: draws the state machine (mechanics with expected timings) next to recorded
// enemy casts (start/end), debuffs applied to party members and damage taken with amounts; damage tooltips include
// the base value estimated across recorded pulls together with the +-5% roll range the game uses
public sealed class FightTimelineWindow : UIWindow
{
    private readonly FightTimelineRecorder _recorder;
    private readonly Type _moduleType;
    private readonly BossModuleRegistry.Info? _info;
    private readonly Timeline _timeline = new();
    private readonly StateMachineTree _tree;
    private readonly List<int> _phaseBranches;
    private readonly Timeline.ColumnGroup _castsGroup;
    private readonly Timeline.ColumnGroup _debuffsGroup;
    private readonly ColumnGenericHistory _colDamage;
    private readonly Dictionary<ActionID, DamageEstimate> _damageEstimates = [];

    private int _selectedPull = -1; // -1 = latest pull, auto-follows new pulls
    private int _builtVersion = -1;
    private int _builtPull = -2;
    private bool _showCasts = true;
    private bool _showDebuffs = true;
    private bool _showDamage = true;
    private bool _recordingArmed; // true once this instance has armed recording, so disposal disarms exactly once

    public FightTimelineWindow(FightTimelineRecorder recorder, Type moduleType) : base($"Fight timeline: {moduleType.Name}", true, new(1000f, 900f))
    {
        _recorder = recorder;
        _moduleType = moduleType;
        _info = BossModuleRegistry.FindByType(moduleType);
        var sm = BossModuleRegistry.CreateModuleForConfigPlanning(moduleType)?.StateMachine ?? new([]);
        _tree = new(sm);
        _phaseBranches = Enumerable.Repeat(0, _tree.Phases.Count).ToList();

        _timeline.Columns.Add(new ColumnStateMachineBranch(_timeline, _tree, _phaseBranches));
        _timeline.Columns.Add(new ColumnSeparator(_timeline));
        _castsGroup = _timeline.Columns.Add(new Timeline.ColumnGroup(_timeline));
        _castsGroup.Name = "Casts";
        _debuffsGroup = _timeline.Columns.Add(new Timeline.ColumnGroup(_timeline));
        _debuffsGroup.Name = "Debuffs";
        _colDamage = _timeline.Columns.Add(new ColumnGenericHistory(_timeline, _tree, _phaseBranches, "Dmg"));

        _timeline.MinTime = -10;
        _timeline.MaxTime = _tree.TotalMaxTime;

        // a detached window whose name already exists is left unregistered with IsOpen == false; only arm recording for
        // the instance that is actually registered and shown
        if (IsOpen)
        {
            _recordingArmed = true;
            _recorder.OnWindowOpened();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (_recordingArmed)
        {
            _recordingArmed = false;
            _recorder.OnWindowClosed();
        }
        base.Dispose(disposing);
    }

    public override void Draw()
    {
        var recordings = _recorder.RecordingsFor(_moduleType);
        DrawControls(recordings);

        if (_builtVersion != _recorder.Version || _builtPull != _selectedPull)
        {
            _builtVersion = _recorder.Version;
            _builtPull = _selectedPull;
            RebuildColumns(recordings);
        }

        DrawDamageSummary();

        _timeline.CurrentTime = null;
        var live = _recorder.CurrentModule;
        if (live?.GetType() == _moduleType && live.StateMachine.ActiveState is StateMachine.State activeState && _tree.Nodes.TryGetValue(activeState.ID, out var activeNode))
        {
            var timeLeft = MathF.Max(0f, activeState.Duration - live.StateMachine.TimeSinceTransitionClamped);
            _timeline.CurrentTime = _tree.Phases[activeNode.PhaseID].StartTime + activeNode.Time - timeLeft;
        }

        _timeline.Draw();
    }

    private void DrawControls(List<FightTimelineRecording> recordings)
    {
        ImGui.SetNextItemWidth(250);
        var preview = _selectedPull >= 0 && _selectedPull < recordings.Count ? PullLabel(recordings, _selectedPull) : "Latest pull (auto)";
        if (ImGui.BeginCombo("Pull", preview))
        {
            if (ImGui.Selectable("Latest pull (auto)", _selectedPull < 0))
            {
                _selectedPull = -1;
            }

            for (var i = 0; i < recordings.Count; ++i)
            {
                if (ImGui.Selectable(PullLabel(recordings, i), _selectedPull == i))
                {
                    _selectedPull = i;
                }
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.Checkbox("Casts", ref _showCasts))
        {
            _builtVersion = -1;
        }

        ImGui.SameLine();
        if (ImGui.Checkbox("Debuffs", ref _showDebuffs))
        {
            _builtVersion = -1;
        }

        ImGui.SameLine();
        if (ImGui.Checkbox("Damage", ref _showDamage))
        {
            _builtVersion = -1;
        }

        for (var i = 0; i < _tree.Phases.Count; ++i)
        {
            var numBranches = _tree.Phases[i].StartingNode.NumBranches;
            if (numBranches > 1)
            {
                ImGui.SetNextItemWidth(150);
                var branch = _phaseBranches[i];
                if (ImGui.SliderInt($"Phase '{_tree.Phases[i].Name}' branch", ref branch, 0, numBranches - 1))
                {
                    _phaseBranches[i] = branch;
                }
            }
        }

        if (recordings.Count == 0)
        {
            ImGui.TextUnformatted("No pulls recorded yet - casts, debuffs and damage are recorded automatically while the encounter is active.");
        }
    }

    private string PullLabel(List<FightTimelineRecording> recordings, int i)
    {
        var r = recordings[i];
        var live = r == _recorder.Current;
        return live ? $"Pull {i + 1}: {r.Started:HH:mm:ss} (in progress)" : $"Pull {i + 1}: {r.Started:HH:mm:ss} ({r.Duration:f0}s)";
    }

    private void RebuildColumns(List<FightTimelineRecording> recordings)
    {
        _castsGroup.Columns.Clear();
        _debuffsGroup.Columns.Clear();
        _colDamage.Entries.Clear();
        _colDamage.Width = 0;
        RebuildDamageEstimates(recordings);

        var pull = _selectedPull >= 0 && _selectedPull < recordings.Count ? recordings[_selectedPull] : recordings.Count > 0 ? recordings[^1] : null;
        if (pull == null)
        {
            return;
        }

        if (_showCasts)
        {
            RebuildCasts(pull);
        }

        if (_showDebuffs)
        {
            RebuildDebuffs(pull);
        }

        if (_showDamage)
        {
            RebuildDamage(pull, recordings.Count);
        }
    }

    private void RebuildCasts(FightTimelineRecording pull)
    {
        Dictionary<uint, ColumnGenericHistory> lanes = []; // one lane per source OID, so simultaneous casts by boss and helpers don't overlap
        var count = pull.Casts.Count;
        for (var i = 0; i < count; ++i)
        {
            var c = pull.Casts[i];
            if (!_tree.Nodes.TryGetValue(c.Anchor.StateID, out var node))
            {
                continue;
            }

            if (!lanes.TryGetValue(c.SourceOID, out var lane))
            {
                lanes[c.SourceOID] = lane = _castsGroup.Add(new ColumnGenericHistory(_timeline, _tree, _phaseBranches));
            }

            var inProgress = c.ActualDuration < 0;
            var duration = inProgress ? c.ExpectedDuration : c.ActualDuration;
            var name = $"{c.Action} ({_info?.ActionIDType?.GetEnumName(c.Action.ID)}) cast by {c.SourceName}";
            var entry = new ColumnGenericHistory.Entry(ColumnGenericHistory.Entry.Type.Range, node, c.Anchor.Delay, duration, name, new(inProgress ? Colors.TextColor8 : Colors.TextColor7));
            entry.TooltipExtra = (res, _) =>
            {
                res.Add($"- expected cast time: {c.ExpectedDuration:f2}s");
                res.Add(c.ActualDuration >= 0 ? $"- actual cast time: {c.ActualDuration:f2}s" : "- cast in progress or interrupted");
            };
            lane.Entries.Add(entry);
        }

        if (lanes.Count > 0)
        {
            _castsGroup.Add(new ColumnSeparator(_timeline));
        }
    }

    private void RebuildDebuffs(FightTimelineRecording pull)
    {
        Dictionary<uint, ColumnGenericHistory> lanes = []; // one lane per status id
        var count = pull.Statuses.Count;
        for (var i = 0; i < count; ++i)
        {
            var s = pull.Statuses[i];
            if (!_tree.Nodes.TryGetValue(s.Anchor.StateID, out var node))
            {
                continue;
            }

            if (!lanes.TryGetValue(s.StatusID, out var lane))
            {
                lanes[s.StatusID] = lane = _debuffsGroup.Add(new ColumnGenericHistory(_timeline, _tree, _phaseBranches));
            }

            var name = $"{Utils.StatusString(s.StatusID)} ({_info?.StatusIDType?.GetEnumName(s.StatusID)}) on {s.TargetName}";
            var entry = new ColumnGenericHistory.Entry(ColumnGenericHistory.Entry.Type.Range, node, s.Anchor.Delay, s.Duration, name, new(0x80808080));
            entry.TooltipExtra = (res, _) =>
            {
                res.Add($"- source: {(s.SourceName.Length > 0 ? s.SourceName : "<unknown>")}");
                res.Add($"- duration: {s.Duration:f1}s, extra: {s.Extra:X}");
            };
            lane.Entries.Add(entry);
        }

        if (lanes.Count > 0)
        {
            _debuffsGroup.Add(new ColumnSeparator(_timeline));
        }
    }

    private void RebuildDamage(FightTimelineRecording pull, int numRecordings)
    {
        _colDamage.Width = ColumnGenericHistory.DefaultWidth;
        var count = pull.Damage.Count;
        for (var i = 0; i < count; ++i)
        {
            var d = pull.Damage[i];
            if (!_tree.Nodes.TryGetValue(d.Anchor.StateID, out var node))
            {
                continue;
            }

            var special = d.Crit || d.DirectHit;
            var name = $"{d.Amount} dmg to {d.TargetName}: {d.Action} ({_info?.ActionIDType?.GetEnumName(d.Action.ID)}) from {d.SourceName}";
            var entry = new ColumnGenericHistory.Entry(ColumnGenericHistory.Entry.Type.Dot, node, d.Anchor.Delay, 0, name, new(special ? Colors.TextColor6 : Colors.TextColor1));
            entry.TooltipExtra = (res, _) =>
            {
                if (special)
                {
                    res.Add($"- {(d.Crit ? "critical hit" : "")}{(d.Crit && d.DirectHit ? ", " : "")}{(d.DirectHit ? "direct hit" : "")} (excluded from base value estimation)");
                }

                if (_damageEstimates.TryGetValue(d.Action, out var est) && est.PlainSamples > 0)
                {
                    res.Add($"- estimated base value: ~{est.EstimatedBase} (game rolls {est.ExpectedMin}-{est.ExpectedMax}, +-5%)");
                    res.Add($"- based on {est.PlainSamples} plain hit(s) across {numRecordings} recorded pull(s), observed {est.MinObserved}-{est.MaxObserved}");
                }
            };
            _colDamage.Entries.Add(entry);
        }
    }

    private void RebuildDamageEstimates(List<FightTimelineRecording> recordings)
    {
        _damageEstimates.Clear();
        var countR = recordings.Count;
        for (var i = 0; i < countR; ++i)
        {
            var damage = recordings[i].Damage;
            var countD = damage.Count;
            for (var j = 0; j < countD; ++j)
            {
                var action = damage[j].Action;
                if (!_damageEstimates.ContainsKey(action) && FightTimelineRecorder.EstimateDamage(recordings, action) is DamageEstimate est)
                {
                    _damageEstimates[action] = est;
                }
            }
        }
    }

    private void DrawDamageSummary()
    {
        if (_damageEstimates.Count == 0 || !ImGui.CollapsingHeader("Damage summary (base value +-5% roll)"))
        {
            return;
        }

        using var table = ImRaii.Table("damage_summary", 5, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.Borders);
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Action");
        ImGui.TableSetupColumn("Base (est.)");
        ImGui.TableSetupColumn("Roll range");
        ImGui.TableSetupColumn("Observed");
        ImGui.TableSetupColumn("Samples");
        ImGui.TableHeadersRow();
        foreach (var (action, est) in _damageEstimates)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{action} ({_info?.ActionIDType?.GetEnumName(action.ID)})");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(est.PlainSamples > 0 ? $"~{est.EstimatedBase}" : "n/a (only crits seen)");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(est.PlainSamples > 0 ? $"{est.ExpectedMin}-{est.ExpectedMax}" : "");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(est.PlainSamples > 0 ? $"{est.MinObserved}-{est.MaxObserved}" : "");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{est.PlainSamples} plain, {est.SpecialSamples} crit/dh");
        }
    }
}
