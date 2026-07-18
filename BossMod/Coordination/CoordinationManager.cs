using BossMod.Assignments;

namespace BossMod.Coordination;

// central runtime: owns the plan database and applies the local player's active directive
// to AIHints each frame. Applied for the LOCAL slot only - every client runs the same shared
// plan and picks its own role's lane, so no client-to-client coordination is needed.
public static class CoordinationManager
{
    public static CoordinationPlanDatabase? Database { get; private set; }
    // the module the live game is running right now; replay windows draw other module instances,
    // and world-space (3D) overlay markers are only meaningful for the live one
    public static BossModule? LiveModule { get; private set; }
    // per-module cache (not a single slot): the arena overlay can ask for a replay window's
    // module while the live module is also being queried the same frame, and a single shared
    // slot would thrash between them. Pruned back to the live module's entry once it grows past
    // a handful of entries, so replay-window churn cannot grow this unbounded.
    private static readonly Dictionary<BossModule, CoordinationPlanExecution> _execCache = [];
    private const int MaxCachedExecutions = 4;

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

        // effective-assignment integration: the resolver asks us for the live remap; registering a
        // delegate (instead of the resolver referencing Coordination) keeps the dependency one-way
        EffectiveAssignments.RemapProvider = static m =>
            Service.Config.Get<CoordinationConfig>().Enabled && GetExecution(m) is { } exec ? exec.ActiveRemap() : RolePermutation.Identity;
    }

    public static CoordinationPlan? SelectedPlan(Type encounter)
    {
        var list = Database?.GetPlans(encounter);
        return list != null && list.SelectedIndex >= 0 && list.SelectedIndex < list.Plans.Count ? list.Plans[list.SelectedIndex] : null;
    }

    // cached execution for (module, selected plan); rebuilt when the module's plan changes. Also
    // used by the arena overlay, which can query a different (replay-window) module than the live
    // one in the same frame - a module with no selected plan just loses its own cache entry and
    // never disturbs any other module's.
    public static CoordinationPlanExecution? GetExecution(BossModule module)
    {
        var plan = SelectedPlan(module.GetType());
        if (plan == null)
        {
            _execCache.Remove(module);
            return null;
        }
        if (!_execCache.TryGetValue(module, out var existing) || existing.Plan != plan)
        {
            existing = new(module, plan);
            _execCache[module] = existing;
            PruneExecCache();
        }
        return existing;
    }

    // keeps the cache from growing unbounded across replay/UIDev module churn: once it exceeds
    // MaxCachedExecutions, drop everything but the current LiveModule's entry (if any)
    private static void PruneExecCache()
    {
        if (_execCache.Count <= MaxCachedExecutions)
            return;
        foreach (var m in _execCache.Keys.ToList())
            if (m != LiveModule)
                _execCache.Remove(m);
    }

    // called once per frame after boss module components have populated hints
    public static void Apply(BossModule? module, AIHints hints, ActionManagerEx? amex = null)
    {
        LiveModule = module;
        UpdateDiveEnd(ApplyDirectives(module, hints, amex), amex);
    }

    // applies the local player's directives to hints; returns the player if a DiveEnd utility
    // directive is active for them this frame (null on every other path, so the invuln releases)
    private static Actor? ApplyDirectives(BossModule? module, AIHints hints, ActionManagerEx? amex)
    {
        var config = Service.Config.Get<CoordinationConfig>();
        if (module == null || !config.Enabled)
        {
            // no active module - safe point to reclaim the whole cache rather than wait for it to
            // grow past MaxCachedExecutions on replay/UIDev churn
            if (module == null)
                _execCache.Clear();
            return null;
        }

        var exec = GetExecution(module);
        if (exec == null)
            return null;

        var roles = EffectiveAssignments.PerSlotPartial(module.Raid, module);
        if (roles.Length == 0)
            return null; // roles unassigned/duplicated; the arena overlay surfaces this

        var player = module.Raid[PartyState.PlayerSlot];
        if (player == null || player.IsDead)
            return null;

        var role = roles[PartyState.PlayerSlot];
        if (exec.ActiveMovement(role) is { } active && CoordinationResolve.ResolvePosition(active.Value, module, player.Position) is { } pos)
        {
            var dest = pos + GetJitter(active.Value);
            if (active.Value.Teleport)
            {
                // snap to the spot while outside the acceptance radius; re-snaps if the anchor moves.
                // radius floor prevents per-frame TP jitter on moving anchors (boss/party frames)
                var r = Math.Max(0.5f, active.Value.Radius);
                if (amex != null && (player.Position - dest).LengthSq() > r * r)
                    amex.TeleportTo(dest.ToVec3(player.PosRot.Y));
            }
            else
            {
                var now = module.WorldState.CurrentTime;
                // safety wins: never *pin* (hard) onto a spot already inside a live mechanic - that
                // would forbid every cell around it and strand the AI in the AOE. Degrade to a soft
                // attractor so it keeps dodging and only drifts on-assignment while the spot is safe.
                var hard = active.Value.Hard && !SpotInLiveForbiddenZone(hints, dest, now);
                var playerPlan = new PlayerPlan(
                    targetPos: dest,
                    radius: active.Value.Radius,
                    activation: now.AddSeconds(active.ExpireIn),
                    hard: hard,
                    weight: active.Value.Weight);
                AssignmentHintBridge.Apply(playerPlan, hints);
            }
        }

        if (exec.ActiveConstraint(role) is { } constraint && CoordinationResolve.ResolveZone(constraint.Value, module, player.Position) is { } zone)
            hints.AddForbiddenZone(zone); // immediate activation: in force for the whole active window

        if (config.EnableBossLane)
            ApplyBossLane(module, hints, exec);

        return config.EnableDiveEnd && exec.ActiveUtility(role) != null ? player : null;
    }

    // edge-triggered DiveEnd invuln (same command sequence as the multibox 'mbox de' pulse):
    // asserted while a utility-lane window is active, released the frame it stops being - including
    // death, wipe, plan deselection and module teardown, since ApplyDirectives returns null there
    private static bool _diveEndActive;

    private static void UpdateDiveEnd(Actor? player, ActionManagerEx? amex)
    {
        var want = player != null;
        if (amex == null || want == _diveEndActive)
            return;
        _diveEndActive = want;
        if (want)
        {
            if (!amex.BlockTerritoryTransport) // already invulnerable (manual/multibox toggle): don't re-send, but release at window end
            {
                amex.BlockTerritoryTransport = true;
                amex.ExecuteCommandComplexLocation(ExecuteCommandComplexFlag.DiveEnd, new Vector3(player!.PosRot.X, player.PosRot.Y, player.PosRot.Z));
                Service.Log("[Coordination] DiveEnd invuln enabled by plan");
            }
        }
        else if (amex.BlockTerritoryTransport)
        {
            amex.BlockTerritoryTransport = false;
            amex.ExecuteCommand(201, 0);
            Service.Log("[Coordination] DiveEnd invuln released by plan");
        }
    }

    // random destination offset, rolled ONCE per directive activation (keyed on the value instance) -
    // a fresh roll each frame would make the pathfinding target dance and the teleport re-snap forever.
    // uniform over the disc of radius RandomRadius (sqrt-distributed distance)
    private static CoordinationValue? _jitterSource;
    private static WDir _jitterOffset;

    private static WDir GetJitter(CoordinationValue v)
    {
        if (!v.Randomize)
            return default;
        if (!ReferenceEquals(_jitterSource, v))
        {
            _jitterSource = v;
            var dist = Math.Max(0f, v.RandomRadius) * MathF.Sqrt(Random.Shared.NextSingle());
            _jitterOffset = (Random.Shared.NextSingle() * 360f).Degrees().ToDirection() * dist;
        }
        return _jitterOffset;
    }

    // true if 'p' sits inside a forbidden zone that is already live (or imminent within the
    // pathfinder's activation cushion) - pinning the player there would trap them in a mechanic.
    // Apply runs after boss components populate hints, so ForbiddenZones here are the encounter AOEs.
    private static bool SpotInLiveForbiddenZone(AIHints hints, WPos p, DateTime now)
    {
        var cutoff = now.AddSeconds(Pathfinding.NavigationDecision.ActivationTimeCushion);
        foreach (var (shape, activation, _) in hints.ForbiddenZones)
            if (activation <= cutoff && shape.Contains(p))
                return true;
        return false;
    }

    // boss lane (HoldAt, spec par.5.1): every client computes the intent (feeds Enemy.DesiredPosition/
    // DesiredRotation for the visualizer and overlay), but only the acting tank's client - the player
    // the boss currently targets, or the assigned MT before pull - emits movement hints.
    private static void ApplyBossLane(BossModule module, AIHints hints, CoordinationPlanExecution exec)
    {
        if (exec.ActiveBoss() is not { } active)
            return;

        var boss = module.PrimaryActor;
        var actingSlot = module.Raid.FindSlot(boss.TargetID);
        if (actingSlot < 0)
        {
            // boss target is not a party member (pre-pull, downtime, NPC/pet target): the assigned MT pre-positions
            var spa = EffectiveAssignments.SlotsPerAssignmentPartial(module.Raid, module);
            actingSlot = spa.Length > 0 ? spa[(int)PartyRolesConfig.Assignment.MT] : -1;
        }
        if (actingSlot < 0)
            return;

        var actingTank = module.Raid[actingSlot];
        if (actingTank == null || actingTank.IsDead)
            return;

        if (CoordinationResolve.ResolveHoldAt(active.Value, module, actingTank.Position) is not { } g)
            return;

        // publish the intent on every client - the debug visualizer and future consumers see it
        if (hints.FindEnemy(boss) is { } enemy)
        {
            enemy.DesiredPosition = g.BossDest;
            enemy.DesiredRotation = g.Facing;
        }

        if (actingSlot != PartyState.PlayerSlot)
            return;

        if (!g.InPosition)
        {
            // drag phase: walk toward a point past the destination so the boss follows
            hints.GoalZones.Add(hints.PullTargetToLocation(boss, g.BossDest, g.Tolerance));
        }
        else
        {
            // hold phase: stand on the facing bearing so the boss stays put and faces the resolved direction
            AssignmentHintBridge.Apply(new PlayerPlan(targetPos: g.TankSpot, radius: 1f, hard: true), hints);
        }
    }
}
