using System.Globalization;
using System.IO;
using System.Text;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// The last inventory for each machine, so the grid is not blank after a restart. Every value
/// here is "as of LastChecked", which is also persisted: the Age column and the stale counter
/// stay honest about how old it is, and Status is never restored (it is Unknown until a check
/// says otherwise).
///
/// Deliberately NOT persisted:
///   IP            - discovery matches existing targets by IP (DiscoveryViewModel.FindExisting).
///                   An address DHCP has since handed to another host would make that host look
///                   "already added". The first quick check fills it back in.
///   Console user  - changes by the hour; a remembered name invites acting on someone who left.
///   Status, ping, heartbeat time, last error - live state, meaningless once the app restarts.
/// </summary>
public static class InventoryStore
{
    public static string FilePath => Path.Combine(Paths.AppDir, "inventory.csv");

    private sealed record Field(string Name, Func<FleetTarget, string> Get, Action<FleetTarget, string> Set);

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly Field[] Fields =
    {
        new("OS",           t => t.Os,           (t, v) => t.Os = v),
        new("Build",        t => t.Build,        (t, v) => t.Build = v),
        new("Model",        t => t.Model,        (t, v) => t.Model = v),
        new("Serial",       t => t.Serial,       (t, v) => t.Serial = v),
        new("CPU",          t => t.Cpu,          (t, v) => t.Cpu = v),
        new("LastBoot",     t => D(t.LastBoot),  (t, v) => t.LastBoot = PD(v)),
        new("RAMGB",        t => N(t.RamGb),     (t, v) => t.RamGb = PN(v)),
        new("DiskFreeGB",   t => N(t.DiskFreeGb),(t, v) => t.DiskFreeGb = PN(v)),
        new("DiskSizeGB",   t => N(t.DiskSizeGb),(t, v) => t.DiskSizeGb = PN(v)),
        new("PendingReboot",t => t.PendingReboot is { } b ? (b ? "Yes" : "No") : "",
                            (t, v) => t.PendingReboot = v == "Yes" ? true : v == "No" ? false : null),
        new("PendingRebootWhy", t => t.PendingRebootWhy, (t, v) => t.PendingRebootWhy = v),
        new("FastStartup",  t => t.FastStartup is { } f ? (f ? "Yes" : "No") : "",
                            (t, v) => t.FastStartup = v == "Yes" ? true : v == "No" ? false : null),
        new("BitLocker",    t => t.BitLocker,    (t, v) => t.BitLocker = v),
        new("LastUpdate",   t => t.LastUpdate,   (t, v) => t.LastUpdate = v),
        new("UpdatesAvailable", t => t.UpdatesAvailable?.ToString(Inv) ?? "",
                            (t, v) => t.UpdatesAvailable = int.TryParse(v, NumberStyles.Integer, Inv, out var n) ? n : null),
        new("LastChecked",  t => D(t.LastChecked),  (t, v) => t.LastChecked = PD(v)),
        // Persisted so the auto full scan honours its age after a restart instead of finding the
        // whole fleet due on its first tick.
        new("LastFullScan", t => D(t.LastFullScan), (t, v) => t.LastFullScan = PD(v)),
    };

    public static void Save(IEnumerable<FleetTarget> targets)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Name," + string.Join(',', Fields.Select(f => f.Name)));
            foreach (var t in targets.Where(t => t.LastChecked is not null || t.LastFullScan is not null))
                sb.AppendLine(string.Join(',', new[] { t.Name }.Concat(Fields.Select(f => f.Get(t))).Select(Q)));
            File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
        }
        catch { /* losing the cache only costs a rescan; it must never fail a save of the target list */ }
    }

    /// <summary>Fills in what the file has for each target. A column missing from an older file
    /// leaves that field alone.</summary>
    public static void Apply(IEnumerable<FleetTarget> targets)
    {
        if (!File.Exists(FilePath)) return;
        try
        {
            var rows = TargetStore.ReadCsv(FilePath)
                .Where(r => r.ContainsKey("Name"))
                .GroupBy(r => r["Name"], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets)
            {
                if (!rows.TryGetValue(t.Name, out var r)) continue;
                foreach (var f in Fields)
                    if (r.TryGetValue(f.Name, out var v)) f.Set(t, v);
            }
        }
        catch { }
    }

    private static string D(DateTime? d) => d?.ToString("yyyy-MM-dd HH:mm:ss", Inv) ?? "";
    private static DateTime? PD(string s) => DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out var d) ? d : null;
    private static string N(double? n) => n?.ToString("0.###", Inv) ?? "";
    private static double? PN(string s) => double.TryParse(s, NumberStyles.Float, Inv, out var n) ? n : null;

    private static string Q(string? s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n')
            ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
