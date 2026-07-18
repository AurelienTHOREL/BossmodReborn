using Dalamud.Bindings.ImGui;

namespace BossMod;

// a lot of boss fights can be modeled as state machines
// by far the most common state has a single transition to a neighbouring state, and by far the most common transition is spell cast/finish by boss
// some bosses have multiple "phases"; when phase condition is triggered, initial state of the next phase is activated
// typical phase condition is boss reaching specific hp %
[SkipLocalsInit]
public sealed class StateMachine(List<StateMachine.Phase> phases)
{
    [Flags]
    public enum StateHint
    {
        None = 0,
        GroupWithNext = 1 << 0, // this state is a logical 'substate' - it should be grouped together with next one for visualization
        BossCastStart = 1 << 1, // state ends when boss starts some cast
        BossCastEnd = 1 << 2, // state ends when boss ends a cast
        Tankbuster = 1 << 3, // state end is a tankbuster event - tank has to press some save
        Raidwide = 1 << 4, // state end is a raidwide damage event - someone better press some save
        Knockback = 1 << 5, // state end is a knockback event - it's a good time to use arm's length, or otherwise avoid being knocked into voidzones/walls/etc.
        DowntimeStart = 1 << 6, // at state end downtime starts - there are no targets to damage
        DowntimeEnd = 1 << 7, // at state end downtime ends
        PositioningStart = 1 << 8, // at state end a phase with movement or precise positioning requirements starts - we should be careful with charges etc.
        PositioningEnd = 1 << 9, // at state end positioning requirements are relaxed
        VulnerableStart = 1 << 10, // at state end some target becomes vulnerable and takes extra damage
        VulnerableEnd = 1 << 11, // at state end vulnerability phase ends
    }

    [Flags]
    public enum PhaseHint
    {
        None = 0,
        StartWithDowntime = 1 << 0, // the phase starts with downtime
    }

    public class State
    {
        public uint ID;
        public float Duration; // estimated state duration
        public string Name = ""; // if name is empty, state is "hidden" from UI
        public string Comment = "";
        public Action? Enter; // callbacks executed when state is activated
        public Action? Exit; // callbacks executed when state is deactivated; note that this can happen unexpectedly, e.g. due to external reset or phase change
        public Func<float, int>? Update; // callback executed every frame when state is active; should return target state index for transition or -1 to remain in current state; argument = time since activation
        public State[]? NextStates; // potential successor states
        public StateHint EndHint = StateHint.None; // special flags for state end (used for visualization, autorotation, etc.)
    }

    public class Phase(State initialState, string name, float expectedDuration = -1)
    {
        public State InitialState = initialState;
        public string Name = name;
        public float ExpectedDuration = expectedDuration; // if >= 0, this is 'expected' phase duration (for use by CD planner etc); <0 means 'calculate from state tree max time'
        public Action? Enter; // callbacks executed when phase is activated
        public Action? Exit; // callbacks executed when phase is deactivated; note that this can happen unexpectedly, e.g. due to external reset
        public Func<bool>? Update; // callback executed every frame when phase is active; should return whether transition to next phase should happen
        public PhaseHint Hint = PhaseHint.None; // special flags for phase
    }

    public readonly List<Phase> Phases = phases;

    private DateTime _curTime;
    private DateTime _activation;
    private DateTime _phaseEnter;
    private DateTime _lastTransition;
    public float TimeSinceActivation => (float)(_curTime - _activation).TotalSeconds;
    public float TimeSincePhaseEnter => (float)(_curTime - _phaseEnter).TotalSeconds;
    public float TimeSinceTransition => (float)(_curTime - _lastTransition).TotalSeconds;
    public float TimeSinceTransitionClamped => Math.Min(TimeSinceTransition, ActiveState?.Duration ?? 0);

    public int ActivePhaseIndex = -1;
    public Phase? ActivePhase => ActivePhaseIndex >= 0 && ActivePhaseIndex < Phases.Count ? Phases[ActivePhaseIndex] : null;
    public State? ActiveState;

    public void Start(DateTime now)
    {
        _activation = _curTime = now;
        if (Phases.Count != 0)
        {
            TransitionToPhase(0);
        }
    }

    public void Reset() => TransitionToPhase(-1);

    // force the state machine to a specific phase/state, e.g. to resync with an external authoritative
    // source after missing transition-triggering events (packet loss, transport-state invuln);
    // forward jumps walk the transition path, firing every intermediate state/phase enter/exit so
    // per-state component (de)activations happen like in a normal run; backward jumps and jumps to
    // an unreachable branch fall back to a single hop that skips intermediate callbacks
    public bool JumpToState(int phaseIndex, uint stateId, float timeSinceTransition, DateTime now)
    {
        if (phaseIndex < 0 || phaseIndex >= Phases.Count)
        {
            return false;
        }

        _curTime = now;

        if (ActivePhaseIndex == phaseIndex && ActiveState != null)
        {
            var forward = FindPath(ActiveState, stateId);
            if (forward != null)
            {
                WalkPath(forward, 1); // forward[0] is the already-active state
                _lastTransition = _curTime.AddSeconds(-Math.Max(0f, timeSinceTransition));
                return true;
            }
        }

        var path = FindPath(Phases[phaseIndex].InitialState, stateId);
        if (path == null)
        {
            return false;
        }

        if (ActivePhaseIndex < 0)
        {
            _activation = now;
        }

        if (ActivePhaseIndex != phaseIndex)
        {
            ActiveState?.Exit?.Invoke();
            ActiveState = null;
            ActivePhase?.Exit?.Invoke();
            var next = ActivePhaseIndex >= 0 && ActivePhaseIndex < phaseIndex ? ActivePhaseIndex + 1 : phaseIndex;
            for (ActivePhaseIndex = next; ActivePhaseIndex != phaseIndex; ++ActivePhaseIndex)
            {
                ActivePhase?.Enter?.Invoke();
                ActivePhase?.Exit?.Invoke();
            }
            _phaseEnter = _curTime;
            ActivePhase?.Enter?.Invoke();
            WalkPath(path, 0);
        }
        else
        {
            TransitionToState(path[^1]);
        }

        _lastTransition = _curTime.AddSeconds(-Math.Max(0f, timeSinceTransition));
        return true;
    }

