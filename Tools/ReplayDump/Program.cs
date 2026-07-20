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
            _ => Usage(),
        };
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: ReplayDump info <replay.log>");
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
}
