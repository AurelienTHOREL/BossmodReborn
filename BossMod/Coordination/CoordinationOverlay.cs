using Dalamud.Bindings.ImGui;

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
    private static CoordinationPlanExecution? _replayExec;

    // entry currently open in the planner's properties popup; re-stamped every frame the popup draws,
    // so it expires by itself the frame after the popup closes
    private static CoordinationValue? _editedValue;
    private static Type? _editedEncounter;
    private static int _editedFrame = -1;

    public static void ShowEditedValue(CoordinationValue v, Type? encounter)
    {
        _editedValue = v;
        _editedEncounter = encounter;
        _editedFrame = ImGui.GetFrameCount();
    }

    public static void DrawArenaOverlay(BossModule module, int pcSlot, Actor pc)
    {
        DrawEditedValue(module, pc);

        var roles = Assignments.EffectiveAssignments.PerSlotPartial(module.Raid, module);

        // editor preview draws regardless of config (and on replay modules of the matching encounter):
        // the editor's preview checkbox is explicit intent
        if (PreviewTime is { } previewTime && PreviewPlan is { } previewPlan && previewPlan.Encounter == module.GetType())
        {
            if (_previewExec == null || _previewExec.Module != module || _previewExec.Plan != previewPlan)
                _previewExec = new(module, previewPlan);
            DrawPreview(module, pc, _previewExec, previewTime, roles);
            return;
        }
        _previewExec = null;

        var config = Service.Config.Get<CoordinationConfig>();
        if (!config.Enabled || !config.ShowOverlay)
            return;

        if (roles.Length == 0)
        {
            // TextScreen takes absolute screen coordinates; ScreenCenter/ScreenHalfSize are public (MiniArena.cs:45,49)
            module.Arena.TextScreen(module.Arena.ScreenCenter + new Vector2(0, -module.Arena.ScreenHalfSize - 20f), "Coordination: party roles unassigned", Colors.Danger);
            return;
        }

        // the manager's cache only tracks the live module (and is cleared while none is active);
        // replay windows draw their own module instances, so those get an overlay-local cache
        var exec = module == CoordinationManager.LiveModule ? CoordinationManager.GetExecution(module) : GetReplayExecution(module);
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
                // visual clamp only: tight acceptance radii (default 0.01) would draw an invisible dot
                module.Arena.ZoneCircleOutlineUnclipped(pos, Math.Max(0.5f, move.Value.Radius), color, isSelf ? 2f : 1f);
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

    private static void DrawPreview(BossModule module, Actor pc, CoordinationPlanExecution exec, float t, PartyRolesConfig.Assignment[] roles)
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
                var r = Math.Max(0.5f, move.Radius); // visual clamp for tight acceptance radii
                module.Arena.ZoneCircleOutlineUnclipped(pos, r, Colors.Safe);
                module.Arena.TextWorld(pos, role.ToString(), Colors.Safe, 12f);
                DrawWorldMarker(module, pc, pos, r, Colors.Safe);
            }

            if (exec.PreviewConstraintAt(role, t) is { } zone && CoordinationResolve.ResolveZoneGeometry(zone, module, near) is { } g)
            {
                var zoneColor = zone.Option == CoordinationDirective.KeepIn ? Colors.Safe : Colors.Danger;
                DrawZoneOutline(module, g, zoneColor);
                DrawWorldZone(module, pc, g, zoneColor);
            }
        }

        if (exec.PreviewBossAt(t) is { } bossVal && CoordinationResolve.ResolveHoldAt(bossVal, module, module.Center) is { } bossGeo)
        {
            module.Arena.ZoneCircleOutlineUnclipped(bossGeo.BossDest, bossGeo.Tolerance, Colors.Safe);
            module.Arena.AddLine(bossGeo.BossDest, bossGeo.BossDest + bossGeo.Facing.ToDirection() * 3f, Colors.Safe);
            module.Arena.TextWorld(bossGeo.BossDest, "Boss", Colors.Safe, 12f);
            DrawWorldMarker(module, pc, bossGeo.BossDest, bossGeo.Tolerance, Colors.Safe);
        }
    }

    // highlights the entry currently open in the planner popup on the radar and in the game world;
    // not gated on config - an open properties popup is explicit intent to see where the point lands
    private static void DrawEditedValue(BossModule module, Actor pc)
    {
        if (_editedValue is not { } v || ImGui.GetFrameCount() - _editedFrame > 1)
            return;
        if (_editedEncounter != null && _editedEncounter != module.GetType())
            return;

        var color = Colors.Vulnerable;
        if (v.Option.IsMovement() && CoordinationResolve.ResolvePosition(v, module, pc.Position) is { } pos)
        {
            var r = Math.Max(1f, v.Radius);
            module.Arena.ZoneCircleOutlineUnclipped(pos, r, color, 2f);
            module.Arena.AddLine(pos - new WDir(r, 0f), pos + new WDir(r, 0f), color);
            module.Arena.AddLine(pos - new WDir(0f, r), pos + new WDir(0f, r), color);
            module.Arena.TextWorld(pos, v.Option.ToString(), color, 12f);
            DrawWorldMarker(module, pc, pos, r, color);
        }
        else if (v.Option.IsConstraint() && CoordinationResolve.ResolveZoneGeometry(v, module, pc.Position) is { } g)
        {
            DrawZoneOutline(module, g, color);
            DrawWorldZone(module, pc, g, color);
        }
        else if (v.Option.IsBoss() && CoordinationResolve.ResolveHoldAt(v, module, pc.Position) is { } bg)
        {
            module.Arena.ZoneCircleOutlineUnclipped(bg.BossDest, bg.Tolerance, color, 2f);
            module.Arena.AddLine(bg.BossDest, bg.BossDest + bg.Facing.ToDirection() * 3f, color);
            module.Arena.TextWorld(bg.BossDest, "Boss", color, 12f);
            DrawWorldMarker(module, pc, bg.BossDest, bg.Tolerance, color);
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
            var spa = Assignments.EffectiveAssignments.SlotsPerAssignmentPartial(module.Raid, module);
            actingSlot = spa.Length > 0 ? spa[(int)PartyRolesConfig.Assignment.MT] : -1;
        }
        var tankPos = (actingSlot >= 0 ? module.Raid[actingSlot] : null)?.Position ?? boss.Position;
        if (CoordinationResolve.ResolveHoldAt(v, module, tankPos) is not { } g)
            return;

        var color = g.InPosition ? Colors.Safe : Colors.Danger;
        module.Arena.ZoneCircleOutlineUnclipped(g.BossDest, g.Tolerance, color, 2f);
        module.Arena.AddLine(boss.Position, g.BossDest, color);
        module.Arena.AddLine(g.BossDest, g.BossDest + g.Facing.ToDirection() * 3f, color);
        module.Arena.TextWorld(g.BossDest, "Boss", color, 12f);
        module.Arena.ZoneCircleOutlineUnclipped(g.TankSpot, 1f, Colors.Safe);
    }

    private static void DrawZoneOutline(BossModule module, CoordinationResolve.ZoneGeometry g, uint color)
    {
        switch (g.Shape)
        {
            case ZoneShape.Circle:
            case ZoneShape.Donut:
                if (g.RMin > 0)
                    module.Arena.ZoneCircleOutlineUnclipped(g.Anchor, g.RMin, color);
                if (g.RMax < CoordinationResolve.DefaultZoneOuter)
                    module.Arena.ZoneCircleOutlineUnclipped(g.Anchor, g.RMax, color);
                break;
            case ZoneShape.Rect:
                module.Arena.AddRect(g.Anchor, g.CenterDir.ToDirection(), g.RectLenFront, g.RectLenBack, g.RectHalfWidth, color);
                break;
            default: // Cone, DonutSector - no unclipped variant exists, so this outline is clipped to the arena border
                module.Arena.ZoneConeOutline(g.Anchor, g.RMin, Math.Min(g.RMax, CoordinationResolve.DefaultZoneOuter), g.CenterDir, g.HalfWidth, color);
                break;
        }
    }

    private static CoordinationPlanExecution? GetReplayExecution(BossModule module)
    {
        if (CoordinationManager.SelectedPlan(module.GetType()) is not { } plan)
        {
            _replayExec = null;
            return null;
        }
        if (_replayExec == null || _replayExec.Module != module || _replayExec.Plan != plan)
            _replayExec = new(module, plan);
        return _replayExec;
    }

    // in-game 3D marker: ground circle + vertical beacon, drawn at the local player's altitude;
    // suppressed for replay modules - their coordinates belong to the replayed zone, not the one we stand in
    private static void DrawWorldMarker(BossModule module, Actor pc, WPos pos, float radius, uint color)
    {
        if (module != CoordinationManager.LiveModule || Camera.Instance is not { } cam)
            return;
        var center = pos.ToVec3(pc.PosRot.Y);
        cam.DrawWorldCircle(center, radius, color, 2f);
        cam.DrawWorldLine(center, center + new Vector3(0f, 3f, 0f), color, 2f);
    }

    // in-game 3D outline of a constraint zone, mirroring DrawZoneOutline; suppressed for replay modules
    private static void DrawWorldZone(BossModule module, Actor pc, CoordinationResolve.ZoneGeometry g, uint color)
    {
        if (module != CoordinationManager.LiveModule || Camera.Instance is not { } cam)
            return;
        var center = g.Anchor.ToVec3(pc.PosRot.Y);
        switch (g.Shape)
        {
            case ZoneShape.Circle:
            case ZoneShape.Donut:
                if (g.RMin > 0)
                    cam.DrawWorldCircle(center, g.RMin, color, 2f);
                if (g.RMax < CoordinationResolve.DefaultZoneOuter)
                    cam.DrawWorldCircle(center, g.RMax, color, 2f);
                break;
            case ZoneShape.Rect:
            {
                var dir = g.CenterDir.ToDirection();
                var side = g.RectHalfWidth * dir.OrthoR();
                var front = g.Anchor + g.RectLenFront * dir;
                var back = g.Anchor - g.RectLenBack * dir;
                var y = pc.PosRot.Y;
                var c1 = (front + side).ToVec3(y);
                var c2 = (front - side).ToVec3(y);
                var c3 = (back - side).ToVec3(y);
                var c4 = (back + side).ToVec3(y);
                cam.DrawWorldLine(c1, c2, color, 2f);
                cam.DrawWorldLine(c2, c3, color, 2f);
                cam.DrawWorldLine(c3, c4, color, 2f);
                cam.DrawWorldLine(c4, c1, color, 2f);
                break;
            }
            default: // Cone, DonutSector
            {
                var rMax = Math.Min(g.RMax, CoordinationResolve.DefaultZoneOuter);
                DrawWorldArc(cam, center, g.RMin, g.CenterDir, g.HalfWidth, color);
                DrawWorldArc(cam, center, rMax, g.CenterDir, g.HalfWidth, color);
                var edge1 = (g.CenterDir - g.HalfWidth).ToDirection().ToVec3();
                var edge2 = (g.CenterDir + g.HalfWidth).ToDirection().ToVec3();
                cam.DrawWorldLine(center + g.RMin * edge1, center + rMax * edge1, color, 2f);
                cam.DrawWorldLine(center + g.RMin * edge2, center + rMax * edge2, color, 2f);
                break;
            }
        }
    }

    private static void DrawWorldArc(Camera cam, Vector3 center, float radius, Angle dir, Angle halfWidth, uint color)
    {
        if (radius <= 0)
            return;
        var numSegments = CurveApprox.CalculateCircleSegments(radius, halfWidth, 1 / 90f);
        var delta = halfWidth / numSegments;
        var prev = center + radius * (dir - halfWidth).ToDirection().ToVec3();
        for (var i = -numSegments + 1; i <= numSegments; ++i)
        {
            var curr = center + radius * (dir + delta * i).ToDirection().ToVec3();
            cam.DrawWorldLine(prev, curr, color, 2f);
            prev = curr;
        }
    }
}
