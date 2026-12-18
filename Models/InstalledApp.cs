namespace FleetConsole.Models;

/// <summary>One machine-wide installed product, as read from the uninstall registry keys.</summary>
public sealed class InstalledApp : ObservableObject
{
    private bool _queued;
    /// <summary>
    /// Ticked in the machine window to be uninstalled. Lives on the product, not in the grid selection,
    /// because a selection is lost the moment the filter changes or another row is clicked, and finding
    /// each product usually means changing the filter. Never saved: it is only the operator's list for
    /// the next uninstall.
    /// </summary>
    public bool UninstallQueued { get => _queued; set => Set(ref _queued, value); }

    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string InstallDate { get; init; } = "";

    /// <summary>The uninstall registry key's own PSPath, captured at scan time so an uninstall
    /// can re-read it fresh rather than trusting a possibly-stale command line.</summary>
    public string RegistryKeyPath { get; init; } = "";

    /// <summary>The recorded UninstallString exactly as the product wrote it. For MSI products this
    /// is often the MODIFY command (/I{GUID}); the uninstall action rewrites it, this column shows
    /// what is really in the registry.</summary>
    public string UninstallString { get; init; } = "";

    /// <summary>The recorded QuietUninstallString, when the product has one (the uninstall action
    /// prefers it).</summary>
    public string QuietUninstallString { get; init; } = "";

    /// <summary>Registry InstallDate is yyyyMMdd. Rendered rather than stored so a junk value stays visible.</summary>
    public string InstallDateText =>
        InstalledApp.TryParseRegistryDate(InstallDate) is { } d ? d.ToString("yyyy-MM-dd") : InstallDate;

    public static DateTime? TryParseRegistryDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length != 8) return null;
        return DateTime.TryParseExact(s, "yyyyMMdd", null,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }
}

/// <summary>
/// Orders product version strings for patch targeting.
///
/// Installer versions are only loosely numeric — "14.2", "14.2.1.3", "2024.06", "1.0.0-rc2",
/// "" — so this compares the leading numeric run segment by segment, treats a missing segment
/// as zero (14.2 equals 14.2.0), and falls back to an ordinal compare of whatever tail is
/// left. It is not SemVer and does not pretend to be; it just has to be consistent and put
/// the newest build at the top of a list.
/// </summary>
public sealed class VersionComparer : IComparer<string>
{
    public static readonly VersionComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        x ??= ""; y ??= "";
        if (x == y) return 0;
        // A blank version sorts lowest: an unknown build is never the newest.
        if (x.Length == 0) return -1;
        if (y.Length == 0) return 1;

        var (xn, xr) = Split(x);
        var (yn, yr) = Split(y);

        int len = Math.Max(xn.Count, yn.Count);
        for (int i = 0; i < len; i++)
        {
            long a = i < xn.Count ? xn[i] : 0;
            long b = i < yn.Count ? yn[i] : 0;
            if (a != b) return a.CompareTo(b);
        }

        // Equal numerically. A bare version outranks a pre-release tail ("1.0" > "1.0-rc2").
        if (xr.Length == 0 && yr.Length > 0) return 1;
        if (yr.Length == 0 && xr.Length > 0) return -1;
        return string.Compare(xr, yr, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Leading dot/dash separated numeric segments, plus whatever non-numeric tail follows.</summary>
    private static (List<long> nums, string rest) Split(string s)
    {
        var nums = new List<long>();
        int i = 0;
        while (i < s.Length)
        {
            int start = i;
            while (i < s.Length && char.IsDigit(s[i])) i++;
            if (i == start) break;
            // A segment longer than 18 digits cannot be a real version; stop rather than overflow.
            if (i - start > 18) break;
            nums.Add(long.Parse(s[start..i]));
            if (i < s.Length && (s[i] == '.' || s[i] == '-' || s[i] == '_')) { i++; continue; }
            break;
        }
        return (nums, s[i..].Trim());
    }

    public static string Newest(IEnumerable<string> versions)
    {
        string best = "";
        foreach (var v in versions)
            if (Instance.Compare(v, best) > 0) best = v;
        return best;
    }
}

/// <summary>The vendor's current version of one catalogue product, as last fetched.
/// Version is null when the fetch failed; Error says why.</summary>
public sealed record VendorLatest(string ProductId, string? Version, DateTime Checked, string? Error = null);

/// <summary>One version of one product, and the machines carrying it.</summary>
public sealed class AppVersionRow
{
    public string Version { get; init; } = "";
    public List<string> Machines { get; init; } = new();
    public bool IsNewest { get; set; }
    /// <summary>Below the vendor's current version. Null when the vendor's version is not known.</summary>
    public bool? BehindLatest { get; set; }

    public int Count => Machines.Count;
    public string VersionText => string.IsNullOrWhiteSpace(Version) ? "(no version)" : Version;
    public string MachinesText => string.Join(", ", Machines);

