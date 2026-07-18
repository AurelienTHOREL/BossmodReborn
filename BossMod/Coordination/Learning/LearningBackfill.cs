namespace BossMod.Coordination.Learning;

// offline composition root: the external headless harness (ReplayParserLog.Parse) hands us a fully
// parsed Replay; this walks every encounter that matches encounterType and folds it into the store,
// mirroring PullObserver's live analysis path but with the offline defaults from spec par.2.5 (no
// hand-authored plan to consult, no live hint-coverage reconstruction, slot-order roles).
public static class LearningBackfill
{
    // idempotent per (log, encounter type): the ProcessedLogs key includes encounterType so the
    // same log can be backfilled once per encounter type it contains - a path-only key would let
    // the first type's run block every other type's. Recorded on first call whether or not any
    // encounter matched, so a re-run of the same (log, type) pair is always a no-op. Returns the
    // number of matching encounters processed.
    public static int ProcessReplay(Replay replay, Type encounterType, LearningStore store,
        IActionShapeProvider shapes, WPos arenaCenter, float arenaRadius)
    {
        // empty path = in-memory replay with no stable identity: process it, but skip the
        // idempotence bookkeeping so unrelated unnamed replays never dedupe against each other
        if (replay.Path.Length > 0 && !store.ProcessedLogs.Add($"{replay.Path}|{encounterType.FullName}"))
            return 0;

        var processed = 0;
        foreach (var enc in replay.Encounters)
        {
            // matches replay encounters to module types via the same OID->module mapping the live
            // plugin uses (BossModuleRegistry.FindByOID); a replay carries no module Type of its own
            if (BossModuleRegistry.FindByOID(enc.OID)?.ModuleType != encounterType)
                continue;
            if (!IsCleanEightMan(enc))
            {
                Service.Log($"[Learning] backfill skipped encounter {enc.OID:X} in '{replay.Path}': party layout not a clean 8-man ({enc.PartyMembers.Count} members)");
                continue;
            }

            var input = new AnalysisInput(replay, enc, null, BuildRoleByInstance(enc),
                new Dictionary<MechanicFingerprint, bool>(), shapes, arenaCenter, arenaRadius);
            WipeAnalyzer.Analyze(input, store);
            ++processed;
        }
        return processed;
    }

    // positional-integrity guard: enc.PartyMembers comes from PartyState.WithoutSlot, which
    // COMPACTS the party list (skips empty slots, may include alliance members and NPC allies) -
    // list index equals party slot only for a full clean 8-man of real players. Anything else
    // would silently misattribute roles, so those encounters are skipped instead of guessed at.
    private static bool IsCleanEightMan(Replay.Encounter enc)
        => enc.PartyMembers.Count <= CoordinationPlan.NumRoles
            && enc.PartyMembers.All(m => m.p.Type == ActorType.Player);

    // offline default: party slot order == role order (MT,OT,H1,H2,M1,M2,R1,R2 = 0..7); the harness
    // has no live PartyRolesConfig/Assignments to consult (contrast PullObserver.CaptureRoles), so
    // this is the best role inference available from a bare replay. Only valid because
    // IsCleanEightMan guaranteed the list's positional integrity above.
    private static Dictionary<ulong, int> BuildRoleByInstance(Replay.Encounter enc)
    {
        var roleByInstance = new Dictionary<ulong, int>();
        for (var slot = 0; slot < enc.PartyMembers.Count; ++slot)
            roleByInstance[enc.PartyMembers[slot].p.InstanceID] = slot;
        return roleByInstance;
    }
}
