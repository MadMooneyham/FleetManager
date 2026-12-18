using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// The things that open a window rather than run a command: Remote Desktop, a PowerShell
/// session, the MMC snap-ins, Explorer. None of these need WinRM, which is exactly why they
/// are worth having when WinRM is what is broken.
/// </summary>
[SupportedOSPlatform("windows")]
public static class LaunchService
{
    public static void RemoteDesktop(FleetTarget t) => Start("mstsc.exe", $"/v:{t.Name}");

    /// <summary>
    /// A PSCredential cannot be handed to a new process, so when an alternate credential is
    /// set the new console re-prompts with the username filled in. The alternative - putting
    /// the password somewhere the child process can read it - is worse than one extra prompt.
    /// </summary>
    public static void PowerShellSession(FleetTarget t, CredentialStore creds)
    {
        string cmd;
        if (creds.HasCredential)
        {
            var u = creds.DisplayName.Replace("'", "''");
            cmd = $"$c = Get-Credential -UserName '{u}' -Message 'Password for {u}'; " +
                  $"Enter-PSSession -ComputerName {t.Name} -Credential $c";
        }
        else
        {
            cmd = $"Enter-PSSession -ComputerName {t.Name}";
        }
        Start("powershell.exe", $"-NoExit -NoProfile -Command \"{cmd.Replace("\"", "\\\"")}\"");
    }

    /// <summary>Opens the OpenSSH client that ships with Windows in its own console. It prompts for
    /// the password or uses the operator's key; nothing is stored or passed on the command line.</summary>
    public static void Ssh(FleetTarget t) => Start("cmd.exe", $"/k ssh {t.Name.ToLowerInvariant()}");

    public static void ComputerManagement(FleetTarget t) => Start("mmc.exe", $"compmgmt.msc /computer={t.Name}");
    public static void Services(FleetTarget t)           => Start("mmc.exe", $"services.msc /computer={t.Name}");
    public static void EventViewer(FleetTarget t)        => Start("eventvwr.exe", $"\\\\{t.Name}");
    public static void AdminShare(FleetTarget t)         => Start("explorer.exe", $"\\\\{t.Name}\\c$");

    private static void Start(string exe, string args) =>
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });
}

/// <summary>Saved script library on disk, seeded once so the tab is not an empty box.</summary>
public static class ScriptLibrary
{
    public static void EnsureSeeded()
    {
        try
        {
            Paths.EnsureCreated();
            if (Directory.EnumerateFiles(Paths.ScriptDir, "*.ps1").Any()) return;
            foreach (var (name, body) in RemoteScripts.Samples)
                File.WriteAllText(Path.Combine(Paths.ScriptDir, Sanitize(name) + ".ps1"), body);
        }
        catch { }
    }

    public static List<string> List()
    {
        try
        {
            return Directory.EnumerateFiles(Paths.ScriptDir, "*.ps1")
                            .Select(Path.GetFileNameWithoutExtension)
                            .Where(n => !string.IsNullOrEmpty(n))
                            .Cast<string>()
                            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                            .ToList();
        }
        catch { return new List<string>(); }
    }

    public static string Read(string name)
    {
        try { return File.ReadAllText(Path.Combine(Paths.ScriptDir, Sanitize(name) + ".ps1")); }
        catch { return ""; }
    }

    public static void Write(string name, string body) =>
        File.WriteAllText(Path.Combine(Paths.ScriptDir, Sanitize(name) + ".ps1"), body);

    public static void Delete(string name)
    {
        var p = Path.Combine(Paths.ScriptDir, Sanitize(name) + ".ps1");
        if (File.Exists(p)) File.Delete(p);
    }

    public static bool Exists(string name) =>
        File.Exists(Path.Combine(Paths.ScriptDir, Sanitize(name) + ".ps1"));

    public static string Sanitize(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Trim();
    }
}
