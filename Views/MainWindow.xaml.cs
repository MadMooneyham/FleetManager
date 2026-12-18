using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.ViewModels;

namespace FleetConsole.Views;

[SupportedOSPlatform("windows")]
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _heartbeatTimer = new();
    private readonly DispatcherTimer _fullScanTimer = new();
    /// <summary>Uptime and inventory age are computed against the clock; nothing else would ever
    /// tell the grid they changed. Once a minute is as fine as either is displayed.</summary>
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromMinutes(1) };

    /// <summary>Open asset windows, keyed by machine name, so a second double-click refocuses.</summary>
    private readonly Dictionary<string, AssetWindow> _assetWindows = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        Width = _vm.Settings.WindowWidth;
        Height = _vm.Settings.WindowHeight;

        BuildColumns();
        BuildContextMenu();

        _vm.ColumnsChanged += BuildColumns;
        _vm.OpenAssetRequested += OpenAsset;
        _vm.SelectionRequested += ApplySelection;
        _vm.OpenDiscoveryRequested += OpenDiscovery;
        _vm.JobStarted += _ => JobsTab.IsSelected = true;

        _heartbeatTimer.Tick += HeartbeatTick;
        _fullScanTimer.Tick += FullScanTick;
        _vm.AutoCheckChanged += ApplyTimers;
        ApplyTimers();
        _clockTimer.Tick += (_, _) => _vm.RefreshClocks();
        _clockTimer.Start();

        _vm.Log.LineAdded += _ => Dispatcher.BeginInvoke(() =>
        {
            if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
        }, DispatcherPriority.Background);

        Closing += (_, _) =>
        {
            _heartbeatTimer.Stop();
            _fullScanTimer.Stop();
            _clockTimer.Stop();
            // Asset windows are owned children; close them so the process actually exits.
            foreach (var w in _assetWindows.Values.ToList()) w.Close();
            _vm.Settings.WindowWidth = Width;
            _vm.Settings.WindowHeight = Height;
            _vm.SaveSettings();
            _vm.SaveTargets();
        };
    }

    // ---- columns -------------------------------------------------------------------------

    /// <summary>
    /// Columns are generated rather than declared. A DataGridColumn is not part of the visual
    /// tree, so binding its Visibility to the view model silently does nothing — the usual
    /// workaround is a frozen binding proxy, but generating from the catalogue is simpler and
    /// keeps the chooser and the grid reading from one list.
    /// </summary>
    private void BuildColumns()
    {
        TargetGrid.Columns.Clear();
        foreach (var key in _vm.VisibleColumns)
        {
            var def = ColumnCatalog.Find(key);
            if (def is null) continue;

            var col = new DataGridTextColumn
            {
                Header = def.Header,
                Binding = new Binding(def.Path) { Mode = BindingMode.OneWay },
                SortMemberPath = def.SortKey,
                // A column rebuild (column chooser, preset) keeps the arrow on the sorted column.
                SortDirection = def.SortKey == _sortKey ? _sortDir : null,
                Width = def.Width <= 0
                    ? new DataGridLength(1, DataGridLengthUnitType.Star)
                    : new DataGridLength(def.Width)
            };

            if (def.RightAlign)
            {
                var s = new Style(typeof(TextBlock));
                s.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
                col.ElementStyle = s;
            }

            // The columns where the value alone is not the message.
            if (def.Key == "Disk") col.CellStyle = CellStyleFor(nameof(FleetTarget.DiskLow), "ErrorFg", bold: true);
            if (def.Key == "Stale") col.CellStyle = CellStyleFor(nameof(FleetTarget.IsStale), "WarnFg", bold: false);
            if (def.Key is "Warranty" or "WarrEnd")
            {
                var s = CellStyleFor(nameof(FleetTarget.WarrantyExpired), "ErrorFg", bold: true);
                AddTrigger(s, nameof(FleetTarget.WarrantyEndingSoon), "WarnFg", bold: false);
                col.CellStyle = s;
            }
            if (def.Key == "HwAge")
            {
                var s = new Style(typeof(DataGridCell));
                var trigger = new DataTrigger { Binding = new Binding(nameof(FleetTarget.HardwareAgeIsEstimate)), Value = true };
                trigger.Setters.Add(new Setter(FontStyleProperty, FontStyles.Italic));
                s.Triggers.Add(trigger);
                col.CellStyle = s;
            }

            TargetGrid.Columns.Add(col);
        }
    }

    /// <summary>
    /// Setter.Value only accepts a resolved value, a Binding, or a DynamicResourceExtension
    /// when built in code like this — a StaticResourceExtension is rejected outright ("... is
    /// not valid for Setter.Value") because it needs XAML-parse-time context this constructor
    /// never has. Resolving the brush up front sidesteps the whole distinction.
    /// </summary>
    private static Style CellStyleFor(string boolPath, string colourKey, bool bold)
    {
        var style = new Style(typeof(DataGridCell));
        AddTrigger(style, boolPath, colourKey, bold);
        return style;
    }

    private static void AddTrigger(Style style, string boolPath, string colourKey, bool bold)
    {
        var trigger = new DataTrigger { Binding = new Binding(boolPath), Value = true };
        var brush = (Brush)Application.Current.FindResource(colourKey);
        trigger.Setters.Add(new Setter(ForegroundProperty, brush));
        if (bold) trigger.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
        style.Triggers.Add(trigger);
    }

    // ---- network discovery -----------------------------------------------------------------

    private DiscoveryWindow? _discoveryWindow;

    private void OpenDiscovery()
    {
        if (_discoveryWindow is not null)
        {
            if (_discoveryWindow.WindowState == WindowState.Minimized) _discoveryWindow.WindowState = WindowState.Normal;
            _discoveryWindow.Activate();
            return;
        }
        _discoveryWindow = new DiscoveryWindow(_vm.Discovery) { Owner = this };
        _discoveryWindow.Closed += (_, _) => _discoveryWindow = null;
        _discoveryWindow.Show();
    }

    // ---- asset windows -------------------------------------------------------------------

    private void OpenAsset(FleetTarget target)
    {
        if (_assetWindows.TryGetValue(target.Name, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var win = new AssetWindow(new AssetViewModel(_vm, target)) { Owner = this };
        _assetWindows[target.Name] = win;
        win.Closed += (_, _) => _assetWindows.Remove(target.Name);
        win.Show();
    }

    /// <summary>Selects an arbitrary set of rows, used by the Applications tab's patch targeting.</summary>
    private void ApplySelection(IReadOnlyList<FleetTarget> targets)
    {
        TargetGrid.SelectedItems.Clear();
        foreach (var t in targets) TargetGrid.SelectedItems.Add(t);
        if (targets.Count > 0) TargetGrid.ScrollIntoView(targets[0]);
        TargetGrid.Focus();
        _vm.SelectedRows = TargetGrid.SelectedItems;
        _vm.RaiseCounts();
    }

    // ---- timers --------------------------------------------------------------------------
    // Both timers work the same way: they tick often, but only ever act on the targets whose
    // own last-scan age has actually passed the threshold. That is what "so we don't scan the
    // whole collection" means in practice — machines added or last scanned at different times
    // become due at different times, so a tick after startup or after a manual scan typically
    // finds nothing to do, rather than re-blasting the entire fleet on a fixed clock.

    private void ApplyTimers()
    {
        _heartbeatTimer.Stop();
        if (_vm.Settings.AutoHeartbeat)
        {
            _heartbeatTimer.Interval = _vm.HeartbeatTickInterval();
            _heartbeatTimer.Start();
        }

        _fullScanTimer.Stop();
        if (_vm.Settings.AutoFullScan)
        {
            _fullScanTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, _vm.Settings.FullScanCheckMinutes));
            _fullScanTimer.Start();
        }
    }

    // Jobs overlap freely now, so these no longer wait for an unrelated job. They only avoid
    // stacking on themselves: a sweep still running when the next tick fires is left to finish.
    private bool _heartbeatRunning, _fullScanRunning;

    private async void HeartbeatTick(object? sender, EventArgs e)
    {
        if (_heartbeatRunning) return;
        var due = _vm.HeartbeatDue(DateTime.Now);
        if (due.Count == 0) return;
        _heartbeatRunning = true;
        try { await _vm.QuickCheckAsync(due, background: true); }
        finally { _heartbeatRunning = false; }
    }

    private async void FullScanTick(object? sender, EventArgs e)
    {
        if (_fullScanRunning) return;
        var cutoff = DateTime.Now - TimeSpan.FromHours(Math.Max(1, _vm.Settings.FullScanAgeHours));
        // Machines a job is working on are left for the next tick: an unattended scan should not
        // sit in the queue behind a deployment or a restart wait.
        var due = _vm.Targets.Where(t => (t.LastFullScan is null || t.LastFullScan < cutoff) && !_vm.IsTargetBusy(t)).ToList();
        if (due.Count == 0) return;
        _fullScanRunning = true;
        try { await _vm.FullScanAsync(due, background: true); }
        finally { _fullScanRunning = false; }
    }

    // ---- sorting --------------------------------------------------------------------------

    private string? _sortKey;
    private System.ComponentModel.ListSortDirection _sortDir;

    /// <summary>
    /// Replaces the DataGrid's own sort, which sorted on the displayed text and threw away the
    /// group ordering. Click a header to sort ascending, again for descending, a third time to go
    /// back to sorting by name.
    /// </summary>
    private void Grid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var key = e.Column.SortMemberPath;
        string? next = key;
        var dir = System.ComponentModel.ListSortDirection.Ascending;
        if (_sortKey == key)
        {
            if (_sortDir == System.ComponentModel.ListSortDirection.Ascending) dir = System.ComponentModel.ListSortDirection.Descending;
            else next = null;
        }
        _sortKey = next;
        _sortDir = dir;
        foreach (var c in TargetGrid.Columns) c.SortDirection = null;
        if (next is not null) e.Column.SortDirection = dir;
        _vm.SortBy(next, dir);
    }

    // ---- grid plumbing -------------------------------------------------------------------

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // DataGrid.SelectedItems is not a bindable DP, so the view hands it over explicitly.
        _vm.SelectedRows = TargetGrid.SelectedItems;
        _vm.RaiseCounts();
        CommandManager.InvalidateRequerySuggested();
    }

    private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowUnder(e.OriginalSource) is not { Item: FleetTarget t }) return;   // ignore headers and scrollbars
        OpenAsset(t);
    }

    /// <summary>
    /// A WPF DataGrid does not select a row on right-click, so without this the context menu
    /// would act on whatever was selected before.
    /// </summary>
    private void Grid_RightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (RowUnder(e.OriginalSource) is not { } row || row.IsSelected) return;
        TargetGrid.SelectedItems.Clear();
        row.IsSelected = true;
    }

    private static DataGridRow? RowUnder(object? source)
    {
        var d = source as DependencyObject;
        while (d is not null and not DataGridRow)
            d = VisualTreeHelper.GetParent(d);
        return d as DataGridRow;
    }

    // ---- context menu --------------------------------------------------------------------

    private void BuildContextMenu()
    {
        // Built in code rather than XAML: names declared inside an inline ContextMenu are not
        // reliably reachable through the window's name scope. Same groups, same order, same
        // wording as the menu bar, so nothing has two names.
        var menu = new ContextMenu();

        MenuItem Item(ItemsControl parent, string header, ICommand cmd, bool bold = false, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, Command = cmd, InputGestureText = gesture ?? "" };
            if (bold) mi.FontWeight = FontWeights.SemiBold;
            parent.Items.Add(mi);
            return mi;
        }
        MenuItem Sub(string header) { var mi = new MenuItem { Header = header }; menu.Items.Add(mi); return mi; }
        void Sep() => menu.Items.Add(new Separator());

        Item(menu, "Open details…", _vm.OpenAssetCommand, bold: true, gesture: "Enter");
        Sep();
        Item(menu, "Scan…", _vm.ScanCommand, gesture: "Ctrl+F5");
        Item(menu, "Quick check", _vm.QuickCheckCommand, gesture: "F5");
        Sep();
        var connect = Sub("Connect");
        Item(connect, "Remote Desktop", _vm.RdpCommand);
        Item(connect, "PowerShell session", _vm.PsSessionCommand);
        Item(connect, "Open C$ share", _vm.ShareCommand);
        connect.Items.Add(new Separator());
        Item(connect, "Computer Management", _vm.CompMgmtCommand);
        Item(connect, "Services", _vm.ServicesCommand);
        Item(connect, "Event Viewer", _vm.EventViewerCommand);
        Sep();
        Item(menu, "Send message…", _vm.SendMessageCommand);
        Item(menu, "Restart…", _vm.RestartCommand);
        Item(menu, "Shut down…", _vm.ShutdownCommand);
        Item(menu, "Cancel pending restart / shutdown", _vm.AbortCommand);
        Item(menu, "Wake on LAN", _vm.WakeCommand);
        Item(menu, "Dell Command | Update…", _vm.DellUpdateCommand);
        var bitlocker = Sub("BitLocker");
        Item(bitlocker, "Suspend and restart…", _vm.BitLockerSuspendCommand);
        Item(bitlocker, "Resume protection", _vm.BitLockerResumeCommand);
        Sep();
        Item(menu, "Deploy package…", _vm.DeployCommand);
        Item(menu, "Push files and run…", _vm.PushCommand);
        Sep();
        Item(menu, "Edit group / note…", _vm.EditCommand);
        Item(menu, "Enter warranty by hand…", _vm.EnterWarrantyCommand);
        Item(menu, "Copy names", _vm.CopyNamesCommand);
        Item(menu, "Remove from list…", _vm.RemoveCommand);

        TargetGrid.ContextMenu = menu;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void RunScriptTab_Click(object sender, RoutedEventArgs e) => RunScriptTab.IsSelected = true;

    // ---- keyboard ------------------------------------------------------------------------

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.F5:
            {
                var mods = Keyboard.Modifiers;
                ICommand cmd = (mods & ModifierKeys.Control) != 0 ? _vm.ScanCommand
                             : (mods & ModifierKeys.Shift) != 0 ? _vm.InventoryCommand
                             : _vm.QuickCheckCommand;
                if (cmd.CanExecute(null)) cmd.Execute(null);
                e.Handled = true;
                break;
            }
            case Key.Enter when TargetGrid.IsKeyboardFocusWithin && _vm.SelectedTarget is { } t:
                OpenAsset(t);
                e.Handled = true;
                break;
            // Escape is also how a popup, a dropdown or the filter box is dismissed, so on its own it
            // used to cancel every running job - a deployment included - as a side effect of closing
            // the column chooser. It still offers to, but asks.
            case Key.Escape when _vm.IsBusy && !ColumnsButton.IsChecked.GetValueOrDefault():
                if (MainViewModel.Confirm("Cancel every running job?\n\nCommands already running on a machine, and restarts already issued, cannot be recalled."))
                    _vm.CancelAll();
                e.Handled = true;
                break;
        }
        base.OnPreviewKeyDown(e);
    }
}