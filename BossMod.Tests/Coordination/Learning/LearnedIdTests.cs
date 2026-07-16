using System;
using System.IO;
using System.Text.Json;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests.Coordination.Learning;

public class LearnedIdTests
{
    private static CoordinationValue RoundTrip(CoordinationValue v)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            v.SerializeFields(writer);
            writer.WriteEndObject();
        }
        using var jdoc = JsonDocument.Parse(stream.ToArray());
        var res = new CoordinationValue() { Option = v.Option };
        res.DeserializeFields(jdoc.RootElement);
        return res;
    }

    [Fact]
    public void LearnedIdSerializesOnlyWhenSet()
    {
        var learned = new CoordinationValue() { Option = CoordinationDirective.KeepOut, LearnedId = "abc-123" };
        Assert.True(learned.IsLearned);
        Assert.Equal("abc-123", RoundTrip(learned).LearnedId);

        var handAuthored = new CoordinationValue() { Option = CoordinationDirective.KeepOut };
        Assert.False(handAuthored.IsLearned);
        Assert.Equal("", RoundTrip(handAuthored).LearnedId);
    }
}
