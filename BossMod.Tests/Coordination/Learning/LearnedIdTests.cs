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

    [Fact]
    public void LearnedIdAbsentFromJsonWhenUnset()
    {
        // Serialize hand-authored value with empty LearnedId
        var handAuthored = new CoordinationValue() { Option = CoordinationDirective.KeepOut };
        using (var stream = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                handAuthored.SerializeFields(writer);
                writer.WriteEndObject();
            }
            using var jdoc = JsonDocument.Parse(stream.ToArray());
            // Assert LearnedId property is absent from JSON
            Assert.False(jdoc.RootElement.TryGetProperty("LearnedId", out _));
        }

        // Serialize learned value with non-empty LearnedId
        var learned = new CoordinationValue() { Option = CoordinationDirective.KeepOut, LearnedId = "abc-123" };
        using (var stream = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                learned.SerializeFields(writer);
                writer.WriteEndObject();
            }
            using var jdoc = JsonDocument.Parse(stream.ToArray());
            // Assert LearnedId property is present in JSON
            Assert.True(jdoc.RootElement.TryGetProperty("LearnedId", out var learnedProp));
            Assert.Equal("abc-123", learnedProp.GetString());
        }
    }
}
