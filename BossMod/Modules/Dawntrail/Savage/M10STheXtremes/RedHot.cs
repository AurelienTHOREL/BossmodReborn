namespace BossMod.Dawntrail.Savage.M10STheXtremes;

public class VoidzoneShape(BossModule module, uint OID, AOEShape shape) : Components.GenericAOEs(module, default, "GTFO from voidzone!")
{
    public VoidzoneShape(BossModule module, uint OID, float radius) : this(module, OID, new AOEShapeCircle(radius)) { }
    public readonly AOEShape Shape = shape;

    public override ReadOnlySpan<AOEInstance> ActiveAOEs(int slot, Actor actor)
    {
        var aoes = new List<AOEInstance>();
        foreach (var source in GetVoidActors())
        {
            aoes.Add(new(Shape, source.Position, source.Rotation));
        }
        return CollectionsMarshal.AsSpan(aoes);
    }

    private ReadOnlySpan<Actor> GetVoidActors()
    {
        var enemies = Module.Enemies(OID);
        var enemySpan = CollectionsMarshal.AsSpan(enemies);
        var len = enemySpan.Length;

        if (len == 0)
            return [];

        List<Actor> voids = [];
        for (var i = 0; i < len; i++)
        {
            var enemy = enemySpan[i];
            if (enemy.EventState != 7)
            {
                voids.Add(enemy);
            }
        }

        return CollectionsMarshal.AsSpan(voids);
    }
}

sealed class FlameFloaterPuddle(BossModule module) : VoidzoneShape(module, (uint)OID.PuddleFlameFloater, new AOEShapeRect(60f, 4f));
sealed class AlleyOopInfernoPuddle(BossModule module) : VoidzoneShape(module, (uint)OID.PuddleAlleyOopInferno, 5f);
sealed class CutbackBlazePuddle(BossModule module) : VoidzoneShape(module, (uint)OID.PuddleCutbackBlaze, new AOEShapeCone(60f, 165f.Degrees()));
sealed class Pyrorotation(BossModule module) : Components.StackWithIcon(module, (uint)IconID.PyrorotationStack, (uint)AID.Pyrotation, 6f, 5d, 6, 8, 3);
sealed class PyrorotationPuddle(BossModule module) : VoidzoneShape(module, (uint)OID.PuddlePyrorotation, 6f);
sealed class BlastingSnapPuddle(BossModule module) : VoidzoneShape(module, (uint)OID.PuddleInsaneAirCone, new AOEShapeCone(60f, 22.5f.Degrees()));
sealed class HotImpact(BossModule module) : Components.CastSharedTankbuster(module, (uint)AID.HotImpact, 6f);
sealed class CutbackBlaze(BossModule module) : Components.CastCounter(module, (uint)AID.CutbackBlaze)
{
    private readonly DebuffTracker _debuff = module.FindComponent<DebuffTracker>()!;
    private readonly M10STheXtremesConfig _config = Service.Config.Get<M10STheXtremesConfig>();
    private bool _active;
    private WPos? _bossHold;

    // Measured against the 2026-08-22 pulls: the action rotation equals the bearing of the furthest
    // living player at the moment it resolves, to within 0.2 degrees in every clean cast - it is not
    // snapshotted at cast start, so there is no baiting a direction and then moving out of it. Living
    // players were hit at up to 160.3 degrees off-axis, which confirms the 330-degree shape: the only
    // safe ground is the narrow wedge directly opposite whoever is furthest out.
    private static readonly Angle CleaveHalfAngle = 165f.Degrees();
    private static readonly AOEShapeRect FlameFloaterShape = new(60f, 4f);
    private const float InfernoRadius = 5f;
    // clearance the boss needs from every voidzone before the tank stops dragging it
    public const float MinBossClearance = 3f;
    // how much a yalm of extra drag is worth against a yalm of extra clearance
    private const float PullBias = 0.25f;

    public override void Update()
    {
        // only the pre-cast pull needs this, and once the cleave is aimed the boss should stay put
        _bossHold = _active || NumCasts > 0 ? null : ComputeBossHold();
    }

    public override void DrawArenaBackground(int pcSlot, Actor pc)
    {
        if (!_active || GetFurthest() is not { } target)
            return;

        // tracks the live furthest player because the game does: this is what the cleave would look
        // like if it resolved now. don't make it AOE so the AI doesn't freak out - a 330-degree
        // forbidden zone leaves the pathfinder almost no map and it just stops moving.
        var dir = target.Position - Module.PrimaryActor.Position;
        if (dir.LengthSq() > 0.01f)
            Arena.ZoneCone(Module.PrimaryActor.Position, 0f, 60f, dir.ToAngle(), CleaveHalfAngle, Colors.AOE);
    }

