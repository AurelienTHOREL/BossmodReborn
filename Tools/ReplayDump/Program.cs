using BossMod;
using BossMod.Coordination;
using BossMod.Coordination.Learning;

namespace ReplayDump;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            return Usage();
        }

        HeadlessEnv.Initialize();
        return args[0] switch
        {
            "info" => Info(args[1]),
            "extract" when args.Length == 4 && args[2] == "-o" => Extract(args[1], args[3]),
            "learn" => Learn(args[1..]),
            _ => Usage(),
        };
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: ReplayDump info <replay.log>");
        Console.Error.WriteLine("       ReplayDump extract <replay.log|dir> -o <outdir>");
        Console.Error.WriteLine("       ReplayDump learn <replay.log|dir> --store <dir> [--plans <dir>] [--apply] [--jobs <n>]");
        return 2;
    }

    private static int Info(string path)
    {
        var replay = LoadReplay(path);
        Console.WriteLine($"{replay.Path}: game version {replay.GameVersion}, {replay.Ops.Count} ops, {replay.Encounters.Count} encounters");
        for (var i = 0; i < replay.Encounters.Count; ++i)
        {
            var enc = replay.Encounters[i];
            var module = BossModuleRegistry.FindByOID(enc.OID);
            Console.WriteLine($"  [{i}] oid={enc.OID:X} zone={enc.Zone} module={module?.ModuleType.Name ?? "<none>"} duration={enc.Time.Duration:f1}s states={enc.States.Count} errors={enc.Errors.Count} party={enc.PartyMembers.Count}");
        }
        return 0;
    }

    public static Replay LoadReplay(string path)
    {
        var progress = 0f;
        return ReplayParserLog.Parse(path, ref progress, CancellationToken.None);
    }

    private static int Extract(string path, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var logs = Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*.log", SearchOption.AllDirectories).Order().ToList()
            : [path];

        int written = 0, failed = 0;
        foreach (var log in logs)
        {
            try
            {
                var replay = LoadReplay(log);
                var extractor = new PullExtractor(replay);
                for (var i = 0; i < replay.Encounters.Count; ++i)
                {
                    var info = BossModuleRegistry.FindByOID(replay.Encounters[i].OID);
                    if (info == null)
                    {
                        continue; // no module — nothing downstream can anchor to
                    }

                    try
                    {
                        var pull = extractor.Extract(i);
                        var name = OutputName(log, i, info.ModuleType.Name);
                        File.WriteAllText(Path.Combine(outDir, name), pull.ToJson());
                        Console.WriteLine($"OK {name} ({pull.Meta.Outcome}, {pull.Meta.Duration:f0}s, {pull.DamageEvents.Count} dmg events, {pull.Deaths.Count} deaths)");
                        ++written;
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"FAIL {log} encounter {i} ({info.ModuleType.Name}): {e.Message}");
                        ++failed;
                    }
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAIL {log}: {e.Message}");
                ++failed;
            }
        }

        Console.WriteLine($"extracted {written} pulls, {failed} failures");
        return failed == 0 ? 0 : 1; // partial success is still exit 1 — the ingester must know about failed encounters
    }

    // learn <path> --store <learningDir> [--plans <coordinationRoot>] [--apply]
    // Without --apply nothing touches a plan: the store and the per-module changelog are still
    // written, so a dry run is how you see what learning WOULD do. --apply needs --plans, since the
    // adjustments have to land on a selected coordination plan.
    private static int Learn(string[] args)
    {
        string? path = null, storeDir = null, plansDir = null;
        var apply = false;
        var jobs = 0; // 0 = auto
        for (var i = 0; i < args.Length; ++i)
        {
            switch (args[i])
            {
                case "--store" when i + 1 < args.Length:
                    storeDir = args[++i];
                    break;
                case "--plans" when i + 1 < args.Length:
                    plansDir = args[++i];
                    break;
                case "--apply":
                    apply = true;
                    break;
                case "--jobs" when i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedJobs) && parsedJobs > 0:
                    jobs = parsedJobs;
                    ++i;
                    break;
                default:
                    if (path != null)
                        return Usage();
                    path = args[i];
                    break;
            }
        }
        if (path == null || storeDir == null)
            return Usage();
        if (apply && plansDir == null)
        {
            Console.Error.WriteLine("--apply requires --plans <coordination plan directory>");
            return 2;
        }

        var db = plansDir != null ? new CoordinationPlanDatabase(plansDir) : null;
        var opts = new IngestOptions(path, storeDir, new SheetShapeProvider(), ResolveArena, LoadReplay, DateTime.Now)
        {
            Apply = apply,
            MaxParallelism = jobs,
            ApplyAdjustments = db == null ? null : (moduleType, adjustments, rejected) => ApplyTo(db, moduleType, adjustments, rejected),
        };
        return ReplayIngest.Run(opts, Console.Out, Console.Error).ExitCode;
    }

    private static bool ApplyTo(CoordinationPlanDatabase db, Type moduleType,
        IReadOnlyList<PlanAdjustment> adjustments, List<string> rejected)
    {
        var plans = db.GetPlans(moduleType);
        var plan = plans.SelectedIndex >= 0 && plans.SelectedIndex < plans.Plans.Count ? plans.Plans[plans.SelectedIndex] : null;
        if (plan == null)
        {
            rejected.Add($"no coordination plan is selected for {moduleType.Name} in the supplied plan directory");
            return false;
        }
        // no live WorldState offline: CoordinationValidator degrades to the checks that do not need
        // one, which is the same contract the headless tests run under
        if (PlanPatcher.Apply(plan, adjustments, null, rejected) is not { } patched)
        {
            rejected.Add("patch produced no applicable change");
            return false;
        }
        if (!db.TryModifyPlan(plan, patched))
        {
            rejected.Add($"failed to persist the patched plan for {moduleType.Name}");
            return false;
        }
        return true;
    }

    // mirrors PullExtractor.BuildArena: a live BossModule instance is the only source of real arena
    // bounds for a bare replay (no live module.Center/Bounds without one); degrades to a generic
    // default rather than failing the whole encounter when no module or bounds are available.
    private static (WPos Center, float Radius) ResolveArena(uint oid)
    {
        try
        {
            var module = BossModuleRegistry.CreateModuleForTimeline(oid);
            return module != null ? (module.Center, module.Bounds.Radius) : (default, 30f);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"arena info unavailable for oid {oid:X}: {e.Message}");
            return (default, 30f);
        }
    }

    // stable disambiguator: identically named logs in different directories must not collide in outDir
    private static string PathHash(string logPath) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(logPath))))[..8];

    // whitespace-free by construction: the "OK <name> ..." stdout line is parsed with line.split()[1]
    internal static string OutputName(string logPath, int encounterIndex, string moduleTypeName) =>
        $"{SanitizedStem(logPath)}-{PathHash(logPath)}.e{encounterIndex}.{moduleTypeName}.json";

    private static string SanitizedStem(string logPath)
    {
        var stem = Path.GetFileNameWithoutExtension(logPath);
        var chars = stem.ToCharArray();
        for (var i = 0; i < chars.Length; ++i)
        {
            if (char.IsWhiteSpace(chars[i]))
            {
                chars[i] = '_';
            }
        }
        return new string(chars);
    }
}
