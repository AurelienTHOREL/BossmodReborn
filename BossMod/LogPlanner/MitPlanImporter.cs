using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record ImportedMitPlan(Class Cls, Plan Plan, List<string> Warnings, List<string> Unmapped);

// Converts a solved mitplan.py output (Task 2's MitPlanFile) into one native Plan per job that
// appears in the file's tool assignments. Mirrors LogPlanGenerator's use of LogActionMapper -
// the difference is a mitplan file already carries per-tool job/aid/timing data instead of raw
// casts, so there's no anchor/hold-detection step: each event's StateId is used as-is and every
// tool becomes exactly one plan entry (or an Unmapped/warning).
public static class MitPlanImporter
{
    public static List<ImportedMitPlan> Import(MitPlanFile file, Type encounter, int planLevel,
        IReadOnlyDictionary<Class, Type> standardModules,
        IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>? modules = null)
    {
        List<string> fileWarnings = [];
        if (!file.Feasible)
            fileWarnings.Add($"plan was UNSATISFIABLE ({file.DeficitCount} deficits) — imported "
                + "entries cover only what the solver could");

        var moduleTable = modules ?? RotationModuleRegistry.Modules;

        Dictionary<Class, List<(MitPlanEvent Event, MitPlanTool Tool)>> byJob = [];
        HashSet<string> unknownJobsWarned = [];
        HashSet<Class> missingModuleWarned = [];
        foreach (var ev in file.Events)
        {
            foreach (var tool in ev.Tools)
            {
                if (!Enum.TryParse<Class>(tool.Job, out var cls))
                {
                    if (unknownJobsWarned.Add(tool.Job))
                        fileWarnings.Add($"unknown job '{tool.Job}' - its tools were skipped");
                    continue;
                }
                if (!standardModules.TryGetValue(cls, out var standardModuleType))
                {
                    if (missingModuleWarned.Add(cls))
                        fileWarnings.Add($"no standard module registered for {cls} - its tools "
                            + "were skipped");
                    continue;
                }
                byJob.GetOrAdd(cls).Add((ev, tool));
            }
        }

        List<ImportedMitPlan> result = [];
        foreach (var (cls, items) in byJob)
        {
            var standardModuleType = standardModules[cls];
            result.Add(BuildPlan(
                file, encounter, planLevel, cls, standardModuleType, items, moduleTable, modules,
                fileWarnings));
        }
        return result;
    }

    private static ImportedMitPlan BuildPlan(MitPlanFile file, Type encounter, int planLevel,
        Class cls, Type standardModuleType, List<(MitPlanEvent Event, MitPlanTool Tool)> items,
        IReadOnlyDictionary<Type, RotationModuleRegistry.Entry> moduleTable,
        IReadOnlyDictionary<Type, RotationModuleRegistry.Entry>? modules,
        List<string> fileWarnings)
    {
        List<string> warnings = [.. fileWarnings];
        List<string> unmapped = [];
        HashSet<uint> unmappedAidsReported = [];
        HashSet<MitPlanEvent> zeroStateWarned = [];
        HashSet<MitPlanEvent> noStateEnterWarned = [];

        var plan = new Plan($"mitplan {file.Module}", encounter)
        {
            Guid = Guid.NewGuid().ToString(),
            Class = cls,
            Level = planLevel,
            PhaseDurations = [],
        };
        var mapper = new LogActionMapper(cls, planLevel, standardModuleType, modules);
        Dictionary<Type, int> moduleIndex = [];
        foreach (var type in mapper.ModuleTypes)
        {
            var entry = moduleTable[type];
            moduleIndex[type] = plan.AddModule(type, entry.Definition, entry.Builder);
        }

        foreach (var (ev, tool) in items)
        {
            if (ev.StateId == 0)
            {
                if (zeroStateWarned.Add(ev))
                    warnings.Add($"{ev.Name}: unanchored (StateId 0), skipped");
                continue;
            }

            var mapped = mapper.Resolve(new ActionID(ActionType.Spell, tool.Aid));
            if (mapped == null)
            {
                if (unmappedAidsReported.Add(tool.Aid))
                    unmapped.Add($"aid={tool.Aid}");
                continue;
            }

            float timeSinceActivation;
            if (ev.StateEnter is float stateEnter)
            {
                timeSinceActivation = MathF.Max(
                    0, ev.T - stateEnter - LogPlanGenerator.LeadSeconds);
            }
            else
            {
                timeSinceActivation = 0f;
                if (noStateEnterWarned.Add(ev))
                    warnings.Add($"{ev.Name}: no stateEnter recorded, using default timing");
            }

            var value = new StrategyValueTrack { Option = mapped.OptionIndex };
            plan.Modules[moduleIndex[mapped.Binding.ModuleType]]
                .Tracks[mapped.Binding.ConfigIndex]
                .Add(new(value)
                {
                    StateID = ev.StateId,
                    TimeSinceActivation = timeSinceActivation,
                    WindowLength = LogPlanGenerator.WindowSeconds,
                });
        }

        return new(cls, plan, warnings, unmapped);
    }
}
