using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace BossMod.LogPlanner;

public sealed record MitPlanTool(int Slot, string Owner, string Job, uint Aid, string Name);

public sealed record MitPlanEvent(uint StateId, uint Aid, int Occurrence, string Name, float T, float? StateEnter, List<MitPlanTool> Tools);

// Parses the JSON produced by pullplanner's mitplan.py render_json (schemaVersion "mitplan-1").
// Fields the plugin doesn't consume (kind, dmgType, unmitPerTarget, maxHp, highVariance,
// projectedFraction) are present in the source document but intentionally ignored here.
public sealed record MitPlanFile(string Module, float Threshold, int PullsUsed, bool Feasible, List<MitPlanEvent> Events, int DeficitCount)
{
    private const string SchemaVersion = "mitplan-1";

    public static MitPlanFile? Load(string path, out string? error)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            error = $"{path}: failed to read mitplan file: {ex.Message}";
            return null;
        }

        return Parse(text, path, out error);
    }

    // `source` names the payload in error messages: the file path for Load, "pasted text" for the
    // import window, which has no path to report.
    public static MitPlanFile? Parse(string text, string source, out string? error)
    {
        try
        {
            using var jdoc = JsonDocument.Parse(text);
            var root = jdoc.RootElement;

            var schemaVersion = root.GetProperty("schemaVersion").GetString();
            if (schemaVersion != SchemaVersion)
            {
                error = $"{source}: unsupported schemaVersion '{schemaVersion}', " +
                    $"expected '{SchemaVersion}'";
                return null;
            }

            var events = new List<MitPlanEvent>();
            foreach (var je in root.GetProperty("events").EnumerateArray())
                events.Add(ParseEvent(je));

            if (events.Count == 0)
            {
                error = $"{source}: mitplan has no events";
                return null;
            }

            var deficitCount = root.GetProperty("deficits").GetArrayLength();

            error = null;
            return new MitPlanFile(
                root.GetProperty("module").GetString() ?? "",
                root.GetProperty("threshold").GetSingle(),
                root.GetProperty("pullsUsed").GetInt32(),
                root.GetProperty("feasible").GetBoolean(),
                events,
                deficitCount);
        }
        catch (Exception ex)
        {
            error = $"{source}: failed to parse mitplan json: {ex.Message}";
            return null;
        }
    }

    private static MitPlanEvent ParseEvent(JsonElement je)
    {
        var tools = new List<MitPlanTool>();
        foreach (var jt in je.GetProperty("tools").EnumerateArray())
            tools.Add(new MitPlanTool(
                jt.GetProperty("slot").GetInt32(),
                jt.GetProperty("owner").GetString() ?? "",
                jt.GetProperty("job").GetString() ?? "",
                jt.GetProperty("aid").GetUInt32(),
                jt.GetProperty("name").GetString() ?? ""));

        float? stateEnter = je.TryGetProperty("stateEnter", out var se) ? se.GetSingle() : null;

        return new MitPlanEvent(
            je.GetProperty("stateId").GetUInt32(),
            je.GetProperty("aid").GetUInt32(),
            je.GetProperty("occurrence").GetInt32(),
            je.GetProperty("name").GetString() ?? "",
            je.GetProperty("t").GetSingle(),
            stateEnter,
            tools);
    }
}
