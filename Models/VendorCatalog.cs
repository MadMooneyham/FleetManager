using System.Text.Json;
using System.Text.RegularExpressions;

namespace FleetConsole.Models;

/// <summary>
/// One product whose current version the app looks up from the vendor's own release feed.
/// Matches decides, from an installed product's DisplayName, whether it is this product (and so
/// which channel or architecture: Firefox vs Firefox ESR, Zoom 64-bit vs 32-bit). ParseLatest reads
/// the feed. InstalledVersion puts what the registry says into the same form as the feed, or null
/// when it cannot, and a null is shown as "unknown", never guessed as current or behind.
/// </summary>
public sealed record VendorProduct(
    string Id,
    string Label,
    string FeedUrl,
    Func<string, bool> Matches,
    Func<string, string?> ParseLatest,
    Func<InstalledApp, string?> InstalledVersion);

/// <summary>
/// The fixed list. Every feed here was checked live when it was added; each is the vendor's own
/// machine-readable source, the same ones packaging tools such as Evergreen and winget rely on.
///
/// Matching is by exact name pattern on purpose. A loose match ("anything with Java in it") would
/// compare a JDK 21 against the Java 8 feed and flag every machine as behind; a product that
/// matches nothing here keeps the old fleet-only comparison instead.
/// </summary>
public static partial class VendorCatalog
{
    [GeneratedRegex(@"^Mozilla Firefox\s*(\(|$)", RegexOptions.IgnoreCase)] private static partial Regex FirefoxName();
    [GeneratedRegex(@"^Mozilla Firefox ESR\b", RegexOptions.IgnoreCase)] private static partial Regex FirefoxEsrName();
    [GeneratedRegex(@"^VLC media player\b", RegexOptions.IgnoreCase)] private static partial Regex VlcName();
    [GeneratedRegex(@"^Notepad\+\+", RegexOptions.IgnoreCase)] private static partial Regex NotepadName();
    [GeneratedRegex(@"^7-Zip\b", RegexOptions.IgnoreCase)] private static partial Regex SevenZipName();
    // Zoom's installers name the client "Zoom", "Zoom Workplace" or "Zoom(64bit)"; plugins ("Zoom
    // Outlook Plugin") and Rooms are other products with other versions and must not match.
    [GeneratedRegex(@"^Zoom(\s+Workplace)?\s*\(?\s*64[- ]?bit\)?\s*$", RegexOptions.IgnoreCase)] private static partial Regex Zoom64Name();
    [GeneratedRegex(@"^Zoom(\s+Workplace)?\s*\(?\s*32[- ]?bit\)?\s*$", RegexOptions.IgnoreCase)] private static partial Regex Zoom32Name();
    [GeneratedRegex(@"^Java 8 Update (\d+)\b", RegexOptions.IgnoreCase)] private static partial Regex Java8Name();
    [GeneratedRegex(@"^1\.8\.0_(\d+)\s*$", RegexOptions.Multiline)] private static partial Regex Java8Baseline();
    [GeneratedRegex(@"^(\d+(?:\.\d+)+)\s*\((\d+)\)\s*$")] private static partial Regex ZoomRegistryVersion();

    private const string FirefoxFeed = "https://product-details.mozilla.org/1.0/firefox_versions.json";
    private const string ZoomFeed = "https://zoom.us/rest/download?os=win";

    public static readonly VendorProduct[] All =
    {
        new("chrome", "Google Chrome",
            "https://versionhistory.googleapis.com/v1/chrome/platforms/win64/channels/stable/versions",
            n => n.Equals("Google Chrome", StringComparison.OrdinalIgnoreCase),
            body => FirstVersion(body, "versions", "version"),
            a => Clean(a.Version)),

        new("edge", "Microsoft Edge",
            "https://edgeupdates.microsoft.com/api/products",
            // Not WebView2, Edge Update or the Beta/Dev channels: each has its own version line.
            n => n.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase),
            EdgeStable,
            a => Clean(a.Version)),

        new("firefox", "Mozilla Firefox", FirefoxFeed,
            n => FirefoxName().IsMatch(n),
            body => JsonString(body, "LATEST_FIREFOX_VERSION"),
            a => Clean(a.Version)),

        new("firefox-esr", "Mozilla Firefox ESR", FirefoxFeed,
            n => FirefoxEsrName().IsMatch(n),
            body => JsonString(body, "FIREFOX_ESR") is { } v ? v.Replace("esr", "", StringComparison.OrdinalIgnoreCase) : null,
            a => Clean(a.Version)),

        new("vlc", "VLC media player",
            "https://update.videolan.org/vlc/status-win-x64",
            n => VlcName().IsMatch(n),
            body => Clean(body.Split('\n')[0]),
            a => Clean(a.Version)),