    public override void DrawArenaForeground(int pcSlot, Actor pc)
    {
        if (!_config.EnableCutbackBlazeHints || NumCasts > 0 || Raid[pcSlot] is not { } player)
            return;

        if (IsTanking(player))
        {
            // what has to end up inside the circle is the boss, not the tank - the tank stands a
            // tank-distance past it to drag the boss in
            if (_bossHold is { } hold)
                Arena.ZoneCircleOutline(hold, HoldRadius, new SDCircle(hold, HoldRadius).Contains(Module.PrimaryActor.Position) ? Colors.Safe : Colors.Danger, 2f);
            return;
        }

        var stack = StackSpot();
        Arena.ZoneCircleOutline(stack, StackRadius, new SDCircle(stack, StackRadius).Contains(pc.Position) ? Colors.Safe : Colors.Danger, 2f);
    }

    public override void AddHints(int slot, Actor actor, TextHints hints)
    {
        if (_active)
            hints.Add("Cleave hits everyone - stack for heals", false);
    }

    public override void OnCastStarted(Actor caster, ActorCastInfo spell)
    {
        if (spell.Action.ID == (uint)AID.CutbackBlazeCast)
            _active = true;
    }

    public override void OnEventCast(Actor caster, ActorCastEvent spell)
    {
        if (spell.Action.ID == WatchedAction)
        {
            NumCasts++;
            _active = false;
        }
    }

    public override void AddAIHints(int slot, Actor actor, PartyRolesConfig.Assignment assignment, AIHints hints)
    {
        base.AddAIHints(slot, actor, assignment, hints);

        if (!_config.EnableCutbackBlazeHints || NumCasts > 0)
            return;

        // the cleave aims at the furthest living player as it resolves, so no amount of moving gets
        // the party out of it - any plan that relocates the party relocates the cleave onto it. The
        // strat is to eat it stacked, which leaves the module two jobs: keep the cone origin out of
        // the fire, and keep the party together on clean ground so the healing lands.
        if (IsTanking(actor))
        {
            // an attraction goal cannot drag a boss: it loses to the uptime goal that wants the tank
            // stood in melee, and even if it won it would walk to the destination, leaving the boss a
            // tank-distance short of it. the engine pull idiom walks the tank past the destination at
            // high priority so the boss follows it in.
            if (!_active && _bossHold is { } hold)
                hints.GoalZones.Add(hints.PullTargetToLocation(Module.PrimaryActor, hold, HoldRadius));
            return;
        }

        // soft, but weighted past uptime so ranged actually come in - stacking costs nothing here,
        // since the cleave covers every distance anyway
        Assignments.AssignmentHintBridge.Apply(
            new Assignments.PlayerPlan(targetPos: StackSpot(), radius: StackRadius, weight: StackWeight), hints);
    }

    // the party gathers wherever the boss is being parked, which is the clearest ground the search
    // could find; once the boss is already clean that is simply the boss itself
    private WPos StackSpot() => _bossHold ?? Module.PrimaryActor.Position;

    // whoever actually holds aggro owns boss placement - more reliable than the MT role, and it means
    // the pull works with party roles left unconfigured
    private bool IsTanking(Actor actor) => Module.PrimaryActor.TargetID == actor.InstanceID;

    // Where the tank parks the boss for the cleave. The Flame Floater rects run the length of the
    // arena, and a cone origin sitting inside one leaves no reachable safe wedge at all. Scan a
    // coarse grid and take the clearest spot, biased towards where the boss already is so the tank
    // drags it as little as possible.
    private WPos? ComputeBossHold()
    {
        List<ShapeDistance> zones = [];
        AddVoidzones(zones, (uint)OID.PuddleFlameFloater, static v => FlameFloaterShape.Distance(v.Position, v.Rotation));
        AddVoidzones(zones, (uint)OID.PuddleAlleyOopInferno, static v => new SDCircle(v.Position, InfernoRadius));

        if (zones.Count == 0)
            return null;

        return ClearestHold(Arena.Center, Module.PrimaryActor.Position, zones);
    }

