using System;
using System.Collections.Generic;
using System.IO;
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class LearningStoreTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"bmr-learn-{Guid.NewGuid()}.json");

    [Fact]
    public void RoundTripsRecords()
    {
        var fp = new MechanicFingerprint(0x10u, 0x4501u, 111u, 0);
        var store = new LearningStore();
        var rec = store.GetOrAdd(fp);
        rec.PullsObserved = 3;
        rec.LearnedEntryId = "id-1";
        rec.LearnedGoToId = "id-2";
        rec.Pulls.Add(new(5f, 8f, 1f, 2f, 3f, 4f, [new(0, 1f, 1f, 0f, 0f, false, false)]));

        var path = TempPath();
        Assert.True(store.Save(path));
        var loaded = LearningStore.Load(path);
        File.Delete(path);

        var lrec = Assert.Contains(fp.ToString(), (IDictionary<string, MechanicRecord>)loaded.Records);
        Assert.Equal(3, lrec.PullsObserved);
        Assert.Equal("id-1", lrec.LearnedEntryId);
        Assert.Equal("id-2", lrec.LearnedGoToId);
        Assert.Single(lrec.Pulls);
        Assert.Single(lrec.Pulls[0].Roles);
    }

    [Fact]
    public void LoadToleratesMissingAndCorruptFiles()
    {
        Assert.Empty(LearningStore.Load(TempPath()).Records);

        var path = TempPath();
        File.WriteAllText(path, "{not json!");
        Assert.Empty(LearningStore.Load(path).Records);
        File.Delete(path);
    }

    [Fact]
    public void PullListIsCapped()
    {
        var store = new LearningStore();
        var rec = store.GetOrAdd(new(1u, 1u, 1u, 0));
        for (var i = 0; i < LearningStore.MaxPulls + 5; ++i)
            rec.AddPull(new(i, i + 1, 0f, 0f, 0f, 0f, []));
        Assert.Equal(LearningStore.MaxPulls, rec.Pulls.Count);
        Assert.Equal(5f, rec.Pulls[0].CastStateTime); // oldest 5 dropped
    }
}
