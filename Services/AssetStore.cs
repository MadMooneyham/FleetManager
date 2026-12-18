using System.IO;
using System.Text;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// Per-asset data that outlives a session: the installed-software snapshot and the event
/// history. Both are plain text per machine, one file each, so they can be grepped, diffed
/// or handed to somebody else without this application.
/// </summary>
public static class AssetStore
{
    public static string SoftwareDir => Path.Combine(Paths.AppDir, "Software");
    public static string HistoryDir => Path.Combine(Paths.AppDir, "History");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(SoftwareDir);
        Directory.CreateDirectory(HistoryDir);
    }

    private static string Safe(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    private static string SoftwarePath(string machine) => Path.Combine(SoftwareDir, Safe(machine) + ".csv");
    private static string HistoryPath(string machine) => Path.Combine(HistoryDir, Safe(machine) + ".log");

    // ---- software ---------------------------------------------------------------------------

    public static void SaveSoftware(string machine, DateTime taken, IEnumerable<InstalledApp> apps)
    {
        try
        {
            EnsureCreated();
            var sb = new StringBuilder();
            sb.AppendLine($"# taken {taken:yyyy-MM-dd HH:mm:ss}");
            // RegistryKeyPath is what Uninstall asks the machine about. It was left out of this file
            // at first, so every product loaded after a restart had none and could not be uninstalled.
            sb.AppendLine("Name,Version,Publisher,InstallDate,UninstallString,QuietUninstallString,RegistryKeyPath");
            foreach (var a in apps)
                sb.AppendLine(string.Join(',', Q(a.Name), Q(a.Version), Q(a.Publisher), Q(a.InstallDate),
                                         Q(a.UninstallString), Q(a.QuietUninstallString), Q(a.RegistryKeyPath)));
            File.WriteAllText(SoftwarePath(machine), sb.ToString(), Encoding.UTF8);
        }
        catch { /* a snapshot that cannot be written must not fail the scan that produced it */ }

        static string Q(string? s)
        {
            s ??= "";
            return s.Contains(',') || s.Contains('"') || s.Contains('\n')
                ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }

    public static (DateTime? Taken, List<InstalledApp> Apps) LoadSoftware(string machine)
    {
        var apps = new List<InstalledApp>();
        DateTime? taken = null;
        var path = SoftwarePath(machine);
        if (!File.Exists(path)) return (null, apps);

        try
        {
            var lines = File.ReadAllLines(path);
            int start = 0;
            if (lines.Length > 0 && lines[0].StartsWith('#'))
            {
                var stamp = lines[0].Replace("# taken", "").Trim();
                if (DateTime.TryParse(stamp, out var d)) taken = d;
                start = 1;
            }
            if (lines.Length <= start) return (taken, apps);

            var header = TargetStore.SplitCsvLine(lines[start]);
            int iName = header.FindIndex(h => h.Equals("Name", StringComparison.OrdinalIgnoreCase));
            int iVer = header.FindIndex(h => h.Equals("Version", StringComparison.OrdinalIgnoreCase));
            int iPub = header.FindIndex(h => h.Equals("Publisher", StringComparison.OrdinalIgnoreCase));
            int iDate = header.FindIndex(h => h.Equals("InstallDate", StringComparison.OrdinalIgnoreCase));
            int iUn = header.FindIndex(h => h.Equals("UninstallString", StringComparison.OrdinalIgnoreCase));
            int iQu = header.FindIndex(h => h.Equals("QuietUninstallString", StringComparison.OrdinalIgnoreCase));
            int iKey = header.FindIndex(h => h.Equals("RegistryKeyPath", StringComparison.OrdinalIgnoreCase));
            if (iName < 0) return (taken, apps);

            for (int i = start + 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                var c = TargetStore.SplitCsvLine(lines[i]);
                string At(int idx) => idx >= 0 && idx < c.Count ? c[idx] : "";
                if (string.IsNullOrWhiteSpace(At(iName))) continue;
                apps.Add(new InstalledApp
                {
                    Name = At(iName),
                    Version = At(iVer),
                    Publisher = At(iPub),
                    InstallDate = At(iDate),
                    UninstallString = At(iUn),          // older snapshots have no such columns: blank until rescanned
                    QuietUninstallString = At(iQu),
                    RegistryKeyPath = At(iKey)
                });
            }
        }
        catch { }
        return (taken, apps);
    }

    public static void DeleteSoftware(string machine)
    {
        try { var p = SoftwarePath(machine); if (File.Exists(p)) File.Delete(p); } catch { }
    }

    // ---- warranty ---------------------------------------------------------------------------
    // One file for the whole fleet rather than one per machine: it is the list you hand to
    // whoever approves replacements. Keyed by machine, with the tag recorded alongside so a
    // machine whose serial changes can be told apart from the one that was looked up.

    public static string WarrantyFile => Path.Combine(Paths.AppDir, "warranty.csv");

    public static void SaveWarranty(IEnumerable<(string Machine, WarrantyInfo Info)> rows)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Machine,ServiceTag,Found,ShipDate,WarrantyEnd,ServiceLevel,Product,LookedUp,Source");
            foreach (var (m, w) in rows)
                sb.AppendLine(string.Join(',', Q(m), Q(w.ServiceTag), w.Found ? "Yes" : "No",
                    D(w.ShipDate), D(w.End), Q(w.ServiceLevel), Q(w.Product), w.LookedUp.ToString("yyyy-MM-dd HH:mm:ss"),
                    Q(w.Source)));
            File.WriteAllText(WarrantyFile, sb.ToString(), Encoding.UTF8);
        }
        catch { }

        static string D(DateTime? d) => d?.ToString("yyyy-MM-dd") ?? "";
        static string Q(string? s)
        {
            s ??= "";
            return s.Contains(',') || s.Contains('"') || s.Contains('\n')
                ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }

    public static Dictionary<string, WarrantyInfo> LoadWarranty()
    {
        var map = new Dictionary<string, WarrantyInfo>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(WarrantyFile)) return map;
        try
        {
            foreach (var r in TargetStore.ReadCsv(WarrantyFile))
            {
                var m = r.GetValueOrDefault("Machine", "");
                var tag = r.GetValueOrDefault("ServiceTag", "");
                if (m.Length == 0 || tag.Length == 0) continue;
                map[m] = new WarrantyInfo(tag,
                    r.GetValueOrDefault("Found", "").Equals("Yes", StringComparison.OrdinalIgnoreCase),
                    D(r.GetValueOrDefault("ShipDate", "")), D(r.GetValueOrDefault("WarrantyEnd", "")),
                    r.GetValueOrDefault("ServiceLevel", ""), r.GetValueOrDefault("Product", ""),
                    D(r.GetValueOrDefault("LookedUp", "")) ?? DateTime.MinValue,
                    // Files written before hand entry existed have no Source column; all of those came from the API.
                    r.GetValueOrDefault("Source", "") == WarrantySource.Manual ? WarrantySource.Manual : WarrantySource.DellApi);
            }
        }
        catch { }
        return map;

        static DateTime? D(string s) => DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }

    // ---- history ----------------------------------------------------------------------------

    public static void AppendHistory(string machine, string line)
    {
        try
        {
            EnsureCreated();
            File.AppendAllText(HistoryPath(machine),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{line}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>Most recent entries first, capped so a long-lived machine does not stall the window.</summary>
    public static List<AssetEvent> LoadHistory(string machine, int max = 400)
    {
        var list = new List<AssetEvent>();
        var path = HistoryPath(machine);
        if (!File.Exists(path)) return list;
        try
        {
            foreach (var line in File.ReadLines(path).Reverse().Take(max))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0) { list.Add(new AssetEvent("", line)); continue; }
                list.Add(new AssetEvent(line[..tab], line[(tab + 1)..]));
            }
        }
        catch { }
        return list;
    }

    public static void ClearHistory(string machine)
    {
        try { var p = HistoryPath(machine); if (File.Exists(p)) File.Delete(p); } catch { }
    }

    /// <summary>Every machine that has a saved software snapshot, for the fleet-wide rollup.</summary>
    public static IEnumerable<string> MachinesWithSoftware()
    {
        if (!Directory.Exists(SoftwareDir)) yield break;
        foreach (var f in Directory.EnumerateFiles(SoftwareDir, "*.csv"))
        {
            var n = Path.GetFileNameWithoutExtension(f);
            if (!string.IsNullOrWhiteSpace(n)) yield return n;
        }
    }
}

public sealed record AssetEvent(string When, string What);
