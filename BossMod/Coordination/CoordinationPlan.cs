using System.Text.Json;
using System.Text.Json.Serialization;
using BossMod.Autorotation;

namespace BossMod.Coordination;

// per-encounter, class-agnostic positioning plan: one shared file drives all 8 clients
// (spec 2026-07-02-coordination-planner-design.md par.4); reuses Plan.Entry for state-anchored windows
[JsonConverter(typeof(JsonCoordinationPlanConverter))]
public sealed record class CoordinationPlan(string Name, Type Encounter)
{
    public const int NumRoles = 8; // PartyRolesConfig.Assignment MT..R2

    public string Guid = "";
    public string Name = Name;
    public Type Encounter = Encounter;
    public List<float> PhaseDurations = [];
    public List<Plan.Entry>[] Movement = MakeLanes(); // indexed by (int)PartyRolesConfig.Assignment
    public List<Plan.Entry>[] Constraint = MakeLanes(); // indexed by (int)PartyRolesConfig.Assignment
    public List<Plan.Entry> Utility = []; // single shared lane: DiveEnd invuln for the whole party
    public List<Plan.Entry> BossLane = []; // single shared lane for the encounter's primary target (HoldAt)
    public List<Plan.Entry> RoleRemap = []; // single shared lane: windowed role permutations (half-open windows, at most one active; earliest window start wins)

    private static List<Plan.Entry>[] MakeLanes()
    {
        var lanes = new List<Plan.Entry>[NumRoles];
        for (var i = 0; i < NumRoles; ++i)
            lanes[i] = [];
        return lanes;
    }

    public CoordinationPlan MakeClone() => this with
    {
        PhaseDurations = [.. PhaseDurations],
        Movement = [.. Movement.Select(l => new List<Plan.Entry>([.. l]))],
        Constraint = [.. Constraint.Select(l => new List<Plan.Entry>([.. l]))],
        Utility = [.. Utility],
        BossLane = [.. BossLane],
        RoleRemap = [.. RoleRemap.Select(static e => e.Value is RoleRemapValue rv
            ? new Plan.Entry(rv with { }) { StateID = e.StateID, TimeSinceActivation = e.TimeSinceActivation, WindowLength = e.WindowLength, Disabled = e.Disabled }
            : e)]
    };
}

// mirrors JsonPlanConverter: encounter/options by name, StateID as hex, non-default fields only
public class JsonCoordinationPlanConverter : JsonConverter<CoordinationPlan>
{
    public override CoordinationPlan? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var jdoc = JsonDocument.ParseValue(ref reader);
        var name = jdoc.RootElement.GetProperty(nameof(CoordinationPlan.Name)).GetString() ?? "";
        var encName = jdoc.RootElement.GetProperty(nameof(CoordinationPlan.Encounter)).GetString() ?? "";
        var encType = Type.GetType(encName);
        var encInfo = encType != null ? BossModuleRegistry.FindByType(encType) : null;
        if (encInfo == null)
        {
            Service.Log($"Error while deserializing coordination plan {name}: failed to find encounter {encName}");
            return null;
        }

        var res = new CoordinationPlan(name, encType!);
        foreach (var jd in jdoc.RootElement.GetProperty(nameof(CoordinationPlan.PhaseDurations)).EnumerateArray())
        {
            res.PhaseDurations.Add(jd.GetSingle());
        }

        if (jdoc.RootElement.TryGetProperty("Lanes", out var jlanes))
        {
            foreach (var jrole in jlanes.EnumerateObject())
            {
                if (!Enum.TryParse<PartyRolesConfig.Assignment>(jrole.Name, out var role) || role is < PartyRolesConfig.Assignment.MT or >= PartyRolesConfig.Assignment.Unassigned)
                {
                    Service.Log($"Error while deserializing coordination plan {name}: unknown role {jrole.Name}");
                    continue;
                }

                ReadLane(jrole.Value, "Movement", CoordinationLane.Movement, res.Movement[(int)role], name, jrole.Name);
                ReadLane(jrole.Value, "Constraint", CoordinationLane.Constraint, res.Constraint[(int)role], name, jrole.Name);
            }
        }

        if (jdoc.RootElement.TryGetProperty("Boss", out var jboss))
            ReadLaneEntries(jboss, CoordinationLane.Boss, res.BossLane, name, "Boss lane");

        if (jdoc.RootElement.TryGetProperty("Utility", out var jutility))
            ReadLaneEntries(jutility, CoordinationLane.Utility, res.Utility, name, "Utility lane");

