using System;
using System.Collections.Generic;

namespace BossMod.Coordination;

public sealed record ImportedMovePlan(CoordinationPlan Plan, int ReplacedCount,
    List<(PartyRolesConfig.Assignment Role, int Count)> ImportedByRole, List<string> Warnings);

// Converts a solved moveplan.py output (Task 4's MovePlanFile) into per-role Movement lane entries
// on a CoordinationPlan. Mirrors MitPlanImporter's tolerant per-item loop, but there is no job/
// module resolution step: a moveplan role label maps 1:1 onto a PartyRolesConfig.Assignment lane
// index, and every entry becomes exactly one GoTo CoordinationValue (or a skipped/warned item).
//
// Never mutates the input plan (CoordinationPlanDatabase treats stored plans as immutable, same
// contract PlanPatcher upholds): operates on plan.MakeClone() and returns the modified clone.
public static class MovePlanImporter
{
    public const string LearnedIdPrefix = "moveplan ";

    public static ImportedMovePlan Import(MovePlanFile file, CoordinationPlan plan)
    {
        var modified = plan.MakeClone();
        List<string> warnings = [];
        List<(PartyRolesConfig.Assignment Role, int Count)> importedByRole = [];

        var replaced = RemoveExistingMovePlanEntries(modified);

        foreach (var (roleLabel, entries) in file.Roles)
        {
            if (!Enum.TryParse<PartyRolesConfig.Assignment>(roleLabel, out var role)
                || role is < PartyRolesConfig.Assignment.MT or >= PartyRolesConfig.Assignment.Unassigned)
            {
                warnings.Add($"unknown role '{roleLabel}' - {entries.Count} entries skipped "
                    + "(no matching lane in the plan)");
                continue;
            }

            var lane = modified.Movement[(int)role];
            var count = 0;
            foreach (var entry in entries)
            {
                if (!TryBuildValue(file.Module, roleLabel, entry, warnings, out var value))
                    continue;

                lane.Add(new(value)
                {
                    StateID = entry.StateId,
                    TimeSinceActivation = 0f,
                    WindowLength = entry.StateDuration ?? 10f,
                });
                ++count;
            }

            if (count > 0)
                importedByRole.Add((role, count));
        }

        return new(modified, replaced, importedByRole, warnings);
    }

    // moveplan-1 carries no per-entry cast time (unlike mitplan's ev.T): a waypoint is the spot to
    // hold for the WHOLE state, not a timed button press, so there is no 'ev.T - stateEnter -
    // LeadSeconds' delay to mirror and TimeSinceActivation is always 0 (active from state entry).
    // stateEnter's absence still gets mitplan's "no timing data" warning treatment for parity.
    private static bool TryBuildValue(string module, string roleLabel, MovePlanEntry entry,
        List<string> warnings, out CoordinationValue value)
    {
        value = null!;
        if (!TryParsePositionRef(entry.Ref, out var posRef))
        {
            warnings.Add($"{roleLabel} state {entry.StateId:X} ({entry.Name}): unknown ref "
                + $"'{entry.Ref}' - skipped");
            return false;
        }

        if (entry.StateEnter == null)
            warnings.Add($"{roleLabel} state {entry.StateId:X} ({entry.Name}): no stateEnter "
                + "recorded, using default timing");

        value = new CoordinationValue
        {
            Option = CoordinationDirective.GoTo,
            Ref = posRef,
            RefParam = entry.RefParam,
            Offset1 = entry.Offset1,
            Offset2 = entry.Offset2,
            Radius = entry.Radius,
            Hard = false,
            LearnedId = $"{LearnedIdPrefix}{module} {entry.StateId:X} {roleLabel}",
        };
        return true;
    }

    private static bool TryParsePositionRef(string s, out PositionRef posRef)
    {
        try
        {
            posRef = Enum.Parse<PositionRef>(s);
            return true;
        }
        catch (ArgumentException)
        {
            posRef = default;
            return false;
        }
    }

    // re-import must replace, not duplicate: strip every existing entry in the "moveplan " learned
    // id space across all Movement lanes before the fresh set is added back.
    private static int RemoveExistingMovePlanEntries(CoordinationPlan plan)
    {
        var removed = 0;
        foreach (var lane in plan.Movement)
            removed += lane.RemoveAll(e => e.Value is CoordinationValue v
                && v.LearnedId.StartsWith(LearnedIdPrefix, StringComparison.Ordinal));
        return removed;
    }
}
