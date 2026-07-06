namespace BossMod.Autorotation.xan;

public abstract class AIBase<TValues>(RotationModuleManager manager, Actor player) : TypedRotationModule<TValues>(manager, player) where TValues : struct
{
    internal bool Unlocked<AID>(AID aid) where AID : Enum => ActionUnlocked(ActionID.MakeSpell(aid));
    internal float NextChargeIn<AID>(AID aid) where AID : Enum => NextChargeIn(ActionID.MakeSpell(aid));
    internal float NextChargeIn(ActionID action) => ActionDefinitions.Instance[action]!.ReadyIn(World.Client.Cooldowns, World.Client.DutyActions);

    internal static ActionID Spell<AID>(AID aid) where AID : Enum => ActionID.MakeSpell(aid);

    // note "in combat" check here, as deep dungeon enemies can randomly cast interruptible spells out of combat - interjecting causes aggro
    internal bool ShouldInterrupt(AIHints.Enemy e) => e.Actor.InCombat && e.ShouldBeInterrupted;
    internal bool ShouldStun(AIHints.Enemy e) => e.Actor.InCombat && e.ShouldBeStunned;

    internal int NumEnemiesAutoingMe
    {
        get
        {
            var targets = Hints.PotentialTargets;
            var len = targets.Count;
            var count = 0;
            for (var i = 0; i < len; ++i)
            {
                var x = targets[i];
                if (x.Actor.CastInfo == null && x.Actor.TargetID == Player.InstanceID && Player.DistanceToHitbox(x.Actor) <= 6)
                {
                    ++count;
                }
            }
            return count;
        }
    }

    private readonly List<DateTime> _raidwides = [];
    internal List<DateTime> Raidwides
    {
        get
        {
            _raidwides.Clear();
            var pd = Hints.PredictedDamage;
            var count = pd.Count;
            for (var i = 0; i < count; ++i)
            {
                var d = pd[i];
                if (d.Type is AIHints.PredictedDamageType.Raidwide or AIHints.PredictedDamageType.Shared)
                {
                    _raidwides.Add(d.Activation);
                }
            }
            return _raidwides;
        }
    }

    private readonly List<(Actor, DateTime)> _tankbusters = [];
    internal List<(Actor, DateTime)> Tankbusters
    {
        get
        {
            _tankbusters.Clear();
            var pd = Hints.PredictedDamage;
            var count = pd.Count;
            for (var i = 0; i < count; ++i)
            {
                var d = pd[i];
                if (d.Type != AIHints.PredictedDamageType.Tankbuster)
                {
                    continue;
                }

                for (var slot = 0; slot < PartyState.MaxAllies; ++slot)
                {
                    if (!d.Players[slot])
                    {
                        continue;
                    }

                    var p = World.Party[slot];
                    if (p == null || p.IsDead)
                    {
                        continue;
                    }

                    _tankbusters.Add((p, d.Activation));
                }
            }
            return _tankbusters;
        }
    }
}

public enum HintedStrategy
{
    [Option("Don't use")]
    Disabled,
    [Option("Use if the current module suggests it")]
    HintOnly,
    [Option("Always use on applicable targets")]
    Enabled
}

internal static class AIExt
{
    public static RotationModuleDefinition.ConfigRef<EnabledByDefault> AbilityTrack<Track>(this RotationModuleDefinition def, Track track, string name, string display = "", float uiPriority = 0) where Track : Enum
    {
        return def.Define(track).As<EnabledByDefault>(name, display, uiPriority, renderer: typeof(DefaultOnRenderer)).AddOption(EnabledByDefault.Enabled).AddOption(EnabledByDefault.Disabled);
    }

    public static bool Enabled<Track>(this StrategyValues strategy, Track track) where Track : Enum
        => strategy.Option(track).As<EnabledByDefault>().IsEnabled();

    public static bool HintEnabled<Track>(this StrategyValues strategy, Track track, bool hintValue) where Track : Enum
        => strategy.Option(track).As<HintedStrategy>() switch
        {
            HintedStrategy.HintOnly => hintValue,
            HintedStrategy.Enabled => true,
            _ => false
        };

    public static bool IsEnabled(this HintedStrategy s) => s != HintedStrategy.Disabled;
    public static bool Check(this HintedStrategy s, bool hintValue) => s switch
    {
        HintedStrategy.HintOnly => hintValue,
        HintedStrategy.Enabled => true,
        _ => false
    };
}
