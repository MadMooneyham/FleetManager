using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FleetConsole.Models;

/// <summary>
/// Change-notification base. This is the reason the app behaves better than the script it
/// replaces: the grid updates a single cell when a single value changes, instead of the
/// script's Items.Refresh(), which rebuilt every row and threw away the user's sort order
/// and selection on every poll.
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Assigns and notifies only when the value actually changed.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public enum TargetStatus
{
    Unknown,
    Checking,
    Online,     // answered a WinRM port probe
    NoWinRm,    // pings, but nothing listening on 5985
    Offline,    // no ICMP reply and no port
    Error       // answered, but the work we asked for failed
}

/// <summary>
/// What a target runs. Windows targets get everything; Linux targets get liveness (ping and SSH)
/// and their current IP, and every other action skips them with a plain explanation rather than
/// failing against WinRM.
/// </summary>
public enum TargetKind { Windows, Linux }

/// <summary>One computer in the list, plus everything we have learned about it.</summary>
public sealed class FleetTarget : ObservableObject
{
    public FleetTarget(string name) => _name = name;

    private string _name;
    /// <summary>Uppercase host name. Immutable in practice; the list is keyed on it.</summary>
    public string Name { get => _name; set => Set(ref _name, value); }

    // ---- persisted alongside the name -------------------------------------------------
    private string _group = "";
    public string Group { get => _group; set { if (Set(ref _group, value)) Raise(nameof(GroupOrUngrouped)); } }

    /// <summary>Grouping key for the grid; blank groups collapse into one bucket.</summary>
    public string GroupOrUngrouped => string.IsNullOrWhiteSpace(_group) ? "(ungrouped)" : _group;

    private string _note = "";
    public string Note { get => _note; set => Set(ref _note, value); }

    private TargetKind _kind = TargetKind.Windows;
    public TargetKind Kind
    {
        get => _kind;
        set { if (Set(ref _kind, value)) { Raise(nameof(KindText)); Raise(nameof(IsLinux)); } }
    }
    public string KindText => _kind.ToString();
    public bool IsLinux => _kind == TargetKind.Linux;

    private string _mac = "";
    /// <summary>Captured during inventory and persisted so Wake-on-LAN survives a restart.</summary>
    public string Mac { get => _mac; set => Set(ref _mac, value); }

    // ---- reachability ------------------------------------------------------------------
    private TargetStatus _status = TargetStatus.Unknown;
    public TargetStatus Status
    {
        get => _status;
        set { if (Set(ref _status, value)) { Raise(nameof(StatusText)); Raise(nameof(IsOnline)); } }
    }

    public string StatusText => _status switch
    {
        TargetStatus.Online   => "Online",
        TargetStatus.NoWinRm  => "No WinRM",   // Linux targets never use this: they are Online or Offline
        TargetStatus.Offline  => "Offline",
        TargetStatus.Checking => "Checking",
        TargetStatus.Error    => "Error",
        _ => "Unknown"
    };

    public bool IsOnline => _status == TargetStatus.Online;

    private int? _pingMs;
    public int? PingMs { get => _pingMs; set => Set(ref _pingMs, value); }

    private DateTime? _lastHeartbeat;
    /// <summary>Set only by a quick check, never by inventory — kept separate so heartbeat
    /// traffic cannot mask inventory going stale.</summary>
    public DateTime? LastHeartbeat
    {
        get => _lastHeartbeat;
        set { if (Set(ref _lastHeartbeat, value)) Raise(nameof(LastHeartbeatText)); }
    }
    public string LastHeartbeatText => _lastHeartbeat?.ToString("yyyy-MM-dd HH:mm:ss") ?? "never";

    private DateTime? _lastFullScan;
    /// <summary>Set when a full scan (heartbeat + inventory + software + updates + BitLocker)
    /// has been attempted for this machine, whether or not every leg of it succeeded.</summary>
    public DateTime? LastFullScan
    {
        get => _lastFullScan;
        set { if (Set(ref _lastFullScan, value)) Raise(nameof(LastFullScanText)); }
    }
    public string LastFullScanText => _lastFullScan?.ToString("yyyy-MM-dd HH:mm") ?? "never";

