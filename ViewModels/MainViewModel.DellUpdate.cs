using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;

namespace FleetConsole.ViewModels;

/// <summary>
/// Dell Command | Update on each selected machine: find it, scan, optionally install, optionally
/// restart through this app's own BitLocker-verified restart, then wait and rescan. One tracked job,
/// holding each machine's gate throughout, like any other action that changes a machine.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    public AsyncCommand DellUpdateCommand { get; private set; } = null!;

    private void BuildDellUpdateCommands() =>
        // Selection only: this installs BIOS and drivers, and never falls back to "all shown".
        DellUpdateCommand = new AsyncCommand(() => DellUpdateFlowAsync(Require()), concurrent: true);

    public Task DellUpdateFlowAsync(IReadOnlyList<FleetTarget> targets)
    {
        var windows = targets.Where(t => !t.IsLinux).ToList();
        if (windows.Count == 0) { if (targets.Count > 0) Info("Dell Command | Update needs Windows; the selection is all Linux machines."); return Task.CompletedTask; }
        int notDell = windows.Count(t => t.Model.Length > 0 && !DellWarrantyService.IsDell(t.Model));

        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        var dlg = new DellUpdateDialog(
            $"{windows.Count} machine(s): {NameList(windows, 8)}" + (notDell > 0 ? $". {notDell} are not Dells and will be skipped." : ""),
            Settings.DcuTypes, Settings.DcuSeverities, Settings.DcuInstall, Settings.DcuForce, Settings.DcuRestart) { Owner = owner };
        if (dlg.ShowDialog() != true) return Task.CompletedTask;
        var req = dlg.Request;

        if (req.Install)
        {
            var sb = new StringBuilder($"Install Dell updates on {windows.Count} machine(s)?\n\n");
            sb.AppendLine($"Types: {string.Join(", ", req.Types)}");
            sb.AppendLine($"Severities: {string.Join(", ", req.Severities)}");
            if (req.Types.Contains("bios"))
                sb.AppendLine("\nBIOS updates are included: Dell suspends BitLocker for them and the machine restarts by itself to finish. Anyone signed in should save their work.");
            sb.AppendLine(req.RestartAfter
                ? $"\nMachines that still need a restart afterwards get one: BitLocker suspended and checked first, {Settings.RestartDelaySeconds}s warning. Then each is waited on for up to {Settings.RestartWaitMinutes} min and rescanned."
                : "\nNo restart from this app: machines that need one are reported.");
            sb.AppendLine().AppendLine(NameList(windows));
            if (!Confirm(sb.ToString())) return Task.CompletedTask;
        }

        Settings.DcuTypes = req.Types.ToList();
        Settings.DcuSeverities = req.Severities.ToList();
        Settings.DcuInstall = req.Install;
        Settings.DcuForce = req.Force;
        Settings.DcuRestart = req.RestartAfter;
        SaveSettings();
        return DellUpdateJobAsync(windows, req);
    }

    private sealed record DcuResult(string Outcome, string Detail, int? ExitCode);

    private Task DellUpdateJobAsync(IReadOnlyList<FleetTarget> targets, DcuRequest req)
    {
        var who = $@"{Environment.UserDomainName}\{Environment.UserName}";
        var titles = new List<string> { "Find Dell Command | Update", "Scan for updates" };
        if (req.Install)
        {
            titles.Add("Install updates (BitLocker auto-suspend for BIOS; no restart from Dell's CLI)");
            if (req.RestartAfter)
            {
                titles.Add("Restart: suspend BitLocker, verify, restart");
                titles.Add("Wait for it to go down");
                titles.Add($"Wait for it to come back (up to {Settings.RestartWaitMinutes} min)");
                titles.Add("Rescan: inventory");
            }
        }
        int delay = Math.Max(1, Settings.RestartDelaySeconds), waitMinutes = Settings.RestartWaitMinutes;
        var message = Settings.RestartMessage.Length > 0 ? Settings.RestartMessage
            : $"Dell updates were installed on this computer by {who}. It restarts in {delay} seconds to finish. Please save your work.";
        var previousBoot = targets.ToDictionary(t => t, t => t.LastBoot);
        var desc = (req.Install ? "scan and install" : "scan only") + $": {string.Join(",", req.Types)} / {string.Join(",", req.Severities)}";
        Log.Write($"Dell Command | Update ({desc}) by {who} on: {string.Join(", ", targets.Select(t => t.Name))}");

        return RunJobAsync("Dell Command | Update", desc, targets,
            async (t, ctx, ct) =>
            {
                var rep = ctx.Rep;
                // Known not to be a Dell from its inventory: nothing is sent. Unknown model: let DCU say.
                if (t.Model.Length > 0 && !DellWarrantyService.IsDell(t.Model))
                {
                    rep.Plan(new[] { "Check the manufacturer" });
                    rep.Finish(0, StepState.Skipped, null, $"Not a Dell ({t.Model}).");
                    return new DcuResult("Skipped", $"Not a Dell ({t.Model}); nothing was sent.", null);
                }
                rep.Plan(titles);

                var found = await rep.TrackAsync(0, () => RunDcuAsync(t.Name, "Locate", Array.Empty<string>(), Timing.Current.RemoteActionTimeoutMinutes, ct)).ConfigureAwait(false);
                if (!found.IsOk)
                {
                    rep.SkipRemaining(found.Result == "Not installed" ? "Not run: Dell Command | Update is not installed." : "Not run: it could not be found.");
                    return new DcuResult(found.Result, found.Text, null);
                }

                var scan = await rep.TrackAsync(1,
                    () => RunDcuAsync(t.Name, "scan", DellCommandUpdate.ScanOptions(req), Timing.Current.DcuScanTimeoutMinutes, ct),
                    o => o.IsOk && DellCommandUpdate.ReadScan(o.ExitCode) != DellCommandUpdate.ScanVerdict.Failed).ConfigureAwait(false);
                var scanVerdict = scan.IsOk ? DellCommandUpdate.ReadScan(scan.ExitCode) : DellCommandUpdate.ScanVerdict.Failed;
                if (scanVerdict == DellCommandUpdate.ScanVerdict.Failed)
                {
                    rep.SkipRemaining("Not run: the scan did not complete.");
                    return new DcuResult(scan.Result == "OK" ? "Failed" : scan.Result, Explain("Scan", scan), scan.ExitCode);
                }
                if (scanVerdict == DellCommandUpdate.ScanVerdict.UpToDate)
                {
                    rep.SkipRemaining("Not needed: no updates for the chosen types and severities.");
                    return new DcuResult("OK", "Up to date for the chosen types and severities.", scan.ExitCode);
                }
                if (!req.Install) return new DcuResult("Updates available", "Updates are available (scan only):\n" + scan.Text, scan.ExitCode);

                var apply = await rep.TrackAsync(2,
                    () => RunDcuAsync(t.Name, "applyUpdates", DellCommandUpdate.ApplyOptions(req), Timing.Current.DcuApplyTimeoutMinutes, ct),
                    o => DellCommandUpdate.LostConnection(o.Result) ||
                         (o.IsOk && DellCommandUpdate.ReadApply(o.ExitCode) is DellCommandUpdate.ApplyVerdict.Installed or DellCommandUpdate.ApplyVerdict.InstalledRestartNeeded)
                    ).ConfigureAwait(false);

                bool lost = DellCommandUpdate.LostConnection(apply.Result);
                var verdict = lost ? DellCommandUpdate.ApplyVerdict.InstalledRestartNeeded
                            : apply.IsOk ? DellCommandUpdate.ReadApply(apply.ExitCode) : DellCommandUpdate.ApplyVerdict.Failed;
                string lostNote = "The connection dropped during the install. That is what a BIOS update looks like: Dell restarts the machine itself to finish it. ";

                if (verdict is DellCommandUpdate.ApplyVerdict.Failed or DellCommandUpdate.ApplyVerdict.RestartFirst)
                {
                    rep.SkipRemaining("Not run: the install did not complete.");
                    return new DcuResult(verdict == DellCommandUpdate.ApplyVerdict.RestartFirst ? "Restart first" : (apply.Result == "OK" ? "Failed" : apply.Result),
                                         Explain("Install", apply), apply.ExitCode);
                }
                bool needsRestart = verdict == DellCommandUpdate.ApplyVerdict.InstalledRestartNeeded;
                if (!req.RestartAfter)
                    return new DcuResult(needsRestart ? "Restart needed" : "OK",
                        lost ? lostNote + "Check it came back with a quick check, then scan again to see what is left."
                             : needsRestart ? "Installed; a restart is needed to finish." : "Installed.", apply.ExitCode);
                if (!needsRestart)
                {
                    rep.SkipRemaining("Not needed: nothing asked for a restart.");
                    return new DcuResult("OK", "Installed; no restart needed.", apply.ExitCode);
                }

                // Dell restarting it already: wait for that, rather than issue a second restart.
                if (lost) rep.Skip(3, "Not needed: the machine was already restarting (Dell finishing a BIOS update).");
                else
                {
                    var restart = await rep.TrackAsync(3, () => _ps.RunAsync(t.Name, RemoteScripts.BitLockerSuspendReboot,
                        new object?[] { 1, delay, who, true, message }, ct)).ConfigureAwait(false);
                    if (!restart.IsOk)
                    {
                        rep.SkipRemaining("Not run: the restart was not issued, so the machine was left running.");
                        return new DcuResult("Restart needed", "Installed, but the restart was not issued:\n" + restart.Text, apply.ExitCode);
                    }
                }
                var rest = await WaitAndRescanAsync(t, ctx, 4, lost ? 0 : delay, waitMinutes, previousBoot[t], ct).ConfigureAwait(false);
                return new DcuResult(rest.IsOk ? "OK" : rest.Result,
                    (lost ? lostNote : "Installed and restarted. ") + rest.Text, apply.ExitCode);
            },
            (t, r) => new JobLine { Computer = t.Name, Outcome = r.Outcome, Detail = r.Detail, ExitCode = r.ExitCode },
            (t, r) =>
            {
                if (r.Outcome is "Failed" or "Not reached" or "Timed out" or "Restart first" or "Not installed") t.Error = FirstLineOf(r.Detail);
                else if (r.Outcome == "OK") t.Error = "";
            });
    }

    /// <summary>One CLI call with its own time limit on top of the script's: the script stops the CLI
    /// at the limit, and this stops waiting for the script a little later in case the session hangs.</summary>
    private async Task<RemoteOutcome> RunDcuAsync(string computer, string action, string[] options, int minutes, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(minutes + 5));
        try
        {
            var o = await _ps.RunAsync(computer, RemoteScripts.DellCommandUpdate, new object?[] { action, options, minutes }, limit.Token).ConfigureAwait(false);
            // The step's output leads with what the exit code means, then the script's own detail.
            return o.ExitCode is { } code ? o with { Text = $"Exit code {code}: {DellCommandUpdate.Meaning(code)}.{Nl}{o.Text}" } : o;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new RemoteOutcome(computer, "Timed out", $"No answer within {minutes + 5} minute(s); stopped waiting.");
        }
    }

    private static string Explain(string what, RemoteOutcome o) =>
        o.ExitCode is { } c ? $"{what}: exit code {c}, {DellCommandUpdate.Meaning(c)}.{Nl}{o.Text}" : $"{what}: {o.Text}";
}
