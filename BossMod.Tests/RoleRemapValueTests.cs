using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using BossMod;
using BossMod.Assignments;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests;

public class RoleRemapValueTests
{
    private static string Serialize(RoleRemapValue v)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            v.SerializeFields(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static RoleRemapValue Deserialize(string json)
    {
        var v = new RoleRemapValue();
        using var doc = JsonDocument.Parse(json);
        v.DeserializeFields(doc.RootElement);
        return v;
    }

    [Fact]
    public void RoundTripsNonIdentityMap()
    {
        var pairs = new List<(PartyRolesConfig.Assignment, PartyRolesConfig.Assignment)>
        {
            (PartyRolesConfig.Assignment.M1, PartyRolesConfig.Assignment.M2),
            (PartyRolesConfig.Assignment.M2, PartyRolesConfig.Assignment.M1),
        };
        Assert.True(RolePermutation.TryCreate(pairs, out var map));
        var v = new RoleRemapValue { Map = map };

        var round = Deserialize(Serialize(v));
        Assert.Equal(PartyRolesConfig.Assignment.M2, round.Map[PartyRolesConfig.Assignment.M1]);
        Assert.Equal(PartyRolesConfig.Assignment.MT, round.Map[PartyRolesConfig.Assignment.MT]);
    }

    [Fact]
    public void IdentitySerializesToNothing()
    {
        Assert.Equal("{}", Serialize(new RoleRemapValue()));
    }

    [Fact]
    public void MalformedTargetFailsClosedToIdentity()
    {
        var v = Deserialize("""{"Map":{"M1":"NotARole"}}""");
        Assert.True(v.Map.IsIdentity);
    }

    [Fact]
    public void HalfSwapFailsClosedToIdentity()
    {
        // M1->M2 with no reverse mapping is not a permutation
        var v = Deserialize("""{"Map":{"M1":"M2"}}""");
        Assert.True(v.Map.IsIdentity);
    }

    [Fact]
    public void MissingMapPropertyIsIdentity()
    {
        Assert.True(Deserialize("{}").Map.IsIdentity);
    }

    [Fact]
    public void NonObjectMapFailsClosedToIdentity()
    {
        Assert.True(Deserialize("""{"Map":5}""").Map.IsIdentity);
    }

    [Fact]
    public void NonStringTargetFailsClosedToIdentity()
    {
        Assert.True(Deserialize("""{"Map":{"M1":5}}""").Map.IsIdentity);
    }
}
