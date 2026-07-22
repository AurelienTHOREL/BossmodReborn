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

        var moduleType = Type.GetType(file.Module);
        var info = moduleType != null ? BossModuleRegistry.FindByType(moduleType) : null;
        if (info == null)
        {
            print($"[BMR] mitplan: unknown or unregistered module '{file.Module}'");
            return;
        }

        var standardModules = BuildStandardModules();
        var imported = MitPlanImporter.Import(file, info.ModuleType, info.PlanLevel, standardModules);

        if (imported.Count == 0)
        {
            print("[BMR] mitplan: 0 plans imported (no mappable jobs found in the file)");
            ReportUnimportableFile(file, print);
            return;
        }

        foreach (var imp in imported)
        {
            planDB.ModifyPlan(null, imp.Plan);
            var entries = imp.Plan.Modules.Sum(m => m.Tracks.Sum(t => t.Count));
            print($"[BMR] imported plan for {imp.Cls} ({entries} entries)");
            foreach (var warning in imp.Warnings)
                print($"mitplan: {warning}");
            foreach (var unmapped in imp.Unmapped)
                print($"mitplan: unmapped {unmapped}");
        }

        PushBatch(planDB, ws, pushWriter, print, info.ModuleType, imported);
    }

    private static void PushBatch(PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Action<string> print, Type encounter,
        List<ImportedMitPlan> imported)
    {
        var batchId = DateTime.UtcNow.Ticks;
        var json = LogPlanBatchSync.Serialize(batchId, encounter, imported.Select(i => i.Plan));
        var mainClass = ws.Party.Player()?.Class ?? Class.None;
        LogPlanBatchSync.Apply(json, planDB, mainClass); // main's own local apply, mirrors Push()

        if (pushWriter != null)
            pushWriter.WriteCdPlanBatch(json);
        else
            print("[BMR] mitplan: not pushed (multibox inactive)");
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

    // Mirrors UILogPlannerWindow.StandardModulesFor's default-selection logic (first non-utility
    // module for the class, in the same order) - there's no party/UI to ask, so every job present
    // in the file gets whatever module would have been the UI's default first pick.
    private static Dictionary<Class, Type> BuildStandardModules()
    {
        Dictionary<Class, Type> result = [];
        foreach (var cls in Enum.GetValues<Class>())
        {
            if (cls == Class.None)
                continue;
            var options = StandardModulesFor(cls);
            if (options.Count > 0)
                result[cls] = options[0].Type;
        }
        return result;
    }

    private static List<(Type Type, RotationModuleRegistry.Entry Entry)> StandardModulesFor(
        Class cls)
    {
        List<(Type, RotationModuleRegistry.Entry)> result = [];
        foreach (var (type, entry) in RotationModuleRegistry.Modules)
        {
            if (!entry.Definition.Classes[(int)cls])
                continue;
            var name = entry.Definition.DisplayName;
            var category = entry.Definition.Category;
            var isUtility = name.StartsWith("Utility:", StringComparison.Ordinal)
                || category.Contains("Utility", StringComparison.OrdinalIgnoreCase);
            if (isUtility)
                continue;
            result.Add((type, entry));
        }
        result.Sort((a, b) => a.Item2.Definition.Order != b.Item2.Definition.Order
            ? a.Item2.Definition.Order.CompareTo(b.Item2.Definition.Order)
            : string.CompareOrdinal(a.Item2.Definition.DisplayName,
                b.Item2.Definition.DisplayName));
        return result;
    }
}
