using System;
using System.IO;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public static class TestData
{
    public static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "LogPlanner", "fixtures", name);
}

public class FixtureTests
{
    [Fact]
    public void FixtureIsPresent() =>
        Assert.True(File.Exists(TestData.FixturePath("raalm_trimmed.json")));
}
