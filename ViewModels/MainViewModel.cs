using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using System.Windows.Data;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;

namespace FleetConsole.ViewModels;

[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel : ObservableObject
{
    public AppSettings Settings { get; }
    public CredentialStore Credentials { get; } = new();
    public ActivityLog Log { get; } = new();

    private readonly PowerShellService _ps;
    private readonly PushService _push;
    private readonly PackageRunner _packages;
    private readonly RebootTracker _reboot;

    /// <summary>The network discovery section. Lives here so its results survive closing its window.</summary>
    public DiscoveryViewModel Discovery { get; }

    public ObservableCollection<FleetTarget> Targets { get; } = new();
    public ObservableCollection<JobRecord> Jobs { get; } = new();
    public ICollectionView TargetsView { get; }

    /// <summary>Rows the operator has selected. Set by the view; the grid's SelectedItems is not bindable.</summary>
    public IList SelectedRows { get; set; } = new List<object>();

    public MainViewModel()
    {
        Paths.EnsureCreated();
        ScriptLibrary.EnsureSeeded();
        Settings = SettingsStore.Load();
        Timing.Current = Settings.Timing;

        _ps = new PowerShellService(Credentials);
        _push = new PushService(_ps, Credentials);
        _reboot = new RebootTracker(_ps);
        _packages = new PackageRunner(_ps, _push, _reboot);

        AssetStore.EnsureCreated();
        PackageStore.Root = Settings.PackagesDir;
        PackageStore.EnsureSeeded();
        foreach (var t in TargetStore.Load()) AddTargetInternal(t);
        InventoryStore.Apply(Targets);

        VisibleColumns = ColumnCatalog.Sanitize(Settings.Columns);

        TargetsView = CollectionViewSource.GetDefaultView(Targets);
        TargetsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FleetTarget.GroupOrUngrouped)));
        TargetsView.Filter = FilterRow;
        SortBy(null, ListSortDirection.Ascending);

        ScriptNames = new ObservableCollection<string>(ScriptLibrary.List());
        BuildCommands();
        InitVendorVersions();   // before the snapshots load, so the first rollup already has them
        LoadSavedSoftware();
        LoadSavedWarranty();
        Discovery = new DiscoveryViewModel(this);

        Log.Write($"Mad Mooney's Magic Management Console TM {typeof(MainViewModel).Assembly.GetName().Version} started by " +
                  $@"{Environment.UserDomainName}\{Environment.UserName}. " +
                  $"{Targets.Count} target(s) loaded; " +
                  $"{Targets.Count(t => t.LastChecked is not null)} with saved inventory (status not yet checked).");
    }

    // ---- filtering ------------------------------------------------------------------------

    private string _filter = "";
    public string Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) { TargetsView.Refresh(); RaiseCounts(); } }
    }

    private bool _onlineOnly;
    public bool OnlineOnly
    {
        get => _onlineOnly;
        set { if (Set(ref _onlineOnly, value)) { TargetsView.Refresh(); RaiseCounts(); } }
    }

    /// <summary>Raised when a timer-affecting setting changes so the view can rebuild its timers.</summary>
    public event Action? AutoCheckChanged;

    /// <summary>
    /// Reachability-only heartbeat. Off by default. It never opens a WinRM session and never
    /// touches WMI, so leaving it on does not put meaningful load on the fleet. Fine-grained
    /// timing (age, check interval) lives in Settings and is edited from the settings dialog.
    /// </summary>
    public bool AutoHeartbeat
    {
        get => Settings.AutoHeartbeat;
        set
        {
            if (Settings.AutoHeartbeat == value) return;
            Settings.AutoHeartbeat = value;
            SaveSettings();
            Raise();
            AutoCheckChanged?.Invoke();
            Log.Write(value
                ? $"Auto heartbeat on: machines older than {Settings.HeartbeatAgeMinutes} minute(s) are re-checked."
                : "Auto heartbeat off.");
        }
    }

    /// <summary>
    /// Applies settings the dialog changed that affect the background timers (heartbeat age,
    /// full-scan age, either auto toggle) or the package folder. Saves and lets the view rebuild.
    /// </summary>
    public void ApplySettingsChange()
    {
        SaveSettings();
        PackageStore.Root = Settings.PackagesDir;
        PackageStore.EnsureSeeded();
        Raise(nameof(AutoHeartbeat));
        AutoCheckChanged?.Invoke();
        // The vendor-version switch changes what the rollup and the Apps behind column compare against.
        RebuildRollups();
        RefreshOutdated();
        UpdateVendorStatus();
    }

    /// <summary>
    /// Sorts the list by group, then by the given property (null: just by name), with blanks last
    /// (TargetComparer). Live: a row moves as soon as the value it is sorted on changes - uptime
    /// ticking, a scan coming back - instead of the order going stale until the next header click.
    /// </summary>
    public void SortBy(string? key, ListSortDirection direction)
    {
        if (TargetsView is not ListCollectionView view) return;
        using (view.DeferRefresh())
        {
            view.CustomSort = new TargetComparer(key, direction);
            view.IsLiveSorting = true;
            view.LiveSortingProperties.Clear();
            view.LiveSortingProperties.Add(nameof(FleetTarget.GroupOrUngrouped));
            if (key is not null && key != nameof(FleetTarget.Name)) view.LiveSortingProperties.Add(key);
            view.LiveSortingProperties.Add(nameof(FleetTarget.Name));
        }
    }

    /// <summary>Set by the summary-strip counters; null means no quick filter.</summary>
    private Func<FleetTarget, bool>? _quickPredicate;

    private string _quickFilterName = "";
    public string QuickFilterName
    {
        get => _quickFilterName;
        set { if (Set(ref _quickFilterName, value)) Raise(nameof(HasQuickFilter)); }
    }

    public bool HasQuickFilter => _quickFilterName.Length > 0;

    private bool FilterRow(object o)
    {
        if (o is not FleetTarget t) return false;
        if (_quickPredicate is not null && !_quickPredicate(t)) return false;
        if (_onlineOnly && t.Status != TargetStatus.Online) return false;
        if (string.IsNullOrWhiteSpace(_filter)) return true;

        var f = _filter.Trim();
        return Has(t.Name) || Has(t.StatusText) || Has(t.Group) || Has(t.Note)
            || Has(t.Os) || Has(t.ConsoleUser) || Has(t.Ip) || Has(t.Model) || Has(t.Serial) || Has(t.WarrantyText);

        bool Has(string? s) => s is not null && s.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    // ---- selection ------------------------------------------------------------------------

    private FleetTarget? _selected;
    public FleetTarget? SelectedTarget
    {
        get => _selected;
        set { if (Set(ref _selected, value)) { Raise(nameof(HasSelection)); RefreshTargetJobs(); } }
    }

    public bool HasSelection => _selected is not null;

    /// <summary>
    /// Current selection, or - for the read-only sweeps only - every visible row when nothing
    /// is picked. Anything destructive passes allIfNone: false so a stray click cannot act on
    /// the whole fleet.
    /// </summary>
    public List<FleetTarget> Chosen(bool allIfNone = false)
    {
        var sel = SelectedRows.OfType<FleetTarget>().ToList();
        if (sel.Count > 0) return sel;
        if (allIfNone) return TargetsView.Cast<FleetTarget>().ToList();
        return new List<FleetTarget>();
    }

    private List<FleetTarget> Require(bool allIfNone = false)
    {
        var c = Chosen(allIfNone);
        if (c.Count == 0) Info("Select one or more targets in the list first.");
        return c;
    }

    // ---- counts ---------------------------------------------------------------------------

    public string CountText
    {
        get
        {
            int shown = TargetsView.Cast<object>().Count();
            int sel = SelectedRows.OfType<FleetTarget>().Count();
            return $"{Targets.Count} targets · {shown} shown · {sel} selected";
        }
    }

    // ---- fleet at a glance -------------------------------------------------------------------
    // Four numbers that between them say whether anything needs doing today. Each is also a
    // one-click filter, because a count you cannot act on is decoration.

    public int OnlineCount => Targets.Count(t => t.Status == TargetStatus.Online);
    public int RebootCount => Targets.Count(t => t.PendingReboot == true);
    public int LowDiskCount => Targets.Count(t => t.DiskLow);
    public int UpdatesDueCount => Targets.Count(t => t.UpdatesAvailable is > 0);
    public int StaleCount => Targets.Count(t => t.IsStale);

    /// <summary>Once a minute, from the window's clock timer: uptime, inventory age and the stale
    /// counter move with time alone.</summary>
    public void RefreshClocks()
    {
        FleetTarget.SortClock = DateTime.Now;
        foreach (var t in Targets) t.RefreshClock();
        Raise(nameof(StaleCount));
    }

    public void RaiseCounts()
    {
        Raise(nameof(CountText));
        Raise(nameof(OnlineCount));
        Raise(nameof(RebootCount));
        Raise(nameof(LowDiskCount));
        Raise(nameof(UpdatesDueCount));
        Raise(nameof(StaleCount));
        Raise(nameof(OutOfWarrantyCount));
        Raise(nameof(AppsBehindCount));
    }

    /// <summary>
    /// Records an event in both places it needs to live: the in-session list the detail pane
    /// shows, and the per-asset log on disk that survives a restart.
    /// </summary>
    public void RecordEvent(FleetTarget target, string text)
    {
        target.AddRecent(text);
        AssetStore.AppendHistory(target.Name, text);
    }

    // ---- job status ------------------------------------------------------------------------

    private string _status = "Ready";
    public string StatusText { get => _status; set => Set(ref _status, value); }

    /// <summary>True while any job is running (any number can be).</summary>
    public bool IsBusy => _running.Keys.Any(j => !j.IsHidden);
    public bool NotBusy => !IsBusy;

    private double _progress;
    public double Progress { get => _progress; set => Set(ref _progress, value); }

    private readonly Dictionary<JobRecord, CancellationTokenSource> _running = new();

    private JobRecord? _selectedJob;
    public JobRecord? SelectedJob
    {
        get => _selectedJob;
        set { if (Set(ref _selectedJob, value)) { Raise(nameof(SelectedJobText)); SelectedJobLine = null; } }
    }

    public string SelectedJobText => _selectedJob?.ToPlainText() ?? "";

    private JobLine? _selectedJobLine;
    public JobLine? SelectedJobLine
    {
        get => _selectedJobLine;
        set
        {
            if (!Set(ref _selectedJobLine, value)) return;
            _selectedStep = null;
            Raise(nameof(SelectedStep));
            Raise(nameof(SelectedLineDetail));
        }
    }

    private StepRecord? _selectedStep;
    /// <summary>The step picked in the steps grid; the detail box shows its full output.</summary>
    public StepRecord? SelectedStep
    {
        get => _selectedStep;
        set { if (Set(ref _selectedStep, value)) Raise(nameof(SelectedLineDetail)); }
    }

    /// <summary>The step's full story if one is picked, otherwise the target's summary text.</summary>
    public string SelectedLineDetail
    {
        get
        {
            if (_selectedStep is { } s)
            {
                var sb = new StringBuilder();
                sb.Append($"Step {s.Number}: {s.Title}\r\n{s.StateText}");
                if (s.StartedText.Length > 0) sb.Append($", started {s.StartedText}");
                if (s.DurationText.Length > 0) sb.Append($", {s.DurationText}");
                if (s.ExitCode is { } c) sb.Append($", exit code {c}{(s.ExitCodeMeaning.Length > 0 ? " — " + s.ExitCodeMeaning : "")}");
                sb.Append("\r\n\r\n");
                if (s.IsRunning && !string.IsNullOrEmpty(s.Live)) sb.Append(s.Live).Append("\r\n");
                sb.Append(s.Output);
                return sb.ToString();
            }
            return _selectedJobLine?.Detail ?? "";
        }
    }

    /// <summary>Raised when a job starts so the view can bring the Jobs tab forward.</summary>
    public event Action<JobRecord>? JobStarted;

    /// <summary>Jobs that touched the currently selected target, newest first.</summary>
    public ObservableCollection<JobRecord> TargetJobs { get; } = new();

    private void RefreshTargetJobs()
    {
        TargetJobs.Clear();
        if (_selected is null) return;
        foreach (var j in Jobs.Where(j => j.Targets.Contains(_selected.Name, StringComparer.OrdinalIgnoreCase))
                              .OrderByDescending(j => j.Started).Take(25))
            TargetJobs.Add(j);
    }

    // ---- the job engine ----------------------------------------------------------------------

    /// <summary>
    /// Per-target gates. Jobs run concurrently with each other, but only one job at a time works
    /// on any one machine: a second job that wants a machine already in use waits for it (its line
    /// shows who it is waiting for) while the rest of that job carries on with the machines that
    /// are free. A worker holds at most one gate and never waits while holding one, so jobs cannot
    /// deadlock each other.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _gateOwner = new(StringComparer.OrdinalIgnoreCase);

    private SemaphoreSlim Gate(string name) => _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));

    /// <summary>True while a job is working on this machine. Background sweeps use it to leave busy
    /// machines alone instead of queueing behind a long job.</summary>
    public bool IsTargetBusy(FleetTarget t) => _gates.TryGetValue(t.Name, out var g) && g.CurrentCount == 0;

    /// <summary>
    /// Runs one action across many targets with bounded parallelism, live progress and
    /// cancellation. Any number of jobs may run at once.
    ///
    /// Every target gets its line the moment the job starts (Queued), so the operator sees the
    /// whole set immediately rather than lines trickling in as machines finish. A worker that
    /// wants to report steps plans them through its JobContext; the reporter posts each change
    /// back to the UI thread.
    ///
    /// queuePerTarget: take the machine's gate for the duration of the work (the default for
    /// everything that touches a machine). The quick check opts out: it is a ping and a port
    /// probe, harmless alongside anything, and a restart that is waiting for a machine to come
    /// back is exactly when you want to keep probing it.
    /// linux: the action has a meaning for Linux targets. Otherwise they are skipped, with an
    /// explanation, without anything being sent to them.
    ///
    /// The important part is where results land: a Progress&lt;T&gt; constructed here on the UI
    /// thread marshals every callback back to the UI thread, so worker threads never touch a
    /// model object. That is what lets the grid bind straight to the models with no locking
    /// and no periodic full refresh.
    /// </summary>
    private Task<JobRecord> RunJobAsync<T>(
        string kind,
        string description,
        IReadOnlyList<FleetTarget> targets,
        Func<FleetTarget, CancellationToken, Task<T>> work,
        Func<FleetTarget, T, JobLine> toLine,
        Action<FleetTarget, T>? apply = null,
        bool queuePerTarget = true,
        bool linux = false,
        bool background = false,
        bool hidden = false) =>
        RunJobAsync(kind, description, targets, (t, _, ct) => work(t, ct), toLine, apply, queuePerTarget, linux, background, hidden);

    /// <summary>
    /// Background jobs kept in the list. Without a separate cap the once-a-minute heartbeat
    /// pushed every deployment and restart record off the 200-job list within a few hours.
    /// </summary>
    private const int MaxBackgroundJobs = 20;

    private async Task<JobRecord> RunJobAsync<T>(
        string kind,
        string description,
        IReadOnlyList<FleetTarget> targets,
        Func<FleetTarget, JobContext, CancellationToken, Task<T>> work,
        Func<FleetTarget, T, JobLine> toLine,
        Action<FleetTarget, T>? apply = null,
        bool queuePerTarget = true,
        bool linux = false,
        bool background = false,
        bool hidden = false)
    {
        var job = new JobRecord
        {
            Kind = background ? kind + " (automatic)" : kind,
            Description = description,
            Total = targets.Count,
            Targets = targets.Select(t => t.Name).ToList(),
            IsBackground = background,
            IsHidden = hidden
        };

        var lines = new Dictionary<FleetTarget, JobLine>();
        foreach (var t in targets)
        {
            var l = new JobLine { Computer = t.Name };
            lines[t] = l;
            job.Register(l);
        }
        // A hidden job (the heartbeat) never appears in the list at all.
        if (!hidden)
        {
            Jobs.Insert(0, job);
            PruneJobs();
        }
        // A background sweep never takes the Jobs tab away from what the operator is reading.
        if (!background)
        {
            SelectedJob = job;
            if (targets.Count == 1) SelectedJobLine = lines[targets[0]];
            Log.Write($"{kind} started on {targets.Count} target(s). {description}");
        }

        var cts = new CancellationTokenSource();
        var ct = cts.Token;
        _running[job] = cts;
        RefreshActivity();

        void OnJobChanged(object? s, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(JobRecord.Percent) or nameof(JobRecord.Done)) RefreshActivity();
        }
        job.PropertyChanged += OnJobChanged;

        // Keeps every running duration moving; nothing else would raise a change for elapsed time.
        // Nothing shows a hidden job, so it needs no clock.
        var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) =>
        {
            job.Tick();
            if (_selectedStep?.IsRunning == true) Raise(nameof(SelectedLineDetail));
        };
        if (!hidden) clock.Start();

        // Created here, on the UI thread, so it marshals back to it. Every step change from every
        // worker goes through it; the audit log write happens inside those callbacks, so it is
        // UI-thread too.
        // The Jobs tab is only brought forward for jobs that report steps (deploys, restarts,
        // scripts). Scans and the background heartbeat also run through here and must not yank the
        // operator away from what they are looking at.
        bool announced = false;
        var ui = new Progress<Action>(a =>
        {
            a();
            if (!announced && lines.Values.Any(l => l.Steps.Count > 0))
            {
                announced = true;
                JobStarted?.Invoke(job);
            }
        });
        IProgress<Action> uiPost = ui;
        Action<string> audit = Log.Write;

        // The error slot is a separate field rather than a T: a worker that throws has no
        // valid T to report, and manufacturing one by casting would break the moment the
        // job's result type was not RemoteOutcome.
        var report = new Progress<(FleetTarget Target, T? Result, Exception? Error)>(tuple =>
        {
            var (target, result, error) = tuple;
            var line = lines[target];
            var now = DateTime.Now;
            if (error is not null)
            {
                var msg = CimInventoryService.Clean(error);
                line.CloseOpenSteps("Stopped by an unexpected error: " + msg, "Not run: an earlier step failed with an error.", now);
                line.Complete("Failed", msg, null, now);
                target.Error = msg;
            }
            else
            {
                apply?.Invoke(target, result!);
                var c = toLine(target, result!);
                line.CloseOpenSteps("Did not report an ending.", "Not run.", now);
                line.Complete(c.Outcome, c.Detail, c.ExitCode, now);
            }
            job.Completed(line);
            // Every heartbeat would otherwise write a line into every machine's history file; the changes
            // that matter (came back, stopped answering) are recorded by ApplyQuick.
            if (hidden) return;
            RecordEvent(target, $"{kind}: {line.Outcome}" + (line.ExitCode is { } code ? $" (exit code {code})" : ""));
            if (ReferenceEquals(target, _selected)) RefreshTargetJobs();
            Raise(nameof(SelectedJobText));
            Raise(nameof(SelectedLineDetail));
        });
        IProgress<(FleetTarget, T?, Exception?)> reportPost = report;

        try
        {
            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Settings.MaxParallel),
                CancellationToken = ct
            };
            // Deliberately no ConfigureAwait(false) on this await: the continuation and the
            // finally block below touch UI-bound collections, so they must resume on the UI
            // thread. Only the worker bodies run on the pool.
            await Parallel.ForEachAsync(targets, opts, async (t, token) =>
            {
                var line = lines[t];

                if (t.IsLinux && !linux)
                {
                    uiPost.Report(() =>
                    {
                        line.Complete("Skipped",
                            $"{t.Name} is a Linux target. \"{kind}\" needs Windows (WinRM); on Linux targets only the quick check " +
                            "(online/offline and IP) is supported. Nothing was sent to it.", null, DateTime.Now);
                        job.Completed(line);
                        RecordEvent(t, $"{kind}: skipped (Linux target)");
                    });
                    return;
                }

                var rep = new StepReporter(line, kind, ui, audit);
                var gate = queuePerTarget ? Gate(t.Name) : null;
                bool held = false;
                try
                {
                    if (gate is not null)
                    {
                        if (!gate.Wait(0))
                        {
                            var owner = _gateOwner.TryGetValue(t.Name, out var o) ? o : "another job";
                            uiPost.Report(() => { line.WaitingFor = owner; RefreshActivity(); });
                            await gate.WaitAsync(token).ConfigureAwait(false);
                        }
                        held = true;
                        _gateOwner[t.Name] = kind;
                    }

                    uiPost.Report(() => { line.Begin(DateTime.Now); RefreshActivity(); });
                    try
                    {
                        var result = await work(t, new JobContext(rep, ui), token).ConfigureAwait(false);
                        reportPost.Report((t, result, null));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // One machine throwing must not abort the sweep for all the others.
                        reportPost.Report((t, default, ex));
                    }
                }
                finally
                {
                    if (held)
                    {
                        _gateOwner.TryRemove(t.Name, out _);
                        gate!.Release();
                    }
                }
            });

            job.State = JobState.Completed;
        }
        catch (OperationCanceledException)
        {
            job.State = JobState.Cancelled;
            var now = DateTime.Now;
            // Workers that were mid-flight or still waiting for a busy machine never reported an
            // ending; close their lines honestly instead of leaving "Running" on screen forever.
            foreach (var l in lines.Values.Where(l => !l.IsFinished))
            {
                l.Abandon(l.IsWaiting ? "Cancelled while waiting for another job on this machine." : "Cancelled before it finished.", now);
                job.Completed(l);
            }
            Log.Write($"{kind} cancelled after {job.Done} of {job.Total}.");
        }
        finally
        {
            clock.Stop();
            job.PropertyChanged -= OnJobChanged;
            job.Finished = DateTime.Now;
            if (job.State == JobState.Running) job.State = JobState.Completed;
            _running.Remove(job);
            cts.Dispose();
            RefreshActivity();
            // The heartbeat runs every few seconds when machines are offline; logging each pass buried
            // everything else in the Activity log. Other background jobs (automatic scans) still log.
            if (!hidden)
            {
                Log.Write($"{job.Kind} finished: {job.Summary} in {job.DurationText}.");
                Raise(nameof(SelectedJobText));
                Raise(nameof(SelectedLineDetail));
            }
            RaiseCounts();
        }
        return job;
    }

    /// <summary>Finished jobs only are pruned: a running one still has workers reporting into it.</summary>
    private void PruneJobs()
    {
        var oldBackground = Jobs.Where(j => j.IsBackground && !j.IsRunning).Skip(MaxBackgroundJobs).ToList();
        foreach (var j in oldBackground) Jobs.Remove(j);
        for (int i = Jobs.Count - 1; i >= 0 && Jobs.Count > 200; i--)
            if (!Jobs[i].IsRunning) Jobs.RemoveAt(i);
    }

    /// <summary>Cancels one running job. Lines already finished stay as they are; a command already
    /// running on a target, or a restart already issued, cannot be recalled.</summary>
    public void CancelJob(JobRecord job)
    {
        if (_running.TryGetValue(job, out var cts) && !cts.IsCancellationRequested)
        {
            cts.Cancel();
            StatusText = "Cancelling…";
        }
    }

    public void CancelAll()
    {
        foreach (var j in _running.Keys.ToList()) CancelJob(j);
    }

    /// <summary>Status line, progress bar and busy flag across every running job.</summary>
    private void RefreshActivity()
    {
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        Raise(nameof(IsBusy));
        Raise(nameof(NotBusy));
        if (_running.Count == 0) { Progress = 0; StatusText = "Ready"; return; }

        // Hidden jobs (the heartbeat) are not worth a status-bar flicker every few seconds.
        var jobs = _running.Keys.Where(j => !j.IsHidden).ToList();
        if (jobs.Count == 0) { Progress = 0; StatusText = "Ready"; return; }
        Progress = jobs.Average(j => j.Percent);
        int waiting = jobs.Sum(j => j.Lines.Count(l => l.IsWaiting));
        StatusText = (jobs.Count == 1 ? $"{jobs[0].Kind}: {jobs[0].Done} of {jobs[0].Total} done" : $"{jobs.Count} jobs running") +
                     (waiting > 0 ? $", {waiting} waiting on busy machines" : "");
    }

    // ---- small helpers -----------------------------------------------------------------------

    /// <summary>
    /// For work started without waiting for it (a scan from its dialog, a scan of machines just
    /// added). "_ = SomethingAsync()" discards the task, and with it any exception: a scan that threw
    /// after its job finished simply never rebuilt the Applications tab, with nothing on screen or in
    /// the log to say so. This awaits the task and reports a failure in both places.
    /// </summary>
    internal async void Observe(Task task, string what)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"{what} stopped with an error: {ex.Message}");
            Log.WriteBlock($"{what}: error detail", ex.ToString());
            Info($"{what} stopped with an error:\n\n{ex.Message}\n\nThe full detail is in fleet.log.");
        }
    }

    internal static void Info(string msg) =>
        MessageBox.Show(msg, "Mad Mooney's Magic Management Console TM", MessageBoxButton.OK, MessageBoxImage.Information);

    internal static bool Confirm(string msg) =>
        MessageBox.Show(msg, "Mad Mooney's Magic Management Console TM", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    internal static string NameList(IEnumerable<FleetTarget> targets, int max = 15)
    {
        var names = targets.Select(t => t.Name).ToList();
        var shown = string.Join(", ", names.Take(max));
        return names.Count > max ? $"{shown} … and {names.Count - max} more" : shown;
    }

    private void AddTargetInternal(FleetTarget t)
    {
        Targets.Add(t);
        _index[t.Name] = t;
    }

    private readonly Dictionary<string, FleetTarget> _index = new(StringComparer.OrdinalIgnoreCase);

    public FleetTarget? Find(string name) => _index.TryGetValue(name, out var t) ? t : null;

    public FleetTarget? AddTarget(string rawName, string group = "", string note = "", string mac = "", TargetKind kind = TargetKind.Windows)
    {
        var name = (rawName ?? "").Trim().ToUpperInvariant();
        if (!TargetStore.IsPlausibleName(name) || _index.ContainsKey(name)) return null;
        var t = new FleetTarget(name) { Group = group, Note = note, Mac = mac, Kind = kind };
        AddTargetInternal(t);
        return t;
    }

    public void SaveTargets()
    {
        TargetStore.Save(Targets);
        InventoryStore.Save(Targets);
    }

    public void SaveSettings() => SettingsStore.Save(Settings);

    /// <summary>
    /// A single ad hoc remote call outside the job engine, for asset-window reads (disk usage,
    /// profiles, pending file operations, an uninstall preview) rather than a sweep across
    /// targets. Deliberately does not touch IsBusy or the Jobs list - which also means nothing
    /// can cancel it, so it carries its own time limit. Without one, a machine that stopped
    /// answering mid-scan left the button waiting forever.
    /// </summary>
    public async Task<RemoteOutcome> RunSingleAsync(string computer, string script, object?[]? args)
    {
        int minutes = Timing.Current.RemoteActionTimeoutMinutes;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        try { return await _ps.RunAsync(computer, script, args, limit.Token); }
        catch (OperationCanceledException)
        {
            return new RemoteOutcome(computer, "Timed out",
                $"No answer within {minutes} minute(s); stopped waiting. The setting is under Settings > Timing.");
        }
    }
}

/// <summary>What a worker gets besides its target: the reporter for its steps, and the UI-thread
/// channel for applying results (rescans) to model objects it must not touch from the pool.</summary>
public sealed record JobContext(IStepReporter Rep, IProgress<Action> Ui);
