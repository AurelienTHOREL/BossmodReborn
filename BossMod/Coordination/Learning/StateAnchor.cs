namespace BossMod.Coordination.Learning;

// maps an absolute replay timestamp onto the encounter's state machine. Carries the containing
// state's Entry timestamp as well, so callers that need two timestamps to share one baseline (a
// cast and its resolve, which routinely straddle a state boundary) can rebase the later one onto
// the earlier one's state instead of comparing two different states' relative clocks.
public readonly record struct StatePoint(uint StateID, float TimeSinceActivation, DateTime Entry)
{
    // seconds between this point's state entry and t; negative if t precedes the state
    public float Rebase(DateTime t) => (float)(t - Entry).TotalSeconds;
}

public static class StateAnchor
{
    public static StatePoint? Map(Replay.Encounter enc, DateTime t)
    {
        if (t < enc.Time.Start || t > enc.Time.End)
            return null;
        var enter = enc.Time.Start;
        foreach (var s in enc.States)
        {
            if (t <= s.Exit)
                return new(s.ID, (float)(t - enter).TotalSeconds, enter);
            enter = s.Exit;
        }
        return null;
    }
}
