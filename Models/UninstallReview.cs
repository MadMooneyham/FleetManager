using System.Text.RegularExpressions;

namespace FleetConsole.Models;

/// <summary>
/// One product in the uninstall review: the command the target proposed (after its own MSI
/// fixes) and the command the operator approved, which is what actually runs.
/// </summary>
public sealed class UninstallReviewRow : ObservableObject
{
    public UninstallReviewRow(string name, string keyPath, string proposed, string notes)
    {
        Name = name;
        KeyPath = keyPath;
        Proposed = proposed;
        Notes = notes;
        _command = proposed;
    }

    public string Name { get; }
    public string KeyPath { get; }
    /// <summary>What the target said it would run. Kept so an edit can be recorded against it.</summary>
    public string Proposed { get; }
    /// <summary>What the target changed in the recorded command, and why. Blank if nothing.</summary>
    public string Notes { get; }
    public bool HasNotes => Notes.Length > 0;

    private string _command;
    public string Command
    {
        get => _command;
        set
        {
            if (!Set(ref _command, value)) return;
            Raise(nameof(IsEdited)); Raise(nameof(Warning)); Raise(nameof(HasWarning));
        }
    }

    public bool IsEdited => !string.Equals(_command.Trim(), Proposed.Trim(), StringComparison.Ordinal);
    public string Warning => UninstallReview.Warning(_command);
    public bool HasWarning => Warning.Length > 0;
}

public static partial class UninstallReview
{
    [GeneratedRegex(@"\bmsiexec(\.exe)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Msiexec();

    [GeneratedRegex(@"(?i)(?:^|\s)/(?:qn|quiet|q|qb|qr|passive)\b|(?:^|\s)/q[nbr][+-]?(?:\s|$)")]
    private static partial Regex MsiQuiet();

    [GeneratedRegex(@"(?i)(?:^|\s)/(?:i|package)\s*[{""]?")]
    private static partial Regex MsiInstallSwitch();

    /// <summary>
    /// Warns, never blocks: the operator may know something about this installer that a rule
    /// does not. Only the mistakes that reliably go wrong unattended are called out.
    /// </summary>
    public static string Warning(string? command)
    {
        var c = (command ?? "").Trim();
        if (c.Length == 0) return "Blank: this product will be skipped.";
        if (!Msiexec().IsMatch(c)) return "";
        if (MsiInstallSwitch().IsMatch(c))
            return "Uses /I (install/modify). On an installed product that opens the maintenance UI instead of removing it; /X removes.";
        if (!MsiQuiet().IsMatch(c))
            return "No silent switch (/qn). msiexec will wait for a click nobody can make, until the uninstall timeout.";
        return "";
    }
}
