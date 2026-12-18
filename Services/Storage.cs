using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using FleetConsole.Models;

namespace FleetConsole.Services;

public static class Paths
{
    /// <summary>FLEETCONSOLE_DATA overrides the location. Setting the APPDATA environment variable
    /// does not: GetFolderPath asks Windows, not the environment, so tests and portable copies
    /// need this to avoid touching the real profile.</summary>
    public static readonly string AppDir =
        Environment.GetEnvironmentVariable("FLEETCONSOLE_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FleetConsole");

    public static string ScriptDir => Path.Combine(AppDir, "Scripts");
    public static string TargetsFile => Path.Combine(AppDir, "targets.csv");
    public static string LegacyCsv => Path.Combine(AppDir, "computers.csv");   // from the script version
    public static string LegacyTxt => Path.Combine(AppDir, "computers.txt");
    public static string SettingsFile => Path.Combine(AppDir, "settings.json");
    public static string LogFile => Path.Combine(AppDir, "fleet.log");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(AppDir);
        Directory.CreateDirectory(ScriptDir);
    }
}

/// <summary>
/// Every timeout, retry and polling interval in the app. Services read Timing.Current at the
/// moment they need a value, so a change in the settings dialog applies to the next operation
/// without a restart. Fields lists each one exactly once with its range; the settings dialog is
/// generated from it, so a timing added here without a Fields entry has no UI and will be noticed.
/// </summary>
public sealed class TimingSettings
{
    // ---- liveness ----
    public int PingTimeoutMs { get; set; } = 1500;
    public int PortTimeoutMs { get; set; } = 2000;
    public int DnsTimeoutSeconds { get; set; } = 4;

    // ---- heartbeat ----
    /// <summary>How long before an offline (or pinging-but-no-WinRM) machine is probed again. Online
    /// machines still wait for the General tab's "due after"; this is the faster retry for the
    /// ones we are waiting on.</summary>
    public int HeartbeatOfflineSeconds { get; set; } = 30;
    /// <summary>After a machine is seen coming online, how long to let its services finish
    /// starting before the full scan runs. WinRM answers before everything behind it is ready.</summary>
    public int ComeOnlineSettleSeconds { get; set; } = 20;
    /// <summary>A machine that flaps (up, down, up) is not re-scanned more often than this.</summary>
    public int ComeOnlineCooldownMinutes { get; set; } = 15;

    // ---- inventory ----
    public int InventoryTimeoutSeconds { get; set; } = 30;
    public int RescanAttempts { get; set; } = 3;
    public int RescanRetrySeconds { get; set; } = 15;

    // ---- remote commands ----
    public int ConnectTimeoutSeconds { get; set; } = 20;
    /// <summary>Asset-window scans (disk, profiles, pending file operations), uninstall previews
    /// and messages. These used to have no limit at all, so an unresponsive machine left the
    /// button waiting forever.</summary>
    public int RemoteActionTimeoutMinutes { get; set; } = 10;
    public int UninstallTimeoutMinutes { get; set; } = 10;

    // ---- restart tracking ----
    /// <summary>On top of the countdown: how long a machine may take to actually go down before
    /// the restart is reported as not having happened.</summary>
    public int ShutdownGraceSeconds { get; set; } = 240;
    public int DownPollSeconds { get; set; } = 2;
    public int ReturnPollSeconds { get; set; } = 8;

    // ---- packages ----
    public int DetectAttempts { get; set; } = 3;
    public int DetectRetrySeconds { get; set; } = 15;

    // ---- network discovery ----
    public int DiscoveryPingMs { get; set; } = 900;
    public int DiscoveryPortMs { get; set; } = 700;
    public int DiscoveryDnsMs { get; set; } = 2000;
    public int DiscoveryParallel { get; set; } = 48;

    // ---- Dell warranty API ----
    public int DellApiTimeoutSeconds { get; set; } = 60;

    // ---- Dell Command | Update ----
    public int DcuScanTimeoutMinutes { get; set; } = 20;
    /// <summary>BIOS and driver packages download and install inside this; a large batch is slow.</summary>
    public int DcuApplyTimeoutMinutes { get; set; } = 120;

