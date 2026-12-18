using System.ComponentModel;
using System.Text;

namespace FleetConsole.Models;

public enum JobState { Running, Completed, Failed, Cancelled }

/// <summary>
/// One target's part in a job. Created "Queued" the moment the job starts (so the operator
/// sees every target immediately, not only as each one finishes), moved to "Running" when a
/// worker picks it up, and finally to its outcome. Carries the step plan and per-step results
/// for jobs that track them.
/// </summary>
public sealed class JobLine : ObservableObject
{
    public string Computer { get; init; } = "";

    private string _outcome = "Queued";
    /// <summary>Queued, Running, then OK / Errors / Not reached / Timed out / Failed / Cancelled.</summary>
    public string Outcome
    {
        get => _outcome;
        set
        {
            if (!Set(ref _outcome, value)) return;
            Raise(nameof(IsOk)); Raise(nameof(IsRunning)); Raise(nameof(IsQueued)); Raise(nameof(IsFinished)); Raise(nameof(IsProblem));
            Raise(nameof(DurationText)); Raise(nameof(CurrentStepText)); Raise(nameof(Fraction));
            ProgressChanged?.Invoke();
        }
    }

    private string _waitingFor = "";
    /// <summary>Set while this line is queued behind another job that is working on the same
    /// machine: the name of that job. Cleared when the line starts or ends.</summary>
    public string WaitingFor
    {
        get => _waitingFor;
        set { if (Set(ref _waitingFor, value)) { Raise(nameof(IsWaiting)); Raise(nameof(CurrentStepText)); } }
    }
    public bool IsWaiting => _waitingFor.Length > 0;

    private string _detail = "";
    public string Detail { get => _detail; set { if (Set(ref _detail, value)) Raise(nameof(FirstLine)); } }

    private int? _exitCode;
    /// <summary>The exit code of the step that decided the outcome, when there was one.</summary>
    public int? ExitCode { get => _exitCode; set { if (Set(ref _exitCode, value)) Raise(nameof(ExitCodeText)); } }
    public string ExitCodeText => _exitCode?.ToString() ?? "";

    public bool IsOk => _outcome == "OK";
    public bool IsRunning => _outcome == "Running";
    public bool IsQueued => _outcome == "Queued";
    public bool IsFinished => !IsRunning && !IsQueued;
    /// <summary>Finished badly, for the red row. "Needed" and "Current" are answers, not failures, and
    /// so are "No users" (a message to a machine nobody is signed in to) and Dell Command | Update's
    /// "Updates available" (scan only) and "Restart needed" (installed, restart not requested).
    /// "Declined" is a person at the machine cancelling a restart or shutdown that asked first: their
    /// answer, not a failure of the job.</summary>
    public bool IsProblem => IsFinished && !IsOk && _outcome is not ("Needed" or "Current" or "Skipped" or "No users"
                                                                     or "Updates available" or "Restart needed" or "Declined");

    private DateTime? _started;
    private DateTime? _finished;
    public string DurationText => _started is not { } s ? "" :
        StepRecord.FormatSpan((_finished ?? DateTime.Now) - s) + (IsRunning ? "…" : "");

    // ---- steps -------------------------------------------------------------------------

    public ObservableCollection<StepRecord> Steps { get; } = new();

    public int StepsDone => Steps.Count(s => s.IsFinished);
    public int StepsTotal => Steps.Count;
    public string StepsText => Steps.Count == 0 ? "" : $"{StepsDone}/{StepsTotal}";

    /// <summary>What is happening right now — or, once finished, where it went wrong.</summary>
    public string CurrentStepText
    {
        get
        {
            if (IsWaiting) return $"waiting for \"{_waitingFor}\" to finish on this machine";
            var running = Steps.FirstOrDefault(s => s.IsRunning);
            if (running is not null) return $"{running.Number}. {running.Title}";
            var failed = Steps.FirstOrDefault(s => s.State == StepState.Failed);
            return failed is not null ? $"failed at {failed.Number}. {failed.Title}" : "";
        }
    }

    /// <summary>0–1 share of this target's work that is done, for the job's progress bar.</summary>
    public double Fraction
    {
        get
        {
            if (IsFinished) return 1;
            if (IsQueued) return 0;
            if (Steps.Count == 0) return 0.1;
            double done = Steps.Count(s => s.IsFinished) + (Steps.Any(s => s.IsRunning) ? 0.5 : 0);
            return Math.Min(0.99, done / Steps.Count);
        }
    }