    public static WPos? ClearestHold(WPos center, WPos boss, List<ShapeDistance> zones)
    {
        if (Clearance(zones, boss) >= MinBossClearance)
            return null; // already parked on clean ground - no opinion, keep uptime

        WPos? best = null;
        var bestScore = float.MinValue;

        for (var x = -HoldSearchExtent; x <= HoldSearchExtent; x += HoldSearchStep)
        {
            for (var z = -HoldSearchExtent; z <= HoldSearchExtent; z += HoldSearchStep)
            {
                var candidate = center + new WDir(x, z);
                var clearance = Clearance(zones, candidate);
                if (clearance < MinBossClearance)
                    continue;

                var score = clearance - PullBias * (candidate - boss).Length();
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }
        }

        return best;
    }

    // 2f grid over the arena minus a 4f margin, so the boss never ends up jammed into a wall
    private const float HoldSearchExtent = 16f;
    private const float HoldSearchStep = 2f;
    private const float HoldRadius = 2f;
    // acceptance radius for the stack; loose enough that eight players all fit without shoving
    private const float StackRadius = 3f;
    // uptime goals top out around 3, so this has to clear that to bring ranged in
    private const float StackWeight = 6f;

    private void AddVoidzones(List<ShapeDistance> zones, uint oid, Func<Actor, ShapeDistance> shape)
    {
        var voids = Module.Enemies(oid);
        for (var i = 0; i < voids.Count; ++i)
        {
            var v = voids[i];
            // EventState 7 is a voidzone that has already expired
            if (v.EventState != 7)
                zones.Add(shape(v));
        }
    }

    private static float Clearance(List<ShapeDistance> zones, WPos p)
    {
        var clearance = float.MaxValue;
        for (var i = 0; i < zones.Count; ++i)
        {
            var d = zones[i].Distance(p);
            if (d < clearance)
                clearance = d;
        }
        return clearance;
    }

    private Actor? GetFurthest()
    {
        var party = Raid.WithSlot(false, true, true);
        var fires = _debuff.FirePlayers;

        if (fires.Any())
        {
            party = [.. party.IncludedInMask(fires)];
        }

        var len = party.Length;

        if (len == 0)
            return null;

        var source = Module.PrimaryActor;
        Actor? furthest = null;
        var furthestDistSq = float.MinValue;

        for (var i = 0; i < len; i++)
        {
            ref readonly var player = ref party[i].Item2;
            var distSq = (player.Position - source.Position).LengthSq();

            if (distSq > furthestDistSq)
            {
                furthestDistSq = distSq;
                furthest = player;
            }
        }
        return furthest;
    }
}
sealed class DiversDareRed(BossModule module) : Components.RaidwideCast(module, (uint)AID.DiversDareRed);
sealed class AlleyOopInferno(BossModule module) : Components.SpreadFromCastTargets(module, (uint)AID.AlleyOopInferno, 5f)
{
    private readonly DebuffTracker _debuff = module.FindComponent<DebuffTracker>()!;
    private readonly M10STheXtremesConfig _config = Service.Config.Get<M10STheXtremesConfig>();

    public enum State { None, AfterFlameFloater, Snaking, DeepVarial, SplitArena }
    public State CurrentState = State.None;

    // half-extent of the ring the party lines up on; 2f inside the 20f arena wall
    private const float WallInset = 18f;
    // spacing between adjacent players along the wall; spread radius is 5f, so 9f keeps puddles clear
    private const float WallSpacing = 9f;

    public override void DrawArenaForeground(int pcSlot, Actor pc)
    {
        base.DrawArenaForeground(pcSlot, pc);

        // the wall hug is a different plan from the assigned spread spots, and it is the only one
        // the AI toggle drives on its own - draw it for that toggle too, otherwise the AI walks the
        // player to the wall with nothing on the radar to explain where it is going
        if (CurrentState == State.AfterFlameFloater)
        {
            if ((_config.ShowFireAlleyOopHints || _config.EnableInfernoWallHugHints) && GetWallHugPlan(pcSlot) is { } wall)
                DrawSpot(pc, wall);
            return;
        }

        if (_config.ShowFireAlleyOopHints && GetTargetPosition(pcSlot) is { } hint)
            DrawSpot(pc, hint);
    }

    private void DrawSpot(Actor pc, (WPos Position, float Radius) spot)
    {
        var sd = new SDCircle(spot.Position, spot.Radius);
        Arena.ZoneCircleOutline(spot.Position, spot.Radius, sd.Contains(pc.Position) ? Colors.Safe : Colors.Danger);
    }

