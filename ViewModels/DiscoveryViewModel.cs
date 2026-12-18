using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Windows.Data;
using FleetConsole.Models;
using FleetConsole.Services;
using Microsoft.Win32;

namespace FleetConsole.ViewModels;

/// <summary>
/// The network discovery section: scan the subnets the operator names, list what answered, mark what
/// is already a target, and add the rest. Deliberately outside the job engine - a discovery scan is
/// not an action on targets, so it has its own progress and its own cancel, and it can run alongside
/// anything else.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DiscoveryViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _cts;

    /// <summary>What each target's NAME resolved to at the start of the last scan. A machine can be
    /// in the list under its name without ever having had an IP recorded, so DNS is the only way to
    /// recognise it by address.</summary>
    private Dictionary<string, string> _resolved = new(StringComparer.OrdinalIgnoreCase);

    public DiscoveryViewModel(MainViewModel main)
    {
        _main = main;
        SubnetsText = main.Settings.DiscoverySubnets;
        PortsText = string.IsNullOrWhiteSpace(main.Settings.DiscoveryPorts) ? DiscoveryService.DefaultPortsText : main.Settings.DiscoveryPorts;

        ResultsView = CollectionViewSource.GetDefaultView(Results);
        ResultsView.SortDescriptions.Add(new SortDescription(nameof(DiscoveryRow.IpValue), ListSortDirection.Ascending));
        ResultsView.Filter = o => !_hideAdded || o is DiscoveryRow { IsAdded: false };

        // Marks follow the list: add or remove a target anywhere and the rows update.
        main.Targets.CollectionChanged += (_, _) => MarkAll();

        ScanCommand = new AsyncCommand(ScanAsync, () => !IsScanning);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsScanning);
        UseLocalCommand = new RelayCommand(UseLocalSubnets);
        SelectNewCommand = new RelayCommand(SelectNew);
        AddSelectedCommand = new RelayCommand(AddSelected);
        ExportCommand = new RelayCommand(Export);
        ClearCommand = new RelayCommand(() => { Results.Clear(); StatusText = "Cleared."; UpdateSummary(); }, () => !IsScanning);
    }

    public ObservableCollection<DiscoveryRow> Results { get; } = new();
    public ICollectionView ResultsView { get; }

    /// <summary>Rows selected in the grid. Set by the view; the grid's SelectedItems is not bindable.</summary>
    public IList SelectedRows { get; set; } = new List<object>();
    /// <summary>Raised when "select all new" is clicked, so the view can select them in the grid.</summary>
    public event Action<IReadOnlyList<DiscoveryRow>>? SelectionRequested;

    public AsyncCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand UseLocalCommand { get; }
    public RelayCommand SelectNewCommand { get; }
    public RelayCommand AddSelectedCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand ClearCommand { get; }

    // ---- inputs ----------------------------------------------------------------------------------

    private string _subnets = "";
    public string SubnetsText { get => _subnets; set => Set(ref _subnets, value); }

    private string _ports = "";
    public string PortsText { get => _ports; set => Set(ref _ports, value); }

    private string _group = "";
    public string GroupText { get => _group; set => Set(ref _group, value); }

    private bool _fullNames;
    /// <summary>Add machines under their full DNS name instead of the short one.</summary>
    public bool UseFullNames { get => _fullNames; set => Set(ref _fullNames, value); }

    private int _addAs;
    /// <summary>0 = decide from the guess, 1 = Windows, 2 = Linux.</summary>
    public int AddAsIndex { get => _addAs; set => Set(ref _addAs, value); }

    private bool _hideAdded;
    public bool HideAdded
    {
        get => _hideAdded;
        set { if (Set(ref _hideAdded, value)) ResultsView.Refresh(); }
    }

    // ---- state -------------------------------------------------------------------------------------

    private bool _scanning;
    public bool IsScanning
    {
        get => _scanning;
        private set { if (Set(ref _scanning, value)) { Raise(nameof(NotScanning)); System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    }
    public bool NotScanning => !_scanning;

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private string _status = "Enter the subnets to scan, then Scan.";
    public string StatusText { get => _status; private set => Set(ref _status, value); }

    private string _summary = "";
    public string SummaryText { get => _summary; private set => Set(ref _summary, value); }

    private void UpdateSummary()
    {
        int added = Results.Count(r => r.IsAdded);
        SummaryText = Results.Count == 0 ? "" : $"{Results.Count} found: {Results.Count - added} new, {added} already in the list.";
    }

    // ---- scanning ------------------------------------------------------------------------------------

    private void UseLocalSubnets()
    {
        var local = DiscoveryService.LocalSubnets();
        if (local.Count == 0) { MainViewModel.Info("This machine has no network address to take a subnet from."); return; }
        SubnetsText = string.Join(Environment.NewLine, local);
    }

    private async Task ScanAsync()
    {
        var parse = DiscoveryService.ParseTargets(SubnetsText);
        if (parse.Errors.Count > 0) { MainViewModel.Info("Cannot scan yet:\n\n" + string.Join("\n", parse.Errors)); return; }
        if (parse.Addresses.Count == 0) { MainViewModel.Info("Enter at least one subnet, range or address.\n\nFor example:\n192.168.1.0/24\n10.0.0.1-10.0.0.50\n10.0.0.5-60"); return; }
        var ports = DiscoveryService.ParsePorts(PortsText, out var portError);
        if (ports is null) { MainViewModel.Info(portError ?? "Bad port list."); return; }

        int total = parse.Addresses.Count;
        if (total > 1024 && !MainViewModel.Confirm(
                $"This probes {total:n0} addresses" + (ports.Count > 0 ? $" on {ports.Count} port(s) each" : "") +
                ". It makes a lot of connection attempts and can take a while.\n\nScan only networks you are responsible for. Continue?"))
            return;

        _main.Settings.DiscoverySubnets = SubnetsText;
        _main.Settings.DiscoveryPorts = PortsText;
        _main.SaveSettings();

        Results.Clear();
        UpdateSummary();
        IsScanning = true;
        Progress = 0;
        StatusText = "Looking up the machines already in the list…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        int done = 0;
        var started = DateTime.Now;

        // Created on the UI thread, so each callback lands there: worker threads never touch Results.
        var found = new Progress<DiscoveredHost>(h =>
        {
            var row = new DiscoveryRow(h);
            // The index is rebuilt whenever the list changes (MarkAll), not once per host found:
            // a /16 can find thousands of hosts, each of which used to re-walk the whole list.
            row.AddedAs = FindExisting(row, _index ??= BuildIndex());
            Results.Add(row);
            UpdateSummary();
        });
        var tick = new Progress<int>(d =>
        {
            Progress = 100.0 * d / total;
            StatusText = $"Scanned {d:n0} of {total:n0} addresses, {Results.Count} found…";
        });
        IProgress<DiscoveredHost> foundPost = found;
        IProgress<int> tickPost = tick;

        try
        {
            await ResolveTargetNamesAsync(ct);
            MarkAll();
            StatusText = $"Scanning {total:n0} addresses…";

            var timing = Timing.Current;
            var probe = new ProbeOptions(timing.DiscoveryPingMs, timing.DiscoveryPortMs, timing.DiscoveryDnsMs);
            var opts = new ParallelOptions { MaxDegreeOfParallelism = timing.DiscoveryParallel, CancellationToken = ct };
            // No ConfigureAwait(false): the code after this touches UI-bound collections.
            await Parallel.ForEachAsync(parse.Addresses, opts, async (value, token) =>
            {
                try
                {
                    var host = await DiscoveryService.ProbeAsync(DiscoveryService.FromUInt(value), ports, probe, token).ConfigureAwait(false);
                    if (host is not null) foundPost.Report(host);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* one address misbehaving must not end the sweep */ }

                var d = Interlocked.Increment(ref done);
                if (d % 8 == 0 || d == total) tickPost.Report(d);
            });

            Progress = 100;
            StatusText = $"Done: {total:n0} addresses in {(DateTime.Now - started).TotalSeconds:0}s, {Results.Count} found.";
            _main.Log.Write($"Network discovery: {total:n0} address(es) scanned, {Results.Count} found.");
        }
        catch (OperationCanceledException)
        {
            StatusText = $"Cancelled after {done:n0} of {total:n0} addresses; {Results.Count} found so far.";
        }
        finally
        {
            IsScanning = false;
            _cts?.Dispose();
            _cts = null;
            UpdateSummary();
        }
    }

    public void CancelScan() => _cts?.Cancel();

    private async Task ResolveTargetNamesAsync(CancellationToken ct)
    {
        var names = _main.Targets.Select(t => t.Name).Where(n => !IPAddress.TryParse(n, out _)).ToList();
        var map = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(names, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (n, token) =>
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(n, token).WaitAsync(TimeSpan.FromMilliseconds(Timing.Current.DiscoveryDnsMs), token).ConfigureAwait(false);
                var v4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (v4 is not null) map[n] = v4.ToString();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { /* a name that does not resolve just cannot be matched by address */ }
        });
        _resolved = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
    }

    // ---- recognising what is already in the list -------------------------------------------------

    private sealed class ExistingIndex
    {
        public readonly Dictionary<string, string> ByIp = new();
        public readonly Dictionary<string, string> ByMac = new();
        public readonly Dictionary<string, string> ByName = new(StringComparer.OrdinalIgnoreCase);
    }

    private static string Hex(string mac) => new(mac.Where(Uri.IsHexDigit).ToArray());

    private static string FirstLabel(string name) { var d = name.IndexOf('.'); return d > 0 ? name[..d] : name; }

    private ExistingIndex BuildIndex()
    {
        var ix = new ExistingIndex();
        foreach (var t in _main.Targets)
        {
            ix.ByName.TryAdd(t.Name, t.Name);
            if (IPAddress.TryParse(t.Name, out _)) ix.ByIp.TryAdd(t.Name, t.Name);
            else ix.ByName.TryAdd(FirstLabel(t.Name), t.Name);
            if (!string.IsNullOrWhiteSpace(t.Ip)) ix.ByIp.TryAdd(t.Ip, t.Name);
            if (_resolved.TryGetValue(t.Name, out var ip)) ix.ByIp.TryAdd(ip, t.Name);
            var mac = Hex(t.Mac ?? "");
            if (mac.Length == 12) ix.ByMac.TryAdd(mac.ToUpperInvariant(), t.Name);
        }
        return ix;
    }

    /// <summary>The name of the list entry this host is, matched by address, then MAC, then DNS name
    /// (full or short). Blank if it is not in the list.</summary>
    private static string FindExisting(DiscoveryRow r, ExistingIndex ix)
    {
        if (ix.ByIp.TryGetValue(r.Ip, out var n)) return n;
        var mac = Hex(r.Mac);
        if (mac.Length == 12 && ix.ByMac.TryGetValue(mac.ToUpperInvariant(), out n)) return n;
        if (r.Name.Length > 0)
        {
            if (ix.ByName.TryGetValue(r.Name, out n)) return n;
            if (ix.ByName.TryGetValue(FirstLabel(r.Name), out n)) return n;
        }
        return "";
    }

    /// <summary>Re-evaluates every row against the current list. Called when targets are added or
    /// removed and when the window is brought forward (inventory may have filled in addresses).</summary>
    private ExistingIndex? _index;

    public void MarkAll()
    {
        var ix = _index = BuildIndex();
        foreach (var r in Results) r.AddedAs = FindExisting(r, ix);
        UpdateSummary();
        if (_hideAdded) ResultsView.Refresh();
    }

    // ---- adding ----------------------------------------------------------------------------------------

    private void SelectNew() =>
        SelectionRequested?.Invoke(ResultsView.Cast<DiscoveryRow>().Where(r => !r.IsAdded).ToList());

    /// <summary>The type to add a host as: what the operator forced (1 Windows, 2 Linux), otherwise what
    /// the guess says, or null when it cannot tell - those are skipped rather than added as the wrong thing.</summary>
    public static TargetKind? KindFor(DiscoveryRow r, int addAsIndex) => addAsIndex switch
    {
        1 => TargetKind.Windows,
        2 => TargetKind.Linux,
        _ => r.Guess switch { "Windows" => TargetKind.Windows, "Linux/Unix" => TargetKind.Linux, _ => null }
    };

    private string NameFor(DiscoveryRow r) => (_fullNames ? r.Name.ToUpperInvariant() : r.ShortName) is { Length: > 0 } n ? n : r.Ip;

    private void AddSelected()
    {
        var rows = SelectedRows.OfType<DiscoveryRow>().ToList();
        var already = rows.Where(r => r.IsAdded).ToList();
        rows = rows.Where(r => !r.IsAdded).ToList();
        if (rows.Count == 0)
        {
            MainViewModel.Info(already.Count > 0
                ? "Everything selected is already in the list."
                : "Select one or more hosts first. \"Select all new\" picks every host that is not in the list yet.");
            return;
        }

        var plan = rows.Select(r => (Row: r, Kind: KindFor(r, _addAs))).ToList();
        var skipped = plan.Where(p => p.Kind is null).Select(p => p.Row).ToList();
        var toAdd = plan.Where(p => p.Kind is not null).ToList();
        if (toAdd.Count == 0)
        {
            MainViewModel.Info("None of the selected hosts can be classified as Windows or Linux from what answered.\n\n" +
                               "Choose Add as: Windows or Linux to add them anyway.");
            return;
        }

        var sb = new StringBuilder($"Add {toAdd.Count} target(s) to the list?\n\n");
        foreach (var (row, kind) in toAdd.Take(12)) sb.AppendLine($"  {NameFor(row)}   {row.Ip}   {kind}");
        if (toAdd.Count > 12) sb.AppendLine($"  … and {toAdd.Count - 12} more");
        if (toAdd.Any(p => NameFor(p.Row) == p.Row.Ip))
            sb.AppendLine("\nHosts with no DNS name are added by IP address. Windows management over WinRM generally works better by name.");
        if (skipped.Count > 0)
            sb.AppendLine($"\n{skipped.Count} selected host(s) could not be classified and will be skipped (choose Add as: Windows or Linux to add them).");
        if (_main.Settings.InventoryOnAdd)
            sb.AppendLine("\nThey are then scanned: a full scan for Windows, a quick check for Linux.");
        if (!MainViewModel.Confirm(sb.ToString())) return;

        var (added, refused) = AddRows(toAdd.Select(p => (p.Row, p.Kind!.Value)));
        if (added.Count > 0 && _main.Settings.InventoryOnAdd) _main.Observe(_main.FullScanAsync(added), "Full scan of the machines just added");

        StatusText = $"Added {added.Count} target(s)." + (refused.Count > 0 ? $" {refused.Count} not added." : "");
        if (refused.Count > 0)
            MainViewModel.Info($"Not added (the name is already used by another entry, or is not usable):\n\n{string.Join("\n", refused)}");
    }

    /// <summary>Adds the given hosts to the target list. A name already in the list, or one that is not
    /// usable, is refused and reported rather than overwriting anything. Does not scan them.</summary>
    public (List<FleetTarget> Added, List<string> Refused) AddRows(IEnumerable<(DiscoveryRow Row, TargetKind Kind)> rows)
    {
        var added = new List<FleetTarget>();
        var refused = new List<string>();
        foreach (var (row, kind) in rows)
        {
            var t = _main.AddTarget(NameFor(row), GroupText.Trim(), $"Discovered {DateTime.Now:yyyy-MM-dd} at {row.Ip}", row.Mac, kind);
            if (t is null) { refused.Add($"{NameFor(row)} ({row.Ip})"); continue; }
            t.Ip = row.Ip;
            added.Add(t);
        }

        if (added.Count > 0)
        {
            _main.SaveTargets();
            _main.RaiseCounts();
            _main.Log.Write($"Network discovery added {added.Count} target(s): {MainViewModel.NameList(added)}");
            MarkAll();
        }
        return (added, refused);
    }
    // ---- export -----------------------------------------------------------------------------------------

    private void Export()
    {
        if (Results.Count == 0) { MainViewModel.Info("Nothing to export."); return; }
        var sfd = new SaveFileDialog { Filter = "CSV file (*.csv)|*.csv", FileName = $"discovery-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
        if (sfd.ShowDialog() != true) return;

        static string Q(string? s)
        {
            s ??= "";
            return s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
        var sb = new StringBuilder("IP,Name,InList,LooksLike,Why,OpenPorts,PingMs,TTL,MAC\n");
        foreach (var r in Results.OrderBy(r => r.IpValue))
            sb.AppendLine(string.Join(',', Q(r.Ip), Q(r.Name), Q(r.AddedAs), Q(r.Guess), Q(r.GuessWhy), Q(r.PortsText),
                                           Q(r.Ms?.ToString()), Q(r.Ttl?.ToString()), Q(r.Mac)));
        File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
        StatusText = $"Exported {Results.Count} rows to {sfd.FileName}";
    }
}
