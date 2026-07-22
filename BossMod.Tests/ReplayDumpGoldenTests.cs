using System;
using System.IO;
using System.Linq;
using ReplayDump;
using Xunit;

namespace BossMod.Tests;

public class ReplayDumpGoldenTests
{
    [Fact]
    public void ExtractRealReplay_SatisfiesInvariants()
    {
        var dir = Environment.GetEnvironmentVariable("BMR_REPLAY_DIR");
        if (dir == null)
        {
            return; // requires real replays
        }

        HeadlessEnv.Initialize();
        var extracted = 0;
        foreach (var log in Directory.EnumerateFiles(dir, "*.log", SearchOption.AllDirectories).Order())
        {
            var replay = Program.LoadReplay(log);
            var extractor = new PullExtractor(replay);
            for (var i = 0; i < replay.Encounters.Count; ++i)
            {
                if (BossModuleRegistry.FindByOID(replay.Encounters[i].OID) == null)
                {
                    continue;
                }

                var pull = extractor.Extract(i);
                AssertInvariants(pull);
                ++extracted;
            }

            if (extracted > 0)
            {
                return; // one replay with encounters is enough
            }
        }

        Assert.True(extracted > 0, "BMR_REPLAY_DIR is set but no module-matched encounter was extracted — the test proved nothing");
    }

    [Fact]
    public void OutputName_SanitizesWhitespaceForStdoutContract()
    {
        var name = Program.OutputName("/replays/my raid log.log", 2, "M09SVampFatale");
        Assert.Equal(name, name.Split(' ')[0]); // OK-line parse takes token 1 — the name must be whitespace-free
        Assert.StartsWith("my_raid_log-", name);
        Assert.EndsWith(".e2.M09SVampFatale.json", name);
    }

    private static void AssertInvariants(PullData pull)
    {
        Assert.NotEmpty(pull.Meta.ExtractorSha);
        Assert.True(pull.Meta.Duration > 0);
        Assert.NotEmpty(pull.Meta.Comp);

        var prevExit = 0f;
        foreach (var s in pull.Timeline)
        {
            Assert.True(s.Enter <= s.Exit, $"state {s.Id:X} enter>{s.Exit}");
            Assert.True(s.Enter >= prevExit - 0.01f, $"state {s.Id:X} overlaps previous");
            prevExit = s.Exit;
        }

        var stateIds = pull.Timeline.Select(s => s.Id).ToHashSet();
        stateIds.Add(0u);
        Assert.All(pull.DamageEvents, e => Assert.Contains(e.StateId, stateIds));
        Assert.All(pull.Deaths, d => Assert.Contains(d.StateId, stateIds));
        Assert.Contains(pull.Tracks, t => t.Player && t.Samples.Count > 0);

        // serialization round-trip survives
        var back = PullData.FromJson(pull.ToJson());
        Assert.NotNull(back);
        Assert.Equal(pull.DamageEvents.Count, back.DamageEvents.Count);
        Assert.Equal(pull.Tracks.Count, back.Tracks.Count);
    }
}
