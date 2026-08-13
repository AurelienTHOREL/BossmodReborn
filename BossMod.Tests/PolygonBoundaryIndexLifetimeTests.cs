using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BossMod;
using Xunit;

namespace BossMod.Tests;

// PolygonBoundaryIndex2D keeps its edge data in unmanaged memory freed by a finalizer. The
// pull-learning background analysis creates heavy GC pressure and constantly discards short-lived
// AOEShapeCustom instances, so a polygon (and its lazily built ray index) can lose its last strong
// root while another thread is still inside Contains/Raycast over the raw SoA pointers. Without
// GC.KeepAlive pinning the index for the duration of each call, the JIT may drop the reference
// mid-loop, the finalizer frees the native block, and the running SIMD loop reads freed memory -
// an access violation that kills the process with nothing in any log (the silent post-wipe CTD).
// This test recreates the production shape of that scenario: worker threads hammer point-in-polygon
// checks on shapes that immediately become garbage under LRU eviction, while a GC thread forces
// full collections and drains the finalizer queue. A regression here crashes the test host rather
// than failing an assert - that is the actual failure mode being guarded.
public class PolygonBoundaryIndexLifetimeTests
{
    [Fact]
    public async Task ConcurrentContainsSurvivesGcAndFinalizerPressure()
    {
        const int NumWorkers = 4;
        const int Iterations = 1500;
        var errors = new ConcurrentQueue<Exception>();
        using var stop = new CancellationTokenSource();

        var gcThread = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
            }
        })
        { IsBackground = true };
        gcThread.Start();

        var workers = Enumerable.Range(0, NumWorkers).Select(worker => Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < Iterations; ++i)
                {
                    // every iteration builds a fresh shape, so each polygon (and its native-backed
                    // ray index) becomes garbage almost immediately after use; donut-with-holes
                    // shapes produce enough edges to keep Contains in its SIMD loop long enough for
                    // the GC thread to interleave
                    var radius = 5f + (worker * Iterations + i) % 70;
                    var shape = new AOEShapeCustom(
                        new WPos(100f, 100f),
                        [new Circle(new(100f, 100f), radius)],
                        [new Circle(new(100f, 100f), radius * 0.5f)]);
                    for (var j = 0; j < 8; ++j)
                    {
                        shape.Check(new(95f + j, 100f), new WPos(100f, 100f), default);
                        var dist = shape.Distance(new(100f, 100f), default);
                        dist.Contains(new(97f + j, 103f));
                    }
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
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(120));
        }
        catch (TimeoutException)
        {
            finished = false;
        }
        stop.Cancel();
        Assert.True(finished, "workers did not finish - livelock or deadlock in polygon index");
        Assert.Empty(errors);
    }
}
