namespace BossMod.FightTimeline;

// data recorded during a single encounter attempt (pull) of a boss module: enemy casts, debuffs applied to party members
// and damage dealt to party members, with amounts
// events are anchored to the state that was active when they happened plus time since its transition, so that they can be
// drawn over the state machine tree with expected timings even when actual pull timings drift
public sealed class FightTimelineRecording(Type moduleType, DateTime started)
{
    public readonly record struct Anchor(uint StateID, float Delay);

    public sealed class CastRecord(FightTimelineRecording.Anchor anchor, ActionID action, ulong sourceInstanceID, string sourceName, uint sourceOID, float expectedDuration)
    {
        public readonly Anchor Anchor = anchor;
        public readonly ActionID Action = action;
        public readonly ulong SourceInstanceID = sourceInstanceID;
        public readonly string SourceName = sourceName;
        public readonly uint SourceOID = sourceOID;
        public readonly float ExpectedDuration = expectedDuration;
        public float ActualDuration = -1; // <0 while cast is still in progress (or was never seen finishing)
    }

    public sealed class StatusRecord(FightTimelineRecording.Anchor anchor, uint statusID, ushort extra, string targetName, string sourceName, DateTime applied)
    {
        public readonly Anchor Anchor = anchor;
        public readonly uint StatusID = statusID;
        public ushort Extra = extra;
        public readonly string TargetName = targetName;
        public readonly string SourceName = sourceName;
        public readonly DateTime Applied = applied;
        public float Duration; // initial duration when applied, adjusted if refreshed or removed early
    }

    public sealed class DamageRecord(FightTimelineRecording.Anchor anchor, ActionID action, string sourceName, string targetName, int amount, bool crit, bool directHit)
    {
        public readonly Anchor Anchor = anchor;
        public readonly ActionID Action = action;
        public readonly string SourceName = sourceName;
        public readonly string TargetName = targetName;
        public readonly int Amount = amount;
        public readonly bool Crit = crit;
        public readonly bool DirectHit = directHit;
    }

    public readonly Type ModuleType = moduleType;
    public readonly DateTime Started = started;
    public float Duration; // filled when the module deactivates
    public readonly List<CastRecord> Casts = [];
    public readonly List<StatusRecord> Statuses = [];
    public readonly List<DamageRecord> Damage = [];
}

// aggregated damage statistics for a single action across pulls; the game rolls +-5% around the base value, so given
// enough plain (non-crit, non-direct-hit) samples we can estimate the base: any observed value o implies base in [o/1.05, o/0.95]
public readonly record struct DamageEstimate(int PlainSamples, int SpecialSamples, int MinObserved, int MaxObserved, int EstimatedBase)
{
    public int ExpectedMin => (int)(EstimatedBase * 0.95f);
    public int ExpectedMax => (int)(EstimatedBase * 1.05f);
}

// listens to world state changes while a boss module is active and records timeline-relevant events; keeps a bounded
// history of past pulls per module type so damage values can be aggregated across attempts
public sealed class FightTimelineRecorder : IDisposable
{
    public const int MaxRecordingsPerModule = 8;

    private readonly WorldState _ws;
    private readonly BossModuleManager _bmm;
    private readonly EventSubscriptions _subscriptions;
    private readonly Dictionary<(ulong instanceID, int index), FightTimelineRecording.StatusRecord> _activeStatuses = [];
    private int _openWindows; // recording is only active while at least one timeline window is open

    public readonly Dictionary<Type, List<FightTimelineRecording>> History = [];
    public FightTimelineRecording? Current { get; private set; }
    public BossModule? CurrentModule { get; private set; }
    public Type? LastModuleType { get; private set; }
    public int Version { get; private set; } // incremented whenever recorded data changes, so UI can rebuild lazily

    private bool Enabled => _openWindows > 0;

