namespace FleetConsole.Models;

/// <summary>
/// One thing that starts by itself at sign-in or boot on a machine: a Run-key entry, a file in a Startup
/// folder, or a scheduled task set to run at logon or startup. Kind and Location are exactly what the
/// machine reported and are handed back to RemoteScripts.StartupAct, which validates them again there.
/// </summary>
public sealed class StartupItem : ObservableObject
{
    public string Kind { get; init; } = "";
    public string Location { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>"All users", an account name, or for a task the account it runs as.</summary>
    public string Scope { get; init; } = "";
    public string Command { get; init; } = "";
    public string Publisher { get; init; } = "";
    public bool Enabled { get; init; }
    public string Sid { get; init; } = "";
    /// <summary>For a task, when it runs ("at logon").</summary>
    public string Detail { get; init; } = "";

    /// <summary>Where it lives, in words.</summary>
    public string WhereText => Kind switch
    {
        "Run" => Sid.Length > 0 ? $"Run key ({Scope})" : "Run key (all users)",
        "Run32" => "Run key, 32-bit (all users)",
        "Folder" => Sid.Length > 0 ? $"Startup folder ({Scope})" : "Startup folder (all users)",
        "Task" => $"Scheduled task, {Detail}" + (Scope.Length > 0 && Scope != "Machine" ? $" ({Scope})" : ""),
        _ => Kind
    };

    public string StatusText => Enabled ? "Enabled" : "Disabled";

    /// <summary>Removal is offered for registry entries and files only: a scheduled task is disabled, never deleted here.</summary>
    public bool CanRemove => Kind != "Task";

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    /// <summary>Reads the rows RemoteScripts.StartupList returns (nine tab-separated fields). A short
    /// or malformed row is skipped rather than half-read.</summary>
    public static List<StartupItem> ParseAll(string text)
    {
        var list = new List<StartupItem>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split('\t');
            if (p.Length < 9 || p[0].Length == 0 || p[2].Length == 0) continue;
            list.Add(new StartupItem
            {
                Kind = p[0], Location = p[1], Name = p[2], Scope = p[3], Command = p[4], Publisher = p[5],
                Enabled = !p[6].Equals("False", StringComparison.OrdinalIgnoreCase), Sid = p[7], Detail = p[8]
            });
        }
        return list.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                   .ThenBy(i => i.WhereText, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