    public override void AddAIHints(int slot, Actor actor, PartyRolesConfig.Assignment assignment, AIHints hints)
    {
        base.AddAIHints(slot, actor, assignment, hints);

        // first set, right after Flame Floater: preposition along the wall before the spreads are even
        // assigned, so the puddles land at the edge instead of in the middle of the arena
        if (CurrentState == State.AfterFlameFloater)
        {
            if (_config.EnableInfernoWallHugHints && GetWallHugPlan(slot) is { } wall)
            {
                // soft: the exact slot matters far less than "not in the middle", and the Flame Floater
                // voidzones are already forbidden zones that must stay free to push the player around
                Assignments.AssignmentHintBridge.Apply(
                    new Assignments.PlayerPlan(targetPos: wall.Position, radius: wall.Radius), hints);
            }
            return;
        }

        if (!_config.EnableFireAlleyOopHints)
            return;

        // CurrentState latches to the last value the state machine set, so it can't gate the AI on its
        // own - without this the player would stay pinned to a resolved spot for the rest of the fight.
        // Deep Varial is instead gated on an active cleave inside GetTargetPosition, because the spreads
        // are only assigned just before that cast finishes.
        if (CurrentState != State.DeepVarial && Spreads.Count == 0)
            return;

        if (GetTargetPosition(slot) is not { } hint)
            return;

        // hard plan: the fire spreads have to be dropped on exact spots, so positioning wins over uptime.
        // the inverted circle composes with the AOE forbidden zones, so the AI can't path through danger.
        Assignments.AssignmentHintBridge.Apply(
            new Assignments.PlayerPlan(targetPos: hint.Position, radius: hint.Radius, hard: true), hints);
    }

    // single source of truth for the drawn wall-hug circle and its AI plan, so they can never disagree
    private (WPos Position, float Radius)? GetWallHugPlan(int pcSlot) => GetWallHugPosition(pcSlot) is { } wall ? (wall, WallHugRadius) : null;

    // acceptance radius for the wall slot; wide because "not in the middle" is what actually matters
    private const float WallHugRadius = 3f;

    // "Hug the Wall": line the party up along the arena edge on whichever side the Flame Floater
    // voidzones left clear. Derived from the puddles actually in the world rather than from the
    // configured strat, so it holds for either bait order and for whichever wall the boss started on.
    public WPos? GetWallHugPosition(int pcSlot)
    {
        var puddles = Module.Enemies((uint)OID.PuddleFlameFloater);
        if (puddles.Count == 0)
            return null; // no voidzones yet - nothing to hug away from, so no opinion

        var index = PartyIndex(pcSlot);
        if (index < 0)
            return null;

        var clearest = ClearestPerimeterOffset(puddles);
        if (clearest < 0f)
            return null;

        // fan the party out either side of the clearest point, in a fixed order so everyone
        // picks a different slot and the line stays stable frame to frame
        return PerimeterPoint(clearest + (index - 3.5f) * WallSpacing);
    }

    // scan the inset perimeter and return the offset whose closest voidzone is furthest away
    private float ClearestPerimeterOffset(List<Actor> puddles)
    {
        var rect = new AOEShapeRect(60f, 4f);
        var perimeter = 8f * WallInset;
        var best = -1f;
        var bestClearance = float.MinValue;

        for (var offset = 0f; offset < perimeter; offset += 2f)
        {
            var p = PerimeterPoint(offset);
            var clearance = float.MaxValue;

            for (var i = 0; i < puddles.Count; ++i)
            {
                var puddle = puddles[i];
                // positive distance means outside the voidzone; take the tightest one
                var d = rect.Distance(puddle.Position, puddle.Rotation).Distance(p);
                if (d < clearance)
                    clearance = d;
            }

            if (clearance > bestClearance)
            {
                bestClearance = clearance;
                best = offset;
            }
        }

        // every candidate is inside a voidzone - let the plain forbidden zones sort it out
        return bestClearance <= 0f ? -1f : best;
    }

    private WPos PerimeterPoint(float offset) => PerimeterPoint(Arena.Center, WallInset, offset);

    // walk the square inset by 'inset', starting at its north-west corner and going clockwise.
    // offsets wrap in both directions, so callers can hand it negative values without clamping.
    public static WPos PerimeterPoint(WPos center, float inset, float offset)
    {
        var side = 2f * inset;
        var perimeter = 4f * side;
        offset -= MathF.Floor(offset / perimeter) * perimeter; // wrap into [0, perimeter)

        var min = -inset;
        return offset < side ? new WPos(center.X + min + offset, center.Z + min)
            : offset < 2f * side ? new WPos(center.X + inset, center.Z + min + (offset - side))
            : offset < 3f * side ? new WPos(center.X + inset - (offset - 2f * side), center.Z + inset)
            : new WPos(center.X + min, center.Z + inset - (offset - 3f * side));
    }

