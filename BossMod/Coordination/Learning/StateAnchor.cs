namespace BossMod.Coordination.Learning;

// maps a replay timestamp onto the encounter's state machine timeline - the same
// (StateID, TimeSinceActivation) anchor hand-authored plan entries use (spec par.2.2)
public static class StateAnchor
{
    public static (uint StateID, float TimeSinceActivation)? Map(Replay.Encounter enc, DateTime t)
    {
        if (t < enc.Time.Start || t > enc.Time.End)
            return null;
        var enter = enc.Time.Start;
        foreach (var s in enc.States)
        {
            if (t <= s.Exit)
                return (s.ID, (float)(t - enter).TotalSeconds);
            enter = s.Exit;
        }
        return null;
    }
}
