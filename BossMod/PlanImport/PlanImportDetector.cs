using System.Text.Json;

namespace BossMod.PlanImport;

public enum PlanImportKind { None, MitPlan, MovePlan }

// Kind == None <=> Error != null, for every instance produced by Probe (the only intended
// construction path) - default(PlanImportProbe) is exempt: it has Kind == None and Error == null.
public readonly record struct PlanImportProbe(PlanImportKind Kind, string Module, string Summary,
    string? Error);

// Reads just the envelope (schemaVersion/module/counts) of a pasted plan so the import window can
// show what it is holding and enable the right importer, without paying for a full parse on every
// keystroke or having to try both parsers to find out.
public static class PlanImportDetector
{
    public static PlanImportProbe Probe(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Failure("nothing to import - paste a plan first");

        try
        {
            using var jdoc = JsonDocument.Parse(text);
            var root = jdoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Failure("not a plan document (expected a json object)");

            var schema = StringProp(root, "schemaVersion");
            var module = StringProp(root, "module") ?? "";
            var pulls = root.TryGetProperty("pullsUsed", out var jp)
                && jp.ValueKind == JsonValueKind.Number && jp.TryGetInt32(out var n)
                ? n : 0;

            return schema switch
            {
                "mitplan-1" => new(PlanImportKind.MitPlan, module,
                    $"mitplan-1 / {ShortModule(module)} ({pulls} pulls, " +
                    $"{ArrayLength(root, "events")} events)",
                    null),
                "moveplan-1" => new(PlanImportKind.MovePlan, module,
                    $"moveplan-1 / {ShortModule(module)} ({pulls} pulls, " +
                    $"{ObjectCount(root, "roles")} roles)",
                    null),
                null => Failure("not a plan document (no schemaVersion)"),
                _ => Failure($"unsupported schemaVersion '{schema}'"),
            };
        }
        catch (JsonException ex)
        {
            return Failure($"failed to parse json: {ex.Message}");
        }
    }

    private static PlanImportProbe Failure(string error) => new(PlanImportKind.None, "", "", error);

    private static string? StringProp(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int ArrayLength(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array
            ? prop.GetArrayLength()
            : 0;

    private static int ObjectCount(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Object)
            return 0;
        var count = 0;
        foreach (var _ in prop.EnumerateObject())
            ++count;
        return count;
    }

    // full module type names are long ("BossMod.Dawntrail.Savage.M10STheXtremes.M10STheXtremes");
    // the last segment is what the user recognizes
    private static string ShortModule(string module)
    {
        var dot = module.LastIndexOf('.');
        return dot >= 0 && dot < module.Length - 1 ? module[(dot + 1)..] : module;
    }
}
