using BossMod.Autorotation;

namespace BossMod.LogPlanner;

// Glue for `/bmr mitplan <path>`: loads a pullplanner mitplan-1 json (Task 2), converts it into
// per-job Plans (Task 3), stores them in the plan database and pushes them to alts as one batch.
// Mirrors UILogPlannerWindow's planDB-write + LogPlanBatchSync push flow, but has no UI: every
// job present in the file gets its default (non-utility) standard module, and feedback goes to
// chat instead of an editor window.
public static class MitPlanCommand
{
    public static void Execute(string path, PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print)
    {
        var file = MitPlanFile.Load(path, out var error);
        if (file == null)
        {
            print($"[BMR] mitplan: {error}");
            return;
        }

        Execute(file, planDB, ws, pushWriter, print);
    }

    // same import path for an already-parsed plan: the import window parses pasted text itself and
    // has already reported its own parse errors. Returns whether any plan was actually stored, so
    // callers (the import window) can distinguish a real import from a reported failure.
    public static bool Execute(MitPlanFile file, PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print)
    {
        var moduleType = ResolveModule(file.Module);
        var info = moduleType != null ? BossModuleRegistry.FindByType(moduleType) : null;
        if (info == null)
        {
            print($"[BMR] mitplan: unknown or unregistered module '{file.Module}'");
            return false;
        }

        var standardModules = BuildStandardModules();
        var imported = MitPlanImporter.Import(file, info.ModuleType, info.PlanLevel, standardModules);

        if (imported.Count == 0)
        {
            print("[BMR] mitplan: 0 plans imported (no mappable jobs found in the file)");
            ReportUnimportableFile(file, print);
            return false;
        }

        HashSet<string> printedWarnings = [];
        List<ImportedMitPlan> storable = [];
        foreach (var imp in imported)
        {
            var entries = imp.Plan.Modules.Sum(m => m.Tracks.Sum(t => t.Count));
            if (entries == 0)
            {
                print($"[BMR] mitplan: plan for {imp.Cls} has no mappable entries - skipped");
            }
            else
            {
                planDB.ModifyPlan(null, imp.Plan);
                print($"[BMR] imported plan for {imp.Cls} ({entries} entries)");
                storable.Add(imp);
            }

            foreach (var warning in imp.Warnings)
                if (printedWarnings.Add(warning))
                    print($"mitplan: {warning}");
            foreach (var unmapped in imp.Unmapped)
                print($"mitplan: unmapped {unmapped}");
        }

        if (storable.Count > 0)
            PushBatch(planDB, ws, pushWriter, print, info.ModuleType, storable);

        return storable.Count > 0;
    }

    private static void PushBatch(PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print, Type encounter,
        List<ImportedMitPlan> imported)
    {
        var batchId = DateTime.UtcNow.Ticks;
        var json = LogPlanBatchSync.Serialize(batchId, encounter, imported.Select(i => i.Plan));
        var mainClass = ws.Party.Player()?.Class ?? Class.None;
        LogPlanBatchSync.Apply(json, planDB, mainClass); // main's own local apply, mirrors Push()

        if (pushWriter == null)
        {
            print("[BMR] mitplan: not pushed (multibox inactive)");
            return;
        }

        // mirrors UILogPlannerWindow.Push()'s _pushFailed semantics: WriteCdPlanBatch returns
        // false when the batch was rejected as oversize for the transport instead of queued.
        if (pushWriter.WriteCdPlanBatch(json))
            print($"[BMR] mitplan: pushed to alts ({imported.Count} plans)");
        else
            print("[BMR] mitplan: push failed - batch too large for the transport (plans saved "
                + "locally)");
    }

    // Carried finding: MitPlanImporter.Import returns [] with its file-level warnings (e.g. the
    // UNSATISFIABLE notice) discarded when every job in the file fails to map. Re-derive those
    // facts directly from the MitPlanFile so a zero-import run isn't silent about why.
    private static void ReportUnimportableFile(MitPlanFile file, Action<string> print)
    {
        if (!file.Feasible)
            print($"mitplan: plan was UNSATISFIABLE ({file.DeficitCount} deficits) - imported "
                + "entries cover only what the solver could");

        var unmatchedJobs = file.Events.SelectMany(e => e.Tools).Select(t => t.Job).Distinct();
        foreach (var job in unmatchedJobs)
            print($"mitplan: unmatched job '{job}'");
    }

    // Type.GetType throws (not returns null) on a malformed assembly-qualified name, and the
    // module string comes from a hand-editable json field
    private static Type? ResolveModule(string module)
    {
        try
        {
            return Type.GetType(module);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Uses LogPlanGenerator.StandardModulesFor's default-selection logic (first non-utility
    // module for the class, in the same order the UI presents it) - there's no party/UI to ask,
    // so every job present in the file gets whatever module would have been the UI's default
    // first pick.
    private static Dictionary<Class, Type> BuildStandardModules()
    {
        Dictionary<Class, Type> result = [];
        foreach (var cls in Enum.GetValues<Class>())
        {
            if (cls == Class.None)
                continue;
            var options = LogPlanGenerator.StandardModulesFor(cls);
            if (options.Count > 0)
                result[cls] = options[0].Type;
        }
        return result;
    }
}
