using System.Collections.Generic;
using BossMod.Coordination.Learning;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

// pure logic only (spec: OpBuffer is the sole unit-testable piece of PullObserver - everything
// else is thin glue over Phase A units, verified in-game per Task 15)
public class PullObserverTests
{
    private static WorldState.Operation MakeOp(string tag) => new WorldState.OpUserMarker(tag);

    private static string TagOf(WorldState.Operation op) => ((WorldState.OpUserMarker)op).Text;

    [Fact]
    public void BeginThenAddPreservesOrder()
    {
        var buffer = new OpBuffer();
        buffer.Begin([MakeOp("initial1"), MakeOp("initial2")]);
        buffer.Add(MakeOp("live1"));
        buffer.Add(MakeOp("live2"));

        var ops = buffer.TakeAll();

        Assert.Equal(4, ops.Count);
        Assert.Equal(["initial1", "initial2", "live1", "live2"], ops.ConvertAll(TagOf));
    }

    [Fact]
    public void TakeAllClearsTheBufferAndDeactivates()
    {
        var buffer = new OpBuffer();
        buffer.Begin([MakeOp("a")]);

        var first = buffer.TakeAll();
        Assert.Single(first);
        Assert.False(buffer.Active);

        var second = buffer.TakeAll();
        Assert.Empty(second);
    }

    [Fact]
    public void AddWhileInactiveIsIgnored()
    {
        var buffer = new OpBuffer();
        Assert.False(buffer.Active);

        buffer.Add(MakeOp("dropped"));

        Assert.Empty(buffer.TakeAll());
    }

    [Fact]
    public void BeginActivatesTheBufferAndResetsPriorContent()
    {
        var buffer = new OpBuffer();
        buffer.Begin([MakeOp("stale")]);
        Assert.True(buffer.Active);

        buffer.Begin([MakeOp("fresh")]);

        Assert.Equal(["fresh"], buffer.TakeAll().ConvertAll(TagOf));
    }

    [Fact]
    public void EmptyBufferTakeAllReturnsEmptyList()
    {
        var buffer = new OpBuffer();
        Assert.Empty(buffer.TakeAll());
        Assert.False(buffer.Active);
    }
}
