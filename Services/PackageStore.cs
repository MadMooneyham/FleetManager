using System.IO;
using System.Text.Json;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// A folder of package folders. Each package is a subfolder holding a package.json manifest
/// plus whatever payload files it copies. Deliberately just folders and JSON, not a real
/// package repository with a database or versioned uploads — with a handful of targets and
/// packages, hand-editable files an operator can open in Explorer are the more robust choice,
/// not the less capable one.
/// </summary>
public static class PackageStore
{
    private static string _root = DefaultRoot;
    public static string DefaultRoot => Path.Combine(Paths.AppDir, "Packages");

    /// <summary>Settable so the operator can point this at a share or another drive; see
    /// AppSettings.PackagesDir. Falls back to the default location if left blank or invalid.</summary>
    public static string Root
    {
        get => _root;
        set => _root = string.IsNullOrWhiteSpace(value) ? DefaultRoot : value;
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions JsonWriteOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Keeps a Copy step from carrying "skipWarning": false and other options that only mean
        // something to a different step type.
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    };

    public static void EnsureCreated()
    {
        try { Directory.CreateDirectory(Root); } catch { /* a bad custom path must never stop the app starting */ }
    }

    /// <summary>Every subfolder with a package.json, valid or not, sorted by display name.</summary>
    public static List<Package> List()
    {
        if (!Directory.Exists(Root)) return new();

        var result = new List<Package>();
        foreach (var dir in Directory.GetDirectories(Root))
        {
            var name = Path.GetFileName(dir);
            var manifestPath = Path.Combine(dir, "package.json");
            if (!File.Exists(manifestPath)) continue;

            try
            {
                var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(manifestPath), JsonOpts);
                var error = Validate(manifest);
                result.Add(new Package { FolderPath = dir, FolderName = name, Manifest = error is null ? manifest : null, LoadError = error });
            }
            catch (Exception ex)
            {
                result.Add(new Package { FolderPath = dir, FolderName = name, LoadError = $"Could not read package.json: {ex.Message}" });
            }
        }
        return result.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Shared by the loader and the editor, so a package the editor saves is
    /// guaranteed to be one the loader will accept.</summary>
    public static string? Validate(PackageManifest? m)
    {
        if (m is null) return "package.json is empty.";
        if (string.IsNullOrWhiteSpace(m.Name)) return "Name is required.";
        if (m.Steps.Count == 0) return "No steps defined.";
        for (int i = 0; i < m.Steps.Count; i++)
        {
            var s = m.Steps[i];
            var n = i + 1;
            if (!PackageStepType.All.Contains(s.Type, StringComparer.OrdinalIgnoreCase))
                return $"Step {n}: unknown step type '{s.Type}'. Expected one of: {string.Join(", ", PackageStepType.Selectable)}.";

            bool copies = s.Type.Equals(PackageStepType.Copy, StringComparison.OrdinalIgnoreCase) ||
                          s.Type.Equals(PackageStepType.CopyAndRun, StringComparison.OrdinalIgnoreCase);
            if (copies && s.Files.Count == 0)
                return $"Step {n}: a Copy step needs at least one file.";
            if (s.Type.Equals(PackageStepType.Cleanup, StringComparison.OrdinalIgnoreCase) &&
                !m.Steps.Take(i).Any(p => p.Type is PackageStepType.Copy or PackageStepType.CopyAndRun))
                return $"Step {n}: a Cleanup step removes what earlier Copy steps copied, and there is no Copy step before it.";
            if (copies && s.Files.Any(f => f.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || f is "." or ".."))
                return $"Step {n}: files and folders are listed by plain name (from the package folder); '{s.Files.First(f => f.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || f is "." or "..")}' is a path.";
            if (s.Type.Equals(PackageStepType.RunCommand, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(s.Command))
                return $"Step {n}: a RunCommand step needs a command.";
            if (s.Type.Equals(PackageStepType.RebootAndWait, StringComparison.OrdinalIgnoreCase) && s.DelaySeconds is < 0)
                return $"Step {n}: the restart countdown cannot be negative.";
            if (s.Message is { Length: > 512 })
                return $"Step {n}: the restart message is {s.Message.Length} characters; Windows allows at most 512.";
        }
        if (m.Steps.Any(s => s.Type.Equals(PackageStepType.Verify, StringComparison.OrdinalIgnoreCase)) &&
            m.Detect is not { Command.Length: > 0 })
            return "A Verify step needs Detection: it re-runs the detect command to check the install took.";
        return null;
    }

    /// <summary>Letters, digits, spaces and a handful of safe punctuation only — this becomes a
    /// literal folder name, so anything a filesystem would reject gets rejected here first.</summary>
    public static bool IsValidFolderName(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        name.Trim() == name;

    public static void SaveManifest(string folderPath, PackageManifest manifest)
    {
        Directory.CreateDirectory(folderPath);
        var json = JsonSerializer.Serialize(manifest, JsonWriteOpts);
        File.WriteAllText(Path.Combine(folderPath, "package.json"), json);
    }

    /// <summary>Writes one example package on first run, the same way ScriptLibrary seeds sample
    /// scripts — a concrete template beats a blank folder and a schema doc nobody reads.</summary>
    public static void EnsureSeeded()
    {
        EnsureCreated();
        var dir = Path.Combine(Root, "Example - 7-Zip");
        if (Directory.Exists(dir)) return;
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "package.json"), ExampleManifest);
            File.WriteAllText(Path.Combine(dir, "README.txt"), ExampleReadme);
        }
        catch { }
    }

    private const string ExampleManifest = """
    {
      "name": "7-Zip",
      "version": "24.08",
      "description": "Template package - not a real installer. Replace the payload file and edit the steps below, or delete this folder.",
      "detect": {
        "command": "try { (Get-Item 'C:\\Program Files\\7-Zip\\7z.exe' -ErrorAction Stop).VersionInfo.ProductVersion } catch { '' }",
        "minVersion": "24.08"
      },
      "steps": [
        {
          "type": "Copy",
          "files": [ "7z2408-x64.msi" ]
        },
        {
          "type": "RunCommand",
          "command": "msiexec /i 7z2408-x64.msi /qn /norestart",
          "timeoutSeconds": 600,
          "successCodes": [ 0, 3010 ]
        },
        {
          "type": "Verify"
        },
        {
          "type": "Cleanup"
        }
      ]
    }
    """;

    private const string ExampleReadme = """
    This is a template, not a real installer - there is no 7z2408-x64.msi here. Either drop
    the real installer next to package.json and adjust the version, or delete this folder.

    A package is a folder containing package.json plus whatever files its steps copy.
    Every step is tracked on its own in the Jobs tab: when it started, how long it took, what
    it printed and (for commands) what exit code it returned.

    Step types (the package editor writes these for you; this is just what they mean):
      Copy           Copies "files" into the working folder on the target (C:\Temp\FleetConsole
                     by default; see the Push destination). Each entry is a file or a whole
                     folder, by name, relative to this folder; a folder is copied with
                     everything inside it, keeping its structure. Sizes are verified.
      RunCommand     Runs "command" on the target with that working folder as its directory.
                     Installers need their own quiet flags (msiexec ... /qn /norestart,
                     setup.exe /S, etc.). The step succeeds only if the exit code is one of
                     "successCodes" (default 0 and 3010, "success - restart required").
      RebootAndWait  Restarts the target, waits for it to go down, then waits up to
                     "timeoutSeconds" for it to come back. Optional: "delaySeconds" (countdown,
                     default 60), "message" (what logged-on users see), "skipWarning" (restart
                     immediately, no countdown, no message).
      Cleanup        Removes what the Copy steps before it copied (files, and folders with their
                     contents) from the working folder. Put it last. It also runs after a
                     failed install, so a half-finished one does not leave its payload behind,
                     but not when the machine could not be reached. It removes only what was
                     copied, never the working folder itself.
      Verify         Re-runs "detect" and fails the whole deploy if the target is still below
                     "minVersion" - catches an installer that reported success but did not
                     actually take.

    After a deployment, each machine that was actually touched is rescanned automatically
    (inventory and installed software), so the list shows what really happened.

    "detect" is optional (except that Verify needs it). With it, a target already at or above
    "minVersion" is skipped entirely (deploy) or reported as already current (check
    applicability). Without it, the package always runs.

    Older packages that use a single "CopyAndRun" step still load: it is split into a Copy and a
    RunCommand automatically.
    """;
}
