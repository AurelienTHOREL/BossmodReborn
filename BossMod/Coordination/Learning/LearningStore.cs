using System.IO;
using System.Reflection;
using System.Text.Json;

namespace BossMod.Coordination.Learning;

// one position sample: a role's location at cast resolve, expressed in both candidate frames
// (boss = caster-facing frame, arena = world offset from arena center); spec par.2.3
public sealed record class RoleSample(int Role, float BossX, float BossZ, float ArenaX, float ArenaZ, bool Hit, bool Died);

// one observed cast instance of a mechanic in one pull
public sealed record class PullSample(float CastStateTime, float ResolveStateTime,
    float BossFrameX, float BossFrameZ, float ArenaX, float ArenaZ, List<RoleSample> Roles);

public sealed class MechanicRecord
{
    public int PullsObserved;
    public List<PullSample> Pulls = [];
    public string LearnedEntryId = "";
    public int DeathsSinceEntry;
    public int IneffectiveRefinements;
    public bool Suppressed;

    public void AddPull(PullSample sample)
    {
        Pulls.Add(sample);
        if (Pulls.Count > LearningStore.MaxPulls)
            Pulls.RemoveAt(0);
    }
}

// per-encounter statistical memory, persisted as a sidecar JSON next to the plan database
public sealed class LearningStore
{
    public const int MaxPulls = 20;

    public Dictionary<string, MechanicRecord> Records { get; set; } = [];
    public HashSet<string> ProcessedLogs { get; set; } = [];

    public MechanicRecord GetOrAdd(MechanicFingerprint fp)
    {
        var key = fp.ToString();
        if (!Records.TryGetValue(key, out var rec))
            Records[key] = rec = new();
        return rec;
    }

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        IncludeFields = true,
        WriteIndented = true
    };

    private static void TryLog(string msg)
    {
        try
        {
            var serviceType = Type.GetType("BossMod.Service");
            if (serviceType != null)
            {
                var logMethod = serviceType.GetMethod("Log", BindingFlags.Static | BindingFlags.Public);
                if (logMethod != null)
                {
                    logMethod.Invoke(null, [msg]);
                }
            }
        }
        catch
        {
            // no-op if service is unavailable (e.g., in tests without Lumina)
        }
    }

    public static LearningStore Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new();
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<LearningStore>(stream, _jsonOptions) ?? new();
        }
        catch (Exception ex)
        {
            TryLog($"[Learning] failed to load store '{path}', starting empty: {ex.Message}");
            return new();
        }
    }

    public bool Save(string path)
    {
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = File.Create(tmp))
                JsonSerializer.Serialize(stream, this, _jsonOptions);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            TryLog($"[Learning] failed to save store '{path}': {ex}");
            try { File.Delete(tmp); } catch { /* best-effort temp cleanup */ }
            return false;
        }
    }
}
