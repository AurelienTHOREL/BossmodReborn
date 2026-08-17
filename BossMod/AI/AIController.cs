using Dalamud.Game.ClientState.Conditions;

namespace BossMod.AI;

// utility for simulating user actions based on AI decisions:
// - navigation
// - using actions safely (without spamming, not in cutscenes, etc)
sealed class AIController(WorldState ws, ActionManagerEx amex, MovementOverride movement)
{
    public WPos? NaviTargetPos;
    public float? NaviTargetVertical;
    public bool AllowInterruptingCastByMovement;
    public bool UseTeleport; // teleport mode active this frame: TeleportTo replaces walk input entirely
    public bool ForceTeleport; // danger deadline reached: teleport now even mid-cast
    public bool HoldTeleport; // standing in a pending-but-not-imminent zone: stand still, don't TP yet
    public bool ForceCancelCastOtherAI;
    public bool ForceCancelCastMechanicAI;

    private readonly ActionManagerEx _amex = amex;
    private readonly MovementOverride _movement = movement;

    public bool IsVerticalAllowed => Service.Condition[ConditionFlag.InFlight];
    public Angle CameraFacing => (Camera.Instance?.CameraAzimuth ?? 0f).Radians() + 180f.Degrees();
    public Angle CameraAltitude => (Camera.Instance?.CameraAltitude ?? 0f).Radians();

    public void Clear()
    {
        NaviTargetPos = null;
        NaviTargetVertical = null;
        AllowInterruptingCastByMovement = false;
        UseTeleport = false;
        ForceTeleport = false;
        HoldTeleport = false;
        ForceCancelCastOtherAI = false;
        ForceCancelCastMechanicAI = false;
    }

    public void SetFocusTarget(Actor? actor)
    {
        if (Service.TargetManager.FocusTarget?.EntityId != actor?.InstanceID)
        {
            Service.TargetManager.FocusTarget = actor != null ? Service.ObjectTable.SearchById((uint)actor.InstanceID) : null;
        }
    }

    public void Update(Actor? player, AIHints hints, DateTime now)
    {
        if (player == null || player.IsDead || ws.Party.Members[PartyState.PlayerSlot].InCutscene)
        {
            return;
        }

        Vector3? desiredPosition = null;

        // TODO this checks whether movement keys are pressed, we need a better solution
        var moveRequested = _movement.IsMoveRequested();
        var castInProgress = player.CastInfo != null && !player.CastInfo.EventHappened;

        // teleport mode: replace walk input with a position write. User keyboard input always wins.
        // Gate on the same cast-interruption signal walking uses - it clears at the slidecast window,
        // which is the uptime-optimal release point for casters. ForceTeleport (danger deadline)
        // overrides the cast gate; HoldTeleport (pending zone, not yet imminent) delays for uptime.
        if (UseTeleport)
        {
            // the AI cancel flags are false in TP mode today (gaze/pyretic disables TP mode), but keep
            // the cancel path live in case a future branch sets both flags
            hints.ForceCancelCastMechanic |= ForceCancelCastMechanicAI && castInProgress;
            hints.ForceCancelCastOther |= ForceCancelCastOtherAI && castInProgress;
            if (NaviTargetPos != null && !moveRequested && (NaviTargetPos.Value - player.Position).LengthSq() > 0.04f
                && (ForceTeleport || !HoldTeleport && !_amex.MoveMightInterruptCast))
            {
                _amex.TeleportTo(NaviTargetPos.Value.ToVec3(NaviTargetVertical != null && IsVerticalAllowed ? NaviTargetVertical.Value : player.PosRot.Y));
            }
            return; // never emit walk input in teleport mode
        }
        var forbidMovement = moveRequested || !AllowInterruptingCastByMovement && _amex.MoveMightInterruptCast;
        if (NaviTargetPos != null && !forbidMovement && (NaviTargetPos.Value - player.Position).LengthSq() > 0.001f)
        {
            desiredPosition = NaviTargetPos.Value.ToVec3(NaviTargetVertical != null && IsVerticalAllowed ? NaviTargetVertical.Value : player.PosRot.Y);
        }
        else
        {
            hints.ForceCancelCastMechanic = ForceCancelCastMechanicAI && castInProgress;
            hints.ForceCancelCastOther = ForceCancelCastOtherAI && castInProgress;
        }

        if (hints.ForcedMovement == null && desiredPosition != null)
        {
            hints.ForcedMovement = desiredPosition.Value - player.PosRot.XYZ();
        }
    }
}
