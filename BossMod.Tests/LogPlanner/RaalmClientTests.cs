using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using BossMod.LogPlanner;
using Xunit;

namespace BossMod.Tests.LogPlanner;

public class RaalmClientTests
{
    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "logplanner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public async Task ClientFetchWritesCache()
    {
        var dir = TempDir();
        using var c = new RaalmClient(dir)
        {
            FetchOverride = _ =>
                Task.FromResult(File.ReadAllBytes(TestData.FixturePath("raalm_trimmed.json"))),
        };
        var r = await c.GetRankingAsync("bard-bard", "dancing-mad");
        Assert.True(r.Data != null && r.Error == null, "fetch ok");
        var cachedPath = Path.Combine(dir, "spec_ranking_bard-bard_dancing-mad.json");
        Assert.True(File.Exists(cachedPath), "cached");
    }

    [Fact]
    public async Task ClientCacheHitSkipsFetch()
    {
        var dir = TempDir();
        var calls = 0;
        using var c = new RaalmClient(dir)
        {
            FetchOverride = _ =>
            {
                ++calls;
                return Task.FromResult(
                    File.ReadAllBytes(TestData.FixturePath("raalm_trimmed.json")));
            },
        };
        await c.GetRankingAsync("bard-bard", "dancing-mad");
        await c.GetRankingAsync("bard-bard", "dancing-mad");
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ClientStaleFallbackOnError()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "spec_ranking_bard-bard_dancing-mad.json");
        File.Copy(TestData.FixturePath("raalm_trimmed.json"), path);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromDays(30)); // expired
        using var c = new RaalmClient(dir)
        {
            FetchOverride = _ => Task.FromException<byte[]>(new HttpRequestException("offline")),
        };
        var r = await c.GetRankingAsync("bard-bard", "dancing-mad");
        Assert.True(r.Data != null, "stale cache still parsed");
        Assert.True(r.Error != null, "error surfaced");
        Assert.True(r.FetchedAtUtc < DateTime.UtcNow - TimeSpan.FromDays(29), "age reported");
    }

    [Fact]
    public async Task ClientMalformedResponsePreservesStaleCache()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "spec_ranking_bard-bard_dancing-mad.json");
        File.Copy(TestData.FixturePath("raalm_trimmed.json"), path);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromDays(30)); // expired
        using var c = new RaalmClient(dir)
        {
            FetchOverride = _ => Task.FromResult("<html>rate limited</html>"u8.ToArray()),
        };
        var r = await c.GetRankingAsync("bard-bard", "dancing-mad");
        Assert.True(r.Data != null, "stale cache survives a malformed refresh");
        Assert.True(r.Error != null, "malformed response surfaced as error");
        await using var cached = File.OpenRead(path);
        Assert.True(RaalmSpecRanking.Parse(cached) != null,
            "cache file still parses after failed refresh");
    }

    [Fact]
    public async Task ClientErrorNoCache()
    {
        using var c = new RaalmClient(TempDir())
        {
            FetchOverride = _ => Task.FromException<byte[]>(new HttpRequestException("offline")),
        };
        var r = await c.GetRankingAsync("bard-bard", "dancing-mad");
        Assert.True(r.Data == null && r.Error != null, "hard failure surfaces error");
    }

    [Fact]
    public async Task ClientCorruptCacheReported()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "spec_ranking_bard-bard_dancing-mad.json");
        await File.WriteAllTextAsync(path, "not json");
        var calls = 0;
        using var c = new RaalmClient(dir)
        {
            FetchOverride = _ =>
            {
                ++calls;
                return Task.FromException<byte[]>(new HttpRequestException("should not fetch"));
            },
        };
        var r = await c.GetRankingAsync("bard-bard", "dancing-mad");
        Assert.Equal(0, calls);
        Assert.True(r.Data == null && r.Error != null, "corrupt fresh cache surfaces error");
        Assert.Contains(path, r.Error);
    }
}
