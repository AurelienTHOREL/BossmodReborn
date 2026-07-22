using BossMod;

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
            _ => Usage(),
        };
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: ReplayDump info <replay.log>");
        Console.Error.WriteLine("       ReplayDump extract <replay.log|dir> -o <outdir>");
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
