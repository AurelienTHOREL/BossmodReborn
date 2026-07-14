# Teleport Movement Mode Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** AI movement teleports (raw `SetPosition`) instead of walking, timed for maximum uptime: casters move at the slidecast window, melees dodge 0.3 s before an AOE resolves.

**Architecture:** `AIBehaviour.UpdateMovement` decides *when* a teleport may fire (danger-deadline math from `AIHints.ForbiddenZones`) and communicates via three `AIController` flags (`UseTeleport`, `ForceTeleport`, `HoldTeleport`). `AIController.Update` executes: when teleport mode is on it calls `ActionManagerEx.TeleportTo` instead of emitting walk input. Spec: `docs/superpowers/specs/2026-07-14-teleport-movement-design.md`.

**Tech Stack:** C# 13 / .NET 9 Dalamud plugin. No unit-test harness exists for game-loop code — each task's verification is a clean build (`dotnet build`), final validation is the in-game test plan from the spec.

## Global Constraints

- Repo: `/Volumes/Data/Git/BossmodReborn`, branch `feat/coordination-planner-c`. The working tree has many unrelated modified files — `git add` ONLY the files named in each task, never `git add -A`.
- Build command: `dotnet build /Volumes/Data/Git/BossmodReborn/BossMod/BossMod.csproj 2>&1 | tail -5` — expected: `0 Error(s)` (warnings from unrelated files are pre-existing; introduce no new warnings in touched files).
- Commit messages: conventional commits, no attribution footer (disabled in this repo's user settings).
- Dodge margin is a fixed constant `0.3f` — no config knob.
- Match existing code style: file-scoped namespaces, explicit braces optional per surrounding code, no XML doc comments.

---

### Task 1: Config option + `/bmrai tpmove` command

**Files:**
- Modify: `BossMod/AI/AIConfig.cs` (add property after `MoveDelay`, line ~68)
- Modify: `BossMod/AI/AIManager.cs` (new switch case after `MOVEDELAY` case ~line 217-221; new handler method near `ToggleIdleWhileMounted` ~line 311)

**Interfaces:**
- Produces: `AIConfig.UseTeleportMovement` (public bool field, default false) — read by Task 3 (`AIBehaviour`) and Task 4 (dashboard button).

- [ ] **Step 1: Add config property**

In `BossMod/AI/AIConfig.cs`, after the `MoveDelay` property (line 67-68), add:

```csharp
    [PropertyDisplay("Use teleport instead of walking", tooltip: "Teleports (raw position write) to the movement destination instead of walking. Casters finish casts (moves at the slidecast window), melees dodge AOEs at the last moment. Only active in combat. Same detection risk as other teleport features - use at your own risk!")]
    public bool UseTeleportMovement = false;
```

- [ ] **Step 2: Add slash command case**

In `BossMod/AI/AIManager.cs`, in `OnCommand`, after the `MOVEDELAY` case block (ends line ~221), add:

```csharp
            case "TPMOVE":
                var cfgTpMove = _config.UseTeleportMovement;
                ToggleTeleportMovement(messageData);
                configModified = cfgTpMove != _config.UseTeleportMovement;
                break;
```

- [ ] **Step 3: Add handler method**

In `BossMod/AI/AIManager.cs`, after the `ToggleIdleWhileMounted` method, add (same pattern as `ToggleIdleWhileMounted`):

```csharp
    private void ToggleTeleportMovement(string[] messageData)
    {
        if (messageData.Length == 1)
        {
            _config.UseTeleportMovement = !_config.UseTeleportMovement;
        }
        else
        {
            switch (messageData[1].ToUpperInvariant())
            {
                case "ON":
                    _config.UseTeleportMovement = true;
                    break;
                case "OFF":
                    _config.UseTeleportMovement = false;
                    break;
                default:
                    if (_config.EchoToChat)
                    {
                        Service.ChatGui.Print($"[BMRAI] Unknown teleport movement command: {messageData[1]}");
                    }
                    return;
            }
        }
        if (_config.EchoToChat)
        {
            Service.ChatGui.Print($"[BMRAI] Teleport movement is now {(_config.UseTeleportMovement ? "enabled" : "disabled")}");
        }
    }
```

- [ ] **Step 4: Build**

Run: `dotnet build /Volumes/Data/Git/BossmodReborn/BossMod/BossMod.csproj 2>&1 | tail -5`
Expected: `0 Error(s)`

- [ ] **Step 5: Commit**

```bash
git add BossMod/AI/AIConfig.cs BossMod/AI/AIManager.cs
git commit -m "feat: add teleport movement config option and /bmrai tpmove command"
```

---

### Task 2: AIController teleport execution path

**Files:**
- Modify: `BossMod/AI/AIController.cs`

**Interfaces:**
- Consumes: `ActionManagerEx.TeleportTo(Vector3)` (exists, `Framework/ActionManagerEx.cs:170`).
- Produces: `AIController.ForceTeleport` and `AIController.HoldTeleport` (public bool fields) — set per-frame by Task 3. Existing `AIController.UseTeleport` becomes the effective per-frame switch (also set by Task 3). Semantics:
  - `UseTeleport` — teleport mode active this frame; suppresses ALL walk input emission.
  - `HoldTeleport` — player stands in a pending (not yet imminent) forbidden zone: stand still for uptime, do not TP yet.
  - `ForceTeleport` — danger deadline (≤0.3 s): TP now even if it would clip a cast.

- [ ] **Step 1: Add fields and clear them**

In `BossMod/AI/AIController.cs`, replace lines 10-14:

```csharp
    public WPos? NaviTargetPos;
    public float? NaviTargetVertical;
    public bool AllowInterruptingCastByMovement;
    public bool ForceCancelCast;
    public bool UseTeleport;
```

with:

```csharp
    public WPos? NaviTargetPos;
    public float? NaviTargetVertical;
    public bool AllowInterruptingCastByMovement;
    public bool ForceCancelCast;
    public bool UseTeleport; // teleport mode active this frame: TeleportTo replaces walk input entirely
    public bool ForceTeleport; // danger deadline reached: teleport now even mid-cast
    public bool HoldTeleport; // standing in a pending-but-not-imminent zone: stand still, don't TP yet
```

and extend `Clear()` (lines 23-29) to:

```csharp
    public void Clear()
    {
        NaviTargetPos = null;
        NaviTargetVertical = null;
        AllowInterruptingCastByMovement = false;
        ForceCancelCast = false;
        UseTeleport = false;
        ForceTeleport = false;
        HoldTeleport = false;
    }
```

- [ ] **Step 2: Add teleport branch to Update**

In `BossMod/AI/AIController.cs` `Update()`, after the `moveRequested` declaration (line 49) and before the `castInProgress` line, insert:

```csharp
        // teleport mode: replace walk input with a position write. User keyboard input always wins.
        // Gate on the same cast-interruption signal walking uses - it clears at the slidecast window,
        // which is the uptime-optimal release point for casters. ForceTeleport (danger deadline)
        // overrides the cast gate; HoldTeleport (pending zone, not yet imminent) delays for uptime.
        if (UseTeleport)
        {
            if (NaviTargetPos != null && !moveRequested && (NaviTargetPos.Value - player.Position).LengthSq() > 0.04f
                && (ForceTeleport || !HoldTeleport && !_amex.MoveMightInterruptCast))
            {
                _amex.TeleportTo(NaviTargetPos.Value.ToVec3(NaviTargetVertical != null && IsVerticalAllowed ? NaviTargetVertical.Value : player.PosRot.Y));
            }
            return; // never emit walk input or cast cancels in teleport mode
        }
```

Note: the gaze/pyretic path (`AIBehaviour.UpdateMovement`) sets `UseTeleport = false` (Task 3), so its `ForceCancelCast` handling still reaches the code below this branch.

- [ ] **Step 3: Build**

Run: `dotnet build /Volumes/Data/Git/BossmodReborn/BossMod/BossMod.csproj 2>&1 | tail -5`
Expected: `0 Error(s)`

- [ ] **Step 4: Commit**

```bash
git add BossMod/AI/AIController.cs
git commit -m "feat: teleport execution path in AIController"
```

---

### Task 3: AIBehaviour timing decision

**Files:**
- Modify: `BossMod/AI/AIBehaviour.cs` (`UpdateMovement`, lines 304-385; new private helper + constant)

**Interfaces:**
- Consumes: `AIController.UseTeleport` / `ForceTeleport` / `HoldTeleport` (Task 2 semantics above); `AIConfig.UseTeleportMovement` (Task 1); `AIHints.ForbiddenZones` — `List<(ShapeDistance shapeDistance, DateTime activation, ulong Source)>`, containment test is `shapeDistance.Contains(WPos)`, `activation == default` means active now.
- Produces: nothing consumed by later tasks.

- [ ] **Step 1: Add constant and danger-deadline helper**

In `BossMod/AI/AIBehaviour.cs`, after the `random` field (line 31), add:

```csharp
    private const float TeleportDodgeMargin = 0.3f; // teleport dodges fire this many seconds before the zone under our feet activates
```

After the `TrackMasterMovement` method (ends line 302), add:

```csharp
    // time until the player's current position becomes dangerous: min activation delay over forbidden
    // zones containing it (0 if already active), MaxValue if the spot is safe. Tighter than
    // NavigationDecision.LeewaySeconds, which budgets walking time a teleport doesn't need.
    private float TimeToDangerAt(WPos p)
    {
        var res = float.MaxValue;
        var now = WorldState.CurrentTime;
        var zones = autorot.Hints.ForbiddenZones;
        var count = zones.Count;
        for (var i = 0; i < count; ++i)
        {
            ref var z = ref zones.Ref(i);
            if (z.shapeDistance.Contains(p))
            {
                var t = Math.Max(0f, (float)(z.activation - now).TotalSeconds);
                if (t < res)
                    res = t;
            }
        }
        return res;
    }
```

- [ ] **Step 2: Wire flags in UpdateMovement**

In `UpdateMovement` (line 304), the method currently has three branches: gaze/pyretic (line 306), misdirection (line 313), normal (line 363). Apply these changes:

1. At the top of the method, before `if (gazeOrPyreticImminent)`, insert:

```csharp
        // effective teleport-mode switch: config + in combat only (out-of-combat follow keeps walking).
        // Gaze/pyretic keep the walking pipeline: a position write is server-visible movement and
        // would likely proc pyretic; the branch below drops movement and cancels casts as before.
        ctrl.UseTeleport = _config.UseTeleportMovement && player.InCombat && !gazeOrPyreticImminent;
        ctrl.ForceTeleport = false;
        ctrl.HoldTeleport = false;
```

2. Change the misdirection branch condition (line 313) from:

```csharp
        else if (misdirectionAngle != default && _naviDecision.Destination is WPos destination)
```

to (teleports ignore forced movement direction, so the normal branch handles misdirection in TP mode):

```csharp
        else if (!ctrl.UseTeleport && misdirectionAngle != default && _naviDecision.Destination is WPos destination)
```

3. In the normal branch (starts line 363), replace:

```csharp
            var toDest = _naviDecision.Destination != null ? _naviDecision.Destination.Value - player.Position : default;
            var distSq = toDest.LengthSq();
            ctrl.NaviTargetPos = WorldState.CurrentTime >= _navStartTime ? _naviDecision.Destination : null;
            ctrl.NaviTargetVertical = master != player ? master.PosRot.Y : null;
            ctrl.AllowInterruptingCastByMovement = player.CastInfo != null && _naviDecision.LeewaySeconds <= player.CastInfo.RemainingTime - 0.5d;
            ctrl.ForceCancelCast = false;
```

with:

```csharp
            var toDest = _naviDecision.Destination != null ? _naviDecision.Destination.Value - player.Position : default;
            var distSq = toDest.LengthSq();
            ctrl.NaviTargetPos = WorldState.CurrentTime >= _navStartTime ? _naviDecision.Destination : null;
            ctrl.NaviTargetVertical = master != player ? master.PosRot.Y : null;
            ctrl.ForceCancelCast = false;
            if (ctrl.UseTeleport)
            {
                // dodge case: current spot is inside a pending zone - stand still (keep uptime), snap at the margin.
                // safe spot: range/goal move - TP as soon as the cast gate opens (handled in AIController).
                var timeToDanger = TimeToDangerAt(player.Position);
                ctrl.ForceTeleport = timeToDanger <= TeleportDodgeMargin;
                ctrl.HoldTeleport = !ctrl.ForceTeleport && timeToDanger != float.MaxValue;
                ctrl.AllowInterruptingCastByMovement = false;
            }
            else
            {
                ctrl.AllowInterruptingCastByMovement = player.CastInfo != null && _naviDecision.LeewaySeconds <= player.CastInfo.RemainingTime - 0.5d;
            }
```

4. Gate the sprint queueing at the end of the branch (line 380) — replace:

```csharp
            if (player.InCombat ? _naviDecision.LeewaySeconds <= 0f && distSq > 25f : player != master && distSq > 400f)
```

with:

```csharp
            if (!ctrl.UseTeleport && (player.InCombat ? _naviDecision.LeewaySeconds <= 0f && distSq > 25f : player != master && distSq > 400f))
```

- [ ] **Step 3: Build**

Run: `dotnet build /Volumes/Data/Git/BossmodReborn/BossMod/BossMod.csproj 2>&1 | tail -5`
Expected: `0 Error(s)`

- [ ] **Step 4: Commit**

```bash
git add BossMod/AI/AIBehaviour.cs
git commit -m "feat: uptime-optimal teleport timing in AIBehaviour"
```

---

### Task 4: Rewire multibox dashboard TP button

**Files:**
- Modify: `BossMod/Multibox/MultiboxPositionEditor.cs` (lines 252-259)

**Interfaces:**
- Consumes: `AIConfig.UseTeleportMovement` (Task 1). The old target, `AIManager.Instance.Controller.UseTeleport`, is now driven per-frame by `AIBehaviour` (Task 3) and must not be poked directly.

- [ ] **Step 1: Rewire button to config**

In `BossMod/Multibox/MultiboxPositionEditor.cs`, replace lines 252-259:

```csharp
        var tpOn = AI.AIManager.Instance?.Controller.UseTeleport == true;
        ImGui.SameLine();
        if (ImGui.Button(tpOn ? "TP Off" : "TP On"))
        {
            if (AI.AIManager.Instance != null)
                AI.AIManager.Instance.Controller.UseTeleport = !tpOn;
            setCommandFlags((byte)(tpOn ? 0x40 : 0x20));
        }
```

with:

```csharp
        var aiCfg = Service.Config.Get<AI.AIConfig>();
        var tpOn = aiCfg.UseTeleportMovement;
        ImGui.SameLine();
        if (ImGui.Button(tpOn ? "TP Off" : "TP On"))
        {
            aiCfg.UseTeleportMovement = !tpOn;
            aiCfg.Modified.Fire();
            setCommandFlags((byte)(tpOn ? 0x40 : 0x20)); // broadcast pulse semantics unchanged (spec)
        }
```

- [ ] **Step 2: Build**

Run: `dotnet build /Volumes/Data/Git/BossmodReborn/BossMod/BossMod.csproj 2>&1 | tail -5`
Expected: `0 Error(s)`

- [ ] **Step 3: Commit**

```bash
git add BossMod/Multibox/MultiboxPositionEditor.cs
git commit -m "feat: multibox TP button toggles teleport movement config"
```

---

### Task 5: In-game validation (manual, user-driven)

No files. Walk through the spec's test plan in-game with `/bmrai tpmove on`:

- [ ] Caster mid-cast with pending AOE underfoot → cast completes/reaches slidecast, TP fires ≤0.3 s before activation, no hit.
- [ ] Melee inside a telegraph → keeps attacking until ~0.3 s before resolution, then snaps to safety.
- [ ] Boss leaves melee range with no danger → instant snap back into range (after slidecast if casting).
- [ ] Pyretic/gaze imminent → no teleport fires.
- [ ] `/bmrai tpmove off` → behavior identical to walking AI.
