namespace BossMod.LogPlanner;

public sealed record class AnchoredTime(
    uint StateID, float Delay, bool Clamped, bool WholeFightFallback);

// Converts log ms-from-pull timestamps into plan anchors (StateID + delay-since-state-enter).
// When the log's phase markers match the module's phase count, each cast is re-based against its
// own phase start, which absorbs cross-phase kill-speed drift; the log's actual phase durations
// (capped at the tree's per-phase MaxTime) become the plan's PhaseDurations so the timeline the
// entries were anchored against is exactly the timeline the plan replays.
public sealed class LogTimeAnchor
{
    private readonly StateMachineTree _tree;
    private readonly List<int> _phaseBranches;
    private readonly IReadOnlyList<RaalmPhase> _logPhases;

    public bool PhaseAligned { get; }
    public List<float> PlanPhaseDurations { get; } = [];

    public LogTimeAnchor(StateMachine sm, IReadOnlyList<RaalmPhase> logPhases, long fightDurationMS)
    {
        _tree = new(sm);
        _phaseBranches = [.. Enumerable.Repeat(0, _tree.Phases.Count)];
        _logPhases = logPhases;
        PhaseAligned = logPhases.Count == _tree.Phases.Count && logPhases.Count > 0;
        if (PhaseAligned)
        {
            for (var i = 0; i < logPhases.Count; ++i)
            {
                var endMS = i + 1 < logPhases.Count
                    ? logPhases[i + 1].TimestampMS
                    : fightDurationMS;
                var logDur = (endMS - logPhases[i].TimestampMS) / 1000f;
                PlanPhaseDurations.Add(MathF.Min(logDur, _tree.Phases[i].MaxTime));
            }
            _tree.ApplyTimings(PlanPhaseDurations);
        }
        else
        {
            // Phases[].StartTime is only computed by ApplyTimings (see
            // StateMachineTree.FindPhaseAtTime, which documents this precondition); without it
            // every phase reads StartTime == 0 and the whole-fight fallback below would
            // misattribute every cast to the last phase.
            _tree.ApplyTimings(null);
        }
    }

    public AnchoredTime Anchor(long castTsMS)
    {
        float t;
        var clamped = false;
        if (PhaseAligned)
        {
            var pi = 0;
            while (pi + 1 < _logPhases.Count && _logPhases[pi + 1].TimestampMS <= castTsMS)
                ++pi;
            var offset = (castTsMS - _logPhases[pi].TimestampMS) / 1000f;
            var phase = _tree.Phases[pi];
            if (offset >= phase.Duration)
            {
                offset = MathF.Max(0, phase.Duration - 0.1f);
                clamped = true;
            }
            t = phase.StartTime + offset;
        }
        else
        {
            t = castTsMS / 1000f;
            if (t >= _tree.TotalMaxTime)
            {
                t = MathF.Max(0, _tree.TotalMaxTime - 0.1f);
                clamped = true;
            }
        }
        var (node, delay) = _tree.AbsoluteTimeToNodeAndDelay(t, _phaseBranches);
        return new(node.State.ID, delay, clamped, !PhaseAligned);
    }
}
