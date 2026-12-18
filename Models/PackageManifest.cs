namespace FleetConsole.Models;

/// <summary>
/// One package.json. Property names match the JSON verbatim (case-insensitive) so the file is
/// readable and hand-editable without a schema tool.
/// </summary>
public sealed class PackageManifest
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    public DetectSpec? Detect { get; set; }
    public List<PackageStep> Steps { get; set; } = new();

    /// <summary>
    /// The steps as they will actually run. A legacy CopyAndRun step is split into a Copy and a
    /// RunCommand, because copying and running are tracked — and can fail — separately.
    /// Everything that reads steps for execution or display goes through this.
    /// </summary>
    public List<PackageStep> ExpandedSteps()
    {
        var result = new List<PackageStep>();
        foreach (var s in Steps)
        {
            if (!s.Type.Equals(PackageStepType.CopyAndRun, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(s);
                continue;
            }
            result.Add(new PackageStep { Type = PackageStepType.Copy, Files = new List<string>(s.Files) });
            if (!string.IsNullOrWhiteSpace(s.Command))
                result.Add(new PackageStep
                {
                    Type = PackageStepType.RunCommand,
                    Command = s.Command,
                    TimeoutSeconds = s.TimeoutSeconds,
                    SuccessCodes = s.SuccessCodes
                });
        }
        return result;
    }
}

/// <summary>
/// How to tell whether a target already has this package at or above the version it installs.
/// Command runs on the target and its output (trimmed) is read as the installed version; blank
/// output means "not installed". Without a Detect block, the package always runs.
/// </summary>
public sealed class DetectSpec
{
    public string Command { get; set; } = "";
    public string MinVersion { get; set; } = "";
}

/// <summary>One step in a package's install sequence — see PackageStepType for what each does.</summary>
public sealed class PackageStep
{
    public string Type { get; set; } = "";
    /// <summary>Copy only: files and/or folders, by name, relative to the package folder. A folder
    /// is copied whole, with its structure.</summary>
    public List<string> Files { get; set; } = new();
    public string? Command { get; set; }

    /// <summary>How long a RunCommand may run, or how long a RebootAndWait waits for the
    /// machine to come back.</summary>
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>RunCommand only: exit codes that count as success. Null means 0 and 3010.</summary>
    public List<int>? SuccessCodes { get; set; }

    // ---- RebootAndWait options --------------------------------------------------------------
    /// <summary>What logged-on users see in the countdown dialog. Blank uses the default text.</summary>
    public string? Message { get; set; }
    /// <summary>Restart immediately with no countdown dialog and no message.</summary>
    public bool SkipWarning { get; set; }
    /// <summary>Countdown length in seconds before the restart. Null means 60.</summary>
    public int? DelaySeconds { get; set; }
}

public static class PackageStepType
{
    /// <summary>Copies Files (relative to the package folder) to the destination on the target.</summary>
    public const string Copy = "Copy";
    /// <summary>Runs Command in the destination folder. Tracked separately from any copy.</summary>
    public const string RunCommand = "RunCommand";
    /// <summary>Restarts the target, waits for it to go down, then waits (up to TimeoutSeconds)
    /// for it to come back.</summary>
    public const string RebootAndWait = "RebootAndWait";
    /// <summary>Re-runs Detect and fails the deploy if the target still does not meet MinVersion —
    /// catches an installer that reported success but did not actually take.</summary>
    public const string Verify = "Verify";
    /// <summary>Removes, from the working folder on the target, everything the Copy steps before
    /// it put there (files, and folders with their contents). Meant for the end of a package. It
    /// also runs after a failed install, so a half-finished one does not leave its payload behind.</summary>
    public const string Cleanup = "Cleanup";
    /// <summary>Legacy: a copy and a run in one step. Still loads; split into Copy + RunCommand.</summary>
    public const string CopyAndRun = "CopyAndRun";

    /// <summary>Every type the loader accepts.</summary>
    public static readonly string[] All = { Copy, RunCommand, RebootAndWait, Verify, Cleanup, CopyAndRun };

    /// <summary>The types the editor offers for new steps (no legacy).</summary>
    public static readonly string[] Selectable = { Copy, RunCommand, RebootAndWait, Verify, Cleanup };
}

/// <summary>
/// One package folder under PackageStore.Root. Manifest is null and LoadError set when
/// package.json is missing or malformed, so a bad file shows up as a disabled row with an
/// explanation instead of silently disappearing or crashing the picker.
/// </summary>
public sealed class Package
{
    public required string FolderPath { get; init; }
    public required string FolderName { get; init; }
    public PackageManifest? Manifest { get; init; }
    public string? LoadError { get; init; }

    public bool IsValid => Manifest is not null && LoadError is null;
    public string DisplayName => Manifest is { Name.Length: > 0 } ? Manifest.Name : FolderName;
}
