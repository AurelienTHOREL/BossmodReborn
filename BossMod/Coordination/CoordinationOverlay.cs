namespace BossMod.Coordination;

// draws the coordination plan on the live arena: the local player's active directive (and optionally
// everyone's), plus the editor's preview-at-time. Pure display - never touches AIHints.
public static class CoordinationOverlay
{
    // set by the plan editor while scrubbing; non-null switches the overlay to all-roles preview mode
    public static float? PreviewTime;
    // the editor's live (possibly unsaved) plan clone; preview uses it instead of the selected plan
    public static CoordinationPlan? PreviewPlan;

    private static CoordinationPlanExecution? _previewExec;

    public static void DrawArenaOverlay(BossModule module, int pcSlot, Actor pc)
    {
        var config = Service.Config.Get<CoordinationConfig>();
        if (!config.Enabled || !config.ShowOverlay)
            return;

        var roles = Service.Config.Get<PartyRolesConfig>().AssignmentsPerSlot(module.Raid);

        if (PreviewTime is { } previewTime && PreviewPlan is { } previewPlan && previewPlan.Encounter == module.GetType())
        {
            if (_previewExec == null || _previewExec.Module != module || _previewExec.Plan != previewPlan)
                _previewExec = new(module, previewPlan);
            DrawPreview(module, _previewExec, previewTime, roles);
            return;
        }
        _previewExec = null;

        if (roles.Length == 0)
        {
            // TextScreen takes absolute screen coordinates; ScreenCenter/ScreenHalfSize are public (MiniArena.cs:45,49)
            module.Arena.TextScreen(module.Arena.ScreenCenter + new Vector2(0, -module.Arena.ScreenHalfSize - 20f), "Coordination: party roles unassigned", Colors.Danger);
            return;
        }

        var exec = CoordinationManager.GetExecution(module);
        if (exec == null)
            return;

        for (var slot = 0; slot < roles.Length; ++slot)
        {
            var isSelf = slot == pcSlot;
            if (!isSelf && !config.ShowAllPlayers)
                continue;

            var actor = module.Raid[slot];
            if (actor == null)
                continue;

            var role = roles[slot];
            var color = isSelf ? Colors.Safe : Colors.TextColor1;

            if (exec.ActiveMovement(role) is { } move && CoordinationResolve.ResolvePosition(move.Value, module, actor.Position) is { } pos)
            {
                module.Arena.AddCircle(pos, move.Value.Radius, color, isSelf ? 2f : 1f);
                module.Arena.AddLine(actor.Position, pos, color);
                if (!isSelf || move.Value.Option != CoordinationDirective.GoTo)
                    module.Arena.TextWorld(pos, isSelf ? move.Value.Option.ToString() : role.ToString(), color, 12f);
            }

            if (isSelf && exec.ActiveConstraint(role) is { } zone && CoordinationResolve.ResolveZoneGeometry(zone.Value, module, actor.Position) is { } g)
                DrawZoneOutline(module, g, zone.Value.Option == CoordinationDirective.KeepIn ? Colors.Safe : Colors.Danger);
        }

        if (config.EnableBossLane && exec.ActiveBoss() is { } bossActive)
            DrawBossDirective(module, bossActive.Value);
    }

    private static void DrawPreview(BossModule module, CoordinationPlanExecution exec, float t, PartyRolesConfig.Assignment[] roles)
    {
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var role = (PartyRolesConfig.Assignment)i;
            // best-effort anchor for EnemyByOID resolution: the role's live actor if roles are assigned, else arena center
            var near = module.Center;
            if (roles.Length != 0)
                for (var slot = 0; slot < roles.Length; ++slot)
                    if (roles[slot] == role && module.Raid[slot] is { } actor)
                        near = actor.Position;

            if (exec.PreviewMovementAt(role, t) is { } move && CoordinationResolve.ResolvePosition(move, module, near) is { } pos)
            {
                module.Arena.AddCircle(pos, move.Radius, Colors.Safe);
                module.Arena.TextWorld(pos, role.ToString(), Colors.Safe, 12f);
            }

            if (exec.PreviewConstraintAt(role, t) is { } zone && CoordinationResolve.ResolveZoneGeometry(zone, module, near) is { } g)
                DrawZoneOutline(module, g, zone.Option == CoordinationDirective.KeepIn ? Colors.Safe : Colors.Danger);
        }

        if (exec.PreviewBossAt(t) is { } bossVal && CoordinationResolve.ResolveHoldAt(bossVal, module, module.Center) is { } bossGeo)
        {
            module.Arena.AddCircle(bossGeo.BossDest, bossGeo.Tolerance, Colors.Safe);
            module.Arena.AddLine(bossGeo.BossDest, bossGeo.BossDest + bossGeo.Facing.ToDirection() * 3f, Colors.Safe);
            module.Arena.TextWorld(bossGeo.BossDest, "Boss", Colors.Safe, 12f);
        }
    }

    // destination circle (red while dragging, green once the boss is in position), drag line,
    // facing tick, and the acting tank's stand spot
    private static void DrawBossDirective(BossModule module, CoordinationValue v)
    {
        var boss = module.PrimaryActor;
        var actingSlot = module.Raid.FindSlot(boss.TargetID);
        if (actingSlot < 0)
        {
            // mirror CoordinationManager.ApplyBossLane: fall back to the assigned MT, not the local player
            var spa = Service.Config.Get<PartyRolesConfig>().SlotsPerAssignment(module.Raid);
            actingSlot = spa.Length > 0 ? spa[(int)PartyRolesConfig.Assignment.MT] : -1;
        }
        var tankPos = (actingSlot >= 0 ? module.Raid[actingSlot] : null)?.Position ?? boss.Position;
        if (CoordinationResolve.ResolveHoldAt(v, module, tankPos) is not { } g)
            return;

        var color = g.InPosition ? Colors.Safe : Colors.Danger;
        module.Arena.AddCircle(g.BossDest, g.Tolerance, color, 2f);
        module.Arena.AddLine(boss.Position, g.BossDest, color);
        module.Arena.AddLine(g.BossDest, g.BossDest + g.Facing.ToDirection() * 3f, color);
        module.Arena.TextWorld(g.BossDest, "Boss", color, 12f);
        module.Arena.AddCircle(g.TankSpot, 1f, Colors.Safe);
    }

    private static void DrawZoneOutline(BossModule module, CoordinationResolve.ZoneGeometry g, uint color)
    {
        if (g.FullCircle)
        {
            if (g.RMin > 0)
                module.Arena.AddCircle(g.Anchor, g.RMin, color);
            if (g.RMax < CoordinationResolve.DefaultZoneOuter)
                module.Arena.AddCircle(g.Anchor, g.RMax, color);
        }
        else
        {
            module.Arena.AddDonutCone(g.Anchor, g.RMin, Math.Min(g.RMax, CoordinationResolve.DefaultZoneOuter), g.CenterDir, g.HalfWidth, color);
        }
    }
}
