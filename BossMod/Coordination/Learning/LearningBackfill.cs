namespace BossMod.Coordination.Learning;

// offline composition root: the external headless harness (ReplayParserLog.Parse) hands us a fully
// parsed Replay; this walks every encounter that matches encounterType and folds it into the store,
// mirroring PullObserver's live analysis path but with the offline defaults from spec par.2.5 (no
// hand-authored plan to consult, no live hint-coverage reconstruction, slot-order roles).
public static class LearningBackfill
{
    // idempotent: replay.Path is recorded in store.ProcessedLogs on first call (whether or not any
    // encounter matched) so a re-run of the same log - e.g. incremental backfill over a growing log
    // directory - is a no-op. Returns the number of matching encounters processed.
    public static int ProcessReplay(Replay replay, Type encounterType, LearningStore store,
        IActionShapeProvider shapes, WPos arenaCenter, float arenaRadius)
    {
        if (!store.ProcessedLogs.Add(replay.Path))
            return 0;

        var processed = 0;
        foreach (var enc in replay.Encounters)
        {
            // matches replay encounters to module types via the same OID->module mapping the live
            // plugin uses (BossModuleRegistry.FindByOID); a replay carries no module Type of its own
            if (BossModuleRegistry.FindByOID(enc.OID)?.ModuleType != encounterType)
                continue;

            var input = new AnalysisInput(replay, enc, null, BuildRoleByInstance(enc),
                new Dictionary<MechanicFingerprint, bool>(), shapes, arenaCenter, arenaRadius);
            WipeAnalyzer.Analyze(input, store);
            ++processed;
        }
        return processed;
    }

    // offline default: party slot order == role order (MT,OT,H1,H2,M1,M2,R1,R2 = 0..7); the harness
    // has no live PartyRolesConfig/Assignments to consult (contrast PullObserver.CaptureRoles), so
    // this is the best role inference available from a bare replay.
    private static Dictionary<ulong, int> BuildRoleByInstance(Replay.Encounter enc)
    {
        var roleByInstance = new Dictionary<ulong, int>();
        for (var slot = 0; slot < enc.PartyMembers.Count; ++slot)
            roleByInstance[enc.PartyMembers[slot].p.InstanceID] = slot;
        return roleByInstance;
    }
}
