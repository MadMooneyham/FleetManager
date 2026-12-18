using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;
using Microsoft.Win32;

namespace FleetConsole.ViewModels;

/// <summary>The command surface. Split from the engine above purely to keep files readable.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    // The two scans with keyboard shortcuts (F5, Shift+F5). Everything else is the Scan dialog.
    public AsyncCommand QuickCheckCommand { get; private set; } = null!;
    public AsyncCommand InventoryCommand { get; private set; } = null!;
    public RelayCommand SettingsCommand { get; private set; } = null!;
    public RelayCommand DiscoveryCommand { get; private set; } = null!;
    /// <summary>Raised when the network discovery window should be shown; the view owns the window.</summary>
    public event Action? OpenDiscoveryRequested;
    public RelayCommand AddTargetsCommand { get; private set; } = null!;
    public RelayCommand ImportCommand { get; private set; } = null!;
    public RelayCommand RemoveCommand { get; private set; } = null!;
    public RelayCommand EditCommand { get; private set; } = null!;
    public RelayCommand CopyNamesCommand { get; private set; } = null!;
    public RelayCommand ExportCommand { get; private set; } = null!;
    public RelayCommand CredentialCommand { get; private set; } = null!;
    public RelayCommand CancelCommand { get; private set; } = null!;
    public RelayCommand CancelJobCommand { get; private set; } = null!;

    public RelayCommand RdpCommand { get; private set; } = null!;
    public RelayCommand PsSessionCommand { get; private set; } = null!;
    public RelayCommand CompMgmtCommand { get; private set; } = null!;
    public RelayCommand ServicesCommand { get; private set; } = null!;
    public RelayCommand EventViewerCommand { get; private set; } = null!;
    public RelayCommand ShareCommand { get; private set; } = null!;
    public RelayCommand WakeCommand { get; private set; } = null!;

    public AsyncCommand PushCommand { get; private set; } = null!;
    public RelayCommand DeployCommand { get; private set; } = null!;
    public RelayCommand OpenPackagesFolderCommand { get; private set; } = null!;
    public AsyncCommand RunScriptCommand { get; private set; } = null!;
    public AsyncCommand RestartCommand { get; private set; } = null!;
    public AsyncCommand ShutdownCommand { get; private set; } = null!;
    public AsyncCommand AbortCommand { get; private set; } = null!;
    public AsyncCommand BitLockerSuspendCommand { get; private set; } = null!;
    public AsyncCommand BitLockerResumeCommand { get; private set; } = null!;

    public RelayCommand SaveScriptCommand { get; private set; } = null!;
    public RelayCommand DeleteScriptCommand { get; private set; } = null!;
    public RelayCommand ExportJobCommand { get; private set; } = null!;

    public RelayCommand OpenAssetCommand { get; private set; } = null!;
    public RelayCommand SelectBehindCommand { get; private set; } = null!;
    public RelayCommand SelectVersionCommand { get; private set; } = null!;
    public RelayCommand SelectAllWithAppCommand { get; private set; } = null!;
    public RelayCommand ExportRollupCommand { get; private set; } = null!;
    public RelayCommand ReloadSoftwareCommand { get; private set; } = null!;
    public RelayCommand<string> ColumnPresetCommand { get; private set; } = null!;
    public RelayCommand<string> FilterPresetCommand { get; private set; } = null!;

    private void BuildCommands()
    {
        QuickCheckCommand = new AsyncCommand(() => QuickCheckAsync(Require(allIfNone: true)), concurrent: true);
        InventoryCommand  = new AsyncCommand(() => InventoryAsync(Require(allIfNone: true)), concurrent: true);
        BuildScanCommands();
        BuildMessageCommands();
        BuildDellUpdateCommands();
        WarrantyExportCommand = new RelayCommand(ExportWarrantyWorksheetFlow);
        WarrantyImportCommand = new RelayCommand(ImportWarrantyWorksheetFlow);
        // One machine at a time: dates typed for one serial must never land on a whole selection.
        EnterWarrantyCommand  = new RelayCommand(() =>
        {
            var sel = Require();
            if (sel.Count == 1) EnterWarrantyByHand(sel[0]);
            else if (sel.Count > 1) Info("Enter warranty by hand works on one machine at a time. For several, use Scan > Warranty worksheet.");
        });
        SettingsCommand   = new RelayCommand(SettingsDialogFlow);
        DiscoveryCommand  = new RelayCommand(() => OpenDiscoveryRequested?.Invoke());

        AddTargetsCommand = new RelayCommand(AddTargetsDialogFlow);
        ImportCommand     = new RelayCommand(ImportFlow);
        RemoveCommand     = new RelayCommand(RemoveFlow);
        EditCommand       = new RelayCommand(EditFlow);
        CopyNamesCommand  = new RelayCommand(CopyNamesFlow);
        ExportCommand     = new RelayCommand(ExportFlow);
        CredentialCommand = new RelayCommand(CredentialFlow);
        CancelCommand     = new RelayCommand(CancelAll, () => IsBusy);
        CancelJobCommand  = new RelayCommand(() => { if (SelectedJob is { IsRunning: true } j) CancelJob(j); },
                                             () => SelectedJob is { IsRunning: true });

        RdpCommand         = new RelayCommand(() => ForEachWindow("Remote Desktop", WinOnly(LaunchService.RemoteDesktop)));
        // For a Linux target the session button opens SSH instead.
        PsSessionCommand   = new RelayCommand(() => ForEachWindow("a session",
                                 t => { if (t.IsLinux) LaunchService.Ssh(t); else LaunchService.PowerShellSession(t, Credentials); }));
        CompMgmtCommand    = new RelayCommand(() => ForEachWindow("Computer Management", WinOnly(LaunchService.ComputerManagement)));
        ServicesCommand    = new RelayCommand(() => ForEachWindow("Services", WinOnly(LaunchService.Services)));
        EventViewerCommand = new RelayCommand(() => ForEachWindow("Event Viewer", WinOnly(LaunchService.EventViewer)));
        ShareCommand       = new RelayCommand(() => ForEachWindow("Explorer", WinOnly(LaunchService.AdminShare)));
        WakeCommand        = new RelayCommand(WakeFlow);

        PushCommand             = new AsyncCommand(PushFlowAsync, concurrent: true);
        DeployCommand           = new RelayCommand(DeployDialogFlow);
        OpenPackagesFolderCommand = new RelayCommand(OpenPackagesFolderFlow);
        RunScriptCommand        = new AsyncCommand(RunScriptFlowAsync, concurrent: true);
        RestartCommand          = new AsyncCommand(() => PowerForAsync(Require(), "Restart"), concurrent: true);
        ShutdownCommand         = new AsyncCommand(() => PowerForAsync(Require(), "Shutdown"), concurrent: true);
        AbortCommand            = new AsyncCommand(() => PowerForAsync(Require(), "Abort"), concurrent: true);

        BitLockerSuspendCommand = new AsyncCommand(BitLockerSuspendFlowAsync, concurrent: true);
        BitLockerResumeCommand  = new AsyncCommand(BitLockerResumeFlowAsync, concurrent: true);

        SaveScriptCommand   = new RelayCommand(SaveScriptFlow);
        DeleteScriptCommand = new RelayCommand(DeleteScriptFlow);
        ExportJobCommand    = new RelayCommand(ExportJobFlow);

        OpenAssetCommand        = new RelayCommand(() => { if (SelectedTarget is { } t) OpenAssetRequested?.Invoke(t); });
        SelectBehindCommand     = new RelayCommand(SelectBehindFlow);
        SelectVersionCommand    = new RelayCommand(SelectVersionFlow);
        SelectAllWithAppCommand = new RelayCommand(SelectAllWithAppFlow);
        ExportRollupCommand     = new RelayCommand(ExportRollupFlow);
        ReloadSoftwareCommand   = new RelayCommand(() => { LoadSavedSoftware(); Log.Write("Reloaded software snapshots from disk."); });
        ColumnPresetCommand     = new RelayCommand<string>(ApplyColumnPreset);
        FilterPresetCommand     = new RelayCommand<string>(ApplyFilterPreset);
    }

    /// <summary>Raised when an asset window should be opened; the view owns window lifetime.</summary>
    public event Action<FleetTarget>? OpenAssetRequested;

    /// <summary>
    /// The at-a-glance counters double as filters. A number you cannot click through to the
    /// machines behind it is just decoration.
    /// </summary>
    private void ApplyFilterPreset(string? which)
    {
        OnlineOnly = false;
        Filter = "";
        _quickPredicate = which switch
        {
            "Online"  => t => t.Status == TargetStatus.Online,
            "Reboot"  => t => t.PendingReboot == true,
            "LowDisk" => t => t.DiskLow,
            "Updates" => t => t.UpdatesAvailable is > 0,
            "Stale"   => t => t.IsStale,
            "Warranty" => t => t.WarrantyExpired,
            "AppsBehind" => t => t.NeedsAppUpdates,
            _         => null
        };
        QuickFilterName = which is null or "All" ? "" : which;
        TargetsView.Refresh();
        RaiseCounts();
    }

    // ---- quick check ---------------------------------------------------------------------------

    public async Task QuickCheckAsync(IReadOnlyList<FleetTarget> targets, bool background = false)
    {
        if (targets.Count == 0) return;
        // Filled by the apply callback, which runs on the UI thread, and read after the job on it.
        var cameOnline = new List<FleetTarget>();
        // queuePerTarget: false — a ping and a port probe cannot get in the way of a job already
        // working on the machine, and probing a machine that is rebooting is the point.
        // linux: true — this is the one action Linux targets support.
        await RunJobAsync("Quick check", "ping + management port probe (WinRM for Windows, SSH for Linux)", targets,
            (t, ct) => ReachabilityService.CheckAsync(t.Name, ct, kind: t.Kind),
            (t, r) => { var (outcome, detail) = QuickLine(t, r); return new JobLine { Computer = t.Name, Outcome = outcome, Detail = detail }; },
            (t, r) =>
            {
                var was = t.Status;
                ApplyQuick(t, r);
                if (ShouldScanOnComeOnline(t, was)) cameOnline.Add(t);
            },
            // The heartbeat is the only background quick check, and it is hidden: see JobRecord.IsHidden.
            queuePerTarget: false, linux: true, background: background, hidden: background);

        // One scan for everything that came up in this sweep, not one job per machine: after a power
        // cut or a switch reboot a dozen machines can appear in the same pass. Not awaited, so the
        // heartbeat is free to carry on probing while the scan runs.
        if (cameOnline.Count > 0) Observe(ScanComeOnlineAsync(cameOnline), "Scan of machines that came online");
    }

    // ---- heartbeat schedule ---------------------------------------------------------------------------------

    /// <summary>
    /// Which machines the heartbeat should probe now. Two schedules: a machine believed to be down
    /// (Offline, or pinging without WinRM) is the one we are waiting to hear from, so it is probed on the
    /// short offline interval; everything else keeps the longer "due after" age.
    /// </summary>
    public List<FleetTarget> HeartbeatDue(DateTime now)
    {
        var onlineCutoff = now - TimeSpan.FromMinutes(Math.Max(1, Settings.HeartbeatAgeMinutes));
        var offlineCutoff = now - TimeSpan.FromSeconds(Timing.Current.HeartbeatOfflineSeconds);
        return Targets.Where(t => t.LastHeartbeat is null ||
                                  t.LastHeartbeat < (t.Status is TargetStatus.Offline or TargetStatus.NoWinRm ? offlineCutoff : onlineCutoff))
                      .ToList();
    }

    /// <summary>How often the heartbeat timer ticks: as often as the faster of the two schedules, so an
    /// offline machine is retried on time. Online machines still only come due after their own age.</summary>
    public TimeSpan HeartbeatTickInterval() => TimeSpan.FromSeconds(Math.Max(5, Math.Min(
        Math.Max(15, Settings.HeartbeatCheckSeconds), Timing.Current.HeartbeatOfflineSeconds)));

    // ---- scanning machines as they come online -------------------------------------------------------------

    /// <summary>Machines with a come-online scan waiting or running, so a machine seen coming up twice
    /// in quick succession is scanned once.</summary>
    private readonly HashSet<string> _onlineScanning = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when this quick-check result is a machine appearing that is worth scanning now: it was seen
    /// down (Offline, or pinging without WinRM) and is now answering, or it has never been scanned and
    /// is answering for the first time. Unknown to Online alone is not enough: after every restart of
    /// this app every machine is Unknown, and scanning the whole fleet each launch is not the point.
    /// </summary>
    private bool ShouldScanOnComeOnline(FleetTarget t, TargetStatus was)
    {
        if (t.IsLinux || t.Status != TargetStatus.Online) return false;
        bool cameBack = was is TargetStatus.Offline or TargetStatus.NoWinRm;
        bool firstTime = was == TargetStatus.Unknown && t.LastFullScan is null;
        if (!Settings.ScanOnComeOnline || !(cameBack || firstTime)) return false;

        // A machine that flaps should not be fully scanned on every reconnect.
        int cooldown = Timing.Current.ComeOnlineCooldownMinutes;
        if (cameBack && t.LastFullScan is { } last && DateTime.Now - last < TimeSpan.FromMinutes(cooldown)) return false;

        return _onlineScanning.Add(t.Name);
    }

    private async Task ScanComeOnlineAsync(List<FleetTarget> machines)
    {
        try
        {
            int settle = Timing.Current.ComeOnlineSettleSeconds;
            Log.Write($"{NameList(machines)} {(machines.Count == 1 ? "is" : "are")} answering after being down (or new): full scan in {settle}s.");
            if (settle > 0) await Task.Delay(TimeSpan.FromSeconds(settle));

            // Left alone if a job has taken the machine meanwhile: a restart or deployment rescans it itself.
            var go = machines.Where(m => !IsTargetBusy(m)).ToList();
            foreach (var m in go) RecordEvent(m, "Came online: full scan started automatically.");
            if (go.Count > 0) await FullScanAsync(go, background: true);
        }
        finally
        {
            foreach (var m in machines) _onlineScanning.Remove(m.Name);
        }
    }

    /// <summary>The outcome and one-line explanation of a probe, shared by the quick check job and
    /// the quick-check step of a scan.</summary>
    private static (string Outcome, string Detail) QuickLine(FleetTarget t, Reachability r) => t.IsLinux
        ? (r.Ping || r.Ssh ? "OK" : "Offline",
           (r.Ping ? $"Pings ({r.Ms} ms)." : "No ICMP reply.") + " " +
           (r.Ssh ? $"SSH answered on {ReachabilityService.SshPort}." : $"Nothing listening on SSH port {ReachabilityService.SshPort}.") +
           (r.Ip is null ? " The name did not resolve." : $" IP {r.Ip}."))
        : (r.WinRm ? "OK" : r.Ping ? "No WinRM" : "Offline",
           r.WinRm ? $"Online: WinRM answered on {ReachabilityService.WinRmPort}" + (r.Ms is { } m ? $", ping {m} ms." : ".")
           : r.Ping ? $"Pings ({r.Ms} ms) but nothing is listening on {ReachabilityService.WinRmPort}."
                    : (r.Ip is null ? "The name did not resolve." : "No ICMP reply and no WinRM port."));

    private void ApplyQuick(FleetTarget t, Reachability r)
    {
        var now = DateTime.Now;
        var was = t.Status;
        t.Status = r.ToStatus(t.Kind);
        t.PingMs = r.Ms;
        t.LastHeartbeat = now;
        // Only a change worth a line in the machine's history: it came back, or it stopped answering.
        if (was is TargetStatus.Offline or TargetStatus.NoWinRm && t.Status == TargetStatus.Online)
            RecordEvent(t, $"Came back online (was {(was == TargetStatus.Offline ? "offline" : "pinging without WinRM")}).");
        else if (was == TargetStatus.Online && t.Status is TargetStatus.Offline or TargetStatus.NoWinRm)
            RecordEvent(t, $"Stopped answering ({t.StatusText}).");
        if (t.IsLinux)
        {
            // The quick check is all there is for a Linux machine, so it is also what keeps
            // its "Checked" and age columns honest. The IP is only replaced by a machine
            // that actually answered; an offline one keeps what it last had, and only
            // falls back to what DNS says if it never had one.
            t.LastChecked = now;
            if (t.Os.Length == 0) t.Os = "Linux";
            if (r.Ip is not null && (r.Ping || r.Ssh || t.Ip.Length == 0)) t.Ip = r.Ip;
            if (r.Ping || r.Ssh) t.Error = "";
        }
        else
        {
            // Inventory reports the machine's own primary address and stays authoritative;
            // this only fills a blank.
            if (r.Ip is not null && t.Ip.Length == 0) t.Ip = r.Ip;
            if (r.WinRm) t.Error = "";
        }
    }

    // ---- inventory -------------------------------------------------------------------------------
    // Runs as a part of ScanAsync (MainViewModel.Scan.cs); InventoryAsync is a thin entry point there.

    /// <summary>Inventory plus, only when it failed, the probe that explains why.</summary>
    private sealed record InventoryOutcome(InventoryResult Inv, Reachability? Reach);

    private void ApplyInventory(FleetTarget t, InventoryOutcome o)
    {
        var r = o.Inv;
        t.LastChecked = DateTime.Now;
        if (o.Reach is { } reach) t.PingMs = reach.Ms;

        if (!r.Success)
        {
            t.Error = r.Error ?? "";
            // Classified from the probe we just took, not from a ping that may be hours old. WinRM
            // open but inventory failed (access denied, WMI broken) is an error on a reachable
            // machine, not "No WinRM": that would send the operator to check the listener.
            t.Status = o.Reach is { } p
                ? (p.WinRm ? TargetStatus.Error : p.Ping ? TargetStatus.NoWinRm : TargetStatus.Offline)
                : TargetStatus.Error;
            return;
        }
        t.Error = "";
        t.Status = TargetStatus.Online;
        t.Ip = r.Ip ?? "";
        if (!string.IsNullOrWhiteSpace(r.Mac)) t.Mac = r.Mac!;
        t.Os = r.Os ?? "";
        t.Build = r.Build ?? "";
        t.Model = r.Model ?? "";
        t.Serial = r.Serial ?? "";
        DropWarrantyIfSerialChanged(t);
        t.Cpu = r.Cpu ?? "";
        t.ConsoleUser = r.ConsoleUser ?? "";
        t.LastBoot = r.LastBoot;
        t.RamGb = r.RamGb;
        t.DiskFreeGb = r.DiskFreeGb;
        t.DiskSizeGb = r.DiskSizeGb;
        t.PendingReboot = r.PendingReboot;
        t.PendingRebootWhy = r.PendingRebootWhy ?? "";
        t.FastStartup = r.FastStartup;
        t.LastUpdate = r.LastUpdate ?? "";
        RaiseCounts();
    }

    // ---- generic PowerShell job -----------------------------------------------------------------

    /// <summary>One remote script per target, tracked as a single step so its duration, exit code
    /// and output are recorded the same way a multi-step job records them.</summary>
    private Task SimpleJobAsync(string kind, string description, string script,
                                Action<FleetTarget, RemoteOutcome>? apply,
                                object?[]? args = null, IReadOnlyList<FleetTarget>? explicitTargets = null,
                                string? stepTitle = null)
    {
        var targets = explicitTargets ?? Require();
        if (targets.Count == 0) return Task.CompletedTask;
        var titles = new[] { stepTitle ?? description };

        return RunJobAsync(kind, description, targets,
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                return await ctx.Rep.TrackAsync(0, () => _ps.RunAsync(t.Name, script, args, ct)).ConfigureAwait(false);
            },
            (t, o) => new JobLine { Computer = t.Name, Outcome = o.Result, Detail = o.Text, ExitCode = o.ExitCode },
            (t, o) =>
            {
                apply?.Invoke(t, o);
                if (o.Result == "Not reached" && t.Status == TargetStatus.Online)
                    t.Status = TargetStatus.NoWinRm;
                if (!o.IsOk) t.Error = o.Text;
            });
    }

    // ---- flows ------------------------------------------------------------------------------------

    private void AddTargetsDialogFlow()
    {
        var dlg = new AddTargetsDialog { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) return;

        var added = new List<FleetTarget>();
        foreach (var raw in dlg.Names.Split(new[] { '\r', '\n', ',', ';', ' ', '\t' },
                                            StringSplitOptions.RemoveEmptyEntries))
        {
            var t = AddTarget(raw, dlg.GroupName, dlg.NoteText, "", dlg.Kind ?? TargetKind.Windows);
            if (t is not null) added.Add(t);
        }

        if (added.Count == 0) { Info("Nothing added — the names were blank, invalid, or already in the list."); return; }
        SaveTargets();
        RaiseCounts();
        Log.Write($"Added {added.Count} target(s): {NameList(added)}");

        // The one unprompted scan in the whole app, and only over what was just added. A full
        // scan, not just a quick check, so a newly added machine shows up complete rather than
        // needing a second click before it is actually useful.
        if (Settings.InventoryOnAdd) Observe(FullScanAsync(added), "Full scan of the machines just added");
    }

    private void ImportFlow()
    {
        var ofd = new OpenFileDialog { Filter = "Text or CSV (*.txt;*.csv)|*.txt;*.csv|All files (*.*)|*.*" };
        if (ofd.ShowDialog() != true) return;

        var added = new List<FleetTarget>();
        try
        {
            // A CSV with a Name column keeps Group and Note; anything else is read as one
            // name per line, first column.
            var rows = TargetStore.ReadCsv(ofd.FileName);
            bool hasName = rows.Count > 0 && rows[0].ContainsKey("Name");
            if (hasName)
            {
                foreach (var r in rows)
                {
                    var t = AddTarget(r.GetValueOrDefault("Name", ""), r.GetValueOrDefault("Group", ""),
                                      r.GetValueOrDefault("Note", ""), r.GetValueOrDefault("MAC", ""),
                                      r.GetValueOrDefault("Type", "").Equals("Linux", StringComparison.OrdinalIgnoreCase) ? TargetKind.Linux : TargetKind.Windows);
                    if (t is not null) added.Add(t);
                }
            }
            else
            {
                foreach (var line in File.ReadAllLines(ofd.FileName))
                {
                    var first = TargetStore.SplitCsvLine(line).FirstOrDefault() ?? "";
                    if (first.Equals("Name", StringComparison.OrdinalIgnoreCase)) continue;
                    var t = AddTarget(first);
                    if (t is not null) added.Add(t);
                }
            }
        }
        catch (Exception ex) { Info($"Could not read that file: {ex.Message}"); return; }

        SaveTargets();
        RaiseCounts();
        Log.Write($"Imported {added.Count} target(s) from {ofd.FileName}");
        if (added.Count > 0 && Settings.InventoryOnAdd) Observe(FullScanAsync(added), "Full scan of the machines just imported");
    }

    private void RemoveFlow()
    {
        var sel = Require();
        if (sel.Count == 0) return;
        if (sel.Count > 1 && !Confirm($"Remove {sel.Count} targets from the list?")) return;
        foreach (var t in sel) { Targets.Remove(t); _index.Remove(t.Name); }
        SaveTargets();
        SaveWarranty();   // otherwise a machine later added under the same name would pick the record back up
        RaiseCounts();
        Log.Write($"Removed {sel.Count} target(s).");
    }

    private void EditFlow()
    {
        var sel = Require();
        if (sel.Count == 0) return;
        var groups = sel.Select(t => t.Group).Distinct().ToList();
        var dlg = new AddTargetsDialog
        {
            Owner = Application.Current.MainWindow,
            EditOnly = true,
            GroupName = groups.Count == 1 ? groups[0] : "",
            NoteText = sel.Count == 1 ? sel[0].Note : "",
            Header = sel.Count == 1 ? $"Editing {sel[0].Name}."
                                    : $"Editing {sel.Count} targets. Blank fields are left unchanged."
        };
        var kinds = sel.Select(t => t.Kind).Distinct().ToList();
        if (kinds.Count == 1) dlg.Kind = kinds[0]; else dlg.OfferKeepKind = true;
        if (dlg.ShowDialog() != true) return;

        foreach (var t in sel)
        {
            if (dlg.Kind is { } k) t.Kind = k;
            if (sel.Count == 1 || !string.IsNullOrWhiteSpace(dlg.GroupName)) t.Group = dlg.GroupName;
            if (sel.Count == 1 || !string.IsNullOrWhiteSpace(dlg.NoteText)) t.Note = dlg.NoteText;
        }
        SaveTargets();
        TargetsView.Refresh();
    }

    private void CopyNamesFlow()
    {
        var sel = Require();
        if (sel.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, sel.Select(t => t.Name)));
            Log.Write($"Copied {sel.Count} name(s) to the clipboard.");
        }
        catch (Exception ex) { Info($"Clipboard unavailable: {ex.Message}"); }
    }

    private void WakeFlow()
    {
        var sel = Require();
        if (sel.Count == 0) return;
        int sent = 0;
        foreach (var t in sel)
        {
            try { ReachabilityService.SendWakeOnLan(t.Mac); sent++; t.AddRecent("Wake-on-LAN packet sent."); }
            catch (Exception ex) { t.AddRecent($"Wake-on-LAN: {ex.Message}"); Log.Write($"{t.Name}: {ex.Message}"); }
        }
        // Worth saying plainly: a magic packet is a subnet broadcast and will not cross a
        // router unless directed broadcasts are enabled there.
        Log.Write($"Wake-on-LAN sent for {sent} of {sel.Count} target(s), local broadcast only.");
    }

    private static Action<FleetTarget> WinOnly(Action<FleetTarget> act) => t =>
    {
        if (t.IsLinux) throw new InvalidOperationException("this is a Linux target; this tool is Windows-only.");
        act(t);
    };

    private void ForEachWindow(string what, Action<FleetTarget> act)
    {
        var sel = Require();
        if (sel.Count == 0) return;
        if (sel.Count > 4 && !Confirm($"Open {what} for {sel.Count} targets? That is {sel.Count} windows.")) return;
        foreach (var t in sel)
        {
            try { act(t); t.AddRecent($"Opened {what}."); }
            catch (Exception ex) { Info($"{t.Name}: {ex.Message}"); }
        }
    }

    private void CredentialFlow()
    {
        var dlg = new CredentialDialog { Owner = Application.Current.MainWindow, UserName = Credentials.DisplayName };
        var ok = dlg.ShowDialog();
        if (ok != true) { Credentials.Clear(); }
        else if (dlg.ClearRequested) { Credentials.Clear(); }
        else if (dlg.SecurePassword is { Length: > 0 }) { Credentials.Set(dlg.UserName, dlg.SecurePassword); }
        Raise(nameof(CredentialText));
        Log.Write($"WinRM and SMB actions now run as {Credentials.DisplayName}.");
    }

    public string CredentialText => $"Run as: {Credentials.DisplayName}";

    // ---- settings ---------------------------------------------------------------------------

    private void SettingsDialogFlow()
    {
        var dlg = new SettingsDialog(Settings) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) return;

        dlg.ApplyTo(Settings);
        ApplySettingsChange();
        Log.Write("Settings updated.");
    }

    // ---- BitLocker -------------------------------------------------------------------------------

    private Task BitLockerResumeFlowAsync()
    {
        var sel = Require();
        if (sel.Count == 0) return Task.CompletedTask;
        if (!Confirm($"Resume BitLocker protection on the OS volume of {sel.Count} target(s)?\n\n{NameList(sel)}"))
            return Task.CompletedTask;
        return SimpleJobAsync("BitLocker resume", "Resume-BitLocker on the OS volume", RemoteScripts.BitLockerResume,
            (t, o) => { if (!string.IsNullOrEmpty(o.Summary)) t.BitLocker = o.Summary; }, null, sel);
    }
}
