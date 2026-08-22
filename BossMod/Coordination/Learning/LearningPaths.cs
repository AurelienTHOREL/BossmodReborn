using System.IO;

namespace BossMod.Coordination.Learning;

// single source of truth for where learning keeps its per-module files. PullObserver (live pulls),
// ReplayIngest (replay folder) and the offline CLI all have to agree on these, or a replay ingested
// from the terminal would build a second store the in-game path never reads.
public static class LearningPaths
{
    public const string SubDirectory = "learning";

    // <coordination root>/learning
    public static string DirectoryFor(string coordinationRoot) => Path.Combine(coordinationRoot, SubDirectory);

    public static string StoreFor(string learningDir, Type moduleType) => Path.Combine(learningDir, moduleType.FullName + ".json");

    public static string ChangelogFor(string learningDir, Type moduleType) => Path.Combine(learningDir, moduleType.FullName + ".changelog.md");
}
