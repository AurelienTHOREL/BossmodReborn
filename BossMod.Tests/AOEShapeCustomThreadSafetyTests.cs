using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using BossMod;
using Xunit;

namespace BossMod.Tests;

// The pull-learning background analysis (PullObserver.RunAnalysis) replays boss module code on a
// worker thread while the live game keeps running the same module code on the framework thread.
// Both paths funnel through AOEShapeCustom's static polygon LRU cache, so it must tolerate
// concurrent access; before it was synchronized, the corrupted Dictionary/LinkedList either threw
// or livelocked the game's main thread with nothing in the log.
public class AOEShapeCustomThreadSafetyTests
{
    [Fact]
    public async Task ConcurrentPolygonCacheAccessDoesNotCorruptSharedState()
    {
        const int NumThreads = 4;
        const int Iterations = 2000;
        var errors = new ConcurrentQueue<Exception>();
        var tasks = Enumerable.Range(0, NumThreads).Select(_ => Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < Iterations; ++i)
                {
                    // >50 distinct cache keys force LRU eviction churn; repeated keys exercise the
                    // hit path, which also mutates the recency list on every call
                    var radius = 1f + i % 60;
                    var shape = new AOEShapeCustom([new Circle(new(100f, 100f), radius)]);
                    shape.Check(new(100f, 100f), new WPos(100f, 100f), default);
                    shape.Distance(new(100f, 100f), default);
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })).ToArray();

        var finished = true;
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            finished = false;
        }
        Assert.True(finished, "workers did not finish - corrupted cache livelock or deadlock");
        Assert.Empty(errors);
    }
}
