using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// How a piece of remote work tells the operator what it is doing. Every method is safe to
/// call from a worker thread: the real implementation posts each change to the UI thread, so
/// no worker ever touches a model object directly (the same rule the job engine follows).
/// </summary>
public interface IStepReporter
{
    /// <summary>Declares every step up front, so the whole plan is visible before anything runs.</summary>
    void Plan(IReadOnlyList<string> titles);
    void Start(int index);
    /// <summary>Transient status for a running step, e.g. "copying 2 of 3: setup.msi".</summary>
    void Detail(int index, string live);
    void Finish(int index, StepState state, int? exitCode, string output);
    /// <summary>Marks every step still pending as skipped — used when an earlier step failed,
    /// or made the rest unnecessary.</summary>
    void SkipRemaining(string reason);
    /// <summary>Like SkipRemaining, but only for steps [from, from+count) — so a failed install can
    /// skip its own remaining steps while the rescan planned after them still runs.</summary>
    void SkipRange(int from, int count, string reason);
}

public sealed class NullStepReporter : IStepReporter
{
    public static readonly NullStepReporter Instance = new();
    public void Plan(IReadOnlyList<string> titles) { }
    public void Start(int index) { }
    public void Detail(int index, string live) { }
    public void Finish(int index, StepState state, int? exitCode, string output) { }
    public void SkipRemaining(string reason) { }
    public void SkipRange(int from, int count, string reason) { }
}

/// <summary>Reports one target's steps into its JobLine, and every transition into the audit log.</summary>
public sealed class StepReporter : IStepReporter
{
    private readonly JobLine _line;
    private readonly IProgress<Action> _ui;
    private readonly string _kind;
    private readonly Action<string>? _audit;

    /// <param name="ui">Must have been created on the UI thread — Progress&lt;T&gt; captures the
    /// synchronization context it is constructed on, which is what does the marshalling.</param>
    public StepReporter(JobLine line, string kind, IProgress<Action> ui, Action<string>? audit)
    {
        _line = line;
        _kind = kind;
        _ui = ui;
        _audit = audit;
    }

    public void Plan(IReadOnlyList<string> titles)
    {
        var copy = titles.ToList();
        _ui.Report(() => _line.SetPlan(copy));
    }

    public void Start(int index)
    {
        var now = DateTime.Now;
        _ui.Report(() =>
        {
            if (!InRange(index)) return;
            _line.Steps[index].Begin(now);
            Audit(index, "started");
        });
    }

    public void Detail(int index, string live) =>
        _ui.Report(() => { if (InRange(index)) _line.Steps[index].SetLive(live); });

    public void Finish(int index, StepState state, int? exitCode, string output)
    {
        var now = DateTime.Now;
        _ui.Report(() =>
        {
            if (!InRange(index)) return;
            var s = _line.Steps[index];
            s.End(state, exitCode, output, now);
            Audit(index, s.StateText.ToLowerInvariant() +
                         (exitCode is { } c ? $", exit {c}" + (ExitCodes.Describe(c) is { Length: > 0 } d ? $" ({d})" : "") : "") +
                         (s.DurationText.Length > 0 ? $", {s.DurationText}" : ""));
        });
    }

    public void SkipRemaining(string reason) => SkipRange(0, int.MaxValue, reason);

    public void SkipRange(int from, int count, string reason)
    {
        var now = DateTime.Now;
        _ui.Report(() =>
        {
            long end = Math.Min((long)_line.Steps.Count, (long)from + count);
            for (int i = Math.Max(0, from); i < end; i++)
                if (_line.Steps[i].State == StepState.Pending)
                {
                    _line.Steps[i].End(StepState.Skipped, null, reason, now);
                    Audit(i, "skipped — " + reason);
                }
        });
    }

    private bool InRange(int i) => i >= 0 && i < _line.Steps.Count;

    private void Audit(int i, string what) =>
        _audit?.Invoke($"{_line.Computer} · {_kind} · step {i + 1}/{_line.Steps.Count} \"{_line.Steps[i].Title}\": {what}");
}

public static class StepReporterExtensions
{
    /// <summary>
    /// Runs one step start-to-finish: marks it running, times it, and records the exit code and
    /// output whichever way it ends. A step that throws is recorded as failed rather than
    /// escaping, so the caller decides what a failed step means for the steps after it.
    /// </summary>
    public static async Task<RemoteOutcome> TrackAsync(this IStepReporter rep, int index,
                                                        Func<Task<RemoteOutcome>> work,
                                                        Func<RemoteOutcome, bool>? isOk = null)
    {
        rep.Start(index);
        try
        {
            var o = await work().ConfigureAwait(false);
            bool ok = isOk?.Invoke(o) ?? o.IsOk;
            rep.Finish(index, ok ? StepState.Succeeded : StepState.Failed, o.ExitCode, o.Text);
            return ok || !o.IsOk ? o : o with { Result = "Failed" };
        }
        catch (OperationCanceledException)
        {
            rep.Finish(index, StepState.Failed, null, "Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            var msg = CimInventoryService.Clean(ex);
            rep.Finish(index, StepState.Failed, null, msg);
            return new RemoteOutcome("", "Failed", msg);
        }
    }

    public static void Skip(this IStepReporter rep, int index, string reason) =>
        rep.Finish(index, StepState.Skipped, null, reason);
}