    // ---- inventory ---------------------------------------------------------------------
    private string _ip = "";       public string Ip        { get => _ip;    set { if (Set(ref _ip, value)) Raise(nameof(IpSort)); } }
    private string _os = "";       public string Os        { get => _os;    set => Set(ref _os, value); }
    private string _build = "";    public string Build     { get => _build; set { if (Set(ref _build, value)) Raise(nameof(BuildSort)); } }

    // ---- sort keys: what the text columns sort on (see TargetComparer) -----------------------

    /// <summary>10.0.0.9 before 10.0.0.10, which a text sort gets backwards.</summary>
    public long? IpSort => System.Net.IPAddress.TryParse(_ip, out var a) && a.GetAddressBytes() is { Length: 4 } b
        ? ((long)b[0] << 24) | ((long)b[1] << 16) | ((long)b[2] << 8) | b[3] : null;

    /// <summary>"26100.4061" as build then UBR, so 26100.946 sorts before 26100.4061.</summary>
    public long? BuildSort
    {
        get
        {
            var parts = _build.Split('.');
            if (parts.Length == 0 || !long.TryParse(parts[0], out var major)) return null;
            long ubr = parts.Length > 1 && long.TryParse(parts[1], out var u) ? u : 0;
            return major * 1_000_000 + ubr;
        }
    }

    /// <summary>
    /// "Now" for the sort keys below, moved once a minute by RefreshClock's caller. Measured against
    /// DateTime.Now itself, two machines with the same boot time would differ by however long the
    /// sort took between reading them, and could swap places on every re-sort.
    /// </summary>
    public static DateTime SortClock { get; set; } = DateTime.Now;

    public double? UptimeHours => _lastBoot is { } b ? (SortClock - b).TotalHours : null;
    public double? AgeHours => _lastChecked is { } c ? (SortClock - c).TotalHours : null;
    private string _model = "";    public string Model     { get => _model; set => Set(ref _model, value); }
    private string _serial = "";   public string Serial    { get => _serial;set => Set(ref _serial, value); }
    private string _user = "";     public string ConsoleUser { get => _user; set => Set(ref _user, value); }
    private string _cpu = "";      public string Cpu       { get => _cpu;   set { if (Set(ref _cpu, value)) RaiseLifecycle(); } }

    private DateTime? _lastBoot;
    public DateTime? LastBoot
    {
        get => _lastBoot;
        set { if (Set(ref _lastBoot, value)) { Raise(nameof(UptimeText)); Raise(nameof(UptimeHours)); Raise(nameof(LastBootText)); } }
    }

    public string UptimeText
    {
        get
        {
            if (_lastBoot is not { } b) return "";
            var up = DateTime.Now - b;
            return up.TotalDays >= 1 ? $"{(int)up.TotalDays}d {up.Hours}h" : $"{up.Hours}h {up.Minutes}m";
        }
    }

    private double? _ramGb;      public double? RamGb     { get => _ramGb;   set { if (Set(ref _ramGb, value)) RaiseLifecycle(); } }
    private double? _diskFreeGb; public double? DiskFreeGb{ get => _diskFreeGb; set { if (Set(ref _diskFreeGb, value)) { Raise(nameof(DiskText)); Raise(nameof(DiskPercentFree)); } } }
    private double? _diskSizeGb; public double? DiskSizeGb{ get => _diskSizeGb; set { if (Set(ref _diskSizeGb, value)) { Raise(nameof(DiskText)); Raise(nameof(DiskPercentFree)); RaiseLifecycle(); } } }

    public string DiskText => _diskFreeGb is { } f && _diskSizeGb is { } s && s > 0
        ? $"{f:0} / {s:0} GB" : "";

    public double? DiskPercentFree => _diskSizeGb is { } s && s > 0 && _diskFreeGb is { } f
        ? Math.Round(100 * f / s) : null;

    /// <summary>Drives the "low disk" highlight. 15% is the usual point at which updates start failing.</summary>
    public bool DiskLow => DiskPercentFree is { } p && p < 15;