    /// <summary>What the operator is actually looking for: these are the ones to patch. Against the
    /// vendor's version when it is known, otherwise against the newest version in the fleet.</summary>
    public string Standing => BehindLatest switch
    {
        true => "behind latest",
        false => "current",
        null => IsNewest ? "newest here" : "behind"
    };
    public bool NeedsPatch => BehindLatest ?? !IsNewest;
}

/// <summary>
/// One product rolled up across the fleet. This is the patch-targeting unit: if VersionSpread
/// is greater than one, some machines are behind and the version rows say which.
/// </summary>
public sealed class AppRollup
{
    public string Name { get; init; } = "";
    public string Publisher { get; init; } = "";
    public List<AppVersionRow> Versions { get; init; } = new();

    public int MachineCount => Versions.Sum(v => v.Count);
    public int VersionSpread => Versions.Count;
    public string NewestVersion => Versions.FirstOrDefault(v => v.IsNewest)?.VersionText ?? "";

    /// <summary>The vendor's current version, for catalogue products whose feed answered.</summary>
    public string? Latest { get; set; }
    public string LatestText => Latest ?? "";

    /// <summary>Machines to patch: below the vendor's version when known, else below the fleet's newest.</summary>
    public int BehindCount => Versions.Where(v => v.NeedsPatch).Sum(v => v.Count);

    public bool HasSpread => VersionSpread > 1;
    /// <summary>Worth a look: versions differ across the fleet, or some are behind the vendor. A product
    /// at one version everywhere used to be hidden as "no decision needed" even when that version was old.</summary>
    public bool NeedsAttention => HasSpread || (Latest is not null && BehindCount > 0);

    public string SpreadText => VersionSpread == 1 ? "1 version" : $"{VersionSpread} versions";

    public IEnumerable<string> MachinesBehind => Versions.Where(v => v.NeedsPatch).SelectMany(v => v.Machines);
    public IEnumerable<string> AllMachines => Versions.SelectMany(v => v.Machines);

    /// <summary>
    /// Builds the fleet-wide rollup. Products are keyed by name only, not name+publisher:
    /// publishers get renamed between releases and that would split one product into two rows
    /// for no good reason.
    /// </summary>
    /// <param name="latest">Vendor versions by catalogue product id. Products in the catalogue are
    /// grouped under the catalogue's label and compared in its normalised form ("Mozilla Firefox (x64
    /// en-US)" and "(x64 de)" are one product; each "Java 8 Update N" is one version of Java 8).</param>
    public static List<AppRollup> Build(IEnumerable<(string Machine, InstalledApp App)> rows,
                                        IReadOnlyDictionary<string, VendorLatest>? latest = null)
    {
        var byName = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
        var publishers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var products = new Dictionary<string, VendorProduct>(StringComparer.OrdinalIgnoreCase);

        foreach (var (machine, app) in rows)
        {
            if (string.IsNullOrWhiteSpace(app.Name)) continue;
            var product = VendorCatalog.Match(app.Name);
            var name = product?.Label ?? app.Name;
            if (product is not null) products[name] = product;
            if (!byName.TryGetValue(name, out var versions))
                byName[name] = versions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            var key = (product is not null ? product.InstalledVersion(app) : null) ?? app.Version ?? "";
            if (!versions.TryGetValue(key, out var machines))
                versions[key] = machines = new List<string>();
            if (!machines.Contains(machine, StringComparer.OrdinalIgnoreCase)) machines.Add(machine);

            if (!string.IsNullOrWhiteSpace(app.Publisher)) publishers[name] = app.Publisher;
        }

        var result = new List<AppRollup>(byName.Count);
        foreach (var (name, versions) in byName)
        {
            var rowList = versions
                .Select(kv => new AppVersionRow
                {
                    Version = kv.Key,
                    Machines = kv.Value.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList()
                })
                .OrderByDescending(v => v.Version, VersionComparer.Instance)
                .ToList();

            if (rowList.Count > 0) rowList[0].IsNewest = true;

            string? vendor = null;
            if (products.TryGetValue(name, out var p) && latest is not null &&
                latest.TryGetValue(p.Id, out var l) && l.Version is { } lv)
            {
                vendor = lv;
                foreach (var row in rowList)
                    row.BehindLatest = string.IsNullOrWhiteSpace(row.Version) ? null : VersionComparer.Instance.Compare(row.Version, lv) < 0;
            }

            result.Add(new AppRollup
            {
                Name = name,
                Publisher = publishers.GetValueOrDefault(name, ""),
                Versions = rowList,
                Latest = vendor
            });
        }

        // Products that need a decision float to the top: inconsistent across the fleet, or behind
        // the vendor.
        return result
            .OrderByDescending(r => r.NeedsAttention)
            .ThenByDescending(r => r.HasSpread)
            .ThenByDescending(r => r.BehindCount)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
