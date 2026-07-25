using System;

namespace BossMod.Coordination;

// Glue for `/bmr moveplan <path>`: loads a pullplanner moveplan-1 json (Task 4) and imports its
// per-role movement waypoints into the SELECTED coordination plan for the resolved encounter.
// Saves via CoordinationPlanDatabase.TryModifyPlan - the same persist-then-swap path
// PlanPatcher's learned patches use (CoordinationPlanDatabase.cs) - so the existing PlanModified
// subscription (Plugin.cs's multibox auto-push) fires with no new sync code required.
public static class MovePlanCommand
{
    public static void Execute(string path, CoordinationPlanDatabase? planDB, Action<string> print)
    {
        var file = MovePlanFile.Load(path, out var error);
        if (file == null)
        {
            print($"[BMR] moveplan: {error}");
            return;
        }

        Execute(file, planDB, print);
    }

    // same import path for an already-parsed plan: the import window parses pasted text itself and
    // has already reported its own parse errors. Returns whether the stored plan actually changed,
    // so callers (the import window) can distinguish a real import from a reported failure.
    public static bool Execute(MovePlanFile file, CoordinationPlanDatabase? planDB,
        Action<string> print)
    {
        if (planDB == null)
        {
            print("[BMR] moveplan: coordination plan database not initialized");
            return false;
        }

        var moduleType = ResolveModule(file.Module);
        var info = moduleType != null ? BossModuleRegistry.FindByType(moduleType) : null;
        if (info == null)
        {
            print($"[BMR] moveplan: unknown or unregistered module '{file.Module}'");
            return false;
        }

        var list = planDB.GetPlans(info.ModuleType);
        var plan = list.SelectedIndex >= 0 && list.SelectedIndex < list.Plans.Count
            ? list.Plans[list.SelectedIndex]
            : null;
        if (plan == null)
        {
            print($"[BMR] moveplan: no coordination plan selected for '{file.Module}' - "
                + "open /bmr coord and select or create one first");
            return false;
        }

        var imported = MovePlanImporter.Import(file, plan);

        // imported.Plan is a clone that already had every prior "moveplan " entry stripped
        // (MovePlanImporter.RemoveExistingMovePlanEntries) before the fresh set was added back.
        // When every role in the file fails to map, that clone is an emptied-out plan with
        // nothing new to show for it - never persist that: TryModifyPlan would push the wipe to
        // alts via PlanModified before the "nothing imported" message even prints. Mirrors
        // MitPlanCommand's ReportUnimportableFile guard (0 plans imported -> nothing stored).
        if (imported.ImportedByRole.Count == 0)
        {
            print("[BMR] moveplan: nothing importable - stored plan left unchanged");
            foreach (var warning in imported.Warnings)
                print($"moveplan: {warning}");
            return false;
        }

        if (!planDB.TryModifyPlan(plan, imported.Plan))
        {
            print("[BMR] moveplan: failed to save coordination plan (see log)");
            return false;
        }

        foreach (var (role, count) in imported.ImportedByRole)
            print($"[BMR] moveplan: imported {count} entries for {role}");
        if (imported.ReplacedCount > 0)
            print($"[BMR] moveplan: replaced {imported.ReplacedCount} prior moveplan entries");
        foreach (var warning in imported.Warnings)
            print($"moveplan: {warning}");

        return true;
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
}
