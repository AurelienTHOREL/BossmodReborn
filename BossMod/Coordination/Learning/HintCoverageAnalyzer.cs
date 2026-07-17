namespace BossMod.Coordination.Learning;

// a point-in-time question: was the victim's position forbidden by whatever boss module was active
// at ResolveTime? used to classify a death as module-covered vs a genuine plan gap (spec par.2.1)
public sealed record class CoverageQuery(MechanicFingerprint Fingerprint, DateTime ResolveTime, ulong VictimInstanceId);

// second pass over a pull's buffered ops: replays them through a private WorldState + BossModuleManager
// (mirroring ReplayBuilder's setup) and, at each query's resolve time, checks whether the then-active
// module's AIHints forbade the victim's position (spec par.2.1). Read-only over its inputs; the private
// world/module-manager pair it builds is never exposed.
public static class HintCoverageAnalyzer
{
    public static Dictionary<MechanicFingerprint, bool> Reconstruct(
        IReadOnlyList<WorldState.Operation> ops, ulong qpf, string gameVersion, IReadOnlyList<CoverageQuery> queries)
    {
        var result = new Dictionary<MechanicFingerprint, bool>();
        if (queries.Count == 0)
        {
            return result;
        }

        var sorted = new List<CoverageQuery>(queries);
        sorted.Sort((a, b) => a.ResolveTime.CompareTo(b.ResolveTime));

        var ws = new WorldState(qpf, gameVersion);
        using var mgr = new BossModuleManager(ws);
        var hints = new AIHints();

        var queryIndex = 0;
        var started = false;
        var opCount = ops.Count;
        for (var i = 0; i < opCount; ++i)
        {
            var op = ops[i];
            if (op is WorldState.OpFrameStart && started)
            {
                queryIndex = ResolvePendingQueries(ws, mgr, hints, sorted, queryIndex, result);
            }
            ws.Execute(op);
            started = true;
        }
        queryIndex = ResolvePendingQueries(ws, mgr, hints, sorted, queryIndex, result);

        // queries whose resolve time falls after the last op ever advances the world past: unresolvable
        var count = sorted.Count;
        for (; queryIndex < count; ++queryIndex)
        {
            result.TryAdd(sorted[queryIndex].Fingerprint, false);
        }

        return result;
    }

    // finalizes the frame that just finished (mirrors ReplayBuilder.FinishFrame's mgr.Update() call at
    // frame boundaries) and evaluates every pending query whose resolve time has now been reached
    private static int ResolvePendingQueries(WorldState ws, BossModuleManager mgr, AIHints hints,
        List<CoverageQuery> sorted, int queryIndex, Dictionary<MechanicFingerprint, bool> result)
    {
        mgr.Update();
        var count = sorted.Count;
        while (queryIndex < count && sorted[queryIndex].ResolveTime <= ws.CurrentTime)
        {
            Evaluate(sorted[queryIndex], ws, mgr, hints, result);
            ++queryIndex;
        }
        return queryIndex;
    }

    // invariant: one query per fingerprint per pull; results are first-write-wins (TryAdd) in every
    // path so a duplicated fingerprint keeps its earliest (properly resolved) classification instead
    // of being silently overwritten by a later fallback
    private static void Evaluate(CoverageQuery query, WorldState ws, BossModuleManager mgr, AIHints hints,
        Dictionary<MechanicFingerprint, bool> result)
    {
        // mirror the live pull gate (AIHintsBuilder.Update): the module only provides hints once its
        // encounter has actually started; a loaded-but-unpulled module means no coverage
        var module = mgr.ActiveModule?.StateMachine.ActivePhase != null ? mgr.ActiveModule : null;
        var victim = ws.Actors.Find(query.VictimInstanceId);
        var slot = victim != null ? ws.Party.FindSlot(query.VictimInstanceId) : -1;
        if (module == null || victim == null || slot < 0)
        {
            result.TryAdd(query.Fingerprint, false);
            return;
        }

        hints.Clear();
        module.CalculateAIHints(slot, victim, ResolveAssignment(ws, slot, module), hints);
        hints.Normalize();

        var pos = victim.Position;
        var covered = false;
        var zoneCount = hints.ForbiddenZones.Count;
        for (var i = 0; i < zoneCount; ++i)
        {
            var zone = hints.ForbiddenZones[i];
            // ForbiddenZones also carries forecasted zones that haven't activated yet (AIHints.cs:121);
            // only a zone already active at resolve time counts as the module having forbidden this spot
            if (zone.activation <= ws.CurrentTime && zone.shapeDistance.Contains(pos))
            {
                covered = true;
                break;
            }
        }
        result.TryAdd(query.Fingerprint, covered);
    }

    // mirror the live assignment lookup (AIHintsBuilder.Update): the layered resolver, not a direct
    // PartyRolesConfig read, so per-fight overrides and coordination role remaps shape the hints the
    // same way they did during the pull. The resolver reads global config and an externally registered
    // remap delegate; neither is under this analyzer's control, so degrade to Unassigned (with a log)
    // rather than aborting the whole reconstruction if they misbehave in a minimal host.
    private static PartyRolesConfig.Assignment ResolveAssignment(WorldState ws, int slot, BossModule module)
    {
        try
        {
            return Assignments.EffectiveAssignments.For(ws.Party.Members[slot].ContentId, module);
        }
        catch (Exception ex)
        {
            Service.Log($"[HintCoverage] assignment resolution failed for slot {slot}, falling back to Unassigned: {ex}");
            return PartyRolesConfig.Assignment.Unassigned;
        }
    }
}
