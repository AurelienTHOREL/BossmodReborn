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
        // default Contributed filters out WIP modules, leaving Encounters empty for in-progress fights
        Service.Config.Get<BossModuleConfig>().MinMaturity = BossModuleInfo.Maturity.WIP;
        // ReplayParserLog.Parse reports failures via Service.Log, whose delegate is null headless —
        // without this hookup a parse error silently yields an empty replay (0 ops, 0 encounters)
        Service.LogHandlerDebug = msg => Console.Error.WriteLine(msg);
    }
}
