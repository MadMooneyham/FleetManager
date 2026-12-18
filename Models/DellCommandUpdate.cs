namespace FleetConsole.Models;

/// <summary>
/// What to ask Dell Command | Update (dcu-cli.exe) for, and how to read its answers. Pure, so the
/// harness can check it; the remote side is RemoteScripts.DellCommandUpdate.
///
/// Options are Dell's own (Command | Update CLI reference): /scan and /applyUpdates with
/// -updateType, -updateSeverity, -forceupdate, -autoSuspendBitLocker, -reboot. BitLocker auto-suspend
/// is always on: with it off, Dell skips BIOS updates on a BitLocker machine, and with it on Dell
/// suspends protection for the BIOS install. -reboot is always disable: restarts go through this app's
/// own suspend-verify-restart (BitLocker rule in CLAUDE.md), not through DCU's.
/// </summary>
public sealed record DcuRequest(
    IReadOnlyList<string> Types,        // bios, firmware, driver, application, others
    IReadOnlyList<string> Severities,   // security, critical, recommended, optional
    bool Install,                       // false: scan only
    bool Force,                         // -forceupdate=enable: do not pause for conference calls
    bool RestartAfter);                 // restart machines that need it, then wait and rescan

public static class DellCommandUpdate
{
    public static readonly string[] AllTypes = { "bios", "firmware", "driver", "application", "others" };
    public static readonly string[] AllSeverities = { "security", "critical", "recommended", "optional" };

    /// <summary>Options for /scan. Only values from the fixed lists above ever reach the command line.</summary>
    public static string[] ScanOptions(DcuRequest r) => Filters(r).Prepend("-silent").ToArray();

    public static string[] ApplyOptions(DcuRequest r) => Filters(r)
        .Prepend("-silent")
        .Append("-autoSuspendBitLocker=enable")
        .Append("-reboot=disable")
        .Append(r.Force ? "-forceupdate=enable" : "-forceupdate=disable")
        .ToArray();

    private static IEnumerable<string> Filters(DcuRequest r)
    {
        var types = r.Types.Where(t => AllTypes.Contains(t)).ToList();
        var sev = r.Severities.Where(s => AllSeverities.Contains(s)).ToList();
        // All of a list is the same as no filter; leaving it off keeps the command line Dell's default.
        if (types.Count > 0 && types.Count < AllTypes.Length) yield return "-updateType=" + string.Join(',', types);
        if (sev.Count > 0 && sev.Count < AllSeverities.Length) yield return "-updateSeverity=" + string.Join(',', sev);
    }

    /// <summary>
    /// Exit codes as published in Dell's CLI error-code table. Taken from a third-party module that
    /// reproduces it (Dell's own page was unreachable when this was written), so the raw number is
    /// always shown next to the meaning.
    /// </summary>
    public static string Meaning(int code) => code switch
    {
        0 => "success",
        1 => "a restart is required to finish",
        2 => "unknown application error",
        3 => "this machine is not a Dell",
        4 => "not run with administrative rights",
        5 => "a restart is pending from an earlier operation; restart first",
        6 => "Dell Command | Update is already running (UI or CLI)",
        7 => "this model is not supported by Dell's catalog",
        8 => "no update filters selected",
        >= 100 and <= 113 => "the command line was rejected",
        500 => "no updates found",
        501 => "error while determining the available updates",
        502 => "scan cancelled",
        503 => "a download failed during the scan",
        1000 => "error retrieving the result of the install",
        1001 => "install cancelled",
        1002 => "a download failed during the install",
        3000 => "the Dell Client Management Service is not running",
        3001 => "the Dell Client Management Service is not installed",
        3002 => "the Dell Client Management Service is disabled",
        3003 => "the Dell Client Management Service is busy",
        3004 => "Dell Command | Update is updating itself",
        3005 => "the Dell Client Management Service is installing pending updates",
        _ => "not in Dell's published table"
    };

    public enum ScanVerdict { UpdatesAvailable, UpToDate, Failed }
    public static ScanVerdict ReadScan(int? code) => code switch
    {
        0 => ScanVerdict.UpdatesAvailable,
        500 => ScanVerdict.UpToDate,
        _ => ScanVerdict.Failed
    };

    public enum ApplyVerdict { Installed, InstalledRestartNeeded, RestartFirst, Failed }
    public static ApplyVerdict ReadApply(int? code) => code switch
    {
        0 => ApplyVerdict.Installed,
        1 => ApplyVerdict.InstalledRestartNeeded,
        5 => ApplyVerdict.RestartFirst,
        // 500 from /applyUpdates: nothing applicable after all (the filters, or it changed since the scan).
        500 => ApplyVerdict.Installed,
        _ => ApplyVerdict.Failed
    };

    /// <summary>
    /// Dell documents that a BIOS update installed with BitLocker auto-suspend finishes with an
    /// automatic restart, and others report it restarting with -reboot=disable. A connection lost in
    /// the middle of the install is therefore an expected ending, not a failure, and is reported as such.
    /// </summary>
    public static bool LostConnection(string result) => result == "Not reached";
}
