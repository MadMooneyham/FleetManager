namespace FleetConsole.Models;

/// <summary>What one scan collects. The Scan dialog's checkboxes map one-to-one onto these.</summary>
[Flags]
public enum ScanParts
{
    None             = 0,
    Quick            = 1,     // ping + management port
    Inventory        = 2,     // CIM + registry: OS, hardware, disk, pending reboot, last update
    Software         = 4,     // uninstall keys; saved as the snapshot when unfiltered
    Updates          = 8,     // Windows Update agent search (minutes)
    BitLocker        = 16,
    InstalledUpdates = 32,    // Get-HotFix: the slow COM history walk
    Sessions         = 64,    // quser, including RDP
    Warranty         = 128,   // Dell API; talks to Dell, not the machine

    /// <summary>What a full scan has always meant, and what the background full scan runs.</summary>
    Full = Quick | Inventory | Software | Updates | BitLocker,
}

public static class ScanPartsInfo
{
    /// <summary>Dialog order, which is also the order the steps run in on each machine.</summary>
    public static readonly (ScanParts Part, string Label, string Tip)[] All =
    {
        (ScanParts.Quick,            "Quick check",                 "Ping and the WinRM (or SSH) port. Seconds. The only part Linux machines get."),
        (ScanParts.Inventory,        "Inventory",                   "OS, build, hardware, disk, memory, last boot, pending reboot, last update. A few seconds per machine."),
        (ScanParts.Software,         "Installed software",          "Uninstall registry keys. Saved as the machine's snapshot unless filtered."),
        (ScanParts.Updates,          "Updates available",           "Windows Update agent search. Minutes, not seconds."),
        (ScanParts.BitLocker,        "BitLocker status",            "Protection state of every volume."),
        (ScanParts.InstalledUpdates, "Recently installed updates",  "Walks the COM update history: 5-30 s per machine, so not part of a full scan."),
        (ScanParts.Sessions,         "Who is signed in",            "quser: console and Remote Desktop sessions."),
        (ScanParts.Warranty,         "Dell warranty",               "Asks Dell's API about the service tags. Needs a key in Settings; nothing is sent to the machines."),
    };

    /// <summary>Parts that run on the machine over WinRM, and so need it reachable.</summary>
    public const ScanParts Remote = ScanParts.Inventory | ScanParts.Software | ScanParts.Updates |
                                    ScanParts.BitLocker | ScanParts.InstalledUpdates | ScanParts.Sessions;

    public static string Describe(ScanParts p)
    {
        if (p == ScanParts.Full) return "Full scan";
        if ((p & ~ScanParts.Warranty) == ScanParts.Full) return "Full scan + warranty";
        var names = All.Where(a => p.HasFlag(a.Part)).Select(a => a.Label).ToList();
        return names.Count == 0 ? "Nothing" : string.Join(", ", names);
    }
}
