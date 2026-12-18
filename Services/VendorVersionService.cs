using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// Fetches the current version of each VendorCatalog product from its vendor's feed, from this
/// workstation. Nothing is sent to the managed machines, and the only thing sent anywhere is an
/// ordinary request for each public feed. Answers are cached in vendor-latest.json so the
/// Applications tab is useful at startup and the feeds are not asked more often than
/// Timing.VendorRecheckHours.
/// </summary>
public static class VendorVersionService
{
    // The client's own timeout cannot change after first use, and the timeout is a setting, so it
    // is applied per request. GitHub's API refuses requests without a User-Agent.
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("FleetConsole/2.0 (version check)");
        return c;
    }

    public static string CacheFile => Path.Combine(Paths.AppDir, "vendor-latest.json");

    /// <summary>One request per distinct feed (Firefox and Firefox ESR share one, as do both Zooms),
    /// all at once. A feed that fails or changes format is reported per product, not as a whole failure.</summary>
    public static async Task<Dictionary<string, VendorLatest>> FetchAsync(CancellationToken ct)
    {
        var now = DateTime.Now;
        int seconds = Timing.Current.VendorFeedTimeoutSeconds;
        var feeds = VendorCatalog.All.GroupBy(p => p.FeedUrl).ToList();
        var bodies = await Task.WhenAll(feeds.Select(async g =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                using var resp = await Http.GetAsync(g.Key, limit.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return (g.Key, Body: (string?)null, Error: $"{(int)resp.StatusCode} {resp.ReasonPhrase}");
                // Read as bytes: VideoLAN's feed has no charset, which the string reader trips over.
                var bytes = await resp.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
                return (g.Key, Body: Encoding.UTF8.GetString(bytes), Error: (string?)null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (g.Key, Body: null, Error: $"no answer within {seconds}s");
            }
            catch (HttpRequestException e) { return (g.Key, Body: null, Error: e.Message); }
        })).ConfigureAwait(false);

        var byUrl = bodies.ToDictionary(b => b.Key);
        var result = new Dictionary<string, VendorLatest>();
        foreach (var p in VendorCatalog.All)
        {
            var (_, body, error) = byUrl[p.FeedUrl];
            var version = body is null ? null : p.ParseLatest(body);
            result[p.Id] = new VendorLatest(p.Id, version, now,
                error ?? (version is null ? "the feed answered, but not in the form expected; it may have changed" : null));
        }
        return result;
    }

    public static Dictionary<string, VendorLatest> Load()
    {
        try
        {
            if (File.Exists(CacheFile) &&
                JsonSerializer.Deserialize<List<VendorLatest>>(File.ReadAllText(CacheFile)) is { } list)
                return list.Where(l => l.ProductId is not null).ToDictionary(l => l.ProductId);
        }
        catch { /* a damaged cache only costs one fetch */ }
        return new();
    }

    /// <summary>Keeps the last good version of a product whose feed failed this time: a feed being
    /// down for an hour should not make every machine's Chrome look "unknown".</summary>
    public static Dictionary<string, VendorLatest> Merge(IReadOnlyDictionary<string, VendorLatest> old, IReadOnlyDictionary<string, VendorLatest> fresh)
    {
        var merged = new Dictionary<string, VendorLatest>();
        foreach (var (id, f) in fresh)
            merged[id] = f.Version is null && old.TryGetValue(id, out var o) && o.Version is not null
                ? o with { Error = f.Error }
                : f;
        return merged;
    }

    public static void Save(IReadOnlyDictionary<string, VendorLatest> latest)
    {
        try { File.WriteAllText(CacheFile, JsonSerializer.Serialize(latest.Values.ToList(), new JsonSerializerOptions { WriteIndented = true })); }
        catch { }
    }
}
