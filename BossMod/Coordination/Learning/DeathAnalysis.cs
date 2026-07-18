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
            var lifeStart = enc.Time.Start;
            foreach (var (time, dead) in p.DeadHistory)
            {
                if (!dead)
                {
                    // revive: hits taken during a previous life must not be attributed to a later death
                    if (time > lifeStart)
                    {
                        lifeStart = time;
                    }
                    continue;
                }
                if (!enc.Time.Contains(time))
                {
                    continue;
                }
                res.Add(new(role, p.InstanceID, time, CollectHits(replay, enc, p, lifeStart, time)));
            }
        }
        return res;
    }

    private static List<ContributingHit> CollectHits(Replay replay, Replay.Encounter enc, Replay.Participant victim, DateTime lifeStart, DateTime death)
    {
        var maxHp = Math.Max(1u, victim.HPMPAt(enc.Time.Start).MaxHP);
        var deathState = StateAnchor.Map(enc, death)?.StateID;
        var hits = new List<ContributingHit>();
        foreach (var a in replay.EncounterActions(enc))
        {
            if (a.Timestamp > death)
            {
                break;
            }
            if (a.Timestamp < lifeStart)
            {
                continue;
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
                // the large-hit branch only reaches back within the death's state window (spec par.2.2)
                var largeHitInSameState = frac >= HpFractionThreshold && deathState != null && StateAnchor.Map(enc, a.Timestamp)?.StateID == deathState;
                if (withinWindow || largeHitInSameState)
                {
                    hits.Add(new(a, frac));
                }
            }
        }
        return hits;
    }
}
