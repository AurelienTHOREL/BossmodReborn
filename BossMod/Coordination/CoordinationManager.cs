using BossMod.Assignments;

namespace BossMod.Coordination;

// central runtime: owns the plan database and applies the local player's active directive
// to AIHints each frame. Applied for the LOCAL slot only - every client runs the same shared
// plan and picks its own role's lane, so no client-to-client coordination is needed.
public static class CoordinationManager
{
    public static CoordinationPlanDatabase? Database { get; private set; }
    private static CoordinationPlanExecution? _exec;

    public static void Initialize(string rootPath)
    {
        try
        {
            Database = new CoordinationPlanDatabase(rootPath);
        }
        catch (Exception e)
        {
            Service.Log($"[Coordination] failed to initialize plan database at '{rootPath}': {e}");
        }
    }

    public static CoordinationPlan? SelectedPlan(Type encounter)
    {
        var list = Database?.GetPlans(encounter);
        return list != null && list.SelectedIndex >= 0 && list.SelectedIndex < list.Plans.Count ? list.Plans[list.SelectedIndex] : null;
    }

    // cached execution for (module, selected plan); rebuilt when either changes. Also used by the arena overlay.
    public static CoordinationPlanExecution? GetExecution(BossModule module)
    {
        var plan = SelectedPlan(module.GetType());
        if (plan == null)
        {
            _exec = null;
            return null;
        }
        if (_exec == null || _exec.Module != module || _exec.Plan != plan)
            _exec = new(module, plan);
        return _exec;
    }

    // called once per frame after boss module components have populated hints
    public static void Apply(BossModule? module, AIHints hints)
    {
        if (module == null || !Service.Config.Get<CoordinationConfig>().Enabled)
        {
            _exec = null;
            return;
        }

        var exec = GetExecution(module);
        if (exec == null)
            return;

        var roles = Service.Config.Get<PartyRolesConfig>().AssignmentsPerSlot(module.Raid);
        if (roles.Length == 0)
            return; // roles unassigned/duplicated; the arena overlay surfaces this

        var player = module.Raid[PartyState.PlayerSlot];
        if (player == null || player.IsDead)
            return;

        var role = roles[PartyState.PlayerSlot];
        if (exec.ActiveMovement(role) is { } active && CoordinationResolve.ResolvePosition(active.Value, module, player.Position) is { } pos)
        {
            var playerPlan = new PlayerPlan(
                targetPos: pos,
                radius: active.Value.Radius,
                activation: module.WorldState.CurrentTime.AddSeconds(active.ExpireIn),
                hard: active.Value.Hard,
                weight: active.Value.Weight);
            AssignmentHintBridge.Apply(playerPlan, hints);
        }

        if (exec.ActiveConstraint(role) is { } constraint && CoordinationResolve.ResolveZone(constraint.Value, module, player.Position) is { } zone)
            hints.AddForbiddenZone(zone); // immediate activation: in force for the whole active window
    }
}