    public FightTimelineRecorder(WorldState ws, BossModuleManager bmm)
    {
        _ws = ws;
        _bmm = bmm;
        _subscriptions = new
        (
            bmm.ModuleActivated.Subscribe(OnModuleActivated),
            bmm.ModuleDeactivated.Subscribe(OnModuleDeactivated),
            ws.Actors.CastStarted.Subscribe(OnCastStarted),
            ws.Actors.CastFinished.Subscribe(OnCastFinished),
            ws.Actors.StatusGain.Subscribe(OnStatusGain),
            ws.Actors.StatusLose.Subscribe(OnStatusLose),
            ws.Actors.CastEvent.Subscribe(OnCastEvent)
        );
    }

    public void Dispose() => _subscriptions.Dispose();

    // called when a timeline window is opened; the first open arms recording and, if a fight is already in progress,
    // starts capturing it from this point on
    public void OnWindowOpened()
    {
        if (_openWindows++ == 0 && Current == null && _bmm.ActiveModule is BossModule module and not DemoModule)
        {
            StartRecording(module);
        }
    }

    // called when a timeline window is closed; the last close disarms recording and persists the in-progress pull (if any)
    // so it stays reviewable when a window is reopened
    public void OnWindowClosed()
    {
        if (_openWindows > 0 && --_openWindows == 0)
        {
            FinalizeCurrent();
        }
    }

    // all recordings for a module type, oldest first, including the in-progress one
    public List<FightTimelineRecording> RecordingsFor(Type moduleType)
    {
        List<FightTimelineRecording> res = [];
        if (History.TryGetValue(moduleType, out var h))
        {
            res.AddRange(h);
        }

        if (Current?.ModuleType == moduleType)
        {
            res.Add(Current);
        }

        return res;
    }

    public static DamageEstimate? EstimateDamage(List<FightTimelineRecording> recordings, ActionID action)
    {
        int plain = 0, special = 0, min = int.MaxValue, max = 0;
        var countR = recordings.Count;
        for (var i = 0; i < countR; ++i)
        {
            var damage = recordings[i].Damage;
            var countD = damage.Count;
            for (var j = 0; j < countD; ++j)
            {
                var d = damage[j];
                if (d.Action != action)
                {
                    continue;
                }

                if (d.Crit || d.DirectHit) // crits/direct hits are rolled on top of the +-5% variance, exclude them from base estimation
                {
                    ++special;
                    continue;
                }

                ++plain;
                min = Math.Min(min, d.Amount);
                max = Math.Max(max, d.Amount);
            }
        }

        if (plain == 0)
        {
            return special > 0 ? new(0, special, 0, 0, 0) : null;
        }

        var baseLow = max / 1.05f;
        var baseHigh = min / 0.95f;
        var estimate = (int)MathF.Round((baseLow + baseHigh) * 0.5f);
        return new(plain, special, min, max, estimate);
    }

    private void OnModuleActivated(BossModule module)
    {
        if (!Enabled || module is DemoModule)
        {
            return;
        }

        FinalizeCurrent();
        StartRecording(module);
    }

    private void StartRecording(BossModule module)
    {
        CurrentModule = module;
        LastModuleType = module.GetType();
        Current = new(module.GetType(), _ws.CurrentTime);
        ++Version;
    }

    private void OnModuleDeactivated(BossModule module)
    {
        if (module == CurrentModule)
        {
            FinalizeCurrent();
        }
    }

    private void FinalizeCurrent()
    {
        _activeStatuses.Clear();
        CurrentModule = null;
        if (Current == null)
        {
            return;
        }

        Current.Duration = (float)(_ws.CurrentTime - Current.Started).TotalSeconds;
        if (!History.TryGetValue(Current.ModuleType, out var hist))
        {
            History[Current.ModuleType] = hist = [];
        }

        hist.Add(Current);
        if (hist.Count > MaxRecordingsPerModule)
        {
            hist.RemoveAt(0);
        }

        Current = null;
        ++Version;
    }

    private FightTimelineRecording.Anchor? CurrentAnchor()
    {
        var sm = CurrentModule?.StateMachine;
        return sm?.ActiveState != null ? new(sm.ActiveState.ID, sm.TimeSinceTransition) : null;
    }

