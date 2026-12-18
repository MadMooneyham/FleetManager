using System.Runtime.Versioning;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;

namespace FleetConsole.ViewModels;

/// <summary>
/// Every scan in one place. The operator picks the parts in the Scan dialog; each machine then
/// runs them as the steps of ONE job, in a fixed order, and a machine found unreachable by the
/// quick check or inventory skips the rest with the reason.
///
/// This replaced one job per part run back to back (the old full scan). That made every offline
/// machine wait out a timeout in every part - 30 s of inventory, then 20 s of WinRM connect for
/// each of software, updates and BitLocker - and held every machine's next part until the
/// slowest machine had finished the previous one.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    public RelayCommand ScanCommand { get; private set; } = null!;

    private void BuildScanCommands()
    {
        // Read-only, so nothing selected means every row shown, like the old scan commands.
        ScanCommand = new RelayCommand(() => ScanDialogFlow(Require(allIfNone: true)));
    }

    public void ScanDialogFlow(IReadOnlyList<FleetTarget> targets, string? header = null)
    {
        if (targets.Count == 0) return;
        int linux = targets.Count(t => t.IsLinux);
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        var dlg = new ScanDialog(
            header ?? $"Scan {targets.Count} machine(s)" + (SelectedRows.Count == 0 ? " (everything shown; nothing was selected)" : "") +
                      (linux > 0 ? $". {linux} Linux machine(s) get the quick check only." : "."),
            Settings.LastScanParts) { Owner = owner };
        if (dlg.ShowDialog() != true) return;

        Settings.LastScanParts = dlg.Parts;
        SaveSettings();
        Observe(ScanAsync(targets, dlg.Parts, dlg.SoftwareFilter), JobKind(dlg.Parts & ~ScanParts.Warranty));
    }

    // ---- thin entry points kept for the rest of the app ------------------------------------------

    public Task FullScanAsync(IReadOnlyList<FleetTarget> targets, bool background = false) =>
        ScanAsync(targets, ScanParts.Full, "", background);
    public Task InventoryAsync(IReadOnlyList<FleetTarget> targets) => ScanAsync(targets, ScanParts.Inventory);
    public Task ScanSoftwareAsync(IReadOnlyList<FleetTarget> targets, string filter) => ScanAsync(targets, ScanParts.Software, filter);

    /// <summary>
    /// Runs the chosen parts. Warranty is not an action on the machines (it asks Dell), so it runs
    /// after the job rather than as one of its steps. A scan that covers a full scan also looks up
    /// warranties that are due, as the full scan always has, and stamps LastFullScan.
    /// </summary>
    public async Task ScanAsync(IReadOnlyList<FleetTarget> targets, ScanParts parts, string softwareFilter = "", bool background = false)
    {
        if (targets.Count == 0 || parts == ScanParts.None) return;
        var onMachines = parts & ~ScanParts.Warranty;
        bool full = (parts & ScanParts.Full) == ScanParts.Full;

        if (onMachines == ScanParts.Quick) await QuickCheckAsync(targets, background);
        else if (onMachines != ScanParts.None) await ScanJobAsync(targets, onMachines, softwareFilter.Trim(), background);

        var windows = targets.Where(t => !t.IsLinux).ToList();
        if (parts.HasFlag(ScanParts.Warranty)) await LookUpWarrantyAsync(windows, onlyDue: false, interactive: !background);
        else if (full) await LookUpWarrantyAsync(windows, onlyDue: true, interactive: false);

        if (full)
        {
            // Stamped however each part came out: a machine that was off the whole time still had a
            // full scan attempted, and "never" should not linger just because it is down right now.
            var now = DateTime.Now;
            foreach (var t in targets) t.LastFullScan = now;
        }
        SaveTargets();
    }

    private static string JobKind(ScanParts parts) => parts switch
    {
        ScanParts.Full => "Full scan",
        ScanParts.Inventory => "Inventory",
        ScanParts.Software => "Software scan",
        ScanParts.Updates => "Update scan",
        ScanParts.BitLocker => "BitLocker status",
        ScanParts.InstalledUpdates => "Installed updates",
        ScanParts.Sessions => "Logged-on sessions",
        _ => "Scan"
    };

    private sealed record ScanResult(string Outcome, string Detail, string? Error);

    private async Task ScanJobAsync(IReadOnlyList<FleetTarget> targets, ScanParts parts, string filter, bool background)
    {
        // "Checking" is only a promise that a result is coming. Remember what each machine was, so
        // one that never gets its turn (a cancelled job) goes back to it instead of staying "Checking".
        var before = parts.HasFlag(ScanParts.Inventory)
            ? targets.Where(t => !t.IsLinux).ToDictionary(t => t, t => t.Status)
            : new Dictionary<FleetTarget, TargetStatus>();
        foreach (var t in before.Keys) t.Status = TargetStatus.Checking;

        var desc = ScanPartsInfo.Describe(parts) +
                   (parts.HasFlag(ScanParts.Software) && filter.Length > 0 ? $"; software matching *{filter}* (lookup only, not saved)" : "");

        await RunJobAsync(JobKind(parts), desc, targets,
            (t, ctx, ct) => ScanOneAsync(t, parts, filter, ctx, ct),
            (t, r) => new JobLine { Computer = t.Name, Outcome = r.Outcome, Detail = r.Detail },
            (t, r) =>
            {
                if (r.Error is not null) t.Error = r.Error;
                else if (r.Outcome == "OK") t.Error = "";
            },
            // Linux machines take part only when the quick check is one of the parts.
            linux: parts.HasFlag(ScanParts.Quick),
            background: background);

        foreach (var (t, was) in before)
            if (t.Status == TargetStatus.Checking) t.Status = was;

        // Once per scan rather than once per machine: the rollup is rebuilt from every snapshot.
        if (parts.HasFlag(ScanParts.Software) && filter.Length == 0) ReindexApps();
    }

    /// <summary>One machine's part of a scan. Runs on the pool: everything that touches a model
    /// object goes through ctx.Ui.</summary>
    private async Task<ScanResult> ScanOneAsync(FleetTarget t, ScanParts parts, string filter, JobContext ctx, CancellationToken ct)
    {
        var plan = ScanPartsInfo.All
            .Where(a => parts.HasFlag(a.Part) && a.Part != ScanParts.Warranty && (!t.IsLinux || a.Part == ScanParts.Quick))
            .ToList();
        var rep = ctx.Rep;
        rep.Plan(plan.Select(p => p.Label).ToList());

        var summary = new List<string>();
        var problems = new List<string>();
        string? unreachable = null;      // set once the machine is known not to answer; the rest is skipped
        string? unreachableOutcome = null;
        Reachability? reach = null;

        for (int i = 0; i < plan.Count; i++)
        {
            if (unreachable is not null) { rep.SkipRange(i, plan.Count - i, "Not run: " + unreachable); break; }
            var part = plan[i].Part;

            switch (part)
            {
                case ScanParts.Quick:
                {
                    var o = await rep.TrackAsync(i, async () =>
                    {
                        var r = await ReachabilityService.CheckAsync(t.Name, ct, t.Kind).ConfigureAwait(false);
                        reach = r;
                        var (outcome, detail) = QuickLine(t, r);
                        return new RemoteOutcome(t.Name, outcome, detail);
                    }).ConfigureAwait(false);
                    if (reach is { } got) ctx.Ui.Report(() => ApplyQuick(t, got));
                    summary.Add(o.Text);
                    if (reach is { } rr && !rr.Answered(t.Kind))
                    {
                        unreachable = rr.Ping ? "WinRM is not answering." : "the machine is not answering.";
                        unreachableOutcome = o.Result;
                    }
                    break;
                }

                case ScanParts.Inventory:
                {
                    InventoryOutcome? io = null;
                    var o = await rep.TrackAsync(i, async () =>
                    {
                        var inv = await CimInventoryService.GetAsync(t.Name, Credentials, ct).ConfigureAwait(false);
                        // Only on failure, and only if the quick check did not just probe it: the probe
                        // is what separates "off" from "up but WinRM is not answering" from "WinRM
                        // answers but refused us", and those send the operator to different places.
                        var probe = inv.Success ? (Reachability?)null
                                  : reach ?? await ReachabilityService.CheckAsync(t.Name, ct).ConfigureAwait(false);
                        io = new InventoryOutcome(inv, probe);
                        return inv.Success
                            ? new RemoteOutcome(t.Name, "OK", InventoryText(inv))
                            : new RemoteOutcome(t.Name, probe is { WinRm: true } ? "Failed" : probe is { Ping: true } ? "No WinRM" : "Offline",
                                                (inv.Error ?? "Unknown failure") + ProbeText(probe));
                    }).ConfigureAwait(false);
                    if (io is { } done) ctx.Ui.Report(() => ApplyInventory(t, done));
                    if (o.IsOk) summary.Add(FirstLineOf(o.Text));
                    else if (io?.Reach is { WinRm: false } r)
                    {
                        unreachable = r.Ping ? "WinRM is not answering." : "the machine is not answering.";
                        unreachableOutcome = o.Result;
                        summary.Add("Inventory: " + FirstLineOf(o.Text));
                    }
                    else problems.Add("Inventory: " + FirstLineOf(o.Text));
                    break;
                }

                case ScanParts.Software:
                {
                    List<InstalledApp>? apps = null;
                    var o = await rep.TrackAsync(i, async () =>
                    {
                        var raw = await _ps.RunAsync(t.Name, RemoteScripts.Software, new object?[] { filter }, ct).ConfigureAwait(false);
                        if (!raw.IsOk) return raw;
                        apps = ParseApps(raw.Text);
                        return raw with
                        {
                            Text = filter.Length == 0
                                ? $"{apps.Count} product(s); saved as this machine's snapshot."
                                : $"{apps.Count} product(s) matching *{filter}* (a lookup: the saved snapshot is unchanged)" +
                                  (apps.Count == 0 ? "." : ":" + Nl + string.Join(Nl, apps.Select(a => $"  {a.Name}  {a.Version}")))
                        };
                    }).ConfigureAwait(false);
                    // A filtered scan is a lookup, not an inventory: applying it would replace the
                    // machine's product list with a three-row subset, in memory and in the rollup.
                    if (apps is { } found && filter.Length == 0)
                    {
                        var taken = DateTime.Now;
                        ctx.Ui.Report(() =>
                        {
                            t.SetApps(found, taken);
                            if (Settings.SaveSoftwareSnapshots) AssetStore.SaveSoftware(t.Name, taken, found);
                            RecordEvent(t, $"Software scan: {found.Count} product(s).");
                        });
                    }
                    Note(o, "Software", FirstLineOf(o.Text));
                    break;
                }

                case ScanParts.Updates:
                case ScanParts.InstalledUpdates:
                {
                    bool available = part == ScanParts.Updates;
                    var source = available ? "Available" : "Installed";
                    List<UpdateRow>? rows = null;
                    var o = await rep.TrackAsync(i, async () =>
                    {
                        var raw = await _ps.RunAsync(t.Name, available ? RemoteScripts.UpdateScan : RemoteScripts.InstalledUpdates, null, ct).ConfigureAwait(false);
                        rows = raw.IsOk
                            ? ParseUpdates(t.Name, raw.Text, source)
                            : new() { new UpdateRow { Computer = t.Name, Source = source, Status = raw.Result, Title = FirstLineOf(raw.Text) } };
                        if (!raw.IsOk) return raw;
                        return raw with
                        {
                            Text = rows.Count == 0
                                ? (available ? "Up to date." : "None recorded.")
                                : $"{rows.Count} {(available ? "available" : "recently installed")}:" + Nl +
                                  string.Join(Nl, rows.Select(u => $"  {u.Kb}  {u.Title}"))
                        };
                    }).ConfigureAwait(false);
                    if (rows is { } list)
                        ctx.Ui.Report(() =>
                        {
                            ReplaceUpdateRows(t.Name, source, list);
                            if (available && o.IsOk) t.UpdatesAvailable = list.Count;
                        });
                    Note(o, available ? "Updates" : "Installed updates", FirstLineOf(o.Text));
                    break;
                }

                case ScanParts.BitLocker:
                {
                    var o = await rep.TrackAsync(i, () => _ps.RunAsync(t.Name, RemoteScripts.BitLockerStatus, null, ct)).ConfigureAwait(false);
                    if (o.Summary is { } s) ctx.Ui.Report(() => t.BitLocker = s);
                    Note(o, "BitLocker", o.IsOk ? $"BitLocker: {o.Summary}" : FirstLineOf(o.Text));
                    break;
                }

                case ScanParts.Sessions:
                {
                    var o = await rep.TrackAsync(i, () => _ps.RunAsync(t.Name, RemoteScripts.Quser, null, ct)).ConfigureAwait(false);
                    int n = Math.Max(0, o.Text.Split('\n').Count(l => l.Trim().Length > 0) - 1);
                    Note(o, "Sessions", o.IsOk ? (n == 0 ? "Nobody signed in." : $"{n} session(s) signed in.") : FirstLineOf(o.Text));
                    break;
                }
            }
        }

        if (unreachable is not null)
            return new ScanResult(unreachableOutcome ?? "Not reached", string.Join(Nl, summary), null);
        var detail = string.Join(Nl, summary.Concat(problems));
        if (problems.Count == 0) return new ScanResult("OK", detail, null);
        return new ScanResult(problems.Count == plan.Count ? "Failed" : "Errors", detail, problems[0]);

        // A remote part that could not reach the machine ends the scan for it; any other failure is
        // a problem with that part only.
        void Note(RemoteOutcome o, string label, string line)
        {
            if (o.IsOk) { summary.Add(line); return; }
            if (o.Result == "Not reached")
            {
                unreachable = "the machine stopped answering on WinRM.";
                unreachableOutcome = "Not reached";
            }
            problems.Add($"{label}: {line}");
        }
    }

    private static string InventoryText(InventoryResult inv) =>
        $"{inv.Os}  build {inv.Build}{Nl}{inv.Model}  s/n {inv.Serial}{Nl}{inv.Cpu}{Nl}" +
        $"IP {inv.Ip}  MAC {inv.Mac}{Nl}RAM {inv.RamGb} GB, system drive {inv.DiskFreeGb}/{inv.DiskSizeGb} GB free{Nl}" +
        $"Console user: {(string.IsNullOrWhiteSpace(inv.ConsoleUser) ? "(none)" : inv.ConsoleUser)}{Nl}" +
        $"Last boot {inv.LastBoot:yyyy-MM-dd HH:mm}" + (inv.FastStartup == true ? " (Fast Startup on: shutting down does not reset it)" : "") + Nl +
        $"Reboot pending: {(inv.PendingReboot == true ? "yes, " + inv.PendingRebootWhy : "no")}; last update {inv.LastUpdate}";

    private static string ProbeText(Reachability? r) => r is not { } p ? "" :
        $"{Nl}{Nl}Probe: ping {(p.Ping ? $"replied in {p.Ms} ms" : "no reply")}, port {ReachabilityService.WinRmPort} " +
        (p.WinRm ? "open, so WinRM is up but refused or failed the request." : "closed.");

    // ---- updates tab -----------------------------------------------------------------------------------

    private static List<UpdateRow> ParseUpdates(string computer, string text, string source)
    {
        var rows = new List<UpdateRow>();
        foreach (var line in text.Split('\n'))
        {
            var raw = line.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "Up to date.") continue;
            var p = raw.Split('\t');
            if (p.Length < 2) continue;
            rows.Add(new UpdateRow
            {
                Computer = computer, Source = source, Status = source, Kb = p[0], Title = p[1],
                Severity = p.Length > 2 ? p[2] : "", Date = p.Length > 3 ? p[3] : ""
            });
        }
        return rows;
    }

    /// <summary>
    /// Replaces one machine's rows of one kind. The tab used to be cleared at the start of every
    /// update scan, so scanning one machine threw away every other machine's results.
    /// </summary>
    private void ReplaceUpdateRows(string computer, string source, List<UpdateRow> rows)
    {
        for (int i = Updates.Count - 1; i >= 0; i--)
            if (Updates[i].Source == source && Updates[i].Computer.Equals(computer, StringComparison.OrdinalIgnoreCase))
                Updates.RemoveAt(i);
        if (rows.Count == 0 && source == "Available")
            Updates.Add(new UpdateRow { Computer = computer, Source = source, Status = "Up to date" });
        foreach (var r in rows) Updates.Add(r);
    }
}
