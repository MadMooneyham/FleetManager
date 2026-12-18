using System.Diagnostics;
using System.Runtime.Versioning;

namespace FleetConsole.Services;

/// <summary>
/// The three observable phases of a restart, each reported as its own step so the operator can
/// see exactly where it is: the restart being scheduled (with shutdown.exe's exit code), the
/// machine actually going down, and the machine coming back.
///
/// "Went down" and "came back" both mean WinRM (5985) stopped / started answering, because
/// that is what every other action here needs from the machine — a host that still pings but
/// has no WinRM is not back as far as this app is concerned.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RebootTracker
{
    private readonly PowerShellService _ps;
    public RebootTracker(PowerShellService ps) => _ps = ps;

    public static string DefaultMessage(string action, string by) =>
        $"{action} scheduled by {by} via Mad Mooney's Magic Management Console TM. Save your work.";

    /// <summary>Schedules a restart or shutdown. A delay of 0 is "skip the warning": immediate,
    /// no countdown dialog, no message.</summary>
    public Task<RemoteOutcome> ScheduleAsync(string computer, string action, string by, int delaySeconds,
                                             bool force, string? message, CancellationToken ct, DateTime? atLocal = null) =>
        _ps.RunAsync(computer, RemoteScripts.Power,
                     new object?[] { action, by, Math.Max(0, delaySeconds), force, message ?? "",
                                     atLocal?.ToUniversalTime().ToString("o") ?? "" }, ct);

    /// <summary>
    /// Asks whoever is signed in at the machine whether to go ahead, and waits up to `seconds` for the
    /// answer. Result is OK (Summary "proceed": nobody cancelled, or nobody is signed in), Declined (Summary
    /// names who cancelled) or Failed (could not ask). See RemoteScripts.AskUsers.
    ///
    /// The remote script blocks inside a Windows call that a pipeline stop cannot interrupt, so on cancel
    /// this stops waiting instead of waiting out the prompt; the prompt on the machine stays until it is
    /// answered or times out, and nothing happens when it is.
    /// </summary>
    public async Task<RemoteOutcome> AskAsync(string computer, string action, string by, int seconds,
                                              string? message, CancellationToken ct)
    {
        var title = action == "Shutdown" ? "Shut down scheduled" : "Restart scheduled";
        var run = _ps.RunAsync(computer, RemoteScripts.AskUsers,
                               new object?[] { title, AskText(action, by, seconds, message), seconds }, ct);
        try { return await run.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            _ = run.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    /// <summary>What the person at the machine reads. Yes and No are the only buttons Windows offers
    /// for this kind of prompt, so the text says what each one does.</summary>
    public static string AskText(string action, string by, int seconds, string? message)
    {
        var verb = action == "Shutdown" ? "shut down" : "restart";
        var intro = string.IsNullOrWhiteSpace(message) ? $"IT ({by}) needs to {verb} this computer." : message.Trim();
        return $"{intro}\n\nIt will {verb} in {Span(seconds)} unless you cancel.\n\n" +
               $"YES = {verb} now\nNO = cancel the {verb}\n\n" +
               $"Please save your work first. If you do not answer, it will {verb} when the time is up.";
    }

    public static string Span(int seconds) =>
        seconds < 90 ? $"{seconds} seconds" : seconds < 5400 ? $"{(int)Math.Round(seconds / 60.0)} minutes" : $"{seconds / 3600.0:0.#} hours";

    /// <summary>"today at 22:00" / "tomorrow at 06:30" / "on Fri 24 Oct at 22:00".</summary>
    public static string When(DateTime at, DateTime now) =>
        at.Date == now.Date ? $"today at {at:HH:mm}"
        : at.Date == now.Date.AddDays(1) ? $"tomorrow at {at:HH:mm}"
        : $"on {at:ddd d MMM} at {at:HH:mm}";

    public static string ScheduledMessage(string action, DateTime at, string by, DateTime now) =>
        $"This computer will {(action == "Shutdown" ? "shut down" : "restart")} {When(at, now)} " +
        $"(scheduled by {by}). Please save your work before then.";

    /// <summary>
    /// Waits for the machine to stop answering. The allowance is the countdown plus a grace
    /// period (default four minutes) for applications to close and Windows to run its shutdown —
    /// long enough for a slow machine, short enough that a restart somebody aborted is reported
    /// rather than waited on for the whole return timeout.
    /// </summary>
    public async Task<RemoteOutcome> WaitForShutdownAsync(string computer, int delaySeconds,
                                                          IStepReporter rep, int step, CancellationToken ct)
    {
        var limit = TimeSpan.FromSeconds(Math.Max(0, delaySeconds) + Timing.Current.ShutdownGraceSeconds);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < limit)
        {
            var r = await ReachabilityService.CheckAsync(computer, ct).ConfigureAwait(false);
            if (!r.WinRm)
                return new RemoteOutcome(computer, "OK",
                    $"Stopped answering on WinRM {Fmt(sw.Elapsed)} after the restart was requested" +
                    (r.Ping ? " (still pinging while it shuts down)." : "."));

            rep.Detail(step, $"still answering, {Fmt(sw.Elapsed)} elapsed (countdown {delaySeconds}s, waiting up to {Fmt(limit)})");
            await Task.Delay(TimeSpan.FromSeconds(Timing.Current.DownPollSeconds), ct).ConfigureAwait(false);
        }
        return new RemoteOutcome(computer, "Failed",
            $"Still answering on WinRM {Fmt(limit)} after the restart was requested. It did not restart — " +
            "someone may have aborted it, or a program blocked shutdown.");
    }

    /// <summary>Waits for WinRM to answer again, for up to timeoutMinutes from now.</summary>
    public async Task<RemoteOutcome> WaitForReturnAsync(string computer, int timeoutMinutes,
                                                        IStepReporter rep, int step, CancellationToken ct)
    {
        var limit = TimeSpan.FromMinutes(Math.Max(1, timeoutMinutes));
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < limit)
        {
            var r = await ReachabilityService.CheckAsync(computer, ct).ConfigureAwait(false);
            if (r.WinRm)
                return new RemoteOutcome(computer, "OK",
                    $"Answering on WinRM again after {Fmt(sw.Elapsed)}" + (r.Ms is { } ms ? $" (ping {ms} ms)." : "."));

            rep.Detail(step, $"offline for {Fmt(sw.Elapsed)}, waiting up to {Fmt(limit)}" + (r.Ping ? " — pinging, WinRM not up yet" : ""));
            await Task.Delay(TimeSpan.FromSeconds(Timing.Current.ReturnPollSeconds), ct).ConfigureAwait(false);
        }
        return new RemoteOutcome(computer, "Failed", $"Did not come back within {Fmt(limit)}.");
    }

    private static string Fmt(TimeSpan t) =>
        t.TotalSeconds < 90 ? $"{t.TotalSeconds:0}s" : $"{(int)t.TotalMinutes}m {t.Seconds:00}s";
}
