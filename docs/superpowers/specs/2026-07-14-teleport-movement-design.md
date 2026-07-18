# Teleport Movement Mode for AI Pathfinding — Design

Date: 2026-07-14
Status: approved

## Problem

AI movement (AIBehaviour → AIController) walks the character to the pathfinding
destination. Walking costs uptime two ways:

- A caster must interrupt its cast (or be blocked from moving) whenever the AI
  decides to reposition.
- A melee starts walking out of a telegraphed AOE as soon as pathfinding finds a
  safe cell, abandoning melee range earlier than necessary.

The plugin already has a raw teleport primitive (`ActionManagerEx.TeleportTo`,
a `SetPosition` write) used by the coordination movement lane
(`CoordinationValue.Teleport`) and by `MultiboxPositionalTp`. The multibox
dashboard even has a "TP On/Off" button toggling `AIController.UseTeleport` —
but that field is never read. This feature wires that intent for real: replace
walking with teleports in AI movement, timed for maximum uptime.

## Decisions (user-confirmed)

- **Scope**: global AI toggle in `AIConfig`, applies wherever AIBehaviour drives
  movement (main + alts). The coordination per-directive `Teleport` flag stays
  unchanged.
- **Dodge timing**: teleport fires 0.3 s before the danger at the current
  position activates (fixed constant, no config knob).
- **Cast vs survival**: if a cast would still be in progress at the danger
  deadline, teleport anyway.
- **Range/goal movement (no danger)**: teleport as soon as movement wouldn't
  clip a cast; melee with no cast teleports immediately.

## Design

### Config & control

- `AIConfig.UseTeleportMovement` (bool, default false), displayed on the
  Automovement config page with a tooltip warning that this is a raw position
  write (same risk class as click-TP / positional-TP).
- `AIController.UseTeleport` (existing field) becomes the per-frame *effective*
  switch. `AIBehaviour` sets it each frame:
  `config.UseTeleportMovement && player.InCombat` — out-of-combat follow keeps
  walking.
- New `/bmrai tpmove on|off` subcommand toggles the config, so the toggle can be
  pushed to alts via the existing one-shot multibox command channel.
- The multibox dashboard "TP On/Off" button is rewired to toggle
  `AIConfig.UseTeleportMovement` instead of the (previously dead) controller
  field. Its existing broadcast pulse semantics are left unchanged.

### Decision logic — AIBehaviour.UpdateMovement (when to fire)

- Compute `timeToDanger`: minimum `(activation − now)` over
  `hints.ForbiddenZones` whose `shapeDistance(player.Position) <= 0`; a zone
  with default activation is live now → 0. This is tighter than
  `NavigationDecision.LeewaySeconds`, which subtracts walking time that
  teleporting doesn't need.
- **Danger pending at current spot** (melee dodge case): keep
  `NaviTargetPos` pointed at the destination but do not walk; set
  `ctrl.ForceTeleport = timeToDanger <= 0.3s`. Until then the character stands
  still and keeps attacking.
- **No danger, destination far** (range/goal case): teleport as soon as the
  cast gate opens. The gate is the existing
  `ActionManagerEx.MoveMightInterruptCast`, which clears at the *slidecast
  window* — strictly better than waiting for cast end, with zero loss.
- Sprint queueing is skipped in TP mode.
- Misdirection branch: TP mode bypasses the misdirection walking constraints
  (position writes ignore forced movement direction) and teleports via the
  normal path.
- Gaze/pyretic imminent branch: unchanged — no teleport. A position write is
  server-visible movement and would likely proc pyretic.

### Execution — AIController.Update (how it fires)

- New `public bool ForceTeleport` field alongside `UseTeleport`; both cleared in
  `Clear()`.
- If `UseTeleport` and `NaviTargetPos` is set and beyond a small epsilon:
  instead of writing `hints.ForcedMovement` (walk input), call
  `_amex.TeleportTo(dest)`.
  - Cast gating reuses the existing `forbidMovement` computation;
    `ForceTeleport` overrides it.
  - `IsMoveRequested()` (user keyboard input) always suppresses auto-TP — never
    fight the human, even at the danger deadline.
- Re-teleport self-limits: after a snap, distance to destination ≈ 0 until the
  destination moves, so no per-frame TP spam and no explicit cooldown needed.

### Interplay

- `MultiboxPositionalTp` clears `NaviTargetPos` on frames it fires — no
  conflict.
- Coordination-lane `Teleport` directives snap before AI movement runs; AI then
  sees distance ≈ 0 and no-ops. Compatible.

## Testing

`dotnet build` must be clean. No unit-test harness exists for game-loop code;
in-game validation plan:

1. Caster mid-cast with pending AOE on current spot → cast completes (or
   reaches slidecast), TP fires ≤ 0.3 s before activation, no hit taken.
2. Melee inside a telegraph → keeps attacking until ~0.3 s before resolution,
   then snaps to the safe cell.
3. Boss repositions out of melee range, no danger → instant snap back into
   range (after slidecast window if casting).
4. Pyretic/gaze mechanics → no teleport fires while imminent.
5. Toggle off → behavior identical to current walking AI.