    /// <summary>Raised whenever anything that feeds the job's overall progress changes.</summary>
    public event Action? ProgressChanged;

    public void SetPlan(IEnumerable<string> titles)
    {
        foreach (var old in Steps) old.PropertyChanged -= OnStepChanged;
        Steps.Clear();
        int n = 1;
        foreach (var t in titles)
        {
            var s = new StepRecord { Number = n++, Title = t };
            s.PropertyChanged += OnStepChanged;
            Steps.Add(s);
        }
        NotifySteps();
    }

    private void OnStepChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StepRecord.State)) NotifySteps();
    }

    private void NotifySteps()
    {
        Raise(nameof(StepsDone)); Raise(nameof(StepsTotal)); Raise(nameof(StepsText));
        Raise(nameof(CurrentStepText)); Raise(nameof(Fraction));
        ProgressChanged?.Invoke();
    }

    // ---- lifecycle ---------------------------------------------------------------------

    public void Begin(DateTime now)
    {
        _started = now;
        WaitingFor = "";
        Outcome = "Running";
    }

    public void Complete(string outcome, string detail, int? exitCode, DateTime now)
    {
        _started ??= now;
        _finished = now;
        WaitingFor = "";
        Detail = detail;
        ExitCode = exitCode;
        Outcome = outcome;
    }

    /// <summary>A cancelled job leaves lines mid-flight; close them out honestly rather than
    /// leaving "Running" on screen forever.</summary>
    public void Abandon(string reason, DateTime now)
    {
        foreach (var s in Steps)
        {
            if (s.IsRunning) s.End(StepState.Failed, null, "Cancelled while this step was running.", now);
            else if (s.State == StepState.Pending) s.End(StepState.Skipped, null, reason, now);
        }
        if (!IsFinished) Complete("Cancelled", reason, null, now);
    }

    /// <summary>When a worker died with an exception, nothing else will ever finish its steps.
    /// Whatever was mid-flight failed with it; whatever had not started never will.</summary>
    public void CloseOpenSteps(string runningText, string pendingText, DateTime now)
    {
        foreach (var s in Steps)
        {
            if (s.IsRunning) s.End(StepState.Failed, null, runningText, now);
            else if (s.State == StepState.Pending) s.End(StepState.Skipped, null, pendingText, now);
        }
    }

    public void Tick()
    {
        if (!IsRunning) return;
        Raise(nameof(DurationText));
        foreach (var s in Steps) s.Tick();
    }

    /// <summary>First non-blank line of the detail, for the summary grid.</summary>
    public string FirstLine
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_detail)) return IsFinished ? "(no output)" : "";
            foreach (var raw in _detail.Split('\n'))
            {
                var l = raw.Trim('\r', ' ', '\t');
                if (l.Length > 0) return l.Length > 220 ? l[..220] + "…" : l;
            }
            return "(no output)";
        }
    }
}

