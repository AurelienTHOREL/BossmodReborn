using System.IO;
using System.Threading.Tasks;

namespace BossMod.Coordination.Learning;

// how a replay reaches the learning pipeline. Everything the ingest needs from its host is a
// delegate, so the in-game command (`/bmr learn`) and the offline CLI share one implementation
// instead of the CLI owning a private copy that the plugin could never run.
public sealed record class IngestOptions(
    string Path,                                        // a .log file, or a folder scanned recursively
    string LearningDir,                                 // where stores and changelogs live
    IActionShapeProvider Shapes,
    Func<uint, (WPos Center, float Radius)> ResolveArena,
    Func<string, Replay> LoadReplay,
    DateTime Timestamp)
{
    // false (the default) analyses and writes the changelog without touching any plan
    public bool Apply { get; init; }

    // when set, only encounters belonging to this module are learned from and every other module in
    // the log is ignored. `/bmr learn` always sets it to the active module: a replay folder holds
    // every fight you have ever recorded, and folding all of them in from one command would rewrite
    // plans for fights you are not working on. It also lets the already-processed check run BEFORE
    // parsing, since the store key is known up front.
    public Type? OnlyModule { get; init; }

    // how many replays to parse at once. 0 (the default) picks a conservative degree from the CPU
    // count. 1 disables parallelism entirely. Parsing is the bottleneck - a raid night's folder is
    // hundreds of megabytes - and it is per-log independent, so it is the only stage that runs wide;
    // see Run for why the analysis stage cannot. LoadReplay is invoked from worker threads, so a
    // host delegate that closes over mutable state must be thread-safe or set this to 1.
    public int MaxParallelism { get; init; }

    // patches the module's selected plan with the adjustments and persists it; returns false when
    // nothing was applied, having appended the reason to the supplied list. This is the ONLY seam
    // that touches plan state, so a host with thread affinity (the plugin, whose plan database and
    // WorldState are framework-thread-only) marshals inside this one delegate rather than making
    // the whole ingest main-thread work. Null = the host cannot apply at all.
    public Func<Type, IReadOnlyList<PlanAdjustment>, List<string>, bool>? ApplyAdjustments { get; init; }
}

public sealed record class IngestLogResult(string Log, string Module, int Encounters, LearningReport Report, bool Applied);

public sealed record class IngestReport(List<IngestLogResult> Results, int Learned, int Skipped, int Failed, int Scanned)
{
    public int ExitCode => Failed == 0 ? 0 : 1;

    // Scanned counts every log considered; a log holding no encounter for the requested module is
    // neither learned nor skipped, so without it a filtered run reads as if it did nothing
    public string Summary => $"scanned {Scanned} log(s); learned {Learned}, skipped {Skipped}, failed {Failed}";
}

public static class ReplayIngest
{
    // replays are parsed on worker threads, then analysed one at a time in log order.
    //
    // The analysis stage is deliberately NOT parallel and never should be: every mechanic's verdict
    // depends on the pulls already folded into the store (frame election, cross-pull shape
    // bracketing, refinement/suppression counters), so the store is order-dependent shared state.
    // Running it wide would race the store AND make the learned plan depend on thread scheduling -
    // two runs over the same folder could disagree. Parsing carries none of that: each log becomes
    // its own Replay over its own WorldState, and it is where the wall-clock actually goes.
    public static IngestReport Run(IngestOptions opt, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var logs = EnumerateLogs(opt.Path);
        var stores = new Dictionary<Type, LearningStore>();
        var results = new List<IngestLogResult>();
        int learned = 0, skipped = 0, failed = 0;

        // cheap pass first: with a module filter these need no parse at all, so they must not
        // occupy a parse slot
        var pending = new List<string>(logs.Count);
        foreach (var log in logs)
        {
            if (opt.OnlyModule is { } only && LoadStore(opt, only, stores).ProcessedLogs.Contains(LearningBackfill.ProcessedKey(log, only)))
            {
                stdout?.WriteLine($"SKIP {only.Name} (already processed)");
                ++skipped;
            }
            else
            {
                pending.Add(log);
            }
        }

        var degree = ResolveParallelism(opt);
        // one chunk at a time bounds how many parsed replays are resident at once
        for (var i = 0; i < pending.Count;)
        {
            var chunk = NextChunk(pending, ref i, degree, MaxInFlightLogBytes);
            var parsed = ParseChunk(opt, chunk, degree);
            for (var j = 0; j < chunk.Count; ++j)
            {
                var (replay, error) = parsed[j];
                if (error != null || replay == null)
                {
                    stderr?.WriteLine($"FAIL {chunk[j]}: {error?.Message ?? "parser returned nothing"}");
                    Service.Log($"[Learning] ingest failed for '{chunk[j]}': {error}");
                    ++failed;
                    continue;
                }
                try
                {
                    AnalyzeReplay(opt, replay, stores, results, stdout, stderr, ref learned, ref skipped, ref failed);
                }
                catch (Exception e)
                {
                    stderr?.WriteLine($"FAIL {chunk[j]}: {e.Message}");
                    Service.Log($"[Learning] ingest failed for '{chunk[j]}': {e}");
                    ++failed;
                }
            }
        }

        var report = new IngestReport(results, learned, skipped, failed, logs.Count);
        stdout?.WriteLine(report.Summary);
        return report;
    }

