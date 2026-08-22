using System;
using System.IO;
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class LearningChangelogTests
{
    private static readonly DateTime Stamp = new(2026, 8, 22, 12, 34, 56, DateTimeKind.Utc);

    private static ChangelogEntry Entry(bool applied, int newEntries = 0, int refined = 0, int disabled = 0)
        => new(Stamp, "Replay/x.log", "M10STheXtremes", applied, newEntries, refined, disabled,
            Observing: 2, DeathsObserved: 7, DeathsAttributed: 5,
            Notes: ["mech A: observing"], Warnings: ["role 3 died despite a directive"], Rejected: ["dry run"]);

    [Fact]
    public void RendersTheOutcomeAndEverySection()
    {
        var text = LearningChangelog.Render(Entry(applied: true, newEntries: 1, refined: 2));

        Assert.Contains("## 2026-08-22 12:34:56 - M10STheXtremes (applied)", text);
        Assert.Contains("- source: `Replay/x.log`", text);
        Assert.Contains("- deaths: 7 observed, 5 with an attributable damage source", text);
        Assert.Contains("- outcome: 1 new, 2 refined, 0 disabled, 2 still observing", text);
        Assert.Contains("  - mech A: observing", text);
        Assert.Contains("  - role 3 died despite a directive", text);
        Assert.Contains("  - dry run", text);
    }

    // a pull that changed nothing still has to say so - a silent no-op is what made the feature
    // look switched off in the first place
    [Fact]
    public void DistinguishesNoChangeFromAnUnappliedDryRun()
    {
        Assert.Contains("(no change)", LearningChangelog.Render(Entry(applied: false)));
        Assert.Contains("(dry run - not applied)", LearningChangelog.Render(Entry(applied: false, newEntries: 1)));
    }

    [Fact]
    public void AppendsUnderASingleHeaderAndKeepsEarlierEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bmr-changelog-{Guid.NewGuid()}", "M.changelog.md");
        try
        {
            Assert.True(LearningChangelog.Append(path, Entry(applied: false)));
            Assert.True(LearningChangelog.Append(path, Entry(applied: true, newEntries: 3)));

            var text = File.ReadAllText(path);
            Assert.Equal(1, CountOccurrences(text, "# Coordination learning changelog"));
            Assert.Equal(2, CountOccurrences(text, "## 2026-08-22 12:34:56"));
            Assert.Contains("(no change)", text);
            Assert.Contains("(applied)", text);
        }
        finally
        {
            var dir = Path.GetDirectoryName(path)!;
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AppendFailureIsReportedRatherThanThrown()
    {
        // a directory where the file should be: File.AppendAllText cannot write there
        var dir = Path.Combine(Path.GetTempPath(), $"bmr-changelog-{Guid.NewGuid()}");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "taken.md"));
            Assert.False(LearningChangelog.Append(Path.Combine(dir, "taken.md"), Entry(applied: false)));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            ++count;
            i += needle.Length;
        }
        return count;
    }
}
