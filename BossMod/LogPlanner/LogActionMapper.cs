using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record class TrackBinding(
    Type ModuleType, RotationModuleDefinition Definition, int ConfigIndex,
    StrategyConfigTrack Track, bool IsUtility);

public sealed record class MappedAction(
    TrackBinding Binding, int OptionIndex, StrategyOption Option, bool Ambiguous);

// Reverse index from log cast ActionIDs to plannable strategy tracks. AssociatedActions is
// track-level metadata; the option inside a track is resolved by level bounds, using the
// convention that AssociatedActions[i] corresponds to Options[i+1] when counts line up
// (option 0 is always the "do not use" default).
public sealed class LogActionMapper
{
    private readonly int _level;
    private readonly Dictionary<ActionID, List<(TrackBinding Binding, int AssocIndex)>> _index = [];
    private readonly TrackBinding? _potionTrack;

    public List<Type> ModuleTypes { get; } = [];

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
            ModuleTypes.Add(type);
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
        ModuleTypes.Sort((a, b) => modules[a].Definition.Order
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
        // convention: AssociatedActions[i] <-> Options[i+1]; validated by level bounds
        if (binding.Track.AssociatedActions.Count == opts.Count - 1)
        {
            var byConvention = opts[assocIndex + 1];
            if (_level >= byConvention.MinLevel && _level <= byConvention.MaxLevel)
                return new(binding, assocIndex + 1, byConvention, Ambiguous: false);
        }
        List<int> valid = [];
        for (var i = 1; i < opts.Count; ++i)
        {
            if (_level >= opts[i].MinLevel && _level <= opts[i].MaxLevel)
                valid.Add(i);
        }
        return valid.Count switch
        {
            0 => null,
            1 => new(binding, valid[0], opts[valid[0]], Ambiguous: false),
            _ => new(binding, valid[0], opts[valid[0]], Ambiguous: true),
        };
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
