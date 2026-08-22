using System.Globalization;
using System.IO;
using System.Text;

namespace BossMod.Coordination.Learning;

// one changelog entry per analysed pull, whether or not it changed anything
public sealed record class ChangelogEntry(
    DateTime Timestamp,
    string Source,          // replay log path, or "live pull"
    string Encounter,       // human-readable encounter label
    bool Applied,           // false = dry run, nothing was written to the plan
    int NewEntries,
    int Refined,
    int Disabled,
    int Observing,
    int DeathsObserved,
    int DeathsAttributed,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Rejected);

// appends a human-readable markdown record of what learning did, so a pull that changed nothing
// still leaves an explanation behind. Deliberately append-only and never read back: this is a log
// for the user, not state for the pipeline (that lives in LearningStore).
public static class LearningChangelog
{
    public static string Render(ChangelogEntry e)
    {
        var sb = new StringBuilder();
        var verdict = e.Applied ? "applied" : e.NewEntries + e.Refined + e.Disabled > 0 ? "dry run - not applied" : "no change";
        sb.Append("## ").Append(e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
          .Append(" - ").Append(e.Encounter).Append(" (").Append(verdict).AppendLine(")");
        sb.Append("- source: `").Append(e.Source).AppendLine("`");
        sb.Append("- deaths: ").Append(e.DeathsObserved)
          .Append(" observed, ").Append(e.DeathsAttributed).AppendLine(" with an attributable damage source");
        sb.Append("- outcome: ").Append(e.NewEntries).Append(" new, ").Append(e.Refined).Append(" refined, ")
          .Append(e.Disabled).Append(" disabled, ").Append(e.Observing).AppendLine(" still observing");
        AppendSection(sb, "detail", e.Notes);
        AppendSection(sb, "warnings", e.Warnings);
        AppendSection(sb, "rejected", e.Rejected);
        sb.AppendLine();
        return sb.ToString();
    }

    private static void AppendSection(StringBuilder sb, string title, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return;
        sb.Append("- ").Append(title).AppendLine(":");
        foreach (var l in lines)
            sb.Append("  - ").AppendLine(l);
    }

    // never throws: a changelog write failing must not cost the user the analysis that produced it
    public static bool Append(string path, ChangelogEntry entry)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var header = File.Exists(path) ? "" : $"# Coordination learning changelog{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(path, header + Render(entry));
            return true;
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] failed to append changelog '{path}': {ex.Message}");
            return false;
        }
    }
}