    // stable 0-7 ordering so each player claims a distinct slot along the wall
    private int PartyIndex(int pcSlot)
        => EffectiveSlotsPerAssignment().Length == 0 ? -1 : WallSlot(EffectiveAssignment(Raid.Members[pcSlot].ContentId));

    // Where each role sits along the line. The main tank drags the boss with it, so it takes the slot
    // nearest the clearest point and the melee flank it one spacing either side - that is as close as
    // uptime can get while the puddles still have to stay 9f apart. Healers and ranged, who lose
    // nothing by standing off, take the long ends.
    public static int WallSlot(PartyRolesConfig.Assignment assignment) => assignment switch
    {
        PartyRolesConfig.Assignment.R1 => 0,
        PartyRolesConfig.Assignment.H1 => 1,
        PartyRolesConfig.Assignment.M2 => 2,
        PartyRolesConfig.Assignment.MT => 3,
        PartyRolesConfig.Assignment.M1 => 4,
        PartyRolesConfig.Assignment.OT => 5,
        PartyRolesConfig.Assignment.H2 => 6,
        PartyRolesConfig.Assignment.R2 => 7,
        _ => -1
    };

    // single source of truth for the drawn circle and the AI plan, so they can never disagree
    private (WPos Position, float Radius)? GetTargetPosition(int pcSlot)
    {
        // targetted just before deep varial finishes casting; don't use active spreads
        if (CurrentState == State.None)
            return null;

        if (CurrentState != State.DeepVarial)
            return GetTargetPosition(pcSlot, null, null);

        var deepvarial = Module.FindComponent<DeepVarial>();
        if (deepvarial == null)
            return null;

        var cleaves = deepvarial.ActiveCasters;
        return cleaves.Length == 0 ? null : GetTargetPosition(pcSlot, cleaves[0].Origin, cleaves[0].Rotation);
    }

    private (WPos Position, float Radius)? GetTargetPosition(int pcSlot, WPos? varialOrigin, Angle? varialRotation)
    {
        var firePlayers = _debuff.FirePlayers;
        if (firePlayers.Any())
        {
            if (!firePlayers[pcSlot])
                return null;
        }

        var assignment = EffectiveAssignment(Raid.Members[pcSlot].ContentId);
        if (assignment == PartyRolesConfig.Assignment.Unassigned)
            return null;

        var role = assignment switch
        {
            PartyRolesConfig.Assignment.MT or PartyRolesConfig.Assignment.OT => 0,
            PartyRolesConfig.Assignment.M1 or PartyRolesConfig.Assignment.M2 => 1,
            PartyRolesConfig.Assignment.H1 or PartyRolesConfig.Assignment.H2 => 2,
            PartyRolesConfig.Assignment.R1 or PartyRolesConfig.Assignment.R2 => 3,
            _ => -1
        };

        // no known role -> no position opinion, rather than pinning the AI to the arena origin
        if (role == -1)
            return null;

        var radius = CurrentState switch
        {
            State.Snaking => 1.5f,
            State.DeepVarial => 1f,
            State.SplitArena => 2f,
            _ => 0f
        };

        if (CurrentState == State.Snaking)
        {
            // After snaking
            // Hector -> M R T H in 2x2 box next to wall
            // JP -> R T M H top-down single column along wall
            // both NA and JP resolve fire on east side

            if (_config.HintOption == Strategy.Hector)
            {
                // 1f from edge, 6f apart
                var row = role is 0 or 2 ? 1 : 0;
                var col = role is 2 or 3 ? 1 : 0;
                var origin = new WPos(113f, 97f);
                return (origin + new WDir(col * 6f, row * 6f), radius);
            }
            else
            {
                var origin = new WPos(119f, 93f);
                var mult = role == 3 ? 0 : role + 1;
                return (origin + new WDir(0f, mult * 6f), radius);
            }
        }
        else if (CurrentState == State.DeepVarial)
        {
            if (varialOrigin == null || varialRotation == null)
                return null;

            // Deep Varial
            // Hector -> T M H R from boss, R on other wall
            // JP -> T M H R from boss, all on same wall as deep varial, much tighter

            if (_config.HintOption == Strategy.Hector)
            {
                // more leeway than JP, say 6.5f inbetween
                var targetPos = varialOrigin + varialRotation.Value.ToDirection() + new WDir(5f + (role < 3 ? role : 2) * 6.5f, 0f);
                if (role == 3)
                {
                    targetPos += varialRotation.Value.ToDirection() * 7f;
                }
                return (targetPos.Value, radius);
            }
            else
            {
                // T M H R -> AOE 5f radius, assume 1f from edge, say 5.5f inbetween -> 102.5f, 108f, 113.5f, 119f
                // leeway to move after deep varial resolves
                var targetPos = varialOrigin + varialRotation.Value.ToDirection() + new WDir(2.5f + role * 5.5f, 0f);
                return (targetPos.Value, radius);
            }
        }
        else
        {
            // NA and JP use same strat for split arena, static positions
            WPos targetPos = assignment switch
            {
                PartyRolesConfig.Assignment.R1 => new(81f, 82f),
                PartyRolesConfig.Assignment.MT => new(81f, 89f),
                PartyRolesConfig.Assignment.M1 => new(81f, 111f),
                PartyRolesConfig.Assignment.H1 => new(81f, 118f),
                PartyRolesConfig.Assignment.R2 => new(119f, 82f),
                PartyRolesConfig.Assignment.OT => new(119f, 89f),
                PartyRolesConfig.Assignment.M2 => new(119f, 111f),
                PartyRolesConfig.Assignment.H2 => new(119f, 118f),
                _ => default
            };
            return targetPos == default ? null : (targetPos, radius);
        }
    }
}
sealed class HotImpact2(BossModule module) : Components.CastSharedTankbuster(module, (uint)AID.HotImpact2, 6f);
sealed class HotAerial(BossModule module) : Components.GenericStackSpread(module)
{
    private readonly DebuffTracker _debuffs = module.FindComponent<DebuffTracker>()!;
    private bool _active = false;

