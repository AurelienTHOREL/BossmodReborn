using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace BossMod.LogPlanner;

public sealed record class RaalmFetchResult(
    RaalmSpecRanking? Data,
    DateTime? FetchedAtUtc,
    string? Error);

// Downloads raalm spec-ranking files with a disk cache. Files are ~3.4MB each and change rarely,
// so default TTL is generous; the UI exposes force-refresh. Must be called off the framework
// thread (the UI wraps calls in Task.Run).
public sealed class RaalmClient(string cacheDir) : IDisposable
{
    public static readonly TimeSpan CacheTTL = TimeSpan.FromDays(7);

    // test seam: replaces the real HTTP GET; production leaves null
    public Func<string, Task<byte[]>>? FetchOverride;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public string CachePath(string specSlug, string bossSlug) =>
        Path.Combine(cacheDir, $"spec_ranking_{specSlug}_{bossSlug}.json");

    public async Task<RaalmFetchResult> GetRankingAsync(
        string specSlug, string bossSlug, bool forceRefresh = false)
    {
        var path = CachePath(specSlug, bossSlug);
        var haveCache = File.Exists(path);
        var fresh = haveCache && IsFresh(path);
        string? error = null;

        if (forceRefresh || !fresh)
        {
            var url = RaalmSlugs.Url(specSlug, bossSlug);
            try
            {
                var bytes = await (FetchOverride?.Invoke(url) ?? _http.GetByteArrayAsync(url))
                    .ConfigureAwait(false);
                // parse before touching disk: a malformed response (rate-limit page, truncated
                // body) must never replace a previously good cache copy
                using var mem = new MemoryStream(bytes);
                var fetched = RaalmSpecRanking.Parse(mem);
                if (fetched != null)
                {
                    await ReplaceCacheAsync(path, bytes).ConfigureAwait(false);
                    return new(fetched, File.GetLastWriteTimeUtc(path), null);
                }
                error = $"{url}: response failed to parse";
                Service.Log($"[LogPlanner] fetch returned malformed data, "
                    + $"{(haveCache ? "keeping stale cache" : "no cache")}: {error}");
            }
            catch (Exception ex)
            {
                error = $"{url}: {ex.Message}";
                var cacheState = haveCache ? "using stale cache" : "no cache";
                Service.Log($"[LogPlanner] fetch failed, {cacheState}: {error}");
            }
        }

        if (!haveCache)
            return new(null, null, error);

        try
        {
            await using var stream = File.OpenRead(path);
            var data = RaalmSpecRanking.Parse(stream);
            if (data == null && error == null)
                error = $"{path}: cached file failed to parse";
            return new(data, File.GetLastWriteTimeUtc(path), error);
        }
        catch (Exception ex)
        {
            Service.Log($"[LogPlanner] cache read failed for {path}: {ex.Message}");
            return new(null, null, error ?? $"{path}: {ex.Message}");
        }
    }

    // temp-file + rename so a torn write can never leave a half-written cache behind
    private async Task ReplaceCacheAsync(string path, byte[] bytes)
    {
        Directory.CreateDirectory(cacheDir);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    public void Dispose() => _http.Dispose();

    private static bool IsFresh(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path) > DateTime.UtcNow - CacheTTL;
        }
        catch (Exception ex)
        {
            Service.Log($"[LogPlanner] cache freshness check failed for {path}: {ex.Message}");
            return false;
        }
    }
}