    private bool? _pendingReboot;
    public bool? PendingReboot
    {
        get => _pendingReboot;
        set { if (Set(ref _pendingReboot, value)) { Raise(nameof(PendingRebootText)); Raise(nameof(PendingRebootDetail)); } }
    }
    public string PendingRebootText => _pendingReboot is null ? "" : (_pendingReboot.Value ? "Yes" : "No");

    private string _pendingRebootWhy = "";
    /// <summary>Which flags set it ("Windows Update, rename to PC-NEW"). Blank when none is pending.</summary>
    public string PendingRebootWhy { get => _pendingRebootWhy; set { if (Set(ref _pendingRebootWhy, value)) Raise(nameof(PendingRebootDetail)); } }
    public string PendingRebootDetail => _pendingReboot switch
    {
        null => "Not known yet.",
        false => "No.",
        true => _pendingRebootWhy.Length > 0 ? $"Yes: {_pendingRebootWhy}." : "Yes."
    };

    private bool? _fastStartup;
    /// <summary>With Fast Startup on, Shut down does not reset the boot time; only Restart does.</summary>
    public bool? FastStartup { get => _fastStartup; set { if (Set(ref _fastStartup, value)) Raise(nameof(FastStartupNote)); } }
    public string FastStartupNote => _fastStartup == true
        ? "Fast Startup is on: shutting down does not reset uptime, only Restart does."
        : "";

    /// <summary>
    /// Re-announces the values that are computed against the current time. They change on their
    /// own as time passes, but nothing else raises a change for them, so without this the grid
    /// showed whatever uptime and age a machine had when it was last scanned.
    /// </summary>
    public void RefreshClock()
    {
        if (_lastBoot is not null) { Raise(nameof(UptimeText)); Raise(nameof(UptimeHours)); }
        Raise(nameof(StalenessText));
        Raise(nameof(AgeHours));
        Raise(nameof(IsStale));
    }

    private string _bitLocker = ""; public string BitLocker { get => _bitLocker; set => Set(ref _bitLocker, value); }
    private string _lastUpdate = ""; public string LastUpdate { get => _lastUpdate; set => Set(ref _lastUpdate, value); }

    private int? _updatesAvailable;
    public int? UpdatesAvailable { get => _updatesAvailable; set => Set(ref _updatesAvailable, value); }

    private DateTime? _lastChecked;
    public DateTime? LastChecked
    {
        get => _lastChecked;
        set
        {
            if (!Set(ref _lastChecked, value)) return;
            Raise(nameof(LastCheckedText));
            Raise(nameof(StalenessText));
            Raise(nameof(AgeHours));
            Raise(nameof(IsStale));
        }
    }

    public string LastCheckedText => _lastChecked?.ToString("yyyy-MM-dd HH:mm") ?? "";
    public string LastBootText => _lastBoot?.ToString("yyyy-MM-dd HH:mm") ?? "";

    /// <summary>
    /// How old this machine's inventory is. Stale data quietly misleading the operator is the
    /// main hazard of an on-demand scanner, so the age is a first-class column.
    /// </summary>
    public string StalenessText
    {
        get
        {
            if (_lastChecked is not { } c) return "never";
            var age = DateTime.Now - c;
            if (age.TotalMinutes < 90) return $"{(int)age.TotalMinutes}m";
            if (age.TotalHours < 48) return $"{(int)age.TotalHours}h";
            return $"{(int)age.TotalDays}d";
        }
    }

    /// <summary>Never scanned, or older than a week.</summary>
    public bool IsStale => _lastChecked is not { } c || (DateTime.Now - c).TotalDays > 7;

    // ---- warranty (Dell only) ----------------------------------------------------------------

