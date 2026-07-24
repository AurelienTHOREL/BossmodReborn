using System.IO;
using System.Text.Json;

namespace BossMod.Coordination;

// on-disk store for coordination plans; mirrors Autorotation.PlanDatabase minus the class
// dimension (coordination plans are shared by the whole raid, so keyed by encounter only).
// plans in the database are treated as immutable; ModifyPlan replaces instances.
public sealed class CoordinationPlanDatabase
{
    public record class PlanList
    {
        public int SelectedIndex = -1;
        public List<CoordinationPlan> Plans = [];
    }

    public static readonly VersionedJSONSchema Schema = new(); // v0, no converters yet

    public readonly Dictionary<Type, PlanList> Plans = [];
    public Event<Type> ListModified = new();
    public Event<CoordinationPlan?, CoordinationPlan?> PlanModified = new(); // (old, new)

    // the directory plans are stored under (== the ctor's rootPath); learning wants this to derive
    // its own store path (BossMod/Coordination/Learning/PullObserver.cs:StorePathFor) rather than
    // re-deriving ConfigDirectory + "/coordination" from Service.PluginInterface independently.
    public string RootPath => _planStore.FullName;

    private readonly FileInfo _manifestPath;
    private readonly DirectoryInfo _planStore;

    public CoordinationPlanDatabase(string rootPath)
    {
        _manifestPath = new(rootPath + ".manifest.json");
        _planStore = new(rootPath);
        if (!_planStore.Exists)
            _planStore.Create();

        Dictionary<string, CoordinationPlan> foundPlans = [];
        var serOptions = Serialization.BuildSerializationOptions();
        foreach (var f in _planStore.EnumerateFiles("*.json"))
        {
            try
            {
                var data = Schema.Load(f);
                using var json = data.document;
                var plan = data.payload.Deserialize<CoordinationPlan>(serOptions);
                if (plan != null)
                {
                    plan.Guid = f.Name[..^5];
                    foundPlans[plan.Guid] = plan;
                }
            }
            catch (Exception ex)
            {
                Service.Log($"Failed to parse coordination plan '{f.FullName}': {ex}");
            }
        }

        if (_manifestPath.Exists)
        {
            try
            {
                using var json = Serialization.ReadJson(_manifestPath.FullName);
                _ = json.RootElement.GetProperty("version").GetInt32();
                var payload = json.RootElement.GetProperty("payload");
                foreach (var enc in payload.EnumerateObject())
                {
                    var encType = Type.GetType(enc.Name);
                    var encInfo = encType != null ? BossModuleRegistry.FindByType(encType) : null;
                    if (encInfo == null)
                    {
                        Service.Log($"Error while deserializing coordination plan database: failed to find encounter {enc.Name}");
                        continue;
                    }

                    var planList = Plans[encType!] = new();
                    planList.SelectedIndex = enc.Value.GetProperty(nameof(PlanList.SelectedIndex)).GetInt32();
                    foreach (var planRef in enc.Value.GetProperty(nameof(PlanList.Plans)).EnumerateArray())
                    {
                        var planGuid = planRef.GetString() ?? "";
                        if (!foundPlans.Remove(planGuid, out var plan) || plan.Encounter != encType)
                        {
                            Service.Log($"Error while deserializing coordination plan database: bad reference '{planGuid}' for {enc.Name}");
                            if (plan != null)
                                foundPlans[planGuid] = plan; // wrong bucket - re-add so it lands in the right one below
                            if (planList.SelectedIndex == planList.Plans.Count)
                                planList.SelectedIndex = -1;
                            else if (planList.SelectedIndex > planList.Plans.Count)
                                --planList.SelectedIndex;
                        }
                        else
                        {
                            planList.Plans.Add(plan);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Service.Log($"Failed to parse coordination plan database '{_manifestPath}': {ex}");
            }
        }

        foreach (var plan in foundPlans.Values)
        {
            Service.Log($"Found coordination plan unreferenced by database: '{plan.Guid}' for {plan.Encounter.FullName}");
            GetPlans(plan.Encounter).Plans.Add(plan);
        }
    }

    public PlanList GetPlans(Type module) => Plans.GetOrAdd(module);

    // the only supported way to change which plan an encounter executes: persists the choice and
    // fires ListModified, which is what the multibox auto-push (Plugin.SendCoordinationPlanToAlts)
    // listens on. Pass -1 to deselect. Returns false (writing nothing) for an out-of-range index
    // or a selection that is already current, so callers can't spam the manifest.
    public bool SelectPlan(Type encounter, int index)
    {
        var list = GetPlans(encounter);
        if (index < -1 || index >= list.Plans.Count || index == list.SelectedIndex)
            return false;
        list.SelectedIndex = index;
        ModifyManifest(encounter);
        return true;
    }

    // reference identity, not '==': CoordinationPlan is a record, so a shallow copy compares equal
    // while being a different plan as far as the database is concerned. The multibox push gate
    // depends on this distinction.
    public bool IsSelected(CoordinationPlan plan)
    {
        var list = GetPlans(plan.Encounter);
        return list.SelectedIndex >= 0 && list.SelectedIndex < list.Plans.Count
            && ReferenceEquals(list.Plans[list.SelectedIndex], plan);
    }

    public void ModifyManifest(Type encounter)
    {
        ListModified.Fire(encounter);
        try
        {
            using var fstream = new FileStream(_manifestPath.FullName, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var jwriter = Serialization.WriteJson(fstream);
            jwriter.WriteStartObject();
            jwriter.WriteNumber("version", 0);
            jwriter.WriteStartObject("payload");
            foreach (var (enc, planList) in Plans)
            {
                if (planList.Plans.Count == 0)
                    continue;

                jwriter.WriteStartObject(enc.FullName!);
                jwriter.WriteNumber(nameof(PlanList.SelectedIndex), planList.SelectedIndex);
                jwriter.WriteStartArray(nameof(PlanList.Plans));
                foreach (var p in planList.Plans)
                    jwriter.WriteStringValue(p.Guid);
                jwriter.WriteEndArray();
                jwriter.WriteEndObject();
            }
            jwriter.WriteEndObject();
            jwriter.WriteEndObject();
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to write coordination manifest to '{_manifestPath.FullName}': {ex}");
        }
    }

    // either existing or modified must be non-null
    public void ModifyPlan(CoordinationPlan? existing, CoordinationPlan? modified)
    {
        if (existing == null)
        {
            SavePlan(modified!);
            GetPlans(modified!.Encounter).Plans.Add(modified);
            ModifyManifest(modified.Encounter);
        }
        else if (modified == null)
        {
            DeletePlan(existing);
            var plans = Plans[existing.Encounter];
            var index = plans.Plans.IndexOf(existing);
            plans.Plans.RemoveAt(index);
            if (plans.SelectedIndex == index)
                plans.SelectedIndex = -1;
            else if (plans.SelectedIndex > index)
                --plans.SelectedIndex;
            ModifyManifest(existing.Encounter);
        }
        else if (existing.Guid == modified.Guid && existing.Encounter == modified.Encounter)
        {
            SavePlan(modified);
            var plans = Plans[existing.Encounter].Plans;
            var index = plans.IndexOf(existing);
            plans[index] = modified;
        }
        else
        {
            Service.Log("Trying to change guid/encounter of a coordination plan, which is not supported");
            return;
        }

        PlanModified.Fire(existing, modified);
    }

    // learned-patch path: persistence must succeed BEFORE the in-memory swap and any sync push
    // (spec 2026-07-17-coordination-learning-design.md par.2.4); ModifyPlan keeps its lenient
    // semantics for interactive editor use, where a failed disk write should still update memory.
    public bool TryModifyPlan(CoordinationPlan existing, CoordinationPlan modified)
    {
        if (existing.Guid != modified.Guid || existing.Encounter != modified.Encounter)
            return false;
        if (!SavePlan(modified))
            return false;
        var plans = Plans[existing.Encounter].Plans;
        var index = plans.IndexOf(existing);
        if (index < 0)
            return false;
        plans[index] = modified;
        PlanModified.Fire(existing, modified);
        return true;
    }

    private bool SavePlan(CoordinationPlan plan)
    {
        var filename = $"{_planStore.FullName}/{plan.Guid}.json";
        try
        {
            Schema.Save(new(filename), jwriter => JsonSerializer.Serialize(jwriter, plan, Serialization.BuildSerializationOptions()));
            Service.Log($"Coordination plan saved successfully to '{filename}'");
            return true;
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to write coordination plan to '{filename}': {ex}");
            return false;
        }
    }

    private void DeletePlan(CoordinationPlan plan)
    {
        var filename = $"{_planStore.FullName}/{plan.Guid}.json";
        try
        {
            new FileInfo(filename).Delete();
            Service.Log($"Coordination plan '{filename}' deleted successfully");
        }
        catch (Exception ex)
        {
            Service.Log($"Failed to delete coordination plan '{filename}': {ex}");
        }
    }
}
