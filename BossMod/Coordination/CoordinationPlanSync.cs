using System.IO;
using System.Text.Json;

namespace BossMod.Coordination;

// serialization for pushing coordination plans over the multibox transport: the plan converter
// stores the guid as the filename rather than in the payload, so sync messages wrap the plan in
// an envelope that carries it explicitly
public static class CoordinationPlanSync
{
    public static string Serialize(CoordinationPlan plan)
    {
        using var stream = new MemoryStream();
        using (var writer = Serialization.WriteJson(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("guid", plan.Guid);
            writer.WritePropertyName("plan");
            JsonSerializer.Serialize(writer, plan, Serialization.BuildSerializationOptions());
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // upserts the synced plan into the local database (matching by guid) and selects it, so the
    // local CoordinationManager starts executing it; returns the plan name, or null on failure
    public static string? Apply(string json)
    {
        var db = CoordinationManager.Database;
        if (db == null)
            return null;

        try
        {
            using var jdoc = JsonDocument.Parse(json);
            var guid = jdoc.RootElement.GetProperty("guid").GetString();
            if (string.IsNullOrEmpty(guid))
                return null;

            var plan = jdoc.RootElement.GetProperty("plan").Deserialize<CoordinationPlan>(Serialization.BuildSerializationOptions());
            if (plan == null)
                return null; // converter logs details (e.g. unknown encounter)

            plan.Guid = guid;
            var list = db.GetPlans(plan.Encounter);
            var existing = list.Plans.Find(p => p.Guid == guid);
            db.ModifyPlan(existing, plan);
            // -1 would mean "deselect"; a synced plan that somehow failed to land in the list must
            // not silently clear the alt's current selection
            var index = list.Plans.IndexOf(plan);
            if (index >= 0)
                db.SelectPlan(plan.Encounter, index);
            return plan.Name;
        }
        catch (Exception ex)
        {
            Service.Log($"[Coordination] Failed to apply synced plan: {ex}");
            return null;
        }
    }
}