    private void WalkPath(List<State> path, int startIndex)
    {
        var count = path.Count;
        for (var i = startIndex; i < count; ++i)
        {
            TransitionToState(path[i]);
        }
    }

    // BFS from start following NextStates; returns the shortest path (start..target inclusive) or null
    private static List<State>? FindPath(State start, uint stateId)
    {
        var prev = new Dictionary<State, State?> { [start] = null };
        var queue = new Queue<State>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            if (state.ID == stateId)
            {
                var path = new List<State>();
                for (var s = state; s != null; s = prev[s])
                {
                    path.Add(s);
                }
                path.Reverse();
                return path;
            }

            if (state.NextStates == null)
            {
                continue;
            }

            foreach (var next in state.NextStates)
            {
                if (next != null && !prev.ContainsKey(next))
                {
                    prev[next] = state;
                    queue.Enqueue(next);
                }
            }
        }
        return null;
    }

    public void Update(DateTime now)
    {
        _curTime = now;
        while (ActivePhase != null)
        {
            var transition = ActivePhase.Update?.Invoke() ?? false;
            if (!transition)
            {
                break;
            }

            Service.Log($"[StateMachine] Phase transition from {ActivePhaseIndex} '{ActivePhase.Name}', time={TimeSincePhaseEnter:f2}");
            TransitionToPhase(ActivePhaseIndex + 1);
        }
        while (ActiveState != null)
        {
            var transition = ActiveState.Update?.Invoke(TimeSinceTransition) ?? -1;
            var nextState = ActiveState.NextStates != null && transition >= 0 && transition < ActiveState.NextStates.Length ? ActiveState.NextStates[transition] : null;
            if (nextState == null)
            {
                break;
            }

            Service.Log($"[StateMachine] State transition from {ActiveState.ID:X} '{ActiveState.Name}' to {nextState.ID:X} '{nextState.Name}', overdue={TimeSinceTransition:f2}-{ActiveState.Duration:f2}={TimeSinceTransition - ActiveState.Duration:f2}");
            TransitionToState(nextState);
        }
    }

    public void Draw()
    {
        (var activeName, var next) = ActiveState != null ? BuildComplexStateNameAndDuration(ActiveState, TimeSinceTransition, true) : ("Inactive", null);
        ImGui.TextUnformatted($"Cur: {activeName}");

        var future = BuildStateChain(next, " ---> ");
        if (future.Length == 0)
        {
            ImGui.TextUnformatted("");
        }
        else
        {
            ImGui.TextUnformatted($"Then: {future}");
        }
    }

    public string BuildStateChain(State? start, string sep, int maxCount = 5)
    {
        var count = 0;
        var res = new StringBuilder();
        while (start != null && count < maxCount)
        {
            (var name, var next) = BuildComplexStateNameAndDuration(start, 0, false);
            if (name.Length > 0)
            {
                if (res.Length > 0)
                {
                    res.Append(sep);
                }

                res.Append(name);
                ++count;
            }
            start = next;
        }
        return res.ToString();
    }

    public DateTime NextTransitionWithFlag(StateHint flag)
    {
        var time = _lastTransition;
        var next = ActiveState;
        while (next != null)
        {
            time = time.AddSeconds(next.Duration);
            if (next.EndHint.HasFlag(flag))
            {
                return time;
            }

            next = next.NextStates?.Length == 1 ? next.NextStates[0] : null;
        }
        return DateTime.MaxValue;
    }

    private (string, State?) BuildComplexStateNameAndDuration(State start, float timeActive, bool writeTime)
    {
        var res = new StringBuilder(start.Name);
        var timeLeft = Math.Max(0, start.Duration - timeActive);
        if (writeTime && res.Length > 0)
        {
            res.Append($" in {timeLeft:f1}s");
            timeLeft = 0;
        }

        while (start.EndHint.HasFlag(StateHint.GroupWithNext) && start.NextStates?.Length == 1)
        {
            start = start.NextStates[0];
            timeLeft += Math.Max(0, start.Duration);
            if (start.Name.Length > 0)
            {
                if (res.Length > 0)
                {
                    res.Append(" + ");
                }

                res.Append(start.Name);

                if (writeTime && timeLeft > 0)
                {
                    res.Append($" in {timeLeft:f1}s");
                    timeLeft = 0;
                }
            }
        }

        if (writeTime && timeLeft > 0)
        {
            if (res.Length == 0)
            {
                res.Append("???");
            }

            res.Append($" in {timeLeft:f1}s");
        }

        return (res.ToString(), start.NextStates?.Length == 1 ? start.NextStates[0] : null);
    }

    private void TransitionToPhase(int nextIndex)
    {
        if (ActivePhase != null)
        {
            TransitionToState(null);
        }

        ActivePhase?.Exit?.Invoke();
        ActivePhaseIndex = nextIndex;
        _phaseEnter = _curTime;
        ActivePhase?.Enter?.Invoke();

        if (ActivePhase != null)
        {
            TransitionToState(ActivePhase.InitialState);
        }
    }

    private void TransitionToState(State? nextState)
    {
        ActiveState?.Exit?.Invoke();
        ActiveState = nextState;
        _lastTransition = _curTime;
        ActiveState?.Enter?.Invoke();
    }
}
