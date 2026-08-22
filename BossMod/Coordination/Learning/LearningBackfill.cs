namespace BossMod.Coordination.Learning;

// why an encounter in a replay taught nothing, so the changelog can say so instead of staying silent
public sealed record class SkippedEncounter(uint OID, string Reason);

public sealed record class BackfillResult(List<AnalysisResult> Analyses, List<SkippedEncounter> Skipped)
{
    public static readonly BackfillResult AlreadyProcessed = new([], []);
    public int Processed => Analyses.Count;
}

public static class LearningBackfill
{
    // returns one AnalysisResult per matched encounter. The results used to be discarded here, which
    // meant replay-derived learning could only ever grow the store - it could not patch a plan and
    // could not report what it saw, so ingesting a replay looked like a no-op from outside.
    public static BackfillResult ProcessReplay(Replay replay, Type encounterType, LearningStore store,
        IActionShapeProvider shapes, WPos arenaCenter, float arenaRadius)
    {
        if (replay.Path.Length > 0 && !store.ProcessedLogs.Add(ProcessedKey(replay.Path, encounterType)))
            return BackfillResult.AlreadyProcessed;

        var analyses = new List<AnalysisResult>();
        var skipped = new List<SkippedEncounter>();
        foreach (var enc in replay.Encounters)
        {
            if (BossModuleRegistry.FindByOID(enc.OID)?.ModuleType != encounterType)
                continue;
            if (!IsCleanEightMan(enc))
            {
                var reason = $"party layout is not a clean 8-man ({enc.PartyMembers.Count} member(s), " +
                    $"{enc.PartyMembers.Count(m => m.p.Type != ActorType.Player)} non-player)";
                Service.Log($"[Learning] backfill skipped encounter {enc.OID:X} in '{replay.Path}': {reason}");
                skipped.Add(new(enc.OID, reason));
                continue;
            }

            var input = new AnalysisInput(replay, enc, null, BuildRoleByInstance(enc),
                new Dictionary<MechanicFingerprint, bool>(), shapes, arenaCenter, arenaRadius);
            analyses.Add(WipeAnalyzer.Analyze(input, store));
        }
        return new(analyses, skipped);
    }

    // idempotence key: one log teaches one module exactly once. Public so callers that already know
    // the module (ReplayIngest with a module filter) can test it before paying to parse the log.
    public static string ProcessedKey(string logPath, Type moduleType) => $"{logPath}|{moduleType.FullName}";

    private static bool IsCleanEightMan(Replay.Encounter enc)
        => enc.PartyMembers.Count == CoordinationPlan.NumRoles
            && enc.PartyMembers.All(m => m.p.Type == ActorType.Player);

    private static Dictionary<ulong, int> BuildRoleByInstance(Replay.Encounter enc)
    {
        var roleByInstance = new Dictionary<ulong, int>();
        for (var slot = 0; slot < enc.PartyMembers.Count; ++slot)
            roleByInstance[enc.PartyMembers[slot].p.InstanceID] = slot;
        return roleByInstance;
    }
}