    // half the cores, capped: replay parsing is allocation-heavy, so more workers mostly buys GC
    // pressure and resident memory rather than throughput
    public const int DefaultMaxParallelism = 4;

    // a parsed Replay measured roughly 11x its on-disk log, so a purely count-based bound would let
    // four 70 MB logs reach several GB resident - unacceptable inside the game process. Chunks are
    // therefore capped by cumulative log size as well, which quietly degrades to sequential parsing
    // for the largest logs (exactly the ones that would blow the budget).
    internal const long MaxInFlightLogBytes = 96L << 20;

    // always yields at least one log, even one larger than the whole budget
    internal static List<string> NextChunk(List<string> pending, ref int index, int degree, long maxBytes)
    {
        var chunk = new List<string>(degree);
        var bytes = 0L;
        while (index < pending.Count && chunk.Count < degree)
        {
            var size = LogSize(pending[index]);
            if (chunk.Count > 0 && bytes + size > maxBytes)
                break;
            bytes += size;
            chunk.Add(pending[index++]);
        }
        return chunk;
    }

    // an unreadable log costs nothing to schedule; the parse itself will report the real failure
    private static long LogSize(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static int ResolveParallelism(IngestOptions opt)
        => opt.MaxParallelism > 0
            ? opt.MaxParallelism
            : Math.Clamp(Environment.ProcessorCount / 2, 1, DefaultMaxParallelism);

    // failures are captured per slot rather than thrown: one corrupt log must not cancel the whole
    // chunk, and Parallel.For would surface it as an AggregateException with no per-log attribution
    private static (Replay? Replay, Exception? Error)[] ParseChunk(IngestOptions opt, List<string> chunk, int degree)
    {
        var parsed = new (Replay? Replay, Exception? Error)[chunk.Count];
        if (degree <= 1 || chunk.Count == 1)
        {
            for (var i = 0; i < chunk.Count; ++i)
                parsed[i] = ParseOne(opt, chunk[i]);
            return parsed;
        }

        Parallel.For(0, chunk.Count, new ParallelOptions { MaxDegreeOfParallelism = degree },
            i => parsed[i] = ParseOne(opt, chunk[i]));
        return parsed;
    }

    private static (Replay? Replay, Exception? Error) ParseOne(IngestOptions opt, string log)
    {
        try
        {
            return (opt.LoadReplay(log), null);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    public static List<string> EnumerateLogs(string path)
        => Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*.log", SearchOption.AllDirectories).Order().ToList()
            : [path];

    // sequential stage: mutates the stores, writes changelogs and applies patches, all in log order
    private static void AnalyzeReplay(IngestOptions opt, Replay replay, Dictionary<Type, LearningStore> stores,
        List<IngestLogResult> results, TextWriter? stdout, TextWriter? stderr,
        ref int learned, ref int skipped, ref int failed)
    {
        var seen = new HashSet<Type>();
        foreach (var enc in replay.Encounters)
        {
            var info = BossModuleRegistry.FindByOID(enc.OID);
            if (info == null || (opt.OnlyModule != null && info.ModuleType != opt.OnlyModule) || !seen.Add(info.ModuleType))
                continue; // no module, not the requested one, or already handled for this log

            try
            {
                var result = ProcessEncounterType(opt, replay, info, stores, stdout);
                if (result == null)
                {
                    stdout?.WriteLine($"SKIP {info.ModuleType.Name} (already processed)");
                    ++skipped;
                }
                else
                {
                    results.Add(result);
                    ++learned;
                }
            }
            catch (Exception e)
            {
                stderr?.WriteLine($"FAIL {replay.Path} {info.ModuleType.Name}: {e.Message}");
                Service.Log($"[Learning] ingest failed for '{replay.Path}' {info.ModuleType.Name}: {e}");
                ++failed;
            }
        }
    }

    // null = this log was already folded into the store for this module
    private static IngestLogResult? ProcessEncounterType(IngestOptions opt, Replay replay,
        BossModuleRegistry.Info info, Dictionary<Type, LearningStore> stores, TextWriter? stdout)
    {
        var moduleType = info.ModuleType;
        var storePath = LearningPaths.StoreFor(opt.LearningDir, moduleType);
        var store = LoadStore(opt, moduleType, stores);

        if (replay.Path.Length > 0 && store.ProcessedLogs.Contains(LearningBackfill.ProcessedKey(replay.Path, moduleType)))
            return null;

        var (center, radius) = opt.ResolveArena(info.PrimaryActorOID);
        var backfill = LearningBackfill.ProcessReplay(replay, moduleType, store, opt.Shapes, center, radius);

        // the store must be durable before a plan is patched from it, exactly as the live path
        // orders it (PullObserver.RunAnalysis): a patch whose supporting observations were lost
        // could never be refined or rolled back afterwards
        if (!store.Save(storePath))
            throw new InvalidOperationException($"failed to save learning store '{storePath}'");

        var (report, applied, rejected) = ApplyAndReport(opt, moduleType, backfill);
        WriteChangelog(opt, replay, moduleType, backfill, report, applied, rejected);

        stdout?.WriteLine($"LEARNED {moduleType.Name} ({backfill.Processed} encounter(s)): {report.Summary}"
            + (applied ? " [applied]" : opt.Apply ? " [nothing to apply]" : " [dry run]"));
        return new(replay.Path, moduleType.FullName ?? moduleType.Name, backfill.Processed, report, applied);
    }

    private static LearningStore LoadStore(IngestOptions opt, Type moduleType, Dictionary<Type, LearningStore> stores)
    {
        if (!stores.TryGetValue(moduleType, out var store))
            stores[moduleType] = store = LearningStore.Load(LearningPaths.StoreFor(opt.LearningDir, moduleType));
        return store;
    }

    private static (LearningReport Report, bool Applied, List<string> Rejected) ApplyAndReport(
        IngestOptions opt, Type moduleType, BackfillResult backfill)
    {
        var rejected = new List<string>();
        var adjustments = backfill.Analyses.SelectMany(a => a.Adjustments).ToList();
        var applied = false;

        if (adjustments.Count == 0)
        {
            // nothing to apply either way - the changelog's notes explain why
        }
        else if (!opt.Apply)
        {
            rejected.Add($"dry run: {adjustments.Count} adjustment(s) were computed but not applied - re-run with 'apply' to commit them");
        }
        else if (opt.ApplyAdjustments == null)
        {
            rejected.Add("this host cannot apply learned patches - no plan database is available");
        }
        else
        {
            applied = opt.ApplyAdjustments(moduleType, adjustments, rejected);
        }

        var report = LearningReport.Merge(backfill.Analyses.Select(a => LearningReport.From(a, [])));
        return (report with { Messages = [.. report.Messages, .. rejected] }, applied, rejected);
    }

    // `rejected` is passed separately rather than reusing report.Messages: Messages is the
    // combined user-facing stream (warnings included) that the chat toast and CLI print, so feeding
    // it into the changelog's rejected section would print every warning twice
    private static void WriteChangelog(IngestOptions opt, Replay replay, Type moduleType,
        BackfillResult backfill, LearningReport report, bool applied, List<string> rejected)
    {
        var notes = new List<string>();
        foreach (var a in backfill.Analyses)
            notes.AddRange(a.Notes);
        foreach (var s in backfill.Skipped)
            notes.Add($"encounter {s.OID:X} skipped: {s.Reason}");
        if (backfill.Processed == 0 && backfill.Skipped.Count == 0)
            notes.Add("no encounter in this log matched the module");

        var entry = new ChangelogEntry(opt.Timestamp, replay.Path.Length > 0 ? replay.Path : "<unnamed replay>",
            moduleType.Name, applied, report.NewEntries, report.Refined, report.Disabled, report.Observing,
            backfill.Analyses.Sum(a => a.DeathsObserved), backfill.Analyses.Sum(a => a.DeathsAttributed),
            notes, [.. backfill.Analyses.SelectMany(a => a.Warnings)], rejected);
        LearningChangelog.Append(LearningPaths.ChangelogFor(opt.LearningDir, moduleType), entry);
    }
}