    private WarrantyInfo? _warranty;
    /// <summary>
    /// Dell's answer for this machine's service tag. Unlike inventory it is persisted
    /// (warranty.csv): it hardly ever changes and each lookup is a call to Dell. Cleared when
    /// inventory reports a different serial, so a replacement that kept the old hostname does
    /// not inherit the old box's warranty.
    /// </summary>
    public WarrantyInfo? Warranty
    {
        get => _warranty;
        set
        {
            if (!Set(ref _warranty, value)) return;
            Raise(nameof(WarrantyText)); Raise(nameof(WarrantyEndText)); Raise(nameof(WarrantyLevel));
            Raise(nameof(ShipDateText)); Raise(nameof(WarrantyLookedUpText)); Raise(nameof(WarrantySourceText));
            Raise(nameof(WarrantyEnd)); Raise(nameof(ShipDate));
            Raise(nameof(WarrantyExpired)); Raise(nameof(WarrantyEndingSoon));
            RaiseLifecycle();
        }
    }

    public string WarrantyLookedUpText => _warranty is { LookedUp: var d } w && d > DateTime.MinValue
        ? (w.IsManual ? $"{d:yyyy-MM-dd}, entered by hand" : $"{d:yyyy-MM-dd}, from Dell") : "";

    private bool _warrantyPending;
    /// <summary>Set while a lookup that includes this machine is waiting on Dell, so the row says
    /// so instead of looking as if it was never asked.</summary>
    public bool WarrantyPending { get => _warrantyPending; set { if (Set(ref _warrantyPending, value)) Raise(nameof(WarrantyText)); } }

    /// <summary>Ending soon means within 90 days: about one purchasing cycle's notice.</summary>
    public string WarrantyText => _warrantyPending ? "Looking up…" : _warranty switch
    {
        null => "",
        { Found: false } => "Not found",
        { End: null } => "No dates",
        _ when WarrantyExpired => "Expired",
        _ when WarrantyEndingSoon => "Ends soon",
        _ => "Active"
    };

    public bool WarrantyExpired => _warranty?.End is { } e && e < DateTime.Today;
    public bool WarrantyEndingSoon => _warranty?.End is { } e && e >= DateTime.Today && e < DateTime.Today.AddDays(90);

    public string WarrantyEndText => _warranty?.End?.ToString("yyyy-MM-dd") ?? "";
    public DateTime? WarrantyEnd => _warranty?.End;
    public DateTime? ShipDate => _warranty?.ShipDate;
    public string WarrantySourceText => _warranty?.Source ?? "";
    public string WarrantyLevel => _warranty?.ServiceLevel ?? "";
    public string ShipDateText => _warranty?.ShipDate?.ToString("yyyy-MM-dd") ?? "";

    /// <summary>
    /// Years since Dell shipped it when that is known, otherwise an estimate from the CPU
    /// generation (Lifecycle.EstimatedAgeYears says why not the BIOS or OS install date).
    /// </summary>
    public double? HardwareAgeYears => _warranty?.ShipDate is { } s
        ? Math.Round((DateTime.Today - s).TotalDays / 365.25, 1)
        : Lifecycle.EstimatedAgeYears(_cpu, DateTime.Today);

    /// <summary>Drives the italic "this is a guess" styling on the age column.</summary>
    public bool HardwareAgeIsEstimate => _warranty?.ShipDate is null && HardwareAgeYears is not null;

    public string AgeBasisText => _warranty is { ShipDate: not null, IsManual: true } ? "Ship date, entered by hand"
        : _warranty?.ShipDate is not null ? "Dell ship date"
        : Lifecycle.IdentifyCpu(_cpu) is { } c ? $"CPU estimate ({c.Family}, {c.Year})" : "";

    private Lifecycle.Score? Score => Lifecycle.Replacement(HardwareAgeYears, HardwareAgeIsEstimate,
        Lifecycle.BelowWindows11Floor(_cpu), _warranty, DateTime.Today, _ramGb, _diskSizeGb);

    /// <summary>Higher means replace sooner. Null when nothing about the machine is known yet.</summary>
    public int? ReplacementScore => Score?.Points;
    public string ReplacementWhy => Score?.Why ?? "";