    // ---- vendor version feeds ----
    public int VendorFeedTimeoutSeconds { get; set; } = 30;
    /// <summary>Cached vendor versions older than this are fetched again at startup.</summary>
    public int VendorRecheckHours { get; set; } = 12;

    public sealed record Field(string Group, string Label, string Unit, int Default, int Min, int Max,
                               Func<TimingSettings, int> Get, Action<TimingSettings, int> Set, string? Tip = null);

    private static Field F(string g, string l, string u, int min, int max,
                           System.Linq.Expressions.Expression<Func<TimingSettings, int>> prop, string? tip = null)
    {
        var pi = (System.Reflection.PropertyInfo)((System.Linq.Expressions.MemberExpression)prop.Body).Member;
        var get = prop.Compile();
        return new Field(g, l, u, get(new TimingSettings()), min, max, get, (s, v) => pi.SetValue(s, v), tip);
    }

    public static readonly Field[] Fields =
    {
        F("Online check", "Ping timeout", "ms", 100, 30000, s => s.PingTimeoutMs),
        F("Online check", "WinRM / SSH port probe timeout", "ms", 100, 30000, s => s.PortTimeoutMs),
        F("Online check", "Name lookup timeout", "s", 1, 60, s => s.DnsTimeoutSeconds),

        F("Heartbeat", "Re-check an offline machine every", "s", 5, 3600, s => s.HeartbeatOfflineSeconds,
          "Machines that are Offline, or ping without WinRM, are probed this often. Online ones wait for the General tab's due-after time."),
        F("Heartbeat", "Settle time before the come-online scan", "s", 0, 600, s => s.ComeOnlineSettleSeconds,
          "A machine that has just come online is still starting services; scanning at once can fail on WMI."),
        F("Heartbeat", "Don't re-scan a machine that flaps within", "min", 0, 1440, s => s.ComeOnlineCooldownMinutes,
          "Measured from its last full scan. A machine never scanned is always scanned."),

        F("Inventory", "Per-machine timeout", "s", 5, 600, s => s.InventoryTimeoutSeconds),
        F("Inventory", "Rescan attempts after a restart or install", "", 1, 20, s => s.RescanAttempts,
          "Right after a restart WinRM can answer a little before WMI does."),
        F("Inventory", "Wait between rescan attempts", "s", 1, 600, s => s.RescanRetrySeconds),

        F("Remote commands", "Connect timeout", "s", 5, 300, s => s.ConnectTimeoutSeconds),
        F("Remote commands", "Single-action timeout", "min", 1, 240, s => s.RemoteActionTimeoutMinutes,
          "Asset-window scans, uninstall previews and messages."),
        F("Remote commands", "Uninstall timeout (per product)", "min", 1, 240, s => s.UninstallTimeoutMinutes,
          "The uninstaller is stopped after this. Most that hang are waiting on a prompt nobody can see."),

        F("Restart tracking", "Time to go down, after the countdown", "s", 30, 3600, s => s.ShutdownGraceSeconds,
          "Past this, the restart is reported as not having happened (aborted, or blocked by a program)."),
        F("Restart tracking", "Check for down every", "s", 1, 60, s => s.DownPollSeconds),
        F("Restart tracking", "Check for return every", "s", 2, 300, s => s.ReturnPollSeconds),

        F("Packages", "Detect attempts after install", "", 1, 20, s => s.DetectAttempts),
        F("Packages", "Wait between detect attempts", "s", 1, 600, s => s.DetectRetrySeconds),

        F("Network discovery", "Ping timeout", "ms", 100, 10000, s => s.DiscoveryPingMs),
        F("Network discovery", "Port probe timeout", "ms", 100, 10000, s => s.DiscoveryPortMs),
        F("Network discovery", "Name lookup timeout", "ms", 200, 30000, s => s.DiscoveryDnsMs),
        F("Network discovery", "Addresses probed at once", "", 1, 256, s => s.DiscoveryParallel),

        F("Dell warranty", "API request timeout", "s", 5, 600, s => s.DellApiTimeoutSeconds),

        F("Dell Command | Update", "Scan timeout", "min", 1, 240, s => s.DcuScanTimeoutMinutes),
        F("Dell Command | Update", "Install timeout", "min", 5, 600, s => s.DcuApplyTimeoutMinutes,
          "Past this the CLI is stopped; work already handed to Dell's service may still finish."),

        F("Vendor versions", "Feed request timeout", "s", 5, 300, s => s.VendorFeedTimeoutSeconds),
        F("Vendor versions", "Re-check at startup when older than", "h", 1, 168, s => s.VendorRecheckHours,
          "Check latest versions in the Applications tab always asks again."),
    };

