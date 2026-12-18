using System.IO;
using System.Runtime.Versioning;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>What a detect command found, and whether the package is still needed.</summary>
/// <param name="Error">Set when the detect command could not be run at all (target unreachable,
/// script failed) — distinct from "ran fine and found nothing installed".</param>
public sealed record DetectResult(string Installed, bool Needed, string Text, string? Error = null, string ErrorKind = "Failed");

/// <summary>
/// What a package run did to one target, for the caller to act on.
/// Touched: at least one step that could change the machine actually started, so it is worth
/// rescanning. RestartRequired: an installer asked for a restart (exit code 3010) that no later
/// step performed. ExitCode: the last command's exit code, for the job grid.
/// </summary>
public sealed record PackageRunResult(RemoteOutcome Outcome, bool Touched, bool RestartRequired, bool Restarted);

/// <summary>
/// Runs one package's steps against one target, or just its detection check. Every step is
/// declared up front (BuildPlan) and reported as it runs, so the Jobs tab shows the whole plan,
/// where the run is, and — if it stopped — exactly which step and why.
///
/// Each step makes its own connection rather than sharing one runspace across the sequence: a
/// restart step means the target is briefly unreachable anyway, and independent steps cannot
/// fail as a group when one connection has a bad day.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PackageRunner
{
    private enum Kind { Detect, Copy, Run, RestartSchedule, RestartDown, RestartUp, Verify, Cleanup }
    /// <summary>Names is set on a Cleanup: the top-level names copied by the Copy steps before it.</summary>
    private sealed record PlanItem(Kind Kind, string Title, PackageStep? Step, string[]? Names = null);

    private readonly PowerShellService _ps;
    private readonly PushService _push;
    private readonly RebootTracker _reboot;

    public PackageRunner(PowerShellService ps, PushService push, RebootTracker reboot)
    {
        _ps = ps;
        _push = push;
        _reboot = reboot;
    }

    // ---- the plan --------------------------------------------------------------------------------

    private static List<PlanItem> BuildPlan(Package pkg, string destination)
    {
        var m = pkg.Manifest!;
        var plan = new List<PlanItem>();

        if (m.Detect is { Command.Length: > 0 } d)
            plan.Add(new PlanItem(Kind.Detect,
                "Check the installed version" + (string.IsNullOrWhiteSpace(d.MinVersion) ? "" : $" (needs {d.MinVersion} or newer)"), null));

        var copied = new List<string>();
        foreach (var s in m.ExpandedSteps())
        {
            if (s.Type.Equals(PackageStepType.Copy, StringComparison.OrdinalIgnoreCase))
            {
                copied.AddRange(s.Files);
                plan.Add(new PlanItem(Kind.Copy, $"Copy {string.Join(", ", s.Files)} to {destination}", s));
            }
            else if (s.Type.Equals(PackageStepType.Cleanup, StringComparison.OrdinalIgnoreCase))
            {
                var names = CopySources.TopLevelNames(copied);
                plan.Add(new PlanItem(Kind.Cleanup, $"Clean up: remove {string.Join(", ", names)} from {destination}", s, names));
            }
            else if (s.Type.Equals(PackageStepType.RunCommand, StringComparison.OrdinalIgnoreCase))
                plan.Add(new PlanItem(Kind.Run, "Run: " + PushService.Shorten(s.Command ?? ""), s));
            else if (s.Type.Equals(PackageStepType.RebootAndWait, StringComparison.OrdinalIgnoreCase))
            {
                var warn = s.SkipWarning ? "immediately, no warning" : $"{s.DelaySeconds ?? 60}s warning";
                plan.Add(new PlanItem(Kind.RestartSchedule, $"Restart the machine ({warn})", s));
                plan.Add(new PlanItem(Kind.RestartDown, "Restart: wait for it to go down", s));
                plan.Add(new PlanItem(Kind.RestartUp, $"Restart: wait for it to come back (up to {Math.Max(60, s.TimeoutSeconds) / 60} min)", s));
            }
            else if (s.Type.Equals(PackageStepType.Verify, StringComparison.OrdinalIgnoreCase))
                plan.Add(new PlanItem(Kind.Verify,
                    "Verify the install took" + (m.Detect is { MinVersion.Length: > 0 } dv ? $" (needs {dv.MinVersion} or newer)" : ""), s));
        }
        return plan;
    }

    public IReadOnlyList<string> PlanTitles(Package pkg, string destination) =>
        BuildPlan(pkg, destination).Select(p => p.Title).ToList();

    // ---- detection --------------------------------------------------------------------------------

    /// <summary>
    /// Read-only: runs just the detect command. No Detect block means "always needed". The last
    /// non-blank line of the output is the version (earlier lines are usually warnings). attempts
    /// above 1 retries when the machine cannot be reached, for right after a restart, when WinRM
    /// answers a little before everything behind it is ready.
    /// </summary>
    public async Task<DetectResult> DetectAsync(string computer, Package pkg, CancellationToken ct, int attempts = 1)
    {
        var detect = pkg.Manifest!.Detect;
        if (detect is null || string.IsNullOrWhiteSpace(detect.Command))
            return new DetectResult("", true, "No detect command defined — this package always runs.");

        RemoteOutcome o = default!;
        for (int a = 1; a <= Math.Max(1, attempts); a++)
        {
            o = await _ps.RunAsync(computer, RemoteScripts.RunUserScript, new object?[] { detect.Command }, ct).ConfigureAwait(false);
            if (o.Result != "Not reached" || a == attempts) break;
            await Task.Delay(TimeSpan.FromSeconds(Timing.Current.DetectRetrySeconds), ct).ConfigureAwait(false);
        }

        if (!o.IsOk)
            return new DetectResult("", true, $"Detect command: {detect.Command}{Environment.NewLine}{o.Text}", o.Text, o.Result);

        var installed = o.Text.Split('\n').Select(l => l.Trim('\r', ' ', '\t')).LastOrDefault(l => l.Length > 0) ?? "";
        bool needed = installed.Length == 0 ||
                      (!string.IsNullOrWhiteSpace(detect.MinVersion) &&
                       VersionComparer.Instance.Compare(installed, detect.MinVersion) < 0);

        var verdict = installed.Length == 0
            ? "Not installed."
            : string.IsNullOrWhiteSpace(detect.MinVersion)
                ? $"Installed version: {installed}."
                : $"Installed version: {installed}; needs {detect.MinVersion} or newer — {(needed ? "update needed" : "already current")}.";
        return new DetectResult(installed, needed, $"Detect command: {detect.Command}{Environment.NewLine}{verdict}");
    }

    // ---- the run --------------------------------------------------------------------------------------

    public async Task<PackageRunResult> RunAsync(string computer, Package pkg, string destination,
                                                 IStepReporter rep, CancellationToken ct)
    {
        var manifest = pkg.Manifest!;
        var plan = BuildPlan(pkg, destination);   // the caller already declared it via PlanTitles

        bool touched = false, restartRequired = false, restarted = false;
        int? lastExit = null;
        var cleanupNotes = new List<string>();
        int pending = 0;   // restart delay of the restart being tracked, for the wait-down allowance

        for (int i = 0; i < plan.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = plan[i];
            var step = item.Step;
            RemoteOutcome o;

            switch (item.Kind)
            {
                case Kind.Detect:
                {
                    DetectResult? found = null;
                    o = await rep.TrackAsync(i, async () =>
                    {
                        found = await DetectAsync(computer, pkg, ct).ConfigureAwait(false);
                        return found.Error is not null
                            ? new RemoteOutcome(computer, found.ErrorKind, found.Text)
                            : new RemoteOutcome(computer, "OK", found.Text);
                    }).ConfigureAwait(false);
                    if (!o.IsOk) return await FailAsync(computer, destination, plan, i, o, rep, touched, restarted, lastExit, ct).ConfigureAwait(false);

                    if (found is { Needed: false })
                    {
                        rep.SkipRemaining($"Not needed: already at or above {manifest.Detect!.MinVersion}, nothing changed.");
                        return new PackageRunResult(
                            new RemoteOutcome(computer, "OK", found.Text, "Already current"), false, false, false);
                    }
                    break;
                }

                case Kind.Copy:
                    touched = true;
                    o = await rep.TrackAsync(i, () => _push.CopyAsync(computer,
                            step!.Files.Select(f => Path.Combine(pkg.FolderPath, f)).ToList(), destination, rep, i, ct)).ConfigureAwait(false);
                    if (!o.IsOk) return await FailAsync(computer, destination, plan, i, o, rep, touched, restarted, lastExit, ct).ConfigureAwait(false);
                    break;

                case Kind.Run:
                    touched = true;
                    o = await rep.TrackAsync(i, () => _push.RunCommandAsync(computer, destination, step!.Command!,
                            step.TimeoutSeconds, step.SuccessCodes, ct)).ConfigureAwait(false);
                    if (o.ExitCode is { } code) lastExit = code;
                    if (!o.IsOk) return await FailAsync(computer, destination, plan, i, o, rep, touched, restarted, lastExit, ct).ConfigureAwait(false);
                    if (o.Summary == "restart required") restartRequired = true;
                    break;

                case Kind.RestartSchedule:
                {
                    touched = true;
                    var who = $@"{Environment.UserDomainName}\{Environment.UserName}";
                    pending = step!.SkipWarning ? 0 : Math.Max(0, step.DelaySeconds ?? 60);
                    var msg = step.SkipWarning ? null : string.IsNullOrWhiteSpace(step.Message)
                        ? RebootTracker.DefaultMessage("Restart", who) : step.Message;
                    o = await rep.TrackAsync(i, () => _reboot.ScheduleAsync(computer, "Restart", who, pending, true, msg, ct)).ConfigureAwait(false);
                    if (!o.IsOk) return await FailAsync(computer, destination, plan, i, o, rep, touched, restarted, lastExit, ct).ConfigureAwait(false);
                    break;
                }

                case Kind.RestartDown:
                    o = await rep.TrackAsync(i, () => _reboot.WaitForShutdownAsync(computer, pending, rep, i, ct)).ConfigureAwait(false);
                    if (!o.IsOk) return await FailAsync(computer, destination, plan, i, o, rep, touched, restarted, lastExit, ct).ConfigureAwait(false);
                    break;

                case Kind.RestartUp:
                    o = await rep.TrackAsync(i, () => _reboot.WaitForReturnAsync(computer,
                            (int)Math.Ceiling(Math.Max(60, step!.TimeoutSeconds) / 60.0), rep, i, ct)).ConfigureAwait(false);
                    if (!o.IsOk) return await FailAsync(computer, destination, plan, i, o, rep, touched, restarted, lastExit, ct).ConfigureAwait(false);
                    restarted = true;
                    restartRequired = false;   // the restart that was owed has now happened
                    break;

                case Kind.Cleanup:
                {
                    // Not fatal: the install itself is done and the steps after this (verify,
                    // rescan) are still worth having. The failed step and this note say what is left.
                    o = await rep.TrackAsync(i, () => _push.DeleteAsync(computer, destination, item.Names!, ct)).ConfigureAwait(false);
                    if (!o.IsOk) cleanupNotes.Add("Cleanup problem: " + FirstLine(o.Text));
                    break;
                }

                case Kind.Verify:
                {
                    DetectResult? verified = null;
                    o = await rep.TrackAsync(i, async () =>
                    {
                        // Three tries: right after a restart WinRM can answer before the rest is ready.
                        verified = await DetectAsync(computer, pkg, ct, attempts: Timing.Current.DetectAttempts).ConfigureAwait(false);
                        if (verified.Error is not null) return new RemoteOutcome(computer, verified.ErrorKind, verified.Text);
                        return verified.Needed
                            ? new RemoteOutcome(computer, "Failed", verified.Text + Environment.NewLine +
                                $"Still below {manifest.Detect!.MinVersion} after the install — it may not have actually taken.")
                            : new RemoteOutcome(computer, "OK", verified.Text);
                    }).ConfigureAwait(false);
                    if (!o.IsOk) return await FailAsync(computer, destination, plan, i, o, rep, touched, restarted, lastExit, ct).ConfigureAwait(false);
                    break;
                }

                default:
                    throw new InvalidOperationException($"Unhandled step kind {item.Kind}.");
            }
        }

        var text = $"{manifest.Name} {manifest.Version}: all {plan.Count} step(s) completed." +
                   (cleanupNotes.Count > 0 ? " " + string.Join(" ", cleanupNotes) : "") +
                   (restartRequired ? " A restart is still required to finish (an installer exited 3010)." : "") +
                   (restarted ? " The machine was restarted and came back." : "");
        return new PackageRunResult(
            new RemoteOutcome(computer, "OK", text, restartRequired ? "restart required" : $"{manifest.Name} {manifest.Version}", lastExit),
            touched, restartRequired, restarted);
    }

    private static string FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim('\r', ' ', '\t')).FirstOrDefault(l => l.Length > 0) ?? "(no output)";

    /// <summary>
    /// Stops the run at a failed step: later steps are marked skipped and the outcome names the
    /// step that failed and what it said. The exception is Cleanup: once something was copied, a
    /// failed install should not leave its payload lying on the machine, so cleanup steps after
    /// the failure still run — unless the machine cannot be reached, when they would only fail too.
    /// </summary>
    private async Task<PackageRunResult> FailAsync(string computer, string destination, List<PlanItem> plan, int failedIndex,
                                                   RemoteOutcome o, IStepReporter rep, bool touched, bool restarted,
                                                   int? lastExit, CancellationToken ct)
    {
        var notes = new List<string>();
        for (int j = failedIndex + 1; j < plan.Count; j++)
        {
            if (plan[j].Kind == Kind.Cleanup && touched && o.Result != "Not reached")
            {
                var c = await rep.TrackAsync(j, () => _push.DeleteAsync(computer, destination, plan[j].Names!, ct)).ConfigureAwait(false);
                notes.Add(c.IsOk ? "Cleanup still ran and removed the copied files." : "Cleanup problem: " + FirstLine(c.Text));
            }
            else
                rep.SkipRange(j, 1, plan[j].Kind == Kind.Cleanup && !touched
                    ? $"Not run: nothing had been copied when step {failedIndex + 1} failed."
                    : plan[j].Kind == Kind.Cleanup
                        ? "Not run: the machine could not be reached."
                        : $"Not run: step {failedIndex + 1} failed.");
        }

        var text = $"Stopped at step {failedIndex + 1} of {plan.Count}: {plan[failedIndex].Title}{Environment.NewLine}{FirstLine(o.Text)}" +
                   (notes.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, notes) : "");
        return new PackageRunResult(
            new RemoteOutcome(computer, o.Result == "OK" ? "Failed" : o.Result, text, null, o.ExitCode ?? lastExit),
            touched, false, restarted);
    }
}