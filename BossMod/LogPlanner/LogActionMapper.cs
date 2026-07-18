using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record class TrackBinding(
    Type ModuleType, RotationModuleDefinition Definition, int ConfigIndex,
    StrategyConfigTrack Track, bool IsUtility);

public sealed record class MappedAction(
    TrackBinding Binding, int OptionIndex, StrategyOption Option, bool Ambiguous,
    float TrackMaxCooldown);

// Reverse index from log cast ActionIDs to plannable strategy tracks. AssociatedActions is
// track-level metadata; the option inside a track is resolved by level bounds, using the
// convention that AssociatedActions[i] corresponds to Options[i+1] when counts line up
// (option 0 is always the "do not use" default).
public sealed class LogActionMapper
{
    private readonly int _level;
    private readonly Dictionary<ActionID, List<(TrackBinding Binding, int AssocIndex)>> _index = [];
    private readonly TrackBinding? _potionTrack;

    private readonly List<Type> _moduleTypes = [];
    public IReadOnlyList<Type> ModuleTypes => _moduleTypes;

    // 'modules' is a test seam: tests inject a synthetic registry, production passes null
    // and resolves against the process-wide RotationModuleRegistry.Modules.
    public LogActionMapper(Class cls, int level, Type standardModuleType,
        IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>? modules = null)
    {
        modules ??= RotationModuleRegistry.Modules;
        _level = level;
        foreach (var (type, entry) in modules)
        {
            var def = entry.Definition;
            if (!def.Classes[(int)cls])
                continue;
            var isUtility = def.DisplayName.StartsWith("Utility:", StringComparison.Ordinal)
                || def.Category.Contains("Utility", StringComparison.OrdinalIgnoreCase);
            if (!isUtility && type != standardModuleType)
                continue;
            _moduleTypes.Add(type);
            for (var ci = 0; ci < def.Configs.Count; ++ci)
            {
                if (def.Configs[ci] is not StrategyConfigTrack track)
                    continue;
                var binding = new TrackBinding(type, def, ci, track, isUtility);
                if (!isUtility && _potionTrack == null
                    && track.AssociatedActions.Any(a => a.Type == ActionType.Item))
                    _potionTrack = binding;
                for (var ai = 0; ai < track.AssociatedActions.Count; ++ai)
                    _index.GetOrAdd(track.AssociatedActions[ai]).Add((binding, ai));
            }
        }
        _moduleTypes.Sort((a, b) => modules[a].Definition.Order
            .CompareTo(modules[b].Definition.Order));
        _potionTrack ??= FindPotionTrackByName(modules, standardModuleType);
    }

    public MappedAction? Resolve(ActionID action)
    {
        if (!_index.TryGetValue(action, out var bindings))
            return null;
        // defensive actions can be claimed by both utility and standard modules - prefer utility
        var utilityMatch = bindings.FirstOrDefault(b => b.Binding.IsUtility);
        var (binding, assocIndex) = utilityMatch.Binding != null ? utilityMatch : bindings[0];
        return ResolveOption(binding, assocIndex);
    }

    // any potion item cast maps to the standard module's potion track regardless of grade
    public MappedAction? ResolvePotion() =>
        _potionTrack != null ? ResolveOption(_potionTrack, assocIndex: 0) : null;

    private MappedAction? ResolveOption(TrackBinding binding, int assocIndex)
    {
        var opts = binding.Track.Options;
        var trackMaxCooldown = TrackMaxCooldown(opts);
        // convention: AssociatedActions[i] <-> Options[i+1]; validated by level bounds
        if (binding.Track.AssociatedActions.Count == opts.Count - 1)
        {
            var byConvention = opts[assocIndex + 1];
            if (_level >= byConvention.MinLevel && _level <= byConvention.MaxLevel)
                return new(
                    binding, assocIndex + 1, byConvention, Ambiguous: false, trackMaxCooldown);
        }
        // fallback: the convention doesn't hold (real tracks often mix a scheduling option like
        // "AlignWithRaidBuffs" with a plain "Immediate" one, or 0/N options don't line up 1:1 with
        // associated actions) - among the level-valid non-default options, prefer the one with the
        // largest (Cooldown, Effect); ties keep the first (lowest index) one
        List<int> valid = [];
        for (var i = 1; i < opts.Count; ++i)
        {
            if (_level >= opts[i].MinLevel && _level <= opts[i].MaxLevel)
                valid.Add(i);
        }
        if (valid.Count == 0)
            return null;
        var best = valid[0];
        for (var vi = 1; vi < valid.Count; ++vi)
        {
            var i = valid[vi];
            if (opts[i].Cooldown > opts[best].Cooldown
                || (opts[i].Cooldown == opts[best].Cooldown && opts[i].Effect > opts[best].Effect))
                best = i;
        }
        return new(binding, best, opts[best], Ambiguous: valid.Count > 1, trackMaxCooldown);
    }

    // max Cooldown across all of the track's level-valid, non-default options - independent of
    // which option actually got resolved. Real tracks sometimes record the underlying ability's
    // true cooldown only on one option (e.g. "Immediate") while a scheduling option for the same
    // action (e.g. "AlignWithRaidBuffs") carries Cooldown = 0; using the resolved option's own
    // Cooldown for hold detection would then be permanently inert.
    private float TrackMaxCooldown(List<StrategyOption> opts)
    {
        var max = 0f;
        for (var i = 1; i < opts.Count; ++i)
        {
            if (_level >= opts[i].MinLevel && _level <= opts[i].MaxLevel && opts[i].Cooldown > max)
                max = opts[i].Cooldown;
        }
        return max;
    }

    private static TrackBinding? FindPotionTrackByName(
        IReadOnlyDictionary<Type, RotationModuleRegistry.Entry> modules, Type standardModuleType)
    {
        if (!modules.TryGetValue(standardModuleType, out var entry))
            return null;
        var def = entry.Definition;
        for (var ci = 0; ci < def.Configs.Count; ++ci)
        {
            if (def.Configs[ci] is StrategyConfigTrack t
                && t.InternalName.Contains("Potion", StringComparison.OrdinalIgnoreCase))
                return new(standardModuleType, def, ci, t, IsUtility: false);
        }
        return null;
    }
}
