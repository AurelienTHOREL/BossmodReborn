using BossMod.Assignments;

namespace BossMod.Dawntrail.Savage.M12S2Lindwurm;

// [Experimental] The §7 worked example: bridge Replication 2 staged clock positioning into the AI.
//
// Replication2Staging already tethers each player to an Understudy clone at a clock spot and draws
// the "grab correct tether" overlay, but it has no AddAIHints - so the AI is never driven to its
// assigned spot. This wraps that existing assignment in the shared Assignments layer: during the
// tether-grab window (player clones assigned, wurm tethers not yet locked) it drives each player to
// the world position of their assigned clone (its clock spot), as a hard inverted forbidden zone so
// the AI walks to and holds that spot. Reaching it is what lets the player take the correct tether.
//
// Purely additive and config-gated (off by default): when disabled the resolver reports inactive and
// the fight behaves exactly as before. Still needs in-game tuning (hard-vs-soft, acceptance radius,
// whether to target the matching wurm instead of the understudy) before it could default on.
sealed class Replication2StagingAssignment(BossModule module)
    : AssignedMechanic(module, new DelegateResolver(() => IsActive(module), (slot, _, _, _) => Resolve(module, slot)))
{
    private static bool IsActive(BossModule module)
        => Service.Config.Get<M12S2LindwurmConfig>().ExperimentalStagingAssignment
        && module.FindComponent<Replication2Staging>() is { PlayersAssigned: true, WurmsAssigned: false };

    private static PlayerPlan Resolve(BossModule module, int slot)
    {
        if (module.FindComponent<Replication2Staging>() is not { PlayersAssigned: true, WurmsAssigned: false } staging)
            return PlayerPlan.None;

        // the Understudy fixed-tethered to this player sits at the player's assigned clock spot;
        // its live position is that clock position (the module's Clockspot -> Angle -> WPos mapping)
        var clone = staging.PlayersBySlot[slot];
        return clone == null
            ? PlayerPlan.None
            : new PlayerPlan(targetPos: clone.Actor.Position, radius: 2f, hard: true);
    }
}
