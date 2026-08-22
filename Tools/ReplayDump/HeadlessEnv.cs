using BossMod;

namespace ReplayDump;

public static class HeadlessEnv
{
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        Service.Config.Initialize();
        Service.Config.Get<BossModuleConfig>().MinMaturity = BossModuleInfo.Maturity.WIP;
        Service.LogHandlerDebug = msg => Console.Error.WriteLine(msg);
        InitializeGameData();
    }

    // Without game data every Excel lookup returns null, and coordination learning in particular is
    // crippled by it: SheetShapeProvider cannot tell a self-centred circle from a target-anchored
    // one, so every candidate mechanic falls back to hit/miss geometry and is parked as
    // "observing" forever. The sqpack directory is read-only, so opening it here costs nothing but
    // makes offline `learn` as capable as the in-game path.
    private static void InitializeGameData()
    {
        foreach (var path in CandidateSqpackPaths())
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                continue;
            }
            try
            {
                Service.LuminaGameData = new Lumina.GameData(path);
                Console.Error.WriteLine($"game data loaded from '{path}'");
                return;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"game data at '{path}' unusable: {e.Message}");
            }
        }
        Console.Error.WriteLine("game data not found - action names and cast shapes will be unavailable "
            + "(set FFXIV_GAME_DATA to the game's sqpack directory)");
    }

    private static IEnumerable<string> CandidateSqpackPaths()
    {
        yield return Environment.GetEnvironmentVariable("FFXIV_GAME_DATA") ?? "";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, "Library", "Application Support", "XIV on Mac", "ffxiv", "game", "sqpack");
        yield return Path.Combine(home, ".xlcore", "ffxiv", "game", "sqpack");
        yield return @"C:\Program Files (x86)\SquareEnix\FINAL FANTASY XIV - A Realm Reborn\game\sqpack";
        yield return @"C:\Program Files (x86)\Steam\steamapps\common\FINAL FANTASY XIV Online\game\sqpack";
    }
}
