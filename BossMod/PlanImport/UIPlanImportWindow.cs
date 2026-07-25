using BossMod.Autorotation;
using BossMod.Coordination;
using BossMod.LogPlanner;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BossMod.PlanImport;

// Paste target for pullplanner output: `/bmr mitplan` or `/bmr moveplan` with no path opens this
// window, the plan json goes into the box (pasted by hand or pulled from the clipboard), and Import
// runs the same MitPlanCommand/MovePlanCommand path the `<path>` form uses. Exists because
// pullplanner runs on a workstation while the game often runs on another machine, where the plan
// file is not reachable by path.
public sealed class UIPlanImportWindow : UIWindow
{
    // ImGui's text editor walks the whole buffer every frame and real mitplans run 100-200 KB,
    // which stutters the game visibly. Past this size the editor becomes a read-only summary; the
    // payload still imports.
    private const int LargeTextThreshold = 64 * 1024;
    // Dalamud's ref-string InputTextMultiline overload rents a buffer of this size on every draw;
    // the editor is never drawn above LargeTextThreshold, so the cap only needs to cover that.
    private const int MaxTextLength = LargeTextThreshold + 1;
    private const int MaxLogLines = 200;

    private static readonly Vector4 ColorRed = new(1f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 ColorGreen = new(0.4f, 1f, 0.4f, 1f);
    private static readonly Vector4 ColorGray = new(0.7f, 0.7f, 0.7f, 1f);

    private readonly PlanDatabase _planDB;
    private readonly WorldState _ws;
    private readonly IMultiboxCdPlanSyncWriter? _pushWriter;
    // resolved per import, never captured: CoordinationManager.Database is a static assigned during
    // initialization, so a window opened before that would hold a null forever
    private readonly Func<CoordinationPlanDatabase?> _coordDB;

    private string _text = "";
    private PlanImportProbe _probe;
    private bool _imported;
    private readonly List<string> _log = [];

    public UIPlanImportWindow(PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Func<CoordinationPlanDatabase?> coordDB)
        : base("Plan import", true, new(700f, 500f))
    {
        _planDB = planDB;
        _ws = ws;
        _pushWriter = pushWriter;
        _coordDB = coordDB;
        _probe = PlanImportDetector.Probe("");
    }

    public override void Draw()
    {
        DrawToolbar();
        DrawEditor();
        DrawDetection();
        DrawImportButton();
        DrawLog();
    }

    private void DrawToolbar()
    {
        if (ImGui.Button("Paste from clipboard"))
        {
            var clip = ImGui.GetClipboardText() ?? "";
            if (clip.Length == 0)
                AddLog("[BMR] plan import: clipboard is empty");
            else
                SetText(clip);
        }
        ImGui.SameLine();
        if (ImGui.Button("Clear"))
            SetText("");
        ImGui.SameLine();
        ImGui.TextColored(ColorGray, $"{_text.Length / 1024} KB");
    }

    private void DrawEditor()
    {
        if (_text.Length > LargeTextThreshold)
        {
            ImGui.TextColored(ColorGray,
                "too large to edit in-game - press Clear to replace it");
            return;
        }

        var edited = _text;
        var size = new Vector2(-1f, ImGui.GetTextLineHeight() * 12f);
        if (ImGui.InputTextMultiline("##json", ref edited, MaxTextLength, size))
            SetText(edited);
    }

    private void DrawDetection()
    {
        if (_text.Length == 0)
            ImGui.TextColored(ColorGray, "paste a pullplanner mitplan or moveplan json");
        else if (_probe.Error != null)
            ImGui.TextColored(ColorRed, _probe.Error);
        else
            ImGui.TextColored(ColorGreen, $"detected: {_probe.Summary}");
        ImGui.TextColored(ColorGray, "or /bmr mitplan <path> to import a file on this machine");
    }

    private void DrawImportButton()
    {
        using (ImRaii.Disabled(_probe.Kind == PlanImportKind.None || _imported))
        {
            if (ImGui.Button("Import"))
                Import();
        }
        if (_imported)
            ImGui.TextColored(ColorGray, "imported - paste again to re-import");
    }

    private void DrawLog()
    {
        if (_log.Count == 0)
            return;

        using var child = ImRaii.Child("ImportLog", new Vector2(0f, 0f), true);
        if (!child)
            return;
        for (var i = 0; i < _log.Count; ++i)
            ImGui.TextUnformatted(_log[i]);
    }

    // probing is done here rather than in Draw so a 200 KB payload is parsed once per change
    // instead of once per frame
    private void SetText(string text)
    {
        _text = text;
        _probe = PlanImportDetector.Probe(text);
        _imported = false;
    }

    private void Import()
    {
        try
        {
            switch (_probe.Kind)
            {
                case PlanImportKind.MitPlan:
                    var mit = MitPlanFile.Parse(_text, "pasted text", out var mitError);
                    if (mit == null)
                        AddLog($"[BMR] mitplan: {mitError}");
                    else
                    {
                        MitPlanCommand.Execute(mit, _planDB, _ws, _pushWriter, AddLog);
                        _imported = true;
                    }
                    break;
                case PlanImportKind.MovePlan:
                    var move = MovePlanFile.Parse(_text, "pasted text", out var moveError);
                    if (move == null)
                        AddLog($"[BMR] moveplan: {moveError}");
                    else
                    {
                        MovePlanCommand.Execute(move, _coordDB(), AddLog);
                        _imported = true;
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            AddLog($"[BMR] plan import: {ex.Message}");
        }
    }

    // mirrors what the `<path>` command form does (chat output) while also keeping the lines in the
    // window, where the user is looking
    private void AddLog(string line)
    {
        _log.Add(line);
        if (_log.Count > MaxLogLines)
            _log.RemoveRange(0, _log.Count - MaxLogLines);
        Service.ChatGui.Print(line);
    }
}
