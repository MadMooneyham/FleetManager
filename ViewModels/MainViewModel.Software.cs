using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using Microsoft.Win32;

namespace FleetConsole.ViewModels;

/// <summary>
/// Software inventory and the fleet-wide application rollup — the patch-targeting half of
/// the tool. The rollup answers the question the grid cannot: which machines are behind on
/// which product, and can I select exactly those.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    public ObservableCollection<AppRollup> AppRollups { get; } = new();

    private AppRollup? _selectedRollup;
    public AppRollup? SelectedRollup
    {
        get => _selectedRollup;
        set
        {
            if (!Set(ref _selectedRollup, value)) return;
            RollupVersions.Clear();
            if (value is not null) foreach (var v in value.Versions) RollupVersions.Add(v);
            Raise(nameof(RollupHeading));
            SelectedRollupVersion = null;
        }
    }

    public ObservableCollection<AppVersionRow> RollupVersions { get; } = new();

    private AppVersionRow? _selectedRollupVersion;
    public AppVersionRow? SelectedRollupVersion
    {
        get => _selectedRollupVersion;
        set { if (Set(ref _selectedRollupVersion, value)) Raise(nameof(RollupMachinesText)); }
    }

    public string RollupHeading => _selectedRollup is null
        ? "Select a product to see its versions."
        : $"{_selectedRollup.Name} — {_selectedRollup.SpreadText} across {_selectedRollup.MachineCount} machine(s)" +
          (_selectedRollup.BehindCount > 0
              ? $", {_selectedRollup.BehindCount} behind " + (_selectedRollup.Latest is { } l ? $"the vendor's {l}" : $"the fleet's newest, {_selectedRollup.NewestVersion}")
              : _selectedRollup.Latest is { } cur ? $", all on the vendor's {cur} or newer" : "");

    public string RollupMachinesText => _selectedRollupVersion?.MachinesText ?? "";

    private string _appFilter = "";
    public string AppFilter
    {
        get => _appFilter;
        set { if (Set(ref _appFilter, value)) RebuildRollups(); }
    }

    private bool _onlySpread = true;
    /// <summary>
    /// On by default: shows only products needing a decision (versions differ across the fleet, or
    /// some are behind the vendor), which turns a list of two thousand products into a worklist.
    /// </summary>
    public bool OnlyVersionSpread
    {
        get => _onlySpread;
        set { if (Set(ref _onlySpread, value)) RebuildRollups(); }
    }

    private string _rollupSummary = "No software snapshots loaded yet.";
    public string RollupSummary { get => _rollupSummary; set => Set(ref _rollupSummary, value); }

    /// <summary>Every (machine, app) pair currently loaded. Rebuilt whenever a snapshot changes.</summary>
    private readonly List<(string Machine, InstalledApp App)> _appIndex = new();

    /// <summary>Reads saved snapshots off disk at startup so the rollup is useful immediately.</summary>
    public void LoadSavedSoftware()
    {
        _appIndex.Clear();
        int machines = 0;
        foreach (var t in Targets)
        {
            var (taken, apps) = AssetStore.LoadSoftware(t.Name);
            if (apps.Count == 0 && taken is null) continue;
            t.SetApps(apps, taken);
            foreach (var a in apps) _appIndex.Add((t.Name, a));
            machines++;
        }
        RebuildRollups();
        RefreshOutdated();
        if (machines > 0)
            Log.Write($"Loaded saved software snapshots for {machines} machine(s), {_appIndex.Count} product entries.");
    }

    // ---- vendor versions ---------------------------------------------------------------------------

    private Dictionary<string, VendorLatest> _vendorLatest = new();
    private bool _vendorChecking;

    public AsyncCommand CheckLatestCommand { get; private set; } = null!;

    private string _vendorStatus = "";
    public string VendorStatusText { get => _vendorStatus; private set => Set(ref _vendorStatus, value); }

    private void InitVendorVersions()
    {
        CheckLatestCommand = new AsyncCommand(() => RefreshVendorVersionsAsync(force: true));
        _vendorLatest = VendorVersionService.Load();
        UpdateVendorStatus();
        var oldest = _vendorLatest.Values.Select(v => v.Checked).DefaultIfEmpty(DateTime.MinValue).Min();
        // Only at startup and only when the cache is stale: a lookup is a request to each vendor.
        if (Settings.VendorVersionLookup && DateTime.Now - oldest > TimeSpan.FromHours(Timing.Current.VendorRecheckHours))
            Observe(RefreshVendorVersionsAsync(force: false), "Vendor version check");
    }

    public async Task RefreshVendorVersionsAsync(bool force)
    {
        if (_vendorChecking) return;
        if (!Settings.VendorVersionLookup)
        {
            if (force) Info("Vendor version lookups are turned off under Settings > General.");
            return;
        }
        _vendorChecking = true;
        SideStatus = $"Checking the current version of {VendorCatalog.All.Length} products with their vendors…";
        try
        {
            var fresh = await VendorVersionService.FetchAsync(CancellationToken.None);
            _vendorLatest = VendorVersionService.Merge(_vendorLatest, fresh);
            VendorVersionService.Save(_vendorLatest);
            var failed = fresh.Values.Where(v => v.Version is null).ToList();
            Log.Write($"Vendor versions: {fresh.Count - failed.Count} of {fresh.Count} feeds answered." +
                      (failed.Count > 0 ? " Failed: " + string.Join("; ", failed.Select(f => $"{Label(f.ProductId)} ({f.Error})")) : ""));
            RebuildRollups();
            RefreshOutdated();
            if (force && failed.Count > 0)
                Info("Some vendor feeds did not answer, so those products keep their last known version (or none):\n\n" +
                     string.Join("\n", failed.Select(f => $"  {Label(f.ProductId)}: {f.Error}")));
        }
        catch (Exception ex) { Log.Write("Vendor version check failed: " + ex.Message); if (force) Info("Vendor version check failed: " + ex.Message); }
        finally
        {
            _vendorChecking = false;
            SideStatus = "";
            UpdateVendorStatus();
        }

        static string Label(string id) => VendorCatalog.All.FirstOrDefault(p => p.Id == id)?.Label ?? id;
    }

    private void UpdateVendorStatus()
    {
        if (!Settings.VendorVersionLookup) { VendorStatusText = "Vendor versions: off (Settings > General)."; return; }
        var known = _vendorLatest.Values.Where(v => v.Version is not null).ToList();
        if (known.Count == 0) { VendorStatusText = "Vendor versions: not checked yet."; return; }
        var oldest = known.Min(v => v.Checked);
        int failing = _vendorLatest.Values.Count(v => v.Error is not null);
        VendorStatusText = $"Latest versions of {known.Count} of {VendorCatalog.All.Length} products from their vendors, checked {oldest:yyyy-MM-dd HH:mm}" +
                           (failing > 0 ? $"; {failing} feed(s) failed last time (see Activity)." : ".");
    }

    /// <summary>Each machine's products below the vendor's version, for the Apps behind column.</summary>
    private void RefreshOutdated()
    {
        bool any = Settings.VendorVersionLookup && _vendorLatest.Values.Any(v => v.Version is not null);
        foreach (var t in Targets)
            t.SetOutdated(any && (t.AppsTaken is not null || t.Apps.Count > 0) ? VendorCatalog.Outdated(t.Apps, _vendorLatest) : null);
        Raise(nameof(AppsBehindCount));
    }

    public int AppsBehindCount => Targets.Count(t => t.NeedsAppUpdates);

    private bool _reindexQueued;

    /// <summary>
    /// Coalesces rollup rebuilds. A deployment rescans each machine's software as that machine
    /// finishes, and rebuilding the whole rollup (and its grid) once per machine made a 100-machine
    /// deployment rebuild it 100 times. Queued at Background priority, any number of requests that
    /// arrive together become one rebuild.
    /// </summary>
    private void RequestReindex()
    {
        if (_reindexQueued) return;
        _reindexQueued = true;
        Application.Current.Dispatcher.BeginInvoke(() => { _reindexQueued = false; ReindexApps(); },
                                                   System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ReindexApps()
    {
        _appIndex.Clear();
        foreach (var t in Targets)
            foreach (var a in t.Apps)
                _appIndex.Add((t.Name, a));
        RebuildRollups();
        RefreshOutdated();
    }

    public void RebuildRollups()
    {
        var rows = _appIndex.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(_appFilter))
        {
            var f = _appFilter.Trim();
            rows = rows.Where(r => r.App.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
                                || r.App.Publisher.Contains(f, StringComparison.OrdinalIgnoreCase));
        }

        var all = AppRollup.Build(rows, Settings.VendorVersionLookup ? _vendorLatest : null);
        var shown = _onlySpread ? all.Where(r => r.NeedsAttention).ToList() : all;

        AppRollups.Clear();
        foreach (var r in shown) AppRollups.Add(r);
        SelectedRollup = null;

        int machinesCovered = _appIndex.Select(r => r.Machine).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int spread = all.Count(r => r.HasSpread);
        int behindVendor = all.Count(r => r.Latest is not null && r.BehindCount > 0);
        RollupSummary = _appIndex.Count == 0
            ? "No software snapshots yet — run a software scan, then come back."
            : $"{all.Count} products across {machinesCovered} machine(s). {spread} installed at more than one version" +
              (behindVendor > 0 ? $"; {behindVendor} behind the vendor's latest." : ".") +
              // Says when the tab last caught up, so "did that scan update it?" has an answer on screen.
              $" Rebuilt {DateTime.Now:HH:mm:ss}.";
    }

    /// <summary>Selects, in the main grid, the machines behind on the chosen product.</summary>
    public event Action<IReadOnlyList<FleetTarget>>? SelectionRequested;

    private void SelectMachines(IEnumerable<string> names)
    {
        var wanted = names.Distinct(StringComparer.OrdinalIgnoreCase)
                          .Select(Find)
                          .Where(t => t is not null)
                          .Cast<FleetTarget>()
                          .ToList();
        if (wanted.Count == 0) { Info("None of those machines are in the current list."); return; }

        // Clearing the filters first, otherwise the rows we are about to select may be hidden
        // and the operator sees a selection count that does not match what is on screen.
        Filter = "";
        OnlineOnly = false;
        SelectionRequested?.Invoke(wanted);
        Log.Write($"Selected {wanted.Count} machine(s) from the applications view.");
    }

    private void SelectBehindFlow()
    {
        if (_selectedRollup is null) { Info("Select a product first."); return; }
        var behind = _selectedRollup.MachinesBehind.ToList();
        if (behind.Count == 0)
        {
            Info($"Every machine with {_selectedRollup.Name} is on " +
                 (_selectedRollup.Latest is { } l ? $"the vendor's current {l} or newer." : $"{_selectedRollup.NewestVersion}, the newest in the fleet."));
            return;
        }
        SelectMachines(behind);
    }

    private void SelectVersionFlow()
    {
        if (_selectedRollupVersion is null) { Info("Select a version first."); return; }
        SelectMachines(_selectedRollupVersion.Machines);
    }

    private void SelectAllWithAppFlow()
    {
        if (_selectedRollup is null) { Info("Select a product first."); return; }
        SelectMachines(_selectedRollup.AllMachines);
    }

    private void ExportRollupFlow()
    {
        if (AppRollups.Count == 0) { Info("Nothing to export."); return; }
        var sfd = new SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv",
            FileName = $"applications-{DateTime.Now:yyyyMMdd-HHmm}.csv"
        };
        if (sfd.ShowDialog() != true) return;

        var sb = new StringBuilder("Product,Publisher,VendorLatest,Version,Standing,Machines,MachineList\n");
        foreach (var r in AppRollups)
            foreach (var v in r.Versions)
                sb.AppendLine(string.Join(',', Csv(r.Name), Csv(r.Publisher), Csv(r.LatestText), Csv(v.VersionText),
                                                Csv(v.Standing), v.Count.ToString(), Csv(v.MachinesText)));
        File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
        Log.Write($"Exported {AppRollups.Count} product rollups to {sfd.FileName}");
    }

    private static List<InstalledApp> ParseApps(string text)
    {
        var list = new List<InstalledApp>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split('\t');
            if (p.Length == 0 || string.IsNullOrWhiteSpace(p[0])) continue;
            list.Add(new InstalledApp
            {
                Name = p[0].Trim(),
                Version = p.Length > 1 ? p[1].Trim() : "",
                Publisher = p.Length > 2 ? p[2].Trim() : "",
                InstallDate = p.Length > 3 ? p[3].Trim() : "",
                RegistryKeyPath = p.Length > 4 ? p[4].Trim() : "",
                UninstallString = p.Length > 5 ? p[5].Trim() : "",
                QuietUninstallString = p.Length > 6 ? p[6].Trim() : ""
            });
        }
        return list;
    }
}
