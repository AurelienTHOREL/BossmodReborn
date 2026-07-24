using BossMod;
using BossMod.Coordination.Learning;

namespace ReplayDump;

// testable seam behind Program's "learn" subcommand: batch-mirrors Extract() (per-log/per-encounter
// isolation, summary line, exit 0 iff nothing failed) but wired through LearningBackfill.ProcessReplay
// instead of PullExtractor. Arena lookup and shape provider are injected rather than resolved inline
// so tests can supply fixed values instead of constructing a live BossModule or touching Lumina.
public static class LearnCommand
{
    public readonly record struct Result(int Learned, int Skipped, int Failed)
    {
        public int ExitCode => Failed == 0 ? 0 : 1;
    }

    public static Result Run(string path, string storeDir, IActionShapeProvider shapes,
        Func<uint, (WPos Center, float Radius)> resolveArena, Func<string, Replay> loadReplay,
        TextWriter stdout, TextWriter stderr)
    {
        var logs = Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*.log", SearchOption.AllDirectories).Order().ToList()
            : [path];

        var stores = new Dictionary<Type, LearningStore>();
        int learned = 0, skipped = 0, failed = 0;

        foreach (var log in logs)
        {
            try
            {
                ProcessLog(log, storeDir, shapes, resolveArena, loadReplay, stdout, stderr, stores, ref learned, ref skipped, ref failed);
            }
            catch (Exception e)
            {
                stderr.WriteLine($"FAIL {log}: {e.Message}");
                ++failed;
            }
        }

        stdout.WriteLine($"learned {learned}, skipped {skipped}, failed {failed}");
        return new(learned, skipped, failed);
    }

    private static void ProcessLog(string log, string storeDir, IActionShapeProvider shapes,
        Func<uint, (WPos Center, float Radius)> resolveArena, Func<string, Replay> loadReplay,
        TextWriter stdout, TextWriter stderr,
        Dictionary<Type, LearningStore> stores, ref int learned, ref int skipped, ref int failed)
    {
        var replay = loadReplay(log);
        var seen = new HashSet<Type>();
        foreach (var enc in replay.Encounters)
        {
            var info = BossModuleRegistry.FindByOID(enc.OID);
            if (info == null || !seen.Add(info.ModuleType))
                continue; // no module — nothing to learn; or already handled for this log above

            try
            {
                ProcessEncounterType(replay, info, storeDir, shapes, resolveArena, stdout, stores, ref learned, ref skipped);
            }
            catch (Exception e)
            {
                stderr.WriteLine($"FAIL {log} {info.ModuleType.Name}: {e.Message}");
                ++failed;
            }
        }
    }

    private static void ProcessEncounterType(Replay replay, BossModuleRegistry.Info info, string storeDir,
        IActionShapeProvider shapes, Func<uint, (WPos Center, float Radius)> resolveArena, TextWriter stdout,
        Dictionary<Type, LearningStore> stores, ref int learned, ref int skipped)
    {
        var moduleType = info.ModuleType;
        var storePath = StorePathFor(storeDir, moduleType);
        if (!stores.TryGetValue(moduleType, out var store))
        {
            stores[moduleType] = store = LearningStore.Load(storePath);
        }

        var key = $"{replay.Path}|{moduleType.FullName}";
        if (replay.Path.Length > 0 && store.ProcessedLogs.Contains(key))
        {
            stdout.WriteLine($"SKIP {moduleType.Name} (already processed)");
            ++skipped;
            return;
        }

        var (center, radius) = resolveArena(info.PrimaryActorOID);
        var n = LearningBackfill.ProcessReplay(replay, moduleType, store, shapes, center, radius);
        stdout.WriteLine(n == 0
            ? $"LEARNED {moduleType.Name} (0 encounters matched filters)"
            : $"LEARNED {moduleType.Name} ({n} encounter(s) processed)");
        ++learned;

        if (!store.Save(storePath))
        {
            throw new InvalidOperationException($"failed to save learning store '{storePath}'");
        }
    }

    private static string StorePathFor(string storeDir, Type moduleType) =>
        Path.Combine(storeDir, moduleType.FullName + ".json");
}