    /// <summary>Brings a hand-edited or old settings file back inside the ranges. A 0 timeout
    /// would make every probe fail instantly; a 0 attempt count would skip the work entirely.</summary>
    public void Clamp()
    {
        foreach (var f in Fields) f.Set(this, Math.Clamp(f.Get(this), f.Min, f.Max));
    }
}

/// <summary>The live timing values. Set from settings at startup; the dialog edits the same object.</summary>
public static class Timing
{
    public static TimingSettings Current { get; set; } = new();
}

public sealed class AppSettings
{
    public int MaxParallel { get; set; } = 24;

    public TimingSettings Timing { get; set; } = new();

    /// <summary>Ask vendors' public release feeds for the current version of the catalogue products
    /// (VendorCatalog). Off means the Applications tab compares only within the fleet, as it used to.</summary>
    public bool VendorVersionLookup { get; set; } = true;

    /// <summary>The Dell Command | Update dialog's last choices.</summary>
    public List<string> DcuTypes { get; set; } = new() { "bios", "firmware", "driver", "application", "others" };
    public List<string> DcuSeverities { get; set; } = new() { "security", "critical", "recommended" };
    public bool DcuInstall { get; set; } = true;
    public bool DcuForce { get; set; } = true;
    public bool DcuRestart { get; set; }

    /// <summary>What the Scan dialog had ticked last time. The software name filter is deliberately not
    /// remembered (see ScanDialog); an old settings file's LastSoftwareFilter is simply ignored.</summary>
    public ScanParts LastScanParts { get; set; } = ScanParts.Full;

    // ---- messages to signed-in users ------------------------------------------------------------
    /// <summary>How long a message stays on screen if nobody dismisses it.</summary>
    public int MessageDisplaySeconds { get; set; } = 600;
    public List<string> MessageTemplates { get; set; } = new()
    {
        "Please restart your computer before you leave today. Updates are waiting to finish.",
        "Please save your work. This computer will restart for maintenance at 6:00 PM.",
        "IT maintenance in progress. Please save your work and sign out if you can."
    };

    /// <summary>Where files are copied to on each target, and the working directory every
    /// pushed/deployed command runs in.</summary>
    public const string DefaultPushDestination = @"C:\Temp\FleetConsole";
    public string PushDestination { get; set; } = DefaultPushDestination;
    public int PushTimeoutMinutes { get; set; } = 10;

    // ---- restart / shutdown dialog memory ---------------------------------------------------
    public int RestartDelaySeconds { get; set; } = 60;
    /// <summary>Blank means the built-in "scheduled by X, save your work" text.</summary>
    public string RestartMessage { get; set; } = "";
    public bool RestartSkipWarning { get; set; }
    /// <summary>Ask the people at the machine first and let them cancel (the dialog's last choice).</summary>
    public bool RestartAskFirst { get; set; }
    /// <summary>How long they have to answer. Kept apart from RestartDelaySeconds: a few minutes to
    /// answer a prompt and a short shutdown countdown are different numbers.</summary>
    public int RestartAskSeconds { get; set; } = 300;
    public bool RestartWaitAndRescan { get; set; } = true;
    public int RestartWaitMinutes { get; set; } = 15;

    /// <summary>Run a full scan (not just a quick check) on targets just added or imported.</summary>
    public bool InventoryOnAdd { get; set; } = true;
    public double WindowWidth { get; set; } = 1500;
    public double WindowHeight { get; set; } = 900;

    /// <summary>Visible grid columns, by catalogue key, in display order.</summary>
    public List<string> Columns { get; set; } = new();

