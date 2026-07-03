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

    // called once per frame after boss module components have populated hints
    public static void Apply(BossModule? module, AIHints hints)
    {
        if (module == null || !Service.Config.Get<CoordinationConfig>().Enabled)
        {
            _exec = null;
            return;
        }

        var plan = SelectedPlan(module.GetType());
        if (plan == null)
        {
            _exec = null;
            return;
        }

        if (_exec == null || _exec.Module != module || _exec.Plan != plan)
            _exec = new(module, plan);

        var roles = Service.Config.Get<PartyRolesConfig>().AssignmentsPerSlot(module.Raid);
        if (roles.Length == 0)
            return; // roles unassigned/duplicated; AssignmentStatusHint surfaces this pre-pull

        if (_exec.ActiveMovement(roles[PartyState.PlayerSlot]) is not { } active)
            return;

        if (CoordinationResolve.ResolvePosition(active.Value, module) is not { } pos)
            return;

        var playerPlan = new PlayerPlan(
            targetPos: pos,
            radius: active.Value.Radius,
            activation: module.WorldState.CurrentTime.AddSeconds(active.ExpireIn),
            hard: active.Value.Hard,
            weight: active.Value.Weight);
        AssignmentHintBridge.Apply(playerPlan, hints);
    }
}
