namespace FleetConsole.Services;

/// <summary>One grid column, described once and used by both the grid and the chooser.</summary>
/// <param name="SortPath">The property the column sorts on, when the displayed text would sort
/// wrongly ("10d" before "2d"). Null sorts on Path.</param>
public sealed record ColumnDef(
    string Key,
    string Header,
    string Path,
    double Width,
    string? ToolTip = null,
    bool RightAlign = false,
    string? SortPath = null)
{
    public string SortKey => SortPath ?? Path;
}

/// <summary>
/// The column catalogue. Columns are built from this at run time rather than declared in
/// XAML, because a DataGridColumn is not in the visual tree — binding its Visibility to the
/// view model is a known WPF trap that silently does nothing. Generating them also means the
/// chooser needs no separate list to drift out of step.
/// </summary>
public static class ColumnCatalog
{
    public static readonly ColumnDef[] All =
    {
        new("Name",     "Name",          "Name",             120),
        new("Status",   "Status",        "StatusText",        82, null, false, "Status"),
        new("Ping",     "ms",            "PingMs",            44, "Round-trip from the last quick check", true),
        new("Group",    "Group",         "Group",             95),
        new("Type",     "Type",          "KindText",          62, "Windows or Linux. Linux targets get status and IP only"),
        new("IP",       "IP",            "Ip",               105, null, false, "IpSort"),
        new("OS",       "OS",            "Os",               165),
        new("Build",    "Build",         "Build",             86, "Build and UBR — the precise patch level", false, "BuildSort"),
        new("Model",    "Model",         "Model",            140),
        new("Serial",   "Serial",        "Serial",           110),
        new("Shipped",  "Shipped",       "ShipDateText",      84, "Dell's ship date for the service tag: the nearest thing to a purchase date", false, "ShipDate"),
        new("HwAge",    "HW age",        "HardwareAgeYears",  56, "Years since Dell shipped it. Italic: estimated from the CPU generation (no Dell ship date)", true),
        new("AgeBasis", "Age from",      "AgeBasisText",     150, "Where HW age came from: Dell's ship date, or the CPU generation's launch year"),
        new("Score",    "Replace",       "ReplacementScore",  58, "Replacement score: higher means replace sooner. See the Why column", true),
        new("Why",      "Why",           "ReplacementWhy",   220, "What the replacement score is made of"),
        new("Warranty", "Warranty",      "WarrantyText",      74, "From Dell's warranty API. Dell machines only; run Inventory first so the service tag is known"),
        new("WarrEnd",  "Warranty ends", "WarrantyEndText",   92, "Latest end date across all of the tag's entitlements", false, "WarrantyEnd"),
        new("Coverage", "Coverage",      "WarrantyLevel",    150, "Service level of the entitlement that runs longest"),
        new("WarrSrc",  "Warranty from", "WarrantySourceText",100, "Dell API, or entered by hand (worksheet import or the asset window)"),
        new("Cpu",      "CPU",           "Cpu",              175),
        new("User",     "Console user",  "ConsoleUser",      125, "Console session only. For Remote Desktop sessions, Scan with Who is signed in"),
        new("Uptime",   "Uptime",        "UptimeText",        62, "Since the last Restart. With Fast Startup on, Shut down does not reset it", true, "UptimeHours"),
        new("LastBoot", "Last boot",     "LastBootText",     110, null, false, "LastBoot"),
        new("Disk",     "C: free/total", "DiskText",          92, "Sorts by free space", true, "DiskFreeGb"),
        new("DiskPct",  "C: %",          "DiskPercentFree",   50, "Percent free on the system drive", true),
        new("Ram",      "RAM",           "RamGb",             48, null, true),
        new("Reboot",   "Reboot",        "PendingRebootText", 58, "Pending reboot: Windows servicing, Windows Update, a computer rename or a domain join", false, "PendingReboot"),
        new("RebootWhy","Reboot why",    "PendingRebootWhy", 150, "Which of the pending-reboot flags is set"),
        new("BitLocker","BitLocker",     "BitLocker",         88),
        new("LastUpd",  "Updated",       "LastUpdate",        84, "Windows Update's own last successful install"),
        new("Updates",  "Upd.",          "UpdatesAvailable",  44, "Updates waiting, from the last scan", true),
        new("Apps",     "Apps",          "AppCount",          46, "Installed products in the saved snapshot", true),
        new("AppsBehind","Apps behind",  "AppsBehind",        74, "Products below the vendor's current version (Chrome, Edge, Firefox, VLC, Notepad++, 7-Zip, Zoom, Java 8)", true),
        new("Outdated", "Outdated apps", "AppsBehindText",   260, "Installed version, then the vendor's current one"),
        new("Checked",  "Checked",       "LastCheckedText",  110, null, false, "LastChecked"),
        new("Stale",    "Age",           "StalenessText",     60, "How old the inventory for this machine is", true, "AgeHours"),
        new("Heartbeat","Heartbeat",     "LastHeartbeatText",140, "When this machine last answered a quick check", false, "LastHeartbeat"),
        new("FullScan", "Full scan",     "LastFullScanText", 110, "When heartbeat + inventory + software + updates + BitLocker were last all run together", false, "LastFullScan"),
        new("Note",     "Note",          "Note",             150),
        new("Error",    "Last error",    "Error",              0),   // 0 means star-width
    };

    public static ColumnDef? Find(string key) =>
        All.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Everyday view: enough to triage, not so much that it reads as noise.</summary>
    public static readonly string[] Default =
    {
        "Name", "Status", "Type", "IP", "OS", "User", "Disk", "Reboot", "BitLocker", "Updates", "Checked", "Note", "Error"
    };

    /// <summary>Just the list and whether it is up.</summary>
    public static readonly string[] Compact =
    {
        "Name", "Status", "Ping", "IP", "User", "Checked"
    };

    /// <summary>Everything that bears on deciding what to patch.</summary>
    public static readonly string[] Patch =
    {
        "Name", "Status", "OS", "Build", "Reboot", "BitLocker", "LastUpd", "Updates", "AppsBehind", "Outdated", "Stale", "FullScan", "Error"
    };

    /// <summary>Hardware and identity, for an audit or an asset report.</summary>
    public static readonly string[] Hardware =
    {
        "Name", "Status", "Model", "Serial", "Cpu", "Ram", "Disk", "IP", "Group", "Note"
    };

    /// <summary>Age and coverage, for planning replacements.</summary>
    public static readonly string[] Lifecycle =
    {
        "Name", "Group", "Model", "Serial", "Shipped", "HwAge", "Warranty", "WarrEnd", "Coverage", "WarrSrc", "Score", "Why", "Note"
    };

    public static readonly (string Name, string[] Keys)[] Presets =
    {
        ("Default",   Default),
        ("Compact",   Compact),
        ("Patching",  Patch),
        ("Hardware",  Hardware),
        ("Lifecycle", Lifecycle),
    };

    /// <summary>Drops unknown keys so an old settings file cannot break the grid.</summary>
    public static List<string> Sanitize(IEnumerable<string>? keys)
    {
        var known = keys?.Where(k => Find(k) is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return known is { Count: > 0 } ? known : Default.ToList();
    }
}