    /// <summary>Keep the software snapshot on disk in step with each software scan.</summary>
    public bool SaveSoftwareSnapshots { get; set; } = true;

    // ---- heartbeat: reachability-only, cheap enough to run often -------------------------
    public bool AutoHeartbeat { get; set; }
    /// <summary>When a quick check finds a machine that was offline (or never scanned) now answering,
    /// run a full scan on it to collect its state.</summary>
    public bool ScanOnComeOnline { get; set; } = true;
    /// <summary>A target is due for a heartbeat once its last one is at least this old.</summary>
    public int HeartbeatAgeMinutes { get; set; } = 5;
    /// <summary>How often the timer looks for targets that are due. Deliberately decoupled
    /// from the age itself: a short age with a long tick still catches every target, just in
    /// coarser batches, and a tick shorter than the age would just waste cycles finding
    /// nothing new due.</summary>
    public int HeartbeatCheckSeconds { get; set; } = 60;

    // ---- full scan: heartbeat + inventory + software + updates + BitLocker ---------------
    public bool AutoFullScan { get; set; }
    /// <summary>A target is due for a full scan once its last one is at least this old.</summary>
    public int FullScanAgeHours { get; set; } = 24;
    public int FullScanCheckMinutes { get; set; } = 15;

    /// <summary>Where package folders live. Blank means PackageStore's own default
    /// (%APPDATA%\FleetConsole\Packages).</summary>
    public string PackagesDir { get; set; } = "";

    // ---- network discovery: remembered between runs -------------------------------------------
    public string DiscoverySubnets { get; set; } = "";
    public string DiscoveryPorts { get; set; } = "22,80,135,443,445,3389,5985";

    // ---- Dell warranty (TechDirect API key) ------------------------------------------------------
    public string DellClientId { get; set; } = "";
    /// <summary>DPAPI ciphertext (SecretProtector), never the secret itself.</summary>
    public string DellClientSecretDpapi { get; set; } = "";
    /// <summary>A full scan re-asks Dell about a machine whose answer is older than this, so an
    /// extension bought after the first lookup shows up without anyone remembering to ask.</summary>
    public int WarrantyRecheckDays { get; set; } = 90;
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(Paths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Paths.SettingsFile)) ?? new AppSettings();
                // The old default was persisted verbatim in every settings.json written so far,
                // so changing the constant alone would leave existing installs on C:\Windows\Temp.
                // Only that exact old default is migrated; anything the operator chose themselves
                // is left alone.
                if (s.PushDestination.TrimEnd('\\').Equals(@"C:\Windows\Temp\FleetConsole", StringComparison.OrdinalIgnoreCase))
                    s.PushDestination = AppSettings.DefaultPushDestination;
                // A settings file from before timings existed deserialises Timing as null. Missing
                // individual fields come out as their defaults, so only the whole object needs care.
                s.Timing ??= new TimingSettings();
                s.Timing.Clamp();
                s.MessageTemplates ??= new();
                s.DcuTypes ??= new() { "bios", "firmware", "driver", "application", "others" };
                s.DcuSeverities ??= new() { "security", "critical", "recommended" };
                return s;
            }
        }
        catch { /* a corrupt settings file must never stop the app starting */ }
        return new AppSettings();
    }

    public static void Save(AppSettings s)
    {
        try { File.WriteAllText(Paths.SettingsFile, JsonSerializer.Serialize(s, Opts)); }
        catch { }
    }
}

