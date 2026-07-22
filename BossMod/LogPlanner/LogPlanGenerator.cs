using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record class GeneratedPlan(
    Plan Plan, List<string> Warnings, List<string> UnmappedActions, bool UsedFallbackAnchoring);

// Turns one log fight's ranked-player cast timeline into a native autorotation Plan.
public static class LogPlanGenerator
{
    public const float LeadSeconds = 1f;    // press slightly before the log timing
    public const float WindowSeconds = 10f; // tolerance window for PlanExecution

    // Non-utility rotation modules registered for a class, ordered the same way the UI presents
    // them (Definition.Order, then DisplayName); callers that need a single default pick take
    // options[0]. Shared by UILogPlannerWindow (party table default) and MitPlanCommand (no
    // party/UI to ask, so every job in an imported file gets this same default).
    public static List<(Type Type, RotationModuleRegistry.Entry Entry)> StandardModulesFor(
        Class cls)
    {
        List<(Type, RotationModuleRegistry.Entry)> result = [];
        foreach (var (type, entry) in RotationModuleRegistry.Modules)
        {
            if (!entry.Definition.Classes[(int)cls])
                continue;
            var name = entry.Definition.DisplayName;
            var category = entry.Definition.Category;
            var isUtility = name.StartsWith("Utility:", StringComparison.Ordinal)
                || category.Contains("Utility", StringComparison.OrdinalIgnoreCase);
            if (isUtility)
                continue;
            result.Add((type, entry));
        }
        result.Sort((a, b) => a.Item2.Definition.Order != b.Item2.Definition.Order
            ? a.Item2.Definition.Order.CompareTo(b.Item2.Definition.Order)
            : string.CompareOrdinal(a.Item2.Definition.DisplayName,
                b.Item2.Definition.DisplayName));
        return result;
    }

    public static GeneratedPlan Generate(
        Type encounter, int planLevel, Class cls, Type standardModuleType,
        RaalmFight fight, string reportId, StateMachine sm,
        IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>? modules = null)
    {
        List<string> warnings = [];
        List<string> unmapped = [];
        var ranked = fight.RankedPlayer
            ?? throw new ArgumentException($"fight {reportId}#{fight.FightId} has no cast data");

        var anchor = new LogTimeAnchor(sm, fight.Phases, fight.DurationMS);
        if (!anchor.PhaseAligned)
            warnings.Add(
                $"log has {fight.Phases.Count} phases, module has different count - "
                + "using whole-fight offsets");

        var moduleTable = modules ?? RotationModuleRegistry.Modules;
        var mapper = new LogActionMapper(cls, planLevel, standardModuleType, modules);
        var plan = new Plan($"raalm {reportId}#{fight.FightId}", encounter)
        {
            Guid = Guid.NewGuid().ToString(),
            Class = cls,
            Level = planLevel,
            PhaseDurations = anchor.PlanPhaseDurations,
        };
        Dictionary<Type, int> moduleIndex = [];
        foreach (var type in mapper.ModuleTypes)
        {
            var entry = moduleTable[type];
            moduleIndex[type] = plan.AddModule(type, entry.Definition, entry.Builder);
        }

        foreach (var group in ranked.Casts!.GroupBy(c => c.SpellId))
        {
            var casts = group.OrderBy(c => c.TimestampMS).ToList();
            var mapped = casts[0].IsItem
                ? mapper.ResolvePotion()
                : mapper.Resolve(new ActionID(ActionType.Spell, (uint)group.Key));
            if (mapped == null)
            {
                // GCDs/filler are unmappable by design; only surface low-frequency (cooldown-like)
                // casts so the review list stays readable
                if (casts[0].IsItem || casts.Count <= 6)
                {
                    unmapped.Add(casts[0].IsItem
                        ? $"item {casts[0].ItemId}"
                        : $"spellId={group.Key}");
                }
                continue;
            }
            if (mapped.Ambiguous)
            {
                warnings.Add($"{mapped.Binding.Track.InternalName}: option choice ambiguous, "
                    + $"picked {mapped.Option.InternalName}");
            }

            var emitAll = mapped.Binding.IsUtility || casts[0].IsItem;
            var castTimestamps = casts.Select(c => c.TimestampMS).ToList();
            var indices = emitAll
                ? [.. Enumerable.Range(0, casts.Count)]
                : LogHoldDetector.DetectHolds(castTimestamps, mapped.TrackMaxCooldown);
            foreach (var i in indices)
            {
                var leadMS = (long)(LeadSeconds * 1000);
                var at = anchor.Anchor(Math.Max(0, casts[i].TimestampMS - leadMS));
                if (at.Clamped)
                {
                    var atSeconds = casts[i].TimestampMS / 1000f;
                    warnings.Add($"{mapped.Binding.Track.InternalName}: cast at {atSeconds:f0}s "
                        + "clamped to phase end");
                }
                var value = new StrategyValueTrack { Option = mapped.OptionIndex };
                plan.Modules[moduleIndex[mapped.Binding.ModuleType]]
                    .Tracks[mapped.Binding.ConfigIndex]
                    .Add(new(value)
                    {
                        StateID = at.StateID,
                        TimeSinceActivation = at.Delay,
                        WindowLength = WindowSeconds,
                    });
            }
        }
        return new(plan, warnings, unmapped, !anchor.PhaseAligned);
    }
}