/// <summary>
/// One run of one action against a set of targets. Kept after it finishes so the operator
/// can answer "what did I push to those twelve machines on Tuesday, and what came back?"
/// without digging through a text log.
/// </summary>
public sealed class JobRecord : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Kind { get; init; } = "";
    public string Description { get; init; } = "";
    public DateTime Started { get; init; } = DateTime.Now;
    /// <summary>
    /// Not listed anywhere: the automatic heartbeat. It runs every few seconds while anything is offline, so
    /// listing it buried every job the operator started. It still runs through the engine (and can be
    /// cancelled with Cancel all), but has no row in the Jobs tab, no history line per machine, no entry in
    /// the status bar and no Activity-log lines; its results are the status column itself.
    /// </summary>
    public bool IsHidden { get; init; }

    /// <summary>Started by a timer (heartbeat, automatic full scan), not by the operator.</summary>
    public bool IsBackground { get; init; }

    private DateTime? _finished;
    public DateTime? Finished { get => _finished; set { if (Set(ref _finished, value)) Raise(nameof(DurationText)); } }

    private JobState _state = JobState.Running;
    public JobState State { get => _state; set { if (Set(ref _state, value)) { Raise(nameof(StateText)); Raise(nameof(IsRunning)); Raise(nameof(Summary)); } } }

    public string StateText => _state.ToString();
    public bool IsRunning => _state == JobState.Running;

    /// <summary>Targets finished (successfully or not).</summary>
    private int _done;
    public int Done { get => _done; private set { if (Set(ref _done, value)) { Raise(nameof(ProgressText)); Raise(nameof(Summary)); } } }

    public int Total { get; init; }

    private double _percent;
    /// <summary>Step-weighted, so a long deploy creeps forward as each step completes rather than
    /// jumping only when a whole machine finishes.</summary>
    public double Percent { get => _percent; private set { if (Set(ref _percent, value)) { Raise(nameof(PercentText)); Raise(nameof(Summary)); } } }
    public string PercentText => $"{_percent:0}%";
    public string ProgressText => $"{_done}/{Total}";

    public string DurationText => _finished is { } f
        ? StepRecord.FormatSpan(f - Started)
        : StepRecord.FormatSpan(DateTime.Now - Started) + "…";

    /// <summary>Names this job acted on, for the per-target history filter.</summary>
    public List<string> Targets { get; init; } = new();

    public ObservableCollection<JobLine> Lines { get; } = new();

    private int _okCount;
    public int OkCount { get => _okCount; private set { if (Set(ref _okCount, value)) Raise(nameof(Summary)); } }

    private int _skippedCount;
    /// <summary>Targets the action does not apply to (a Linux machine given a Windows-only action).</summary>
    public int SkippedCount { get => _skippedCount; private set { if (Set(ref _skippedCount, value)) Raise(nameof(Summary)); } }

    private int _declinedCount;
    /// <summary>Machines where someone signed in cancelled a restart or shutdown that asked first.</summary>
    public int DeclinedCount { get => _declinedCount; private set { if (Set(ref _declinedCount, value)) Raise(nameof(Summary)); } }

    private int _badCount;
    public int BadCount { get => _badCount; private set { if (Set(ref _badCount, value)) Raise(nameof(Summary)); } }

    public string Summary => _state == JobState.Running
        ? $"running, {_done} of {Total} ({_percent:0}%)"
        : $"{_okCount} ok, {_badCount} with problems" + (_skippedCount > 0 ? $", {_skippedCount} skipped" : "") +
          (_declinedCount > 0 ? $", {_declinedCount} cancelled by the user" : "");

    public string Title => $"{Started:HH:mm:ss}  {Kind}";

    /// <summary>Adds a target's line (Queued) and starts feeding its progress into the job's.</summary>
    public void Register(JobLine line)
    {
        Lines.Add(line);
        line.ProgressChanged += Recompute;
        Recompute();
    }

    /// <summary>Counts a finished line towards ok / problem totals. Called once per line.</summary>
    public void Completed(JobLine line)
    {
        if (line.IsOk) OkCount++;
        else if (line.Outcome == "Skipped") SkippedCount++;
        else if (line.Outcome == "Declined") DeclinedCount++;
        else BadCount++;
        Recompute();
    }

    private void Recompute()
    {
        Done = Lines.Count(l => l.IsFinished);
        Percent = Total <= 0 ? 0 : 100.0 * Lines.Sum(l => l.Fraction) / Total;
    }

    public void Tick()
    {
        if (!IsRunning) return;
        Raise(nameof(DurationText));
        foreach (var l in Lines) l.Tick();
    }

    public string ToPlainText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{Kind} — {Description}");
        sb.AppendLine($"Started {Started:yyyy-MM-dd HH:mm:ss}, {StateText}, {Summary}, took {DurationText}");
        sb.AppendLine(new string('-', 70));
        foreach (var l in Lines.OrderBy(x => x.Computer, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append($"[{l.Computer}] {l.Outcome}");
            if (l.ExitCode is { } code) sb.Append($"  (exit {code}{(ExitCodes.Describe(code) is { Length: > 0 } d ? " — " + d : "")})");
            sb.AppendLine($"  {l.DurationText}");
            foreach (var s in l.Steps)
            {
                sb.Append($"   {s.Number}. {s.Title}: {s.StateText}");
                if (s.ExitCode is { } sc) sb.Append($"  exit {sc}{(s.ExitCodeMeaning.Length > 0 ? " — " + s.ExitCodeMeaning : "")}");
                if (s.DurationText.Length > 0) sb.Append($"  [{s.StartedText}, {s.DurationText}]");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(s.Output))
                    foreach (var o in s.Output.TrimEnd().Split('\n')) sb.AppendLine("        " + o.TrimEnd('\r'));
            }
            if (l.Steps.Count == 0 && !string.IsNullOrWhiteSpace(l.Detail)) sb.AppendLine(l.Detail.TrimEnd());
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
