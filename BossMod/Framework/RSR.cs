using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
namespace BossMod;

public sealed class RotationSolverRebornModule : IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICallGateSubscriber<SpecialCommandType, object> _triggerSpecialState;
    private readonly ICallGateSubscriber<StateCommandType, object> _changeOperatingMode;
    private readonly ICallGateSubscriber<SpecialCommandType, float, object> _triggerSpecialStateWithDuration;
    private readonly ICallGateSubscriber<byte> _getDesiredPositional;
    private readonly ICallGateSubscriber<byte, object?> _desiredPositionalChanged;
    private const string rsr = "Rotation Solver Reborn";

    // current value of RSR's desired positional, kept up to date via the DesiredPositionalChanged event
    public Positional DesiredPositional { get; private set; } = Positional.Any;

    public event Action<Positional>? DesiredPositionalChanged;

    public RotationSolverRebornModule(IDalamudPluginInterface pluginInterface)
    {
        _pluginInterface = pluginInterface;
        _triggerSpecialState = pluginInterface.GetIpcSubscriber<SpecialCommandType, object>("RotationSolverReborn.TriggerSpecialState");
        _changeOperatingMode = pluginInterface.GetIpcSubscriber<StateCommandType, object>("RotationSolverReborn.ChangeOperatingMode");
        _triggerSpecialStateWithDuration = pluginInterface.GetIpcSubscriber<SpecialCommandType, float, object>("RotationSolverReborn.TriggerSpecialStateWithDuration");
        _getDesiredPositional = pluginInterface.GetIpcSubscriber<byte>("RotationSolverReborn.GetDesiredPositional");
        _desiredPositionalChanged = pluginInterface.GetIpcSubscriber<byte, object?>("RotationSolverReborn.ActionUpdater.DesiredPositionalChanged");
        try
        {
            _desiredPositionalChanged.Subscribe(OnDesiredPositionalChanged);
        }
        catch
        {
            // RSR not installed/loaded yet - ignore, we'll still be able to poll GetDesiredPositional() later
        }
        DesiredPositional = GetDesiredPositional();
    }

    public void Dispose()
    {
        try
        {
            _desiredPositionalChanged.Unsubscribe(OnDesiredPositionalChanged);
        }
        catch
        {
            // ignore
        }
    }

    public bool IsInstalled
    {
        get
        {
            var installedPlugins = _pluginInterface.InstalledPlugins;
            foreach (var x in installedPlugins)
            {
                if (x.IsLoaded && x.Name.Equals(rsr, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public void PauseRSR() => _triggerSpecialState.InvokeAction(SpecialCommandType.NoCasting);

    public void UnPauseRSR() => _triggerSpecialState.InvokeAction(SpecialCommandType.EndSpecial);

    // switch RSR's operating mode (Off/Auto/Manual/...); returns false if the IPC call did not go through
    public bool ChangeOperatingMode(StateCommandType mode)
    {
        if (!IsInstalled)
        {
            Service.Log($"[RSR] ChangeOperatingMode({mode}) skipped: RSR is not installed");
            return false;
        }
        try
        {
            _changeOperatingMode.InvokeAction(mode);
            return true;
        }
        catch (Exception e)
        {
            Service.Log($"[RSR] ChangeOperatingMode({mode}) failed: {e}");
            return false;
        }
    }

    public bool TurnOff() => ChangeOperatingMode(StateCommandType.Off);

    public void TriggerSpecialStateWithDuration(SpecialCommandType specialCommand, float duration) => _triggerSpecialStateWithDuration.InvokeAction(specialCommand, duration);

    // polls RSR's current desired positional (0=None, 1=Rear, 2=Flank, 3=Front); returns Any if RSR is not installed/loaded
    public Positional GetDesiredPositional()
    {
        try
        {
            return MapPositional(_getDesiredPositional.InvokeFunc());
        }
        catch
        {
            return Positional.Any;
        }
    }

    private void OnDesiredPositionalChanged(byte value)
    {
        DesiredPositional = MapPositional(value);
        DesiredPositionalChanged?.Invoke(DesiredPositional);
    }

    //I cant be fucked to rework this on RSRs side, so we just map the values here
    private static Positional MapPositional(byte value) => value switch
    {
        1 => Positional.Rear,
        2 => Positional.Flank,
        3 => Positional.Front,
        _ => Positional.Any,
    };

    // mirrors RotationSolver.Basic.Data.StateCommandType
    public enum StateCommandType : byte
    {
        Off,
        Auto,
        TargetOnly,
        Manual,
        AutoDuty,
        Henched,
        PvP,
    }

    public enum SpecialCommandType : byte
    {
        EndSpecial,
        HealArea,
        HealSingle,
        DefenseArea,
        DefenseSingle,
        DispelStancePositional,
        RaiseShirk,
        MoveForward,
        MoveBack,
        AntiKnockback,
        Burst,
        Speed,
        LimitBreak,
        NoCasting,
    }
}
