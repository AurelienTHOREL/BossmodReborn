using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace BossMod.Coordination;

public sealed record MovePlanEntry(uint StateId, string Name, float? StateEnter, float? StateDuration,
    string Ref, int RefParam, float Offset1, float Offset2, float Radius, float Confidence,
    bool Multimodal, int Samples);

// Parses the JSON produced by pullplanner's moveplan.py render_json (schemaVersion "moveplan-1").
// Roles are keyed by PartyRolesConfig.Assignment label (MT, OT, H1, H2, M1, M2, R1, R2); fields
// the plugin doesn't consume (confidence, multimodal, samples) are present in the source document
// as clustering provenance/debugging metadata and intentionally ignored past parsing.
public sealed record MovePlanFile(string Module, int PullsUsed, Dictionary<string, List<MovePlanEntry>> Roles)
{
    private const string SchemaVersion = "moveplan-1";

    public static MovePlanFile? Load(string path, out string? error)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            error = $"{path}: failed to read moveplan file: {ex.Message}";
            return null;
        }

        return Parse(text, path, out error);
    }

    // `source` names the payload in error messages: the file path for Load, "pasted text" for the
    // import window, which has no path to report.
    public static MovePlanFile? Parse(string text, string source, out string? error)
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

            var roles = new Dictionary<string, List<MovePlanEntry>>();
            foreach (var jrole in root.GetProperty("roles").EnumerateObject())
            {
                var entries = new List<MovePlanEntry>();
                foreach (var je in jrole.Value.EnumerateArray())
                    entries.Add(ParseEntry(je));
                roles[jrole.Name] = entries;
            }

            if (roles.Count == 0)
            {
                error = $"{source}: moveplan has no roles";
                return null;
            }

            error = null;
            return new MovePlanFile(
                root.GetProperty("module").GetString() ?? "",
                root.GetProperty("pullsUsed").GetInt32(),
                roles);
        }
        catch (Exception ex)
        {
            error = $"{source}: failed to parse moveplan json: {ex.Message}";
            return null;
        }
    }

    private static MovePlanEntry ParseEntry(JsonElement je)
    {
        float? stateEnter = je.TryGetProperty("stateEnter", out var se) ? se.GetSingle() : null;
        float? stateDuration = je.TryGetProperty("stateDuration", out var sd) ? sd.GetSingle() : null;

        return new MovePlanEntry(
            je.GetProperty("stateId").GetUInt32(),
            je.GetProperty("name").GetString() ?? "",
            stateEnter,
            stateDuration,
            je.GetProperty("ref").GetString() ?? "",
            je.GetProperty("refParam").GetInt32(),
            je.GetProperty("offset1").GetSingle(),
            je.GetProperty("offset2").GetSingle(),
            je.GetProperty("radius").GetSingle(),
            je.TryGetProperty("confidence", out var jc) ? jc.GetSingle() : 0f,
            je.TryGetProperty("multimodal", out var jm) && jm.GetBoolean(),
            je.TryGetProperty("samples", out var js) ? js.GetInt32() : 0);
    }
}
