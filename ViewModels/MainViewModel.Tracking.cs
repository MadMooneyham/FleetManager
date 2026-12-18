using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;

namespace FleetConsole.ViewModels;

/// <summary>
/// Everything that reports steps: restarts and their wait-and-rescan phases, the BitLocker
/// reboot, package deployment, and sequences of remote calls from the asset window. The engine
/// (RunJobAsync) only knows about targets and lines; the step plans live here, next to the work.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    private static readonly string Nl = Environment.NewLine;

    // ---- rescans -------------------------------------------------------------------------------

    /// <summary>
    /// Re-reads a machine's inventory after it changed (a restart, an install) and applies it to
    /// the grid. Retries because right after a restart WinRM can answer a little before WMI does.
    /// previousBoot lets it say whether the machine really restarted rather than just blipped.
    /// </summary>
    private async Task<RemoteOutcome> RescanInventoryAsync(FleetTarget t, JobContext ctx, int step,
                                                           DateTime? previousBoot, CancellationToken ct)
    {
        InventoryResult inv = null!;
        int attempts = Timing.Current.RescanAttempts, wait = Timing.Current.RescanRetrySeconds;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            inv = await CimInventoryService.GetAsync(t.Name, Credentials, ct).ConfigureAwait(false);
            if (inv.Success) break;
            if (attempt < attempts)
            {
                ctx.Rep.Detail(step, $"attempt {attempt} of {attempts} failed ({CimInventoryService.Clean(new Exception(inv.Error ?? "unknown"))}); retrying in {wait}s");
                await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
            }
        }
        if (!inv.Success)
            return new RemoteOutcome(t.Name, "Failed", $"Inventory failed after {attempts} attempt(s): {inv.Error ?? "unknown error"}");

        var applied = inv;
        ctx.Ui.Report(() => ApplyInventory(t, new InventoryOutcome(applied, null)));

        var lines = new List<string>();
        if (previousBoot is { } before && inv.LastBoot is { } after)
            lines.Add(after > before
                ? $"Boot time moved from {before:yyyy-MM-dd HH:mm} to {after:yyyy-MM-dd HH:mm}: it really restarted."
                : $"WARNING: last boot time is unchanged ({after:yyyy-MM-dd HH:mm}). The machine may not have restarted.");
        lines.Add($"{inv.Os}  build {inv.Build}");
        lines.Add($"Last boot {inv.LastBoot:yyyy-MM-dd HH:mm}; restart pending: {(inv.PendingReboot is { } p ? (p ? "yes" : "no") : "unknown")}");
        lines.Add($"C: {inv.DiskFreeGb}/{inv.DiskSizeGb} GB free; console user: {(string.IsNullOrWhiteSpace(inv.ConsoleUser) ? "(none)" : inv.ConsoleUser)}");
        return new RemoteOutcome(t.Name, "OK", string.Join(Nl, lines));
    }

    /// <summary>Full software snapshot, stored the same way a normal software scan stores it.</summary>
    private async Task<RemoteOutcome> RescanSoftwareAsync(FleetTarget t, JobContext ctx, CancellationToken ct)
    {
        var o = await _ps.RunAsync(t.Name, RemoteScripts.Software, new object?[] { "" }, ct).ConfigureAwait(false);
        if (!o.IsOk) return o;

        var apps = ParseApps(o.Text);
        var taken = DateTime.Now;
        ctx.Ui.Report(() =>
        {
            t.SetApps(apps, taken);
            if (Settings.SaveSoftwareSnapshots) AssetStore.SaveSoftware(t.Name, taken, apps);
            RequestReindex();
            RecordEvent(t, $"Software rescan: {apps.Count} product(s).");
        });
        return o with { Text = $"{apps.Count} product(s) found; snapshot updated." };
    }

    /// <summary>
    /// The phases after a restart request: wait for the machine to go down, wait for it to come
    /// back, rescan it. firstStep is the index of the wait-for-down step; the other two follow.
    /// A failure skips what is left of these three and is returned as the outcome.
    /// </summary>
    private async Task<RemoteOutcome> WaitAndRescanAsync(FleetTarget t, JobContext ctx, int firstStep,
                                                         int delaySeconds, int waitMinutes,
                                                         DateTime? previousBoot, CancellationToken ct)
    {
        var rep = ctx.Rep;
        var down = await rep.TrackAsync(firstStep,
            () => _reboot.WaitForShutdownAsync(t.Name, delaySeconds, rep, firstStep, ct)).ConfigureAwait(false);
        if (!down.IsOk)
        {
            rep.SkipRange(firstStep + 1, 2, "Not run: the machine never went down.");
            return down;
        }
        ctx.Ui.Report(() => { t.Status = TargetStatus.Offline; });

        var up = await rep.TrackAsync(firstStep + 1,
            () => _reboot.WaitForReturnAsync(t.Name, waitMinutes, rep, firstStep + 1, ct)).ConfigureAwait(false);
        if (!up.IsOk)
        {
            rep.SkipRange(firstStep + 2, 1, "Not run: the machine did not come back.");
            return up;
        }

        var scan = await rep.TrackAsync(firstStep + 2,
            () => RescanInventoryAsync(t, ctx, firstStep + 2, previousBoot, ct)).ConfigureAwait(false);
        return up with
        {
            Text = string.Join(Nl, down.Text, up.Text, scan.IsOk ? scan.Text : "Rescan problem: " + scan.Text)
        };
    }

    // ---- restart / shutdown / abort -------------------------------------------------------------

    public Task PowerForAsync(IReadOnlyList<FleetTarget> targets, string action)
    {
        if (targets.Count == 0) return Task.CompletedTask;
        var who = $@"{Environment.UserDomainName}\{Environment.UserName}";

        if (action == "Abort")
        {
            Log.Write($"Abort of a pending shutdown/restart requested by {who} for: {string.Join(", ", targets.Select(t => t.Name))}");
            return SimpleJobAsync("Abort shutdown", $"shutdown /a, requested by {who}", RemoteScripts.Power, null,
                                  new object?[] { "Abort", who, 0, false, "" }, targets,
                                  "Cancel the pending shutdown or restart (shutdown.exe /a)");
        }

        bool restart = action == "Restart";
        var dlg = new PowerDialog(action, Settings.RestartDelaySeconds, Settings.RestartMessage,
                                  Settings.RestartSkipWarning, Settings.RestartWaitAndRescan, Settings.RestartWaitMinutes,
                                  Settings.RestartAskFirst, Settings.RestartAskSeconds)
        { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) return Task.CompletedTask;

        Settings.RestartAskFirst = dlg.AskFirst;
        if (dlg.AskFirst)
        {
            Settings.RestartAskSeconds = dlg.DelaySeconds;
            if (dlg.Message.Length > 0) Settings.RestartMessage = dlg.Message;
            SaveSettings();
            return AskFirstPowerAsync(targets, action, dlg, who);
        }
        SaveSettings();

        if (dlg.ScheduledAt is { } at) return ScheduledPowerAsync(targets, action, at, dlg, who);

        var verb = restart ? "Restart" : "Shut down";
        var sb = new StringBuilder($"{verb} {targets.Count} target(s)?\n\n");
        sb.AppendLine(dlg.SkipWarning
            ? "Immediately, with NO warning to logged-on users."
            : $"Logged-on users get a {dlg.DelaySeconds}-second warning" +
              (dlg.Message.Length > 0 ? " with your message." : "."));
        if (restart) sb.AppendLine(dlg.WaitAndRescan
            ? $"Each machine is then waited on for up to {dlg.WaitMinutes} minute(s) and rescanned when it returns."
            : "The job ends as soon as the restart is requested; nothing waits for the machine to return.");
        sb.AppendLine().AppendLine(NameList(targets));
        var users = targets.Where(t => !string.IsNullOrWhiteSpace(t.ConsoleUser))
                           .Select(t => $"{t.Name} ({t.ConsoleUser})").ToList();
        if (users.Count > 0) sb.Append("\nLast seen logged on:\n").AppendLine(string.Join(", ", users.Take(10)));
        if (!Confirm(sb.ToString())) return Task.CompletedTask;

        if (!dlg.SkipWarning) { Settings.RestartDelaySeconds = dlg.DelaySeconds; Settings.RestartMessage = dlg.Message; }
        Settings.RestartSkipWarning = dlg.SkipWarning;
        if (restart) { Settings.RestartWaitAndRescan = dlg.WaitAndRescan; Settings.RestartWaitMinutes = dlg.WaitMinutes; }
        SaveSettings();

        Log.Write($"{action} requested by {who} for: {string.Join(", ", targets.Select(t => t.Name))} " +
                  (dlg.SkipWarning ? "(no warning)" : $"({dlg.DelaySeconds}s warning)"));
        if (dlg.Message.Length > 0) Log.WriteBlock("restart message", dlg.Message);

        int delay = dlg.DelaySeconds;
        bool force = dlg.ForceClose;
        bool wait = restart && dlg.WaitAndRescan;
        int waitMinutes = dlg.WaitMinutes;
        string? message = dlg.SkipWarning ? null : (dlg.Message.Length > 0 ? dlg.Message : RebootTracker.DefaultMessage(action, who));
        var previousBoot = targets.ToDictionary(t => t, t => t.LastBoot);

        var titles = new List<string>
        {
            $"Send the {action.ToLowerInvariant()} request (shutdown.exe, " + (delay == 0 ? "immediately, no warning)" : $"{delay}s warning)")
        };
        if (wait)
        {
            titles.Add("Wait for it to go down");
            titles.Add($"Wait for it to come back (up to {waitMinutes} min)");
            titles.Add("Rescan: inventory");
        }

        return RunJobAsync(action, $"{(delay == 0 ? "no warning" : $"{delay}s warning")}, requested by {who}" + (wait ? ", wait and rescan" : ""),
            targets,
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                var sched = await ctx.Rep.TrackAsync(0,
                    () => _reboot.ScheduleAsync(t.Name, action, who, delay, force, message, ct)).ConfigureAwait(false);
                if (!sched.IsOk)
                {
                    ctx.Rep.SkipRemaining("Not run: the request failed.");
                    return sched;
                }
                if (!wait) return sched;
                var rest = await WaitAndRescanAsync(t, ctx, 1, delay, waitMinutes, previousBoot[t], ct).ConfigureAwait(false);
                return rest.IsOk ? rest with { Text = sched.Text + Nl + rest.Text, ExitCode = sched.ExitCode }
                                 : rest with { Text = sched.Text + Nl + rest.Text };
            },
            (t, o) => new JobLine { Computer = t.Name, Outcome = o.Result, Detail = o.Text, ExitCode = o.ExitCode },
            (t, o) =>
            {
                if (o.Result == "Not reached" && t.Status == TargetStatus.Online) t.Status = TargetStatus.NoWinRm;
                if (!o.IsOk) t.Error = o.Text;
            });
    }

    /// <summary>
    /// A restart or shutdown that asks first. Each machine is asked (RemoteScripts.AskUsers): every
    /// person signed in gets a Yes / No prompt and the countdown is how long they have to answer.
    /// Yes, or no answer, goes ahead at once; No from anyone leaves that machine running and the line
    /// says who cancelled; nobody signed in means nobody to ask, so it goes ahead. The machine is held
    /// (its gate) while it waits for the answer, so no other job starts on it in the meantime.
    /// </summary>
    private Task AskFirstPowerAsync(IReadOnlyList<FleetTarget> targets, string action, PowerDialog dlg, string who)
    {
        bool restart = action == "Restart";
        var verb = restart ? "restart" : "shut down";
        int seconds = dlg.DelaySeconds;
        var custom = dlg.Message;
        bool force = dlg.ForceClose;
        bool wait = restart && dlg.WaitAndRescan;
        int waitMinutes = dlg.WaitMinutes;

        var sb = new StringBuilder($"Ask first, then {verb} {targets.Count} target(s)?\n\n");
        sb.AppendLine($"Everyone signed in at a machine gets a Yes / No prompt and {RebootTracker.Span(seconds)} to answer.");
        sb.AppendLine("Yes, or no answer, goes ahead. No from anyone cancels it for that machine and nothing is sent to it.");
        sb.AppendLine("A machine nobody is signed in to goes ahead at once.");
        if (restart) sb.AppendLine(wait
            ? $"Machines that go ahead are then waited on for up to {waitMinutes} minute(s) and rescanned."
            : "The job ends when the restart is requested; nothing waits for the machine to return.");
        sb.AppendLine().AppendLine(NameList(targets));
        if (!Confirm(sb.ToString())) return Task.CompletedTask;

        Log.Write($"{action} (ask first, {seconds}s to answer) requested by {who} for: {string.Join(", ", targets.Select(t => t.Name))}");
        if (custom.Length > 0) Log.WriteBlock("restart prompt message", custom);

        var previousBoot = targets.ToDictionary(t => t, t => t.LastBoot);
        var titles = new List<string>
        {
            $"Ask whoever is signed in (they have {RebootTracker.Span(seconds)} to cancel)",
            $"Send the {verb} request (shutdown.exe, immediately)"
        };
        if (wait)
        {
            titles.Add("Wait for it to go down");
            titles.Add($"Wait for it to come back (up to {waitMinutes} min)");
            titles.Add("Rescan: inventory");
        }

        return RunJobAsync($"{action} (asks first)", $"{RebootTracker.Span(seconds)} to cancel, requested by {who}" + (wait ? ", wait and rescan" : ""),
            targets,
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                // A Declined answer is the question being answered, so that step counts as done.
                var ask = await ctx.Rep.TrackAsync(0, () =>
                {
                    ctx.Rep.Detail(0, $"prompt shown; waiting up to {RebootTracker.Span(seconds)} for an answer");
                    return _reboot.AskAsync(t.Name, action, who, seconds, custom, ct);
                }, o => o.IsOk || o.Result == "Declined").ConfigureAwait(false);

                if (ask.Result == "Declined")
                {
                    ctx.Rep.SkipRemaining($"Not run: cancelled by {ask.Summary}.");
                    return ask;
                }
                if (!ask.IsOk)
                {
                    ctx.Rep.SkipRemaining("Not run: the machine could not be asked, so nothing was sent.");
                    return ask;
                }

                var sched = await ctx.Rep.TrackAsync(1,
                    () => _reboot.ScheduleAsync(t.Name, action, who, 0, force, null, ct)).ConfigureAwait(false);
                if (!sched.IsOk)
                {
                    ctx.Rep.SkipRemaining("Not run: the request failed.");
                    return sched with { Text = ask.Text + Nl + sched.Text };
                }
                if (!wait) return sched with { Text = ask.Text + Nl + sched.Text };

                var rest = await WaitAndRescanAsync(t, ctx, 2, 0, waitMinutes, previousBoot[t], ct).ConfigureAwait(false);
                return rest with { Text = ask.Text + Nl + sched.Text + Nl + rest.Text, ExitCode = rest.IsOk ? sched.ExitCode : rest.ExitCode };
            },
            (t, o) => new JobLine { Computer = t.Name, Outcome = o.Result, Detail = o.Text, ExitCode = o.ExitCode },
            (t, o) =>
            {
                if (o.Result == "Declined") RecordEvent(t, $"{action} cancelled by {o.Summary} when asked.");
                if (o.Result == "Not reached" && t.Status == TargetStatus.Online) t.Status = TargetStatus.NoWinRm;
                if (!o.IsOk && o.Result != "Declined") t.Error = o.Text;
            });
    }

    /// <summary>
    /// A restart or shutdown at a set time. Windows holds it (shutdown.exe /t), so nothing here
    /// waits: holding each machine's gate for hours would block every other job on it. An
    /// optional popup goes out now, because Windows' own countdown warning may only appear close
    /// to the time. The countdown is computed on the target from a UTC instant (RemoteScripts.Power).
    /// </summary>
    private Task ScheduledPowerAsync(IReadOnlyList<FleetTarget> targets, string action, DateTime at, PowerDialog dlg, string who)
    {
        var now = DateTime.Now;
        var verb = action == "Restart" ? "Restart" : "Shut down";
        var message = dlg.Message.Length > 0 ? dlg.Message : RebootTracker.ScheduledMessage(action, at, who, now);
        var plain = MessageText.ToPlain(message);
        bool popup = dlg.MessageNow;

        var sb = new StringBuilder($"{verb} {targets.Count} target(s) {RebootTracker.When(at, now)}?\n\n");
        sb.AppendLine($"Users see: \"{message}\"");
        sb.AppendLine(popup ? "That message is also shown as a popup now." : "No popup now; Windows shows its own warning near the time.");
        sb.AppendLine("\nNothing waits for the machines afterwards. Cancel pending shutdown undoes it.");
        sb.AppendLine().AppendLine(NameList(targets));
        if (!Confirm(sb.ToString())) return Task.CompletedTask;

        if (dlg.Message.Length > 0) { Settings.RestartMessage = dlg.Message; SaveSettings(); }
        Log.Write($"{action} scheduled for {at:yyyy-MM-dd HH:mm} by {who} for: {string.Join(", ", targets.Select(t => t.Name))}");
        Log.WriteBlock("scheduled restart message", message);

        bool force = dlg.ForceClose;
        int seconds = Settings.MessageDisplaySeconds;
        var titles = new List<string> { $"Schedule the {action.ToLowerInvariant()} for {at:yyyy-MM-dd HH:mm} (shutdown.exe /t)" };
        if (popup) titles.Add("Show the message to signed-in users now");

        return RunJobAsync($"{action} at {at:HH:mm}", $"{RebootTracker.When(at, now)}, requested by {who}", targets,
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                var sched = await ctx.Rep.TrackAsync(0,
                    () => _reboot.ScheduleAsync(t.Name, action, who, 0, force, message, ct, at)).ConfigureAwait(false);
                if (!sched.IsOk)
                {
                    ctx.Rep.SkipRemaining("Not run: nothing was scheduled, so there is nothing to warn about.");
                    return sched;
                }
                if (!popup) return sched;
                // A popup that fails does not undo the schedule; the line stays OK and says so.
                var shown = await ctx.Rep.TrackAsync(1, () => SendMessageToAsync(t.Name, plain, seconds, ct)).ConfigureAwait(false);
                return sched with { Text = sched.Text + Nl + (shown.IsOk || shown.Result == "No users" ? shown.Text : "Popup not shown: " + shown.Text) };
            },
            (t, o) => new JobLine { Computer = t.Name, Outcome = o.Result, Detail = o.Text, ExitCode = o.ExitCode },
            (t, o) =>
            {
                if (o.IsOk) RecordEvent(t, $"{action} scheduled for {at:yyyy-MM-dd HH:mm} by {who}.");
                if (o.Result == "Not reached" && t.Status == TargetStatus.Online) t.Status = TargetStatus.NoWinRm;
                if (!o.IsOk) t.Error = o.Text;
            });
    }

    // ---- BitLocker suspend + reboot ---------------------------------------------------------------

    private Task BitLockerSuspendFlowAsync()
    {
        var sel = Require();
        if (sel.Count == 0) return Task.CompletedTask;

        var dlg = new BitLockerDialog(Math.Max(1, Settings.RestartDelaySeconds), Settings.RestartMessage,
                                      Settings.RestartSkipWarning, Settings.RestartWaitAndRescan, Settings.RestartWaitMinutes)
        { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) return Task.CompletedTask;

        var span = dlg.RebootCount == 0 ? "INDEFINITELY, until you resume it by hand" : $"{dlg.RebootCount} reboot(s)";
        var msg = $"Suspend BitLocker on the OS volume and reboot {sel.Count} target(s)?\n\n" +
                  $"Suspension lasts: {span}\n" +
                  (dlg.SkipWarning ? "Reboot IMMEDIATELY, with no warning to logged-on users.\n" : $"Reboot in {dlg.DelaySeconds} second(s).\n") +
                  (dlg.WaitAndRescan ? $"Then wait up to {dlg.WaitMinutes} minute(s) for each machine, re-read its BitLocker state and rescan it.\n" : "") +
                  "\nAny machine whose suspend fails is reported and left running.\n\n" + NameList(sel);
        if (!Confirm(msg)) return Task.CompletedTask;

        Settings.RestartSkipWarning = dlg.SkipWarning;
        if (!dlg.SkipWarning) { Settings.RestartDelaySeconds = dlg.DelaySeconds; Settings.RestartMessage = dlg.Message; }
        Settings.RestartWaitAndRescan = dlg.WaitAndRescan;
        Settings.RestartWaitMinutes = dlg.WaitMinutes;
        SaveSettings();

        var who = $@"{Environment.UserDomainName}\{Environment.UserName}";
        Log.Write($"BitLocker suspend+reboot by {who} (count={dlg.RebootCount}, delay={(dlg.SkipWarning ? "none" : dlg.DelaySeconds + "s")}) " +
                  $"for: {string.Join(", ", sel.Select(t => t.Name))}");

        int count = dlg.RebootCount, delay = dlg.DelaySeconds, waitMinutes = dlg.WaitMinutes;
        bool force = dlg.ForceClose, wait = dlg.WaitAndRescan;
        var message = dlg.Message;
        var previousBoot = sel.ToDictionary(t => t, t => t.LastBoot);

        var titles = new List<string> { "Suspend BitLocker, verify it took, then schedule the reboot" };
        if (wait)
        {
            titles.Add("Wait for it to go down");
            titles.Add($"Wait for it to come back (up to {waitMinutes} min)");
            titles.Add("Rescan: inventory");
            titles.Add("Re-read BitLocker state");
        }

        return RunJobAsync("BitLocker suspend + reboot",
            $"{span}, {(delay == 0 ? "no warning" : $"reboot in {delay}s")}", sel,
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                var first = await ctx.Rep.TrackAsync(0,
                    () => _ps.RunAsync(t.Name, RemoteScripts.BitLockerSuspendReboot,
                                       new object?[] { count, delay, who, force, message }, ct)).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(first.Summary)) ctx.Ui.Report(() => t.BitLocker = first.Summary);
                if (!first.IsOk)
                {
                    ctx.Rep.SkipRemaining("Not run: the suspend or reboot request failed, so the machine was left as it was.");
                    return first;
                }
                if (!wait) return first;

                var rest = await WaitAndRescanAsync(t, ctx, 1, delay, waitMinutes, previousBoot[t], ct).ConfigureAwait(false);
                if (!rest.IsOk)
                {
                    ctx.Rep.SkipRange(4, 1, "Not run: the machine did not come back.");
                    return rest with { Text = first.Text + Nl + rest.Text };
                }

                var bl = await ctx.Rep.TrackAsync(4,
                    () => _ps.RunAsync(t.Name, RemoteScripts.BitLockerStatus, null, ct)).ConfigureAwait(false);
                if (bl.IsOk && !string.IsNullOrEmpty(bl.Summary)) ctx.Ui.Report(() => t.BitLocker = bl.Summary);
                return rest with
                {
                    ExitCode = first.ExitCode,
                    Text = string.Join(Nl, first.Text, rest.Text, bl.IsOk ? "BitLocker now: " + bl.Summary : "BitLocker re-read problem: " + bl.Text)
                };
            },
            (t, o) => new JobLine { Computer = t.Name, Outcome = o.Result, Detail = o.Text, ExitCode = o.ExitCode },
            (t, o) => { if (!o.IsOk) t.Error = o.Text; });
    }

    // ---- deployment -----------------------------------------------------------------------------------

    private Task DeployJobAsync(List<FleetTarget> targets, Package pkg)
    {
        var manifest = pkg.Manifest!;
        var dest = Settings.PushDestination;

        var titles = _packages.PlanTitles(pkg, dest).ToList();
        int n = titles.Count;
        titles.Add("Rescan: inventory (boot time, pending restart, disk)");
        titles.Add("Rescan: installed software");
        var bootBefore = targets.ToDictionary(t => t, t => t.LastBoot);

        return RunJobAsync($"Deploy: {manifest.Name}", $"{manifest.Version}, {n} step(s), then rescan", targets,
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                var prevBoot = bootBefore[t];
                var res = await _packages.RunAsync(t.Name, pkg, dest, ctx.Rep, ct).ConfigureAwait(false);

                // Nothing changed on the machine (already current, or it could not be reached
                // before anything ran): the rescan steps would only repeat what the list shows.
                if (!res.Touched)
                {
                    ctx.Rep.SkipRange(n, 2, "Not run: nothing was changed on this machine.");
                    return res;
                }
                if (res.Outcome.Result == "Not reached")
                {
                    ctx.Rep.SkipRange(n, 2, "Not run: the machine could not be reached.");
                    return res;
                }

                // Also after a failed install: a half-finished one is exactly when a fresh look helps.
                var scan = await ctx.Rep.TrackAsync(n,
                    () => RescanInventoryAsync(t, ctx, n, res.Restarted ? prevBoot : null, ct)).ConfigureAwait(false);
                var soft = await ctx.Rep.TrackAsync(n + 1, () => RescanSoftwareAsync(t, ctx, ct)).ConfigureAwait(false);

                var notes = new List<string>();
                if (!scan.IsOk) notes.Add("Inventory rescan problem: " + scan.Text);
                if (!soft.IsOk) notes.Add("Software rescan problem: " + soft.Text);
                return notes.Count == 0 ? res
                    : res with { Outcome = res.Outcome with { Text = res.Outcome.Text + Nl + string.Join(Nl, notes) } };
            },
            (t, r) => new JobLine { Computer = t.Name, Outcome = r.Outcome.Result, Detail = r.Outcome.Text, ExitCode = r.Outcome.ExitCode },
            (t, r) =>
            {
                if (!r.Outcome.IsOk) t.Error = r.Outcome.Text;
                if (r.Touched) SaveTargets();
            });
    }

    // ---- sequences of remote calls (asset window) -----------------------------------------------

    public sealed record RemoteStep(string Title, string Script, object?[]? Args);

    /// <summary>
    /// Runs a list of remote scripts against one machine, one tracked step each, carrying on past
    /// a failure so one bad uninstall does not stop the others. Returns the job so the caller can
    /// look at how it went.
    /// </summary>
    public Task<JobRecord> RunStepsJobAsync(string kind, string description, FleetTarget target,
                                            IReadOnlyList<RemoteStep> steps)
    {
        var titles = steps.Select(s => s.Title).ToList();
        return RunJobAsync(kind, description, new[] { target },
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                var outcomes = new List<RemoteOutcome>();
                for (int i = 0; i < steps.Count; i++)
                    outcomes.Add(await ctx.Rep.TrackAsync(i,
                        () => _ps.RunAsync(t.Name, steps[i].Script, steps[i].Args, ct)).ConfigureAwait(false));
                return outcomes;
            },
            (t, outs) =>
            {
                int bad = outs.Count(o => !o.IsOk);
                var detail = string.Join(Nl, outs.Select((o, i) =>
                    $"{i + 1}. {steps[i].Title}: {(o.IsOk ? "OK" : o.Result)}" +
                    (o.ExitCode is { } c ? $" (exit {c})" : "") + Nl + "   " + FirstLineOf(o.Text)));
                return new JobLine
                {
                    Computer = t.Name,
                    Outcome = bad == 0 ? "OK" : bad == outs.Count ? "Failed" : "Errors",
                    Detail = detail,
                    ExitCode = outs.LastOrDefault(o => !o.IsOk)?.ExitCode ?? outs.LastOrDefault()?.ExitCode
                };
            },
            (t, outs) => { if (outs.Any(o => !o.IsOk)) t.Error = outs.First(o => !o.IsOk).Text; });
    }

    private static string FirstLineOf(string text)
    {
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var l = raw.Trim('\r', ' ', '\t');
            if (l.Length > 0) return l.Length > 200 ? l[..200] + "…" : l;
        }
        return "(no output)";
    }
}
