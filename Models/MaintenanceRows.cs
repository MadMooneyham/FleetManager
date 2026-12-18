namespace FleetConsole.Models;

/// <summary>One reclaimable location found by a disk usage scan, or a synthetic entry (the
/// DISM component cleanup) that has no size to report in advance.</summary>
public sealed class DiskUsageRow : ObservableObject
{
    public string Label { get; init; } = "";

    /// <summary>Matches a case in the DiskClean script's switch — see RemoteScripts.cs.</summary>
    public string Kind { get; init; } = "";
    public string Path { get; init; } = "";
    public long? SizeBytes { get; init; }

    public double? SizeGb => SizeBytes is { } b ? Math.Round(b / 1024d / 1024d / 1024d, 2) : null;
    public string SizeText => SizeGb is { } g ? $"{g:0.##} GB" : "n/a";

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

/// <summary>One queued file operation from PendingFileRenameOperations — a move, rename or
/// delete Windows could not do immediately (the file was in use) and will finish during the
/// next boot instead. This is the concrete answer to "how long/risky will the next reboot be",
/// as opposed to the plain pending-reboot yes/no flag.</summary>
public sealed class PendingFileOpRow
{
    public string Action { get; init; } = "";
    public string Source { get; init; } = "";
    public string Dest { get; init; } = "";
    public long? SizeBytes { get; init; }
    public string SizeText => SizeBytes is { } b ? $"{Math.Round(b / 1024d / 1024d, 2):0.##} MB" : "";
}

/// <summary>One local user profile, as read from Win32_UserProfile.</summary>
public sealed class UserProfileRow : ObservableObject
{
    public string Name { get; init; } = "";
    public string Sid { get; init; } = "";
    public string LocalPath { get; init; } = "";
    public long SizeBytes { get; init; }
    public double SizeGb => Math.Round(SizeBytes / 1024d / 1024d / 1024d, 2);
    public string LastUseText { get; init; } = "";

    /// <summary>Currently logged on. Removal is refused, client- and server-side, while true.</summary>
    public bool Loaded { get; init; }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}