    private static bool IsHostile(Actor? actor) => actor != null && actor.Type is ActorType.Enemy or ActorType.Helper && !actor.IsAlly;

    private bool IsPartyMember(ulong instanceID)
    {
        var slot = _ws.Party.FindSlot(instanceID);
        return slot >= 0 && slot < PartyState.MaxPartySize;
    }

    private void OnCastStarted(Actor actor)
    {
        if (Current == null || actor.CastInfo == null || !IsHostile(actor) || CurrentAnchor() is not FightTimelineRecording.Anchor anchor)
        {
            return;
        }

        Current.Casts.Add(new(anchor, actor.CastInfo.Action, actor.InstanceID, actor.Name, actor.OID, actor.CastInfo.NPCTotalTime));
        ++Version;
    }

    private void OnCastFinished(Actor actor)
    {
        if (Current == null || actor.CastInfo == null)
        {
            return;
        }

        for (var i = Current.Casts.Count - 1; i >= 0; --i)
        {
            var c = Current.Casts[i];
            if (c.SourceInstanceID == actor.InstanceID && c.Action == actor.CastInfo.Action && c.ActualDuration < 0)
            {
                c.ActualDuration = actor.CastInfo.ElapsedTime;
                ++Version;
                return;
            }
        }
    }

    private void OnStatusGain(Actor actor, int index)
    {
        if (Current == null || !IsPartyMember(actor.InstanceID))
        {
            return;
        }

        ref var status = ref actor.Statuses[index];
        var source = _ws.Actors.Find(status.SourceID);
        if (source != null && !IsHostile(source))
        {
            return; // only record debuffs applied by enemies (or with unknown source, e.g. environment)
        }

        var key = (actor.InstanceID, index);
        if (_activeStatuses.TryGetValue(key, out var existing) && existing.StatusID == status.ID)
        {
            // refresh or stack change - extend the existing record instead of adding a new one
            existing.Duration = MathF.Max(0f, (float)(status.ExpireAt - existing.Applied).TotalSeconds);
            existing.Extra = status.Extra;
        }
        else if (CurrentAnchor() is FightTimelineRecording.Anchor anchor)
        {
            var rec = new FightTimelineRecording.StatusRecord(anchor, status.ID, status.Extra, actor.Name, source?.Name ?? "", _ws.CurrentTime)
            {
                Duration = MathF.Max(0f, (float)(status.ExpireAt - _ws.CurrentTime).TotalSeconds)
            };
            Current.Statuses.Add(rec);
            _activeStatuses[key] = rec;
        }
        else
        {
            return;
        }

        ++Version;
    }

    private void OnStatusLose(Actor actor, int index)
    {
        if (Current == null || !_activeStatuses.Remove((actor.InstanceID, index), out var rec))
        {
            return;
        }

        rec.Duration = MathF.Max(0f, (float)(_ws.CurrentTime - rec.Applied).TotalSeconds);
        ++Version;
    }

    private void OnCastEvent(Actor source, ActorCastEvent ev)
    {
        if (Current == null || !IsHostile(source) || CurrentAnchor() is not FightTimelineRecording.Anchor anchor)
        {
            return;
        }

        var count = ev.Targets.Count;
        for (var i = 0; i < count; ++i)
        {
            var target = ev.Targets[i];
            if (!IsPartyMember(target.ID))
            {
                continue;
            }

            var amount = 0;
            bool crit = false, dhit = false;
            var effects = target.Effects.ValidEffects();
            var len = effects.Length;
            for (var j = 0; j < len; ++j)
            {
                ref readonly var eff = ref effects[j];
                if (eff.Type is ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage && !eff.AtSource)
                {
                    amount += eff.DamageHealValue;
                    crit |= (eff.Param0 & 0x20) != 0;
                    dhit |= (eff.Param0 & 0x40) != 0;
                }
            }

            if (amount > 0)
            {
                Current.Damage.Add(new(anchor, ev.Action, source.Name, _ws.Actors.Find(target.ID)?.Name ?? "", amount, crit, dhit));
                ++Version;
            }
        }
    }
}
