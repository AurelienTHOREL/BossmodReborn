using System.Linq;
using System.Runtime.CompilerServices;
using BossMod;
using Xunit;

namespace BossMod.Tests;

public class PartyStateTests
{
    [Fact]
    public void FilteredViewsPreserveExistingSemantics()
    {
        var actors = new ActorState();
        var party = new PartyState(actors);
        AddActor(0);
        AddActor(1, dead: true);
        AddActor(8);
        AddActor(24);

        var cases = new[]
        {
            (includeDead: false, excludeAlliance: false, excludeNPCs: false, expected: new[] { 0, 8, 24 }),
            (includeDead: true, excludeAlliance: false, excludeNPCs: false, expected: new[] { 0, 1, 8, 24 }),
            (includeDead: false, excludeAlliance: false, excludeNPCs: true, expected: new[] { 0, 8 }),
            (includeDead: false, excludeAlliance: true, excludeNPCs: false, expected: new[] { 0, 24 }),
            (includeDead: false, excludeAlliance: true, excludeNPCs: true, expected: new[] { 0 }),
        };

        foreach (var test in cases)
        {
            Assert.Equal(test.expected, party.WithoutSlot(test.includeDead, test.excludeAlliance, test.excludeNPCs).Select(a => a.SpawnIndex));
            Assert.Equal(test.expected, party.WithSlot(test.includeDead, test.excludeAlliance, test.excludeNPCs).Select(a => a.Item1));
        }

        void AddActor(int slot, bool dead = false)
        {
            var instanceID = (ulong)(slot + 1);
            var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
            actor.InstanceID = instanceID;
            actor.SpawnIndex = slot;
            actor.Name = $"Actor {slot}";
            actor.IsDead = dead;
            actor.Type = ActorType.Player;
            party.Members[slot] = new(instanceID, instanceID, false, actor.Name);
            actors.Added.Fire(actor);
        }
    }
}
