using BossMod.AI;
using BossMod.Autorotation;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Utility.Raii;

namespace BossMod;

internal sealed class DTRProvider : IDisposable
{
    private readonly RotationModuleManager _mgr;
    private readonly AIManager _ai;
    private readonly IDtrBarEntry _autorotationEntry = Service.DtrBar.Get("bmr-autorotation");
    private readonly IDtrBarEntry _aiEntry = Service.DtrBar.Get("bmr-ai");
    private static readonly AIConfig _aiConfig = Service.Config.Get<AIConfig>();
    private bool _wantOpenPopup;
    private bool? _autorotationShown;
    private AutorotationConfig.DtrStatus _autorotationMode;
    private BitmapFontIcon _autorotationIcon;
    private string? _autorotationName;
    private bool? _aiShown;
    private bool? _aiActive;

    public DTRProvider(RotationModuleManager manager, AIManager ai)
    {
        _mgr = manager;
        _ai = ai;

        _autorotationEntry.OnClick = _ => _wantOpenPopup = true;
        _aiEntry.Tooltip = "Left Click => Toggle Enabled";

        _aiEntry.OnClick = _ =>
        {
            if (_ai.Beh == null)
            {
                _ai.SwitchToFollow(_aiConfig.FollowSlot);
            }
            else
            {
                _ai.SwitchToIdle();
            }
        };
    }

    public void Dispose()
    {
        _autorotationEntry.Remove();
        _aiEntry.Remove();
    }

    public void Update()
    {
        var mode = RotationModuleManager.Config.ShowDTR;
        var show = mode != AutorotationConfig.DtrStatus.None;
        if (_autorotationShown != show)
        {
            _autorotationEntry.Shown = show;
            _autorotationShown = show;
        }
        if (show)
        {
            var (icon, name) = _mgr.Preset == null ? (BitmapFontIcon.SwordSheathed, "Idle") : _mgr.Preset == RotationModuleManager.ForceDisable ? (BitmapFontIcon.SwordSheathed, "Disabled") : (BitmapFontIcon.SwordUnsheathed, _mgr.Preset.Name);
            if (_autorotationMode != mode || _autorotationIcon != icon || _autorotationName != name)
            {
                Payload prefix = mode == AutorotationConfig.DtrStatus.TextOnly ? new TextPayload("bmr: ") : new IconPayload(icon);
                _autorotationEntry.Text = new SeString(prefix, new TextPayload(name));
                _autorotationMode = mode;
                _autorotationIcon = icon;
                _autorotationName = name;
            }
        }

        var show2 = _aiConfig.ShowDTR;
        if (_aiShown != show2)
        {
            _aiEntry.Shown = show2;
            _aiShown = show2;
        }
        var beh = _ai.Beh;
        var aiActive = beh != null;
        if (show2 && _aiActive != aiActive)
        {
            _aiEntry.Text = aiActive ? "AI: On" : "AI: Off";
            _aiActive = aiActive;
        }

        if (_wantOpenPopup && _mgr.Player != null)
        {
            ImGui.OpenPopup("bmr_dtr_menu");
            _wantOpenPopup = false;
        }

        using var popup = ImRaii.Popup("bmr_dtr_menu");
        if (popup)
        {
            if (UIRotationWindow.DrawRotationSelector(_mgr))
            {
                ImGui.CloseCurrentPopup();
            }
        }
    }
}