    // TODO: jumps onto furthest player with firesnaking (or random if players dead?)
    // don't show all baits at once
    // only show baits if player has the right status
    // missing cutback 330 cone, not necessarily boss rotation? or just lag?
    // missing purorotation stack indicator
    public override void OnCastStarted(Actor caster, ActorCastInfo spell)
    {
        if (spell.Action.ID == (uint)AID.HotAeriaCast)
        {
            _active = true;
        }
    }

    public override void OnEventCast(Actor caster, ActorCastEvent spell)
    {
        if (spell.Action.ID == (uint)AID.HotAerial4)
        {
            _active = false;
            Spreads.Clear();
        }
    }

    public override void Update()
    {
        if (!_active)
            return;

        Spreads.Clear();

        var target = FindActorByDistance(false);
        if (target == null)
            return;

        Spreads.Add(new(target, 6f));
    }

    private Actor? FindActorByDistance(bool findClosest)
    {
        var fires = Raid.WithSlot(false, true, true).IncludedInMask(_debuffs.FirePlayers);
        var source = Module.PrimaryActor;
        Actor? selected = null;

        var bestDistance = findClosest ? float.MaxValue : float.MinValue;

        foreach (var (_, p) in fires)
        {
            var distSq = (p.Position - source.Position).LengthSq();
            var isBetter = findClosest ? distSq < bestDistance : distSq > bestDistance;

            if (isBetter)
            {
                bestDistance = distSq;
                selected = p;
            }
        }
        return selected;
    }
}
sealed class FreakyPyrotation(BossModule module) : Components.StackWithIcon(module, (uint)IconID.FreakyPyrotation, (uint)AID.FreakyPyrotation, 6f, 5f, 2, 2);
sealed class FlameFloaterSplit(BossModule module) : Components.SimpleAOEs(module, (uint)AID.FlameFloaterSplit, new AOEShapeRect(60f, 4f))
{
    public override void OnCastStarted(Actor caster, ActorCastInfo spell)
    {
        if (spell.Action.ID == (uint)AID.FlameFloaterSplitCast)
        {
            var origin = spell.LocXZ;
            var rotation = spell.Rotation;
            Casters.Add(new(Shape, origin, rotation, Module.CastFinishAt(spell), actorID: caster.InstanceID, shapeDistance: Shape.Distance(origin, rotation)));
        }
    }

    public override void OnEventCast(Actor caster, ActorCastEvent spell)
    {
        if (spell.Action.ID == WatchedAction)
        {
            Casters.Clear();
        }
    }
}
