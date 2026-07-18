using BossMod.Autorotation;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BossMod.LogPlanner;

// Serialization for pushing a whole batch of generated cooldown plans over the multibox
// transport in ONE message (the plan/cmd channels are latest-wins mailboxes - per-job messages
// would drop all but the last). Mirrors CoordinationPlanSync: guid travels in the envelope
// because the plan converter keeps it as the filename.
public static class LogPlanBatchSync
{
    // the guid becomes a filename in PlanDatabase - reject anything that isn't a plain token
    private static readonly Regex ValidGuid = new("^[A-Za-z0-9-]+$", RegexOptions.Compiled);

    public static string Serialize(long batchId, Type encounter, IEnumerable<Plan> plans)
    {
        using var stream = new MemoryStream();
        using (var writer = Serialization.WriteJson(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("batchId", batchId);
            writer.WriteString("encounter", encounter.FullName);
            writer.WriteStartArray("plans");
            foreach (var plan in plans)
            {
                writer.WriteStartObject();
                writer.WriteString("class", plan.Class.ToString());
                writer.WriteString("guid", plan.Guid);
                writer.WritePropertyName("plan");
                JsonSerializer.Serialize(writer, plan, Serialization.BuildSerializationOptions());
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // upserts (by guid) and selects only the entries matching myClass; returns (batchId, null)
    // when the batch has no plan for myClass (class-mismatch ack), null on parse failure
    public static (long BatchId, string? PlanName)? Apply(string json, PlanDatabase db,
        Class myClass)
    {
        try
        {
            using var jdoc = JsonDocument.Parse(json);
            var batchId = jdoc.RootElement.GetProperty("batchId").GetInt64();
            string? appliedName = null;
            foreach (var item in jdoc.RootElement.GetProperty("plans").EnumerateArray())
                appliedName = ApplyItem(item, db, myClass) ?? appliedName;
            return (batchId, appliedName);
        }
        catch (Exception ex)
        {
            Service.Log($"[LogPlanner] failed to apply plan batch: {ex}");
            return null;
        }
    }

    private static string? ApplyItem(JsonElement item, PlanDatabase db, Class myClass)
    {
        var clsStr = item.GetProperty("class").GetString();
        if (!Enum.TryParse<Class>(clsStr, out var cls) || cls != myClass)
            return null;

        var guid = item.GetProperty("guid").GetString();
        if (string.IsNullOrEmpty(guid) || !ValidGuid.IsMatch(guid))
        {
            Service.Log($"[LogPlanner] skipped batch item with invalid guid: '{guid}'");
            return null;
        }

        var options = Serialization.BuildSerializationOptions();
        var plan = item.GetProperty("plan").Deserialize<Plan>(options);
        if (plan == null)
            return null;

        plan.Guid = guid;
        var list = db.GetPlans(plan.Encounter, cls);
        var existing = list.Plans.Find(p => p.Guid == guid);
        db.ModifyPlan(existing, plan);
        var index = list.Plans.FindIndex(p => p.Guid == guid);
        if (index >= 0 && list.SelectedIndex != index)
        {
            list.SelectedIndex = index;
            db.ModifyManifest(plan.Encounter, cls);
        }
        return plan.Name;
    }
}
