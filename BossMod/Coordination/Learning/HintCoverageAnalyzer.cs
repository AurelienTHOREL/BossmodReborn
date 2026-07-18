namespace BossMod.Coordination.Learning;

// a point-in-time question: was the victim's position forbidden by whatever boss module was active
// at ResolveTime? used to classify a death as module-covered vs a genuine plan gap (spec par.2.1)
public sealed record class CoverageQuery(MechanicFingerprint Fingerprint, DateTime ResolveTime, ulong VictimInstanceId);

// second pass over a pull's buffered ops: replays them through a private WorldState + BossModuleManager
// (mirroring ReplayBuilder's setup) and, at each query's resolve time, checks whether the then-active
// module's AIHints forbade the victim's position (spec par.2.1). Read-only over its inputs; the private
// world/module-manager pair it builds is never exposed.
//
// Runs entirely on PullObserver's background analysis Task. It must NEVER call
// Assignments.EffectiveAssignments (or anything reaching CoordinationManager) itself: that resolver's
// RemapProvider delegate reaches CoordinationManager.GetExecution, which mutates the unsynchronized
// _execCache - safe only from the main/framework thread, which calls CoordinationManager.Apply every
// frame. A background call there raced that mutation (final-review C1). assignmentByInstance is a
// plain snapshot dictionary built by PullObserver.CaptureRoles on the main thread instead.
public static class HintCoverageAnalyzer
{
    public static Dictionary<MechanicFingerprint, bool> Reconstruct(
        IReadOnlyList<WorldState.Operation> ops, ulong qpf, string gameVersion, IReadOnlyList<CoverageQuery> queries,
        IReadOnlyDictionary<ulong, PartyRolesConfig.Assignment> assignmentByInstance)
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
                queryIndex = ResolvePendingQueries(ws, mgr, hints, sorted, queryIndex, result, assignmentByInstance);
            }
            ws.Execute(op);
            started = true;
        }
        queryIndex = ResolvePendingQueries(ws, mgr, hints, sorted, queryIndex, result, assignmentByInstance);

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
        List<CoverageQuery> sorted, int queryIndex, Dictionary<MechanicFingerprint, bool> result,
        IReadOnlyDictionary<ulong, PartyRolesConfig.Assignment> assignmentByInstance)
    {
        mgr.Update();
        var count = sorted.Count;
        while (queryIndex < count && sorted[queryIndex].ResolveTime <= ws.CurrentTime)
        {
            Evaluate(sorted[queryIndex], ws, mgr, hints, result, assignmentByInstance);
            ++queryIndex;
        }
        return queryIndex;
    }

    // invariant: one query per fingerprint per pull; results are first-write-wins (TryAdd) in every
    // path so a duplicated fingerprint keeps its earliest (properly resolved) classification instead
    // of being silently overwritten by a later fallback
    private static void Evaluate(CoverageQuery query, WorldState ws, BossModuleManager mgr, AIHints hints,
        Dictionary<MechanicFingerprint, bool> result,
        IReadOnlyDictionary<ulong, PartyRolesConfig.Assignment> assignmentByInstance)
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

        var assignment = assignmentByInstance.GetValueOrDefault(query.VictimInstanceId, PartyRolesConfig.Assignment.Unassigned);
        hints.Clear();
        module.CalculateAIHints(slot, victim, assignment, hints);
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
}