        new("notepadpp", "Notepad++",
            "https://api.github.com/repos/notepad-plus-plus/notepad-plus-plus/releases/latest",
            n => NotepadName().IsMatch(n),
            body => GitHubTag(body),
            a => Clean(a.Version)),

        new("7zip", "7-Zip",
            "https://api.github.com/repos/ip7z/7zip/releases/latest",
            n => SevenZipName().IsMatch(n),
            body => GitHubTag(body),
            a => Clean(a.Version)),

        new("zoom-x64", "Zoom (64-bit)", ZoomFeed,
            n => Zoom64Name().IsMatch(n),
            body => ZoomVersion(body, "zoomX64"),
            a => ZoomInstalled(a.Version)),

        new("zoom-x86", "Zoom (32-bit)", ZoomFeed,
            n => Zoom32Name().IsMatch(n),
            body => ZoomVersion(body, "zoom"),
            a => ZoomInstalled(a.Version)),

        // Java 8's registry DisplayVersion is "8.0.4310.11" for Update 431, which no feed uses. The
        // update number in the DisplayName is the dependable part, so both sides become 8.0.<update>.
        new("java8", "Java 8", "https://javadl-esd-secure.oracle.com/update/baseline.version",
            n => Java8Name().IsMatch(n),
            body => Java8Baseline().Match(body) is { Success: true } m ? $"8.0.{m.Groups[1].Value}" : null,
            a => Java8Name().Match(a.Name) is { Success: true } m ? $"8.0.{m.Groups[1].Value}" : null),
    };

    /// <summary>The product an installed DisplayName is, or null. Cached by name: the same few
    /// hundred names recur on every machine.</summary>
    public static VendorProduct? Match(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(displayName, out var hit)) return hit;
            var found = All.FirstOrDefault(p => p.Matches(displayName.Trim()));
            Cache[displayName] = found;
            return found;
        }
    }
    private static readonly Dictionary<string, VendorProduct?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Behind(string Product, string Installed, string Latest);

    /// <summary>
    /// A machine's catalogue products that are below the vendor's version. Products whose installed
    /// version cannot be read in the feed's form, or whose feed did not answer, are left out rather
    /// than counted either way.
    /// </summary>
    public static List<Behind> Outdated(IEnumerable<InstalledApp> apps, IReadOnlyDictionary<string, VendorLatest> latest)
    {
        var found = new Dictionary<string, Behind>();
        foreach (var a in apps)
        {
            if (Match(a.Name) is not { } p || !latest.TryGetValue(p.Id, out var l) || l.Version is not { } lv) continue;
            if (p.InstalledVersion(a) is not { } iv || VersionComparer.Instance.Compare(iv, lv) >= 0) continue;
            // One line per product even if, say, two Firefox language packs are both behind.
            if (!found.TryGetValue(p.Id, out var have) || VersionComparer.Instance.Compare(iv, have.Installed) < 0)
                found[p.Id] = new Behind(p.Label, iv, lv);
        }
        return found.Values.OrderBy(b => b.Product, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---- feed readers --------------------------------------------------------------------------

    private static string? Clean(string? v)
    {
        var s = (v ?? "").Trim();
        return s.Length > 0 && char.IsDigit(s[0]) ? s : null;
    }

    private static string? JsonString(string body, string property) => Clean(RawJsonString(body, property));

    private static string? RawJsonString(string body, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A release tag: "v8.9.9" (Notepad++) or "26.06" (7-Zip). The "v" has to come off
    /// before the digits check, or every v-prefixed tag reads as "not a version".</summary>
    private static string? GitHubTag(string body) => Clean(RawJsonString(body, "tag_name")?.Trim().TrimStart('v', 'V'));

    private static string? FirstVersion(string body, string arrayName, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty(arrayName, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            foreach (var e in arr.EnumerateArray())
                if (e.TryGetProperty(property, out var v) && Clean(v.GetString()) is { } s) return s;
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static string? EdgeStable(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            foreach (var product in doc.RootElement.EnumerateArray())
            {
                if (!product.TryGetProperty("Product", out var name) || name.GetString() != "Stable") continue;
                foreach (var r in product.GetProperty("Releases").EnumerateArray())
                    if (r.GetProperty("Platform").GetString() == "Windows" && r.GetProperty("Architecture").GetString() == "x64")
                        return Clean(r.GetProperty("ProductVersion").GetString());
            }
            return null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private static string? ZoomVersion(string body, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("result").GetProperty("downloadVO").GetProperty(key).GetProperty("version").GetString() is { } v
                ? Clean(v) : null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>Zoom records "7.2.5 (51704)"; its feed says "7.2.5.51704".</summary>
    private static string? ZoomInstalled(string? v) =>
        ZoomRegistryVersion().Match((v ?? "").Trim()) is { Success: true } m ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : Clean(v);
}
