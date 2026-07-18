namespace BossMod.LogPlanner;

public sealed record class LogCandidate(
    string ReportId, int FightId, long DurationMS, List<string> Composition,
    Dictionary<Class, RaalmFight> FightByClass)
{
    public int Coverage => FightByClass.Count;
    public int CompMatch; // filled by Rank against the requesting party
}

// Joins per-spec ranking files on (report, fight) and ranks kills for a specific party.
public static class LogCandidateSelector
{
    public static List<LogCandidate> Rank(
        IReadOnlyDictionary<Class, RaalmSpecRanking> files, IReadOnlyList<Class> party)
    {
        Dictionary<(string, int), LogCandidate> byKey = [];
        foreach (var (cls, file) in files)
        {
            foreach (var report in file.Reports)
            {
                foreach (var fight in report.Fights)
                {
                    if (fight.RankedPlayer is not { DeathCount: 0 })
                        continue;
                    var key = (report.ReportId, fight.FightId);
                    if (!byKey.TryGetValue(key, out var cand))
                        byKey[key] = cand = new(report.ReportId, fight.FightId, fight.DurationMS,
                            fight.Composition, []);
                    cand.FightByClass[cls] = fight;
                }
            }
        }
        var result = byKey.Values.ToList();
        foreach (var c in result)
            c.CompMatch = CompMatchScore(c.Composition, party);
        result.Sort((a, b) => b.Coverage != a.Coverage ? b.Coverage - a.Coverage
            : b.CompMatch != a.CompMatch ? b.CompMatch - a.CompMatch
            : a.DurationMS.CompareTo(b.DurationMS));
        return result;
    }

    public static Dictionary<Class, (string ReportId, RaalmFight Fight)> FillIns(
        IReadOnlyDictionary<Class, RaalmSpecRanking> files, IReadOnlyList<Class> party,
        LogCandidate chosen)
    {
        Dictionary<Class, (string, RaalmFight)> result = [];
        foreach (var cls in party.Distinct())
        {
            if (chosen.FightByClass.ContainsKey(cls) || !files.TryGetValue(cls, out var file))
                continue;
            (string, RaalmFight)? best = null;
            var bestScore = (-1, long.MaxValue);
            foreach (var report in file.Reports)
            {
                foreach (var fight in report.Fights)
                {
                    if (fight.RankedPlayer is not { DeathCount: 0 })
                        continue;
                    var score = (CompMatchScore(fight.Composition, party), fight.DurationMS);
                    if (score.Item1 > bestScore.Item1
                        || score.Item1 == bestScore.Item1 && score.Item2 < bestScore.Item2)
                    {
                        bestScore = score;
                        best = (report.ReportId, fight);
                    }
                }
            }
            if (best != null)
                result[cls] = best.Value;
        }
        return result;
    }

    public static int CompMatchScore(IReadOnlyList<string> composition, IReadOnlyList<Class> party)
    {
        List<Class> pool = [.. composition
            .Select(s => RaalmSlugs.ClassBySpecSlug.GetValueOrDefault(s))
            .Where(c => c != Class.None)];
        var score = 0;
        foreach (var cls in party)
        {
            if (pool.Remove(cls)) // multiset: each comp slot consumable once
                ++score;
        }
        return score;
    }
}