/// <summary>
/// Target list persistence. Deliberately a plain CSV: it is the file an operator is most
/// likely to want to edit by hand or generate from somewhere else.
/// </summary>
public static class TargetStore
{
    public static List<FleetTarget> Load()
    {
        var list = new List<FleetTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var file = File.Exists(Paths.TargetsFile) ? Paths.TargetsFile
                 : File.Exists(Paths.LegacyCsv)   ? Paths.LegacyCsv
                 : null;

        if (file is not null)
        {
            foreach (var row in ReadCsv(file))
            {
                if (!row.TryGetValue("Name", out var n) || string.IsNullOrWhiteSpace(n)) continue;
                var name = n.Trim().ToUpperInvariant();
                if (!seen.Add(name)) continue;
                list.Add(new FleetTarget(name)
                {
                    Group = Get(row, "Group"),
                    Note  = Get(row, "Note"),
                    Mac   = Get(row, "MAC"),
                    Kind  = Get(row, "Type").Equals("Linux", StringComparison.OrdinalIgnoreCase) ? TargetKind.Linux : TargetKind.Windows
                });
            }
            return list;
        }

        // Last resort: the original plain-text list, one name per line.
        if (File.Exists(Paths.LegacyTxt))
        {
            foreach (var line in File.ReadAllLines(Paths.LegacyTxt))
            {
                var name = line.Trim().ToUpperInvariant();
                if (name.Length == 0 || !seen.Add(name)) continue;
                list.Add(new FleetTarget(name));
            }
        }
        return list;

        static string Get(Dictionary<string, string> r, string k) => r.TryGetValue(k, out var v) ? v : "";
    }

    public static void Save(IEnumerable<FleetTarget> targets)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Name,Group,Note,MAC,Type");
            foreach (var t in targets)
                sb.AppendLine(string.Join(',', Q(t.Name), Q(t.Group), Q(t.Note), Q(t.Mac), Q(t.KindText)));
            File.WriteAllText(Paths.TargetsFile, sb.ToString(), Encoding.UTF8);
        }
        catch { }

        static string Q(string s)
        {
            s ??= "";
            return s.Contains(',') || s.Contains('"') || s.Contains('\n')
                ? "\"" + s.Replace("\"", "\"\"") + "\""
                : s;
        }
    }

    /// <summary>
    /// Minimal RFC4180-ish reader. Enough for a file this app wrote or a person typed, and
    /// it handles quoted fields containing commas, which a naive Split would mangle.
    /// </summary>
    public static List<Dictionary<string, string>> ReadCsv(string path)
    {
        var rows = new List<Dictionary<string, string>>();
        var lines = File.ReadAllLines(path);
        if (lines.Length == 0) return rows;

        var header = SplitCsvLine(lines[0]);
        for (int i = 1; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            var cells = SplitCsvLine(lines[i]);
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < header.Count; c++)
                d[header[c]] = c < cells.Count ? cells[c] : "";
            rows.Add(d);
        }
        return rows;
    }

    public static List<string> SplitCsvLine(string line)
    {
        var outp = new List<string>();
        var cur = new StringBuilder();
        bool inQ = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQ)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else inQ = false;
                }
                else cur.Append(ch);
            }
            else if (ch == '"') inQ = true;
            else if (ch == ',') { outp.Add(cur.ToString().Trim()); cur.Clear(); }
            else cur.Append(ch);
        }
        outp.Add(cur.ToString().Trim());
        return outp;
    }

    /// <summary>
    /// NetBIOS / DNS sanity check. Also filters the stray punctuation that arrives when
    /// somebody pastes a column out of a spreadsheet.
    /// </summary>
    public static bool IsPlausibleName(string s) =>
        !string.IsNullOrWhiteSpace(s)
        && s.Length <= 253
        && char.IsLetterOrDigit(s[0])
        && s.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_');
}

/// <summary>Append-only activity log. Mirrors to disk so a push is auditable after the fact.</summary>
public sealed class ActivityLog
{
    private readonly object _gate = new();
    public ObservableCollection<string> Lines { get; } = new();

    public event Action<string>? LineAdded;

    public void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}";
        Lines.Add(line);
        while (Lines.Count > 3000) Lines.RemoveAt(0);
        LineAdded?.Invoke(line);
        lock (_gate)
        {
            try { File.AppendAllText(Paths.LogFile, line + Environment.NewLine, Encoding.UTF8); }
            catch { }
        }
    }

    /// <summary>Records a verbatim block (a script body, say) for the audit trail only.</summary>
    public void WriteBlock(string header, string body)
    {
        lock (_gate)
        {
            try
            {
                File.AppendAllText(Paths.LogFile,
                    $"----- {header} -----{Environment.NewLine}{body}{Environment.NewLine}" +
                    new string('-', 24) + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }

    public static string Stamp(DateTime d) => d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
