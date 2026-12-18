namespace FleetConsole.Models;

public enum StepState { Pending, Running, Succeeded, Failed, Skipped }

/// <summary>
/// One tracked step of one target's part in a job: what it was, when it ran, how long it took,
/// what exit code it produced and everything it said. Steps are declared up front (so the
/// operator sees the whole plan before anything runs) and then move Pending → Running →
/// Succeeded/Failed, or Skipped when an earlier step failed or made them unnecessary.
/// </summary>
public sealed class StepRecord : ObservableObject
{
    public int Number { get; init; }
    public string Title { get; init; } = "";

    private StepState _state = StepState.Pending;
    public StepState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(StateText));
            Raise(nameof(IsFinished));
            Raise(nameof(IsRunning));
            Raise(nameof(DurationText));
            Raise(nameof(DetailText));
        }
    }

    public string StateText => _state switch
    {
        StepState.Pending => "Pending",
        StepState.Running => "Running",
        StepState.Succeeded => "Done",
        StepState.Failed => "FAILED",
        StepState.Skipped => "Skipped",
        _ => ""
    };

    public bool IsFinished => _state is StepState.Succeeded or StepState.Failed or StepState.Skipped;
    public bool IsRunning => _state == StepState.Running;

    private DateTime? _started;
    private DateTime? _finished;
    public string StartedText => _started?.ToString("HH:mm:ss") ?? "";

    private int? _exitCode;
    public int? ExitCode { get => _exitCode; private set { if (Set(ref _exitCode, value)) { Raise(nameof(ExitCodeText)); Raise(nameof(ExitCodeMeaning)); } } }
    public string ExitCodeText => _exitCode?.ToString() ?? "";
    public string ExitCodeMeaning => _exitCode is { } c ? ExitCodes.Describe(c) : "";

    private string _output = "";
    /// <summary>Everything the step produced, kept whole for the detail pane.</summary>
    public string Output { get => _output; private set { if (Set(ref _output, value)) Raise(nameof(DetailText)); } }

    private string _live = "";
    /// <summary>Transient progress text ("copying 2 of 3: setup.msi") shown only while running.</summary>
    public string Live { get => _live; private set { if (Set(ref _live, value)) Raise(nameof(DetailText)); } }

    /// <summary>One line for the grid: live status while running, otherwise the first line of output.</summary>
    public string DetailText
    {
        get
        {
            if (IsRunning) return string.IsNullOrEmpty(_live) ? "in progress…" : _live;
            foreach (var raw in _output.Split('\n'))
            {
                var l = raw.Trim('\r', ' ', '\t');
                if (l.Length > 0) return l.Length > 200 ? l[..200] + "…" : l;
            }
            return "";
        }
    }

    public string DurationText
    {
        get
        {
            if (_started is not { } s) return "";
            return FormatSpan((_finished ?? DateTime.Now) - s) + (IsRunning ? "…" : "");
        }
    }

    public static string FormatSpan(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{t.TotalSeconds:0.0}s"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes}m {t.Seconds:00}s"
        : $"{(int)t.TotalHours}h {t.Minutes:00}m";

    public void Begin(DateTime now)
    {
        _started = now;
        Raise(nameof(StartedText));
        State = StepState.Running;
    }

    public void SetLive(string text) => Live = text;

    public void End(StepState state, int? exitCode, string output, DateTime now)
    {
        _started ??= now;
        _finished = now;
        Raise(nameof(StartedText));
        ExitCode = exitCode;
        Output = output ?? "";
        Live = "";
        State = state;
    }

    /// <summary>Called by the once-a-second clock so a running step's elapsed time keeps moving.</summary>
    public void Tick()
    {
        if (IsRunning) Raise(nameof(DurationText));
    }
}
