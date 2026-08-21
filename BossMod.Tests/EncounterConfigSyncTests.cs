using BossMod;
using BossMod.Stormblood.Ultimate.UCOB;
using Xunit;

namespace BossMod.Tests;

public class EncounterConfigSyncTests
{
    private const string UCOBType = "BossMod.Stormblood.Ultimate.UCOB.UCOBConfig";

    private static ConfigRoot RootWith(params ConfigNode[] nodes)
    {
        var root = new ConfigRoot();
        foreach (var n in nodes)
            root._nodes[n.GetType()] = n;
        return root;
    }

    [Fact]
    public void EncounterNodeRoundTrips()
    {
        var source = new UCOBConfig();
        source.P3QuickmarchTrioAssignments.Assignments = [7, 6, 5, 4, 3, 2, 1, 0];
        var json = EncounterConfigSync.Serialize(source);

        var target = new UCOBConfig();
        var modified = 0;
        using var sub = target.Modified.Subscribe(() => ++modified);

        var applied = EncounterConfigSync.Apply(RootWith(target), json);

        Assert.Equal(typeof(UCOBConfig), applied);
        Assert.Equal(source.P3QuickmarchTrioAssignments.Assignments, target.P3QuickmarchTrioAssignments.Assignments);
        Assert.Equal(1, modified); // fired exactly once, so the alt's config file is saved once per push
    }

    [Fact]
    public void UnknownTypeIsRejected()
    {
        var root = RootWith(new UCOBConfig());

        Assert.Null(EncounterConfigSync.Apply(root, """{"type":"BossMod.NotAConfig","payload":{}}"""));
    }

    [Fact]
    public void NodeOutsideTheEncounterTreeIsRejected()
    {
        // a garbled or hostile message must not be able to rewrite window layout, AI or hotkey settings
        var target = new BossModuleConfig();
        var json = EncounterConfigSync.Serialize(target);
        var modified = 0;
        using var sub = target.Modified.Subscribe(() => ++modified);

        Assert.Null(EncounterConfigSync.Apply(RootWith(target), json));
        Assert.Equal(0, modified);
    }

    [Fact]
    public void NodeMissingFromTheLocalRootIsRejected()
    {
        var json = EncounterConfigSync.Serialize(new UCOBConfig());

        Assert.Null(EncounterConfigSync.Apply(RootWith(new BossModuleConfig()), json));
    }

    [Fact]
    public void MalformedJsonIsRejected()
    {
        var root = RootWith(new UCOBConfig());

        Assert.Null(EncounterConfigSync.Apply(root, "not json"));
        Assert.Null(EncounterConfigSync.Apply(root, "{}"));
        Assert.Null(EncounterConfigSync.Apply(root, $$"""{"type":"{{UCOBType}}"}"""));
        Assert.Null(EncounterConfigSync.Apply(root, $$"""{"type":"{{UCOBType}}","payload":42}"""));
    }

    [Fact]
    public void UnparseableFieldLeavesTheRestApplied()
    {
        var json = "{\"type\":\"" + UCOBType + "\",\"payload\":{"
            + "\"P3QuickmarchTrioAssignments\":\"garbage\","
            + "\"P3HeavensfallTrioTowers\":{\"Assignments\":[1,0,2,3,4,5,6,7]}}}";

        var target = new UCOBConfig();
        var applied = EncounterConfigSync.Apply(RootWith(target), json);

        Assert.Equal(typeof(UCOBConfig), applied);
        Assert.Equal([1, 0, 2, 3, 4, 5, 6, 7], target.P3HeavensfallTrioTowers.Assignments);
    }

    [Fact]
    public void NodeForResolvesOnlyRegisteredEncounterNodes()
    {
        var encounter = new UCOBConfig();
        var root = RootWith(encounter, new BossModuleConfig());

        Assert.Same(encounter, EncounterConfigSync.NodeFor(root, typeof(UCOBConfig)));
        Assert.Null(EncounterConfigSync.NodeFor(root, null)); // module without a config node
        Assert.Null(EncounterConfigSync.NodeFor(root, typeof(BossModuleConfig)));
        Assert.Null(EncounterConfigSync.NodeFor(RootWith(new BossModuleConfig()), typeof(UCOBConfig)));
    }

    [Fact]
    public void IsEncounterConfigFollowsTheConfigDisplayParentChain()
    {
        Assert.True(EncounterConfigSync.IsEncounterConfig(typeof(UCOBConfig))); // -> StormbloodConfig -> ModuleConfig
        Assert.False(EncounterConfigSync.IsEncounterConfig(typeof(ModuleConfig))); // the tree root itself carries no settings
        Assert.False(EncounterConfigSync.IsEncounterConfig(typeof(BossModuleConfig)));
        Assert.False(EncounterConfigSync.IsEncounterConfig(typeof(object)));
    }
}