    // Whole sentences for the asset window, so an unknown value reads as unknown rather than as
    // a row of labels with gaps between them.
    public string AgeSummaryText => HardwareAgeYears is { } a ? $"{a:0.#} years, from {AgeBasisText}" : "Unknown: no Dell ship date and the CPU was not recognised.";
    public string WarrantySummaryText => _warranty switch
    {
        null => "Not looked up.",
        { Found: false } => $"Dell has no record of tag {_warranty.ServiceTag}.",
        { End: { } e } w => $"{WarrantyText}, ends {e:yyyy-MM-dd}" + (w.ServiceLevel.Length > 0 ? $" ({w.ServiceLevel})" : "")
                            + (w.IsManual ? ". Entered by hand." : ""),
        { IsManual: true } => "Ship date entered by hand; no warranty end given.",
        _ => "Dell returned no coverage dates."
    };
    public string ReplacementSummaryText => ReplacementScore is { } p ? $"{p}: {ReplacementWhy}" : "Not enough known yet. Run Inventory.";

    private void RaiseLifecycle()
    {
        Raise(nameof(HardwareAgeYears)); Raise(nameof(HardwareAgeIsEstimate)); Raise(nameof(AgeBasisText));
        Raise(nameof(ReplacementScore)); Raise(nameof(ReplacementWhy));
        Raise(nameof(AgeSummaryText)); Raise(nameof(WarrantySummaryText)); Raise(nameof(ReplacementSummaryText));
    }

    // ---- installed software ----------------------------------------------------------------

    /// <summary>The saved snapshot for this machine. Loaded from disk, refreshed by a scan.</summary>
    public ObservableCollection<InstalledApp> Apps { get; } = new();

    private DateTime? _appsTaken;
    public DateTime? AppsTaken
    {
        get => _appsTaken;
        set { if (Set(ref _appsTaken, value)) Raise(nameof(AppsTakenText)); }
    }

    public string AppsTakenText => _appsTaken?.ToString("yyyy-MM-dd HH:mm") ?? "never";

    private int _appCount;
    /// <summary>Kept as its own field so the grid column does not depend on the collection being loaded.</summary>
    public int AppCount { get => _appCount; set => Set(ref _appCount, value); }

    private int? _appsBehind;
    /// <summary>Catalogue products below the vendor's version. Null: no software snapshot, or no
    /// vendor versions known yet.</summary>
    public int? AppsBehind { get => _appsBehind; private set { if (Set(ref _appsBehind, value)) Raise(nameof(NeedsAppUpdates)); } }
    private string _appsBehindText = "";
    public string AppsBehindText { get => _appsBehindText; private set => Set(ref _appsBehindText, value); }
    public bool NeedsAppUpdates => _appsBehind is > 0;

    /// <summary>Recomputed when the snapshot or the vendor versions change.</summary>
    public void SetOutdated(IReadOnlyList<VendorCatalog.Behind>? behind)
    {
        AppsBehind = behind?.Count;
        AppsBehindText = behind is null ? "" : string.Join(", ", behind.Select(b => $"{b.Product} {b.Installed} → {b.Latest}"));
    }

    public void SetApps(IEnumerable<InstalledApp> apps, DateTime? taken)
    {
        Apps.Clear();
        foreach (var a in apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)) Apps.Add(a);
        AppCount = Apps.Count;
        AppsTaken = taken;
    }

    private string _error = "";
    public string Error { get => _error; set { if (Set(ref _error, value)) Raise(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(_error);

    /// <summary>Per-target activity, newest first. Feeds the detail pane.</summary>
    public ObservableCollection<string> Recent { get; } = new();

    public void AddRecent(string line)
    {
        Recent.Insert(0, $"{DateTime.Now:HH:mm:ss}  {line}");
        while (Recent.Count > 40) Recent.RemoveAt(Recent.Count - 1);
    }

    /// <summary>Clears everything inventory filled in, without touching user-owned fields.</summary>
    public void ClearInventory()
    {
        Ip = Os = Build = Model = Serial = ConsoleUser = Cpu = "";
        LastBoot = null; RamGb = null; DiskFreeGb = null; DiskSizeGb = null;
        PendingReboot = null; LastUpdate = ""; UpdatesAvailable = null;
    }
}
