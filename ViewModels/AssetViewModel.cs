using System.Collections;
using System.Runtime.Versioning;
using FleetConsole.Models;
using FleetConsole.Services;

namespace FleetConsole.ViewModels;

/// <summary>
/// View model behind one asset window. It owns no remoting of its own: every action delegates
/// to the main view model so a scan launched from here shows up in the same job list, obeys
/// the same one-job-at-a-time rule, and lands in the same history.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AssetViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    public AssetViewModel(MainViewModel main, FleetTarget target)
    {
        _main = main;
        Target = target;

        ReloadHistory();
        if (target.Apps.Count == 0 && target.AppsTaken is null)
        {
            var (taken, apps) = AssetStore.LoadSoftware(target.Name);
            if (apps.Count > 0 || taken is not null) target.SetApps(apps, taken);
        }

        // Anything the main window records for this machine appears here without a refresh.
        // Detached again in Detach(): the target outlives the window, and a handler left on it kept
        // every closed window alive and re-reading the history file on each new event.
        target.Recent.CollectionChanged += OnRecentChanged;

        QuickCheckCommand = new AsyncCommand(() => _main.QuickCheckAsync(One()), concurrent: true);
        ScanCommand       = new RelayCommand(() => _main.ScanDialogFlow(One(), $"Scan {Target.Name}"));
        ScanSoftwareCommand = new AsyncCommand(() => _main.ScanSoftwareAsync(One(), ""), concurrent: true);
        DellUpdateCommand   = new AsyncCommand(() => _main.DellUpdateFlowAsync(One()), concurrent: true);
        EnterWarrantyCommand = new RelayCommand(() => _main.EnterWarrantyByHand(Target));
        SendMessageCommand   = new RelayCommand(() => _main.SendMessageTo(Target));
        UninstallCommand  = new AsyncCommand(UninstallSelectedFlowAsync, concurrent: true);
        UninstallCheckedCommand = new AsyncCommand(UninstallCheckedFlowAsync, () => QueuedCount > 0, concurrent: true);
        CheckSelectedCommand = new RelayCommand(() => { foreach (var a in SelectedApps.OfType<InstalledApp>().ToList()) a.UninstallQueued = true; });
        ClearChecksCommand = new RelayCommand(() => { foreach (var a in Target.Apps.ToList()) a.UninstallQueued = false; }, () => QueuedCount > 0);
        Target.Apps.CollectionChanged += OnAppsListChanged;
        HookApps();

        ScanDiskCommand    = new AsyncCommand(ScanDiskFlowAsync, concurrent: true);
        CleanDiskCommand   = new AsyncCommand(CleanDiskFlowAsync, concurrent: true);
        ScanProfilesCommand   = new AsyncCommand(ScanProfilesFlowAsync, concurrent: true);
        RemoveProfilesCommand = new AsyncCommand(RemoveProfilesFlowAsync, concurrent: true);

        ScanPendingFileOpsCommand = new AsyncCommand(ScanPendingFileOpsFlowAsync, concurrent: true);

        ScanStartupCommand    = new AsyncCommand(ScanStartupFlowAsync, concurrent: true);
        DisableStartupCommand = new AsyncCommand(() => StartupActionFlowAsync("Disable"), concurrent: true);
        EnableStartupCommand  = new AsyncCommand(() => StartupActionFlowAsync("Enable"), concurrent: true);
        RemoveStartupCommand  = new AsyncCommand(() => StartupActionFlowAsync("Remove"), concurrent: true);

        RdpCommand        = new RelayCommand(() => Launch(t => LaunchService.RemoteDesktop(t)));
        PsSessionCommand  = new RelayCommand(() => Launch(t => LaunchService.PowerShellSession(t, _main.Credentials)));
        CompMgmtCommand   = new RelayCommand(() => Launch(LaunchService.ComputerManagement));
        ServicesCommand   = new RelayCommand(() => Launch(LaunchService.Services));
        EventViewerCommand= new RelayCommand(() => Launch(LaunchService.EventViewer));
        ShareCommand      = new RelayCommand(() => Launch(LaunchService.AdminShare));
        WakeCommand       = new RelayCommand(WakeFlow);

        RestartCommand    = new AsyncCommand(() => _main.PowerForAsync(One(), "Restart"), concurrent: true);
        ShutdownCommand   = new AsyncCommand(() => _main.PowerForAsync(One(), "Shutdown"), concurrent: true);
        AbortCommand      = new AsyncCommand(() => _main.PowerForAsync(One(), "Abort"), concurrent: true);

        ClearHistoryCommand = new RelayCommand(ClearHistoryFlow);
        CopyNameCommand     = new RelayCommand(() =>
        {
            try { System.Windows.Clipboard.SetText(Target.Name); } catch { }
        });
    }

    public FleetTarget Target { get; }

    private void OnRecentChanged(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => ReloadHistory();

    /// <summary>Called when the window closes.</summary>
    public void Detach()
    {
        Target.Recent.CollectionChanged -= OnRecentChanged;
        Target.Apps.CollectionChanged -= OnAppsListChanged;
        foreach (var a in _hooked) a.PropertyChanged -= OnAppChanged;
        _hooked.Clear();
    }
    public string WindowTitle => $"{Target.Name} — Mad Mooney's Magic Management Console TM";

    private List<FleetTarget> One() => new() { Target };

    private void Launch(Action<FleetTarget> act)
    {
        try
        {
            act(Target);
            _main.RecordEvent(Target, "Opened a session window.");
            ReloadHistory();
        }
        catch (Exception ex) { MainViewModel.Info($"{Target.Name}: {ex.Message}"); }
    }

    private void WakeFlow()
    {
        try
        {
            ReachabilityService.SendWakeOnLan(Target.Mac);
            _main.RecordEvent(Target, "Wake-on-LAN packet sent (local broadcast).");
            ReloadHistory();
        }
        catch (Exception ex) { MainViewModel.Info(ex.Message); }
    }

    // ---- history ------------------------------------------------------------------------

    public ObservableCollection<AssetEvent> History { get; } = new();

    public void ReloadHistory()
    {
        History.Clear();
        foreach (var e in AssetStore.LoadHistory(Target.Name)) History.Add(e);
        Raise(nameof(HistoryCountText));
    }

    public string HistoryCountText => History.Count == 0
        ? "No history recorded yet."
        : $"{History.Count} event(s), newest first.";

    private void ClearHistoryFlow()
    {
        if (!MainViewModel.Confirm($"Clear the recorded history for {Target.Name}?")) return;
        AssetStore.ClearHistory(Target.Name);
        Target.Recent.Clear();
        ReloadHistory();
    }

    // ---- software -------------------------------------------------------------------------

    private string _appFilter = "";
    public string AppFilter
    {
        get => _appFilter;
        set { if (Set(ref _appFilter, value)) { AppsView.Refresh(); Raise(nameof(AppSummary)); } }
    }

    private System.ComponentModel.ICollectionView? _appsView;
    public System.ComponentModel.ICollectionView AppsView
    {
        get
        {
            if (_appsView is not null) return _appsView;
            _appsView = System.Windows.Data.CollectionViewSource.GetDefaultView(Target.Apps);
            _appsView.Filter = o =>
            {
                if (string.IsNullOrWhiteSpace(_appFilter)) return true;
                if (o is not InstalledApp a) return false;
                return a.Name.Contains(_appFilter, StringComparison.OrdinalIgnoreCase)
                    || a.Publisher.Contains(_appFilter, StringComparison.OrdinalIgnoreCase)
                    || a.Version.Contains(_appFilter, StringComparison.OrdinalIgnoreCase)
                    || a.UninstallString.Contains(_appFilter, StringComparison.OrdinalIgnoreCase);
            };
            return _appsView;
        }
    }

    public string AppSummary
    {
        get
        {
            if (Target.Apps.Count == 0) return "No software snapshot yet — use Scan software.";
            int shown = AppsView.Cast<object>().Count();
            return shown == Target.Apps.Count
                ? $"{Target.Apps.Count} product(s), captured {Target.AppsTakenText}."
                : $"{shown} of {Target.Apps.Count} shown, captured {Target.AppsTakenText}.";
        }
    }

    public void RefreshAppSummary()
    {
        AppsView.Refresh();
        Raise(nameof(AppSummary));
    }

    /// <summary>Rows the operator has selected in the Software grid. Set by the view.</summary>
    public IList SelectedApps { get; set; } = new List<object>();

    // ---- the uninstall list (ticked products) -------------------------------------------------------

    private readonly List<InstalledApp> _hooked = new();
    private bool _rehookQueued;

    private void OnAppsListChanged(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // A scan replaces the list item by item; hook the products once the burst is over.
        if (_rehookQueued) return;
        _rehookQueued = true;
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() => { _rehookQueued = false; HookApps(); },
                                                                   System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>Listens to each product's tick box so the count and the button text follow it.</summary>
    private void HookApps()
    {
        foreach (var a in _hooked) a.PropertyChanged -= OnAppChanged;
        _hooked.Clear();
        foreach (var a in Target.Apps) { a.PropertyChanged += OnAppChanged; _hooked.Add(a); }
        RaiseQueue();
    }

    private void OnAppChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstalledApp.UninstallQueued)) RaiseQueue();
    }

    private void RaiseQueue()
    {
        Raise(nameof(QueuedCount)); Raise(nameof(HasQueue)); Raise(nameof(QueueButtonText)); Raise(nameof(QueueText));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public int QueuedCount => Target.Apps.Count(a => a.UninstallQueued);
    public bool HasQueue => QueuedCount > 0;
    public string QueueButtonText => QueuedCount == 0 ? "Uninstall checked..." : $"Uninstall checked ({QueuedCount})...";

    /// <summary>Names the ticked products, so ones hidden by the filter are still visible somewhere.</summary>
    public string QueueText
    {
        get
        {
            var names = Target.Apps.Where(a => a.UninstallQueued).Select(a => a.Name).ToList();
            if (names.Count == 0) return "";
            var shown = string.Join(", ", names.Take(6));
            return $"Checked for uninstall ({names.Count}): {shown}" + (names.Count > 6 ? $" and {names.Count - 6} more" : "");
        }
    }

    private Task UninstallSelectedFlowAsync() =>
        UninstallFlowAsync(SelectedApps.OfType<InstalledApp>().ToList(), "Select one or more products first.");

    private Task UninstallCheckedFlowAsync() =>
        UninstallFlowAsync(Target.Apps.Where(a => a.UninstallQueued).ToList(), "Tick the Remove box on one or more products first.");

    /// <summary>
    /// Ask the machine what it would run for each product, let the operator review and edit
    /// that, then run exactly the approved commands. The preview is a read; nothing is removed
    /// until the review dialog's Uninstall.
    /// </summary>
    private async Task UninstallFlowAsync(List<InstalledApp> apps, string nothingChosen)
    {
        if (apps.Count == 0) { MainViewModel.Info(nothingChosen); return; }
        // Snapshots saved before the key path was recorded load with it blank, and without it the
        // machine cannot be asked what it would run.
        if (apps.Any(a => a.RegistryKeyPath.Length == 0))
        {
            MainViewModel.Info("This product list was loaded from a snapshot saved by an older version, which did not record " +
                               "where each product's uninstall entry is. Scan this machine's software once (Scan, with " +
                               "Installed software ticked), then try again.");
            return;
        }

        // Each preview is its own WinRM connection (about two seconds), so a long list read one at a
        // time kept the operator waiting with nothing on screen. A few at once; four is well inside
        // the shells WinRM allows one user by default.
        var answers = new RemoteOutcome[apps.Count];
        using (var gate = new SemaphoreSlim(4))
            await Task.WhenAll(apps.Select(async (a, i) =>
            {
                await gate.WaitAsync();
                try
                {
                    answers[i] = await _main.RunSingleAsync(Target.Name, RemoteScripts.Uninstall,
                                                            new object?[] { a.RegistryKeyPath, true, true, "", 0, "" });
                }
                finally { gate.Release(); }
            }));

        var rows = new List<UninstallReviewRow>();
        var problems = new List<string>();
        for (int i = 0; i < apps.Count; i++)
        {
            var a = apps[i];
            var o = answers[i];
            if (o.Result is "Not reached" or "Timed out")
            {
                MainViewModel.Info($"{Target.Name} could not be asked for its uninstall commands: {o.Text}");
                return;
            }
            if (o.IsOk) rows.Add(new UninstallReviewRow(a.Name, a.RegistryKeyPath, o.Text.Trim(), o.Summary ?? ""));
            else problems.Add($"{a.Name}: {o.Text}");
        }
        if (problems.Count > 0)
            MainViewModel.Info($"Skipped {problems.Count} product(s) that have nothing to run:\n\n{string.Join("\n", problems)}");
        if (rows.Count == 0) return;

        var owner = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w.IsActive);
        var dlg = new Views.UninstallReviewDialog(Target.Name, rows) { Owner = owner };
        if (dlg.ShowDialog() != true) return;

        var chosen = rows.Where(r => !string.IsNullOrWhiteSpace(r.Command)).ToList();
        int timeout = Timing.Current.UninstallTimeoutMinutes;
        foreach (var r in chosen.Where(r => r.IsEdited))
            _main.Log.WriteBlock($"uninstall command edited on {Target.Name}: {r.Name}",
                                 $"proposed: {r.Proposed}{Environment.NewLine}approved: {r.Command.Trim()}");

        var job = await _main.RunStepsJobAsync("Uninstall software", $"{chosen.Count} product(s) on {Target.Name}", Target,
            chosen.Select(r => new MainViewModel.RemoteStep(
                $"Uninstall {r.Name}" + (r.IsEdited ? " (edited command)" : ""),
                RemoteScripts.Uninstall,
                new object?[]
                {
                    r.KeyPath, true, false, r.Command.Trim(), timeout,
                    r.IsEdited ? $"Command edited by the operator. Proposed was: {r.Proposed}" : r.Notes
                })).ToList());
        MainViewModel.Info($"Uninstall finished on {Target.Name}: {job.Summary}.\n\nPer-product exit codes and output are in the Jobs tab.");
        await _main.ScanSoftwareAsync(One(), "");
    }

    // ---- disk space -----------------------------------------------------------------------

    public ObservableCollection<DiskUsageRow> DiskUsage { get; } = new();

    private string _diskSummary = "Not scanned yet.";
    public string DiskSummary { get => _diskSummary; set => Set(ref _diskSummary, value); }

    private async Task ScanDiskFlowAsync()
    {
        var o = await _main.RunSingleAsync(Target.Name, RemoteScripts.DiskUsageScan, null);
        DiskUsage.Clear();
        if (!o.IsOk) { MainViewModel.Info($"{Target.Name}: {o.Text}"); return; }

        foreach (var raw in o.Text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split('\t');
            if (p.Length < 4) continue;
            long? size = long.TryParse(p[3], out var v) ? v : null;
            DiskUsage.Add(new DiskUsageRow { Label = p[0], Kind = p[1], Path = p[2], SizeBytes = size });
        }
        DiskSummary = o.Summary ?? "";
        _main.RecordEvent(Target, "Disk usage scanned.");
    }

    private async Task CleanDiskFlowAsync()
    {
        var chosen = DiskUsage.Where(d => d.IsSelected).ToList();
        if (chosen.Count == 0) { MainViewModel.Info("Select one or more items first."); return; }
        if (!MainViewModel.Confirm(
                $"Clean {chosen.Count} item(s) on {Target.Name}?\n\n{string.Join("\n", chosen.Select(d => d.Label))}\n\n" +
                "This deletes files. It does not touch anything outside the listed locations."))
            return;

        var job = await _main.RunStepsJobAsync("Disk clean", $"{chosen.Count} item(s) on {Target.Name}", Target,
            new[] { new MainViewModel.RemoteStep($"Clean: {string.Join(", ", chosen.Select(d => d.Label))}",
                                                 RemoteScripts.DiskClean, new object?[] { chosen.Select(d => d.Kind).ToArray() }) });
        if (job.Lines.Count == 0) return;
        MainViewModel.Info(job.Lines.FirstOrDefault()?.Detail ?? job.Summary);
        await ScanDiskFlowAsync();
    }

    // ---- user profiles ----------------------------------------------------------------------

    public ObservableCollection<UserProfileRow> Profiles { get; } = new();

    private string _profileSummary = "Not scanned yet.";
    public string ProfileSummary { get => _profileSummary; set => Set(ref _profileSummary, value); }

    private async Task ScanProfilesFlowAsync()
    {
        var o = await _main.RunSingleAsync(Target.Name, RemoteScripts.ListUserProfiles, null);
        Profiles.Clear();
        if (!o.IsOk) { MainViewModel.Info($"{Target.Name}: {o.Text}"); return; }

        foreach (var raw in o.Text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split('\t');
            if (p.Length < 6) continue;
            Profiles.Add(new UserProfileRow
            {
                Name = p[0],
                Sid = p[1],
                LocalPath = p[2],
                SizeBytes = long.TryParse(p[3], out var s) ? s : 0,
                LastUseText = p[4],
                Loaded = p[5].Equals("True", StringComparison.OrdinalIgnoreCase)
            });
        }
        ProfileSummary = o.Summary ?? "";
        _main.RecordEvent(Target, "User profiles listed.");
    }

    private async Task RemoveProfilesFlowAsync()
    {
        var chosen = Profiles.Where(p => p.IsSelected).ToList();
        if (chosen.Count == 0) { MainViewModel.Info("Select one or more profiles first."); return; }

        var loaded = chosen.Where(p => p.Loaded).ToList();
        if (loaded.Count > 0)
        {
            MainViewModel.Info($"{string.Join(", ", loaded.Select(p => p.Name))} " +
                                $"{(loaded.Count == 1 ? "is" : "are")} currently logged on. Sign out first.");
            return;
        }

        if (!MainViewModel.Confirm(
                $"Permanently remove {chosen.Count} user profile(s) from {Target.Name}?\n\n" +
                string.Join("\n", chosen.Select(p => $"{p.Name} ({p.SizeGb} GB)")) +
                "\n\nThis deletes each profile's files and registration. It cannot be undone."))
            return;

        var job = await _main.RunStepsJobAsync("Remove user profiles", $"{chosen.Count} profile(s) on {Target.Name}", Target,
            chosen.Select(p => new MainViewModel.RemoteStep($"Remove profile {p.Name} ({p.SizeGb} GB)",
                                                            RemoteScripts.RemoveUserProfile, new object?[] { p.Sid })).ToList());
        if (job.Lines.Count == 0) return;
        MainViewModel.Info($"Profile removal finished on {Target.Name}: {job.Summary}.\n\nPer-profile results are in the Jobs tab.");
        await ScanProfilesFlowAsync();
    }

    // ---- pending filesystem actions ------------------------------------------------------

    public ObservableCollection<PendingFileOpRow> PendingFileOps { get; } = new();

    private string _pendingFileOpsSummary = "Not scanned yet.";
    public string PendingFileOpsSummary { get => _pendingFileOpsSummary; set => Set(ref _pendingFileOpsSummary, value); }

    /// <summary>
    /// Re-reads the pending-reboot flag (an inventory, so the flag has exactly one definition) and,
    /// alongside it, the queued file operations. This tab's scan used to read only the file list,
    /// so the flag it sits under never changed however often it was run.
    /// </summary>
    private async Task ScanPendingFileOpsFlowAsync()
    {
        var inventory = _main.InventoryAsync(One());
        var o = await _main.RunSingleAsync(Target.Name, RemoteScripts.PendingFileOps, null);
        await inventory;
        PendingFileOps.Clear();
        if (!o.IsOk) { MainViewModel.Info($"{Target.Name}: {o.Text}"); return; }

        foreach (var raw in o.Text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split('\t');
            if (p.Length < 4) continue;
            PendingFileOps.Add(new PendingFileOpRow
            {
                Action = p[0],
                Source = p[1],
                Dest = p[2],
                SizeBytes = long.TryParse(p[3], out var v) ? v : null
            });
        }
        PendingFileOpsSummary = o.Summary ?? "";
        _main.RecordEvent(Target, "Pending file operations scanned.");
    }

    // ---- startup items -----------------------------------------------------------------------

    public ObservableCollection<StartupItem> StartupItems { get; } = new();

    private string _startupSummary = "Not scanned yet.";
    public string StartupSummary { get => _startupSummary; set => Set(ref _startupSummary, value); }

    private async Task ScanStartupFlowAsync()
    {
        var o = await _main.RunSingleAsync(Target.Name, RemoteScripts.StartupList, null);
        if (!o.IsOk) { MainViewModel.Info($"{Target.Name}: {o.Text}"); return; }

        StartupItems.Clear();
        foreach (var i in StartupItem.ParseAll(o.Text)) StartupItems.Add(i);

        // The script appends anything it could not read (a locked profile) after the count; show it.
        var notes = o.Summary is { } s && s.Contains("; ") ? " Note: " + s[(s.IndexOf("; ") + 2)..].Trim() + "." : "";
        StartupSummary = $"{StartupItems.Count} item(s), {StartupItems.Count(i => !i.Enabled)} disabled. Read {DateTime.Now:HH:mm:ss}.{notes}";
        _main.RecordEvent(Target, "Startup items listed.");
    }

    /// <summary>
    /// Enable, disable or remove the ticked items, as one job with a step per item. Disable and Enable
    /// are the reversible ones and only ask for a quick confirmation; Remove deletes the Run entry or
    /// file and says so plainly. Scheduled tasks are never removed from here.
    /// </summary>
    private async Task StartupActionFlowAsync(string action)
    {
        var ticked = StartupItems.Where(i => i.IsSelected).ToList();
        if (ticked.Count == 0) { MainViewModel.Info("Tick one or more startup items first."); return; }

        var chosen = action switch
        {
            "Disable" => ticked.Where(i => i.Enabled).ToList(),
            "Enable" => ticked.Where(i => !i.Enabled).ToList(),
            _ => ticked.Where(i => i.CanRemove).ToList()
        };
        var left = ticked.Count - chosen.Count;
        if (chosen.Count == 0)
        {
            MainViewModel.Info(action switch
            {
                "Disable" => "Everything ticked is already disabled.",
                "Enable" => "Everything ticked is already enabled.",
                _ => "Scheduled tasks are not removed from here. Disable them instead; that can be undone."
            });
            return;
        }

        var list = string.Join("\n", chosen.Take(12).Select(i => $"  {i.Name}   ({i.WhereText})")) + (chosen.Count > 12 ? $"\n  ... and {chosen.Count - 12} more" : "");
        var skipped = left > 0 ? $"\n\n{left} ticked item(s) are left out: " + (action == "Remove" ? "scheduled tasks are only ever disabled." : "already in that state.") : "";
        var ok = action switch
        {
            "Disable" => MainViewModel.Confirm($"Disable {chosen.Count} startup item(s) on {Target.Name}?\n\n{list}\n\nThey will not start at the next sign-in or boot. Anything already running keeps running. This can be undone with Enable, or from Task Manager.{skipped}"),
            "Enable" => MainViewModel.Confirm($"Enable {chosen.Count} startup item(s) on {Target.Name}?\n\n{list}{skipped}"),
            _ => MainViewModel.Confirm($"REMOVE {chosen.Count} startup item(s) from {Target.Name}?\n\n{list}\n\nThis deletes the Run entry or the file itself. It cannot be undone from here (the job output records what was removed). Disable is the reversible choice.{skipped}")
        };
        if (!ok) return;

        if (action == "Remove")
            _main.Log.WriteBlock($"startup items removed from {Target.Name}", string.Join(Environment.NewLine, chosen.Select(i => $"{i.WhereText}: {i.Name} = {i.Command}")));

        var job = await _main.RunStepsJobAsync("Startup items", $"{action.ToLowerInvariant()} {chosen.Count} item(s) on {Target.Name}", Target,
            chosen.Select(i => new MainViewModel.RemoteStep($"{action} {i.Name} ({i.WhereText})", RemoteScripts.StartupAct,
                                                            new object?[] { action, i.Kind, i.Location, i.Name, i.Sid })).ToList());
        if (job.Lines.Count == 0) return;
        _main.RecordEvent(Target, $"Startup items ({action.ToLowerInvariant()}): {string.Join(", ", chosen.Select(i => i.Name))} - {job.Summary}.");
        MainViewModel.Info($"{action} finished on {Target.Name}: {job.Summary}.\n\nPer-item results are in the Jobs tab.");
        await ScanStartupFlowAsync();
    }

    // ---- commands ---------------------------------------------------------------------------

    public AsyncCommand QuickCheckCommand { get; }
    public RelayCommand ScanCommand { get; }
    public AsyncCommand ScanSoftwareCommand { get; }
    public AsyncCommand DellUpdateCommand { get; }
    public RelayCommand EnterWarrantyCommand { get; }
    public RelayCommand SendMessageCommand { get; }
    public AsyncCommand UninstallCommand { get; }
    public AsyncCommand UninstallCheckedCommand { get; }
    public RelayCommand CheckSelectedCommand { get; }
    public RelayCommand ClearChecksCommand { get; }
    public AsyncCommand ScanDiskCommand { get; }
    public AsyncCommand CleanDiskCommand { get; }
    public AsyncCommand ScanProfilesCommand { get; }
    public AsyncCommand RemoveProfilesCommand { get; }
    public AsyncCommand ScanPendingFileOpsCommand { get; }
    public AsyncCommand ScanStartupCommand { get; }
    public AsyncCommand DisableStartupCommand { get; }
    public AsyncCommand EnableStartupCommand { get; }
    public AsyncCommand RemoveStartupCommand { get; }
    public RelayCommand RdpCommand { get; }
    public RelayCommand PsSessionCommand { get; }
    public RelayCommand CompMgmtCommand { get; }
    public RelayCommand ServicesCommand { get; }
    public RelayCommand EventViewerCommand { get; }
    public RelayCommand ShareCommand { get; }
    public RelayCommand WakeCommand { get; }
    public AsyncCommand RestartCommand { get; }
    public AsyncCommand ShutdownCommand { get; }
    public AsyncCommand AbortCommand { get; }
    public RelayCommand ClearHistoryCommand { get; }
    public RelayCommand CopyNameCommand { get; }
}