        if (jdoc.RootElement.TryGetProperty(nameof(CoordinationPlan.RoleRemap), out var jremap))
        {
            foreach (var js in jremap.EnumerateArray())
            {
                var e = new Plan.Entry(new RoleRemapValue());
                ReadEntryFields(ref e, js);
                res.RoleRemap.Add(e);
            }
        }

        return res;
    }

    public override void Write(Utf8JsonWriter writer, CoordinationPlan value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString(nameof(CoordinationPlan.Name), value.Name);
        writer.WriteString(nameof(CoordinationPlan.Encounter), value.Encounter.FullName);
        writer.WriteStartArray(nameof(CoordinationPlan.PhaseDurations));
        foreach (var d in value.PhaseDurations)
            writer.WriteNumberValue(d);
        writer.WriteEndArray();
        writer.WriteStartObject("Lanes");
        for (var i = 0; i < CoordinationPlan.NumRoles; ++i)
        {
            var movement = value.Movement[i];
            var constraint = value.Constraint[i];
            if (movement.Count == 0 && constraint.Count == 0)
                continue;

            writer.WriteStartObject(((PartyRolesConfig.Assignment)i).ToString());
            WriteLane(writer, "Movement", movement);
            WriteLane(writer, "Constraint", constraint);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        WriteLane(writer, "Boss", value.BossLane);
        WriteLane(writer, "Utility", value.Utility);
        WriteRemapLane(writer, value.RoleRemap);
        writer.WriteEndObject();
    }

    private static void ReadLane(JsonElement jrole, string laneKey, CoordinationLane lane, List<Plan.Entry> dest, string planName, string roleName)
    {
        if (jrole.TryGetProperty(laneKey, out var jlane))
            ReadLaneEntries(jlane, lane, dest, planName, $"{laneKey} lane for {roleName}");
    }

    private static void ReadLaneEntries(JsonElement jlane, CoordinationLane lane, List<Plan.Entry> dest, string planName, string laneDesc)
    {
        foreach (var js in jlane.EnumerateArray())
        {
            var optName = js.GetProperty(nameof(CoordinationValue.Option)).GetString() ?? "";
            if (!Enum.TryParse<CoordinationDirective>(optName, out var opt) || !Enum.IsDefined(opt) || (opt != CoordinationDirective.Disabled && !opt.IsValidFor(lane)))
            {
                Service.Log($"Error while deserializing coordination plan {planName}: invalid directive {optName} in {laneDesc}");
                continue;
            }

            var e = new Plan.Entry(new CoordinationValue() { Option = opt });
            ReadEntryFields(ref e, js);
            dest.Add(e);
        }
    }

    private static void WriteLane(Utf8JsonWriter writer, string laneKey, List<Plan.Entry> lane)
    {
        if (lane.Count == 0)
            return;

        writer.WriteStartArray(laneKey);
        foreach (var e in lane)
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(CoordinationValue.Option), ((CoordinationValue)e.Value).Option.ToString());
            WriteEntryFields(writer, e);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteRemapLane(Utf8JsonWriter writer, List<Plan.Entry> lane)
    {
        if (lane.Count == 0)
            return;
        writer.WriteStartArray(nameof(CoordinationPlan.RoleRemap));
        foreach (var e in lane)
        {
            writer.WriteStartObject();
            WriteEntryFields(writer, e);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    // mirror of JsonPlanConverter.ReadEntryFields/WriteEntryFields (private there, so duplicated)
    private static void ReadEntryFields(ref Plan.Entry entry, in JsonElement jelem)
    {
        entry.StateID = uint.Parse((jelem.GetProperty(nameof(Plan.Entry.StateID)).GetString() ?? "")[2..], System.Globalization.NumberStyles.HexNumber);
        entry.TimeSinceActivation = jelem.GetProperty(nameof(Plan.Entry.TimeSinceActivation)).GetSingle();
        entry.WindowLength = jelem.GetProperty(nameof(Plan.Entry.WindowLength)).GetSingle();
        if (jelem.TryGetProperty(nameof(Plan.Entry.Disabled), out var jdisabled))
            entry.Disabled = jdisabled.GetBoolean();

        entry.Value.DeserializeFields(jelem);
    }

    private static void WriteEntryFields(Utf8JsonWriter writer, in Plan.Entry entry)
    {
        writer.WriteString(nameof(Plan.Entry.StateID), $"0x{entry.StateID:X8}");
        writer.WriteNumber(nameof(Plan.Entry.TimeSinceActivation), entry.TimeSinceActivation);
        writer.WriteNumber(nameof(Plan.Entry.WindowLength), entry.WindowLength);
        if (entry.Disabled)
            writer.WriteBoolean(nameof(Plan.Entry.Disabled), entry.Disabled);

        entry.Value.SerializeFields(writer);
    }
}
