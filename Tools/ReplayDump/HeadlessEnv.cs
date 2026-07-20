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
    }
}
