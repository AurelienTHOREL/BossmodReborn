namespace BossMod.Coordination.Learning;

public sealed record class ContributingHit(Replay.Action Action, float HpFraction);
public sealed record class DeathEvent(int Role, ulong VictimInstanceId, DateTime Time, List<ContributingHit> Hits);

// finds party deaths and the damaging hits that plausibly caused each one; considering
// contributing hits (not just the killing blow) is what lets us catch "ate an avoidable AOE,
// then died to the raidwide" (spec par.2.2)
public static class DeathAnalysis
{
    public const float AttributionWindowSec = 6f;
    public const float HpFractionThreshold = 0.4f;

    public static List<DeathEvent> FindDeaths(Replay replay, Replay.Encounter enc, IReadOnlyDictionary<ulong, int> roleByInstance)
    {
        var res = new List<DeathEvent>();
        foreach (var (p, _, _) in enc.PartyMembers)
        {
            if (!roleByInstance.TryGetValue(p.InstanceID, out var role))
            {
                continue;
            }
            foreach (var (time, dead) in p.DeadHistory)
            {
                if (!dead || !enc.Time.Contains(time))
                {
                    continue;
                }
                res.Add(new(role, p.InstanceID, time, CollectHits(replay, enc, p, time)));
            }
        }
        return res;
    }

    private static List<ContributingHit> CollectHits(Replay replay, Replay.Encounter enc, Replay.Participant victim, DateTime death)
    {
        var maxHp = Math.Max(1u, victim.HPMPAt(enc.Time.Start).MaxHP);
        var hits = new List<ContributingHit>();
        foreach (var a in replay.EncounterActions(enc))
        {
            if (a.Timestamp > death)
            {
                break;
            }
            foreach (var t in a.Targets)
            {
                if (t.Target != victim)
                {
                    continue;
                }
                var dmg = ReplayUtils.ActionDamage(t);
                if (dmg <= 0)
                {
                    continue;
                }
                var frac = (float)dmg / maxHp;
                var withinWindow = (death - a.Timestamp).TotalSeconds <= AttributionWindowSec;
                if (withinWindow || frac >= HpFractionThreshold)
                {
                    hits.Add(new(a, frac));
                }
            }
        }
        return hits;
    }
}
