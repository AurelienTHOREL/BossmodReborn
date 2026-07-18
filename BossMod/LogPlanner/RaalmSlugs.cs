namespace BossMod.LogPlanner;

// raalm.com slug tables. Spec slugs follow "{englishjobname}-{englishjobname}".
// Boss slugs are per-encounter and must be curated; unknown encounters fall back to a
// user-typed slug in the planner UI.
public static class RaalmSlugs
{
    private static readonly Dictionary<Class, string> _specByClass = new()
    {
        [Class.PLD] = "paladin-paladin", [Class.WAR] = "warrior-warrior",
        [Class.DRK] = "darkknight-darkknight", [Class.GNB] = "gunbreaker-gunbreaker",
        [Class.WHM] = "whitemage-whitemage", [Class.SCH] = "scholar-scholar",
        [Class.AST] = "astrologian-astrologian", [Class.SGE] = "sage-sage",
        [Class.MNK] = "monk-monk", [Class.DRG] = "dragoon-dragoon",
        [Class.NIN] = "ninja-ninja", [Class.SAM] = "samurai-samurai",
        [Class.RPR] = "reaper-reaper", [Class.VPR] = "viper-viper",
        [Class.BRD] = "bard-bard", [Class.MCH] = "machinist-machinist",
        [Class.DNC] = "dancer-dancer", [Class.BLM] = "blackmage-blackmage",
        [Class.SMN] = "summoner-summoner", [Class.RDM] = "redmage-redmage",
        [Class.PCT] = "pictomancer-pictomancer",
    };

    // key: boss module Type.FullName, value: raalm boss slug, e.g.
    // ["BossMod.Dawntrail.Ultimate.DMU.DMU"] = "dancing-mad". Extend as encounters get raalm
    // coverage.
    private static readonly Dictionary<string, string> _bossByEncounter = new()
    {
    };

    public static IReadOnlyDictionary<string, Class> ClassBySpecSlug { get; } =
        _specByClass.ToDictionary(kv => kv.Value, kv => kv.Key);

    public static string? SpecSlug(Class cls) => _specByClass.GetValueOrDefault(cls);
    public static string? BossSlug(Type encounter) =>
        encounter.FullName is var fn && fn != null ? _bossByEncounter.GetValueOrDefault(fn) : null;
    public static string Url(string specSlug, string bossSlug) =>
        $"https://raalm.com/m-spec/data/spec_ranking_{specSlug}_{bossSlug}.json";
}
