using System.Globalization;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FleetConsole.ViewModels;

namespace FleetConsole.Views;

[SupportedOSPlatform("windows")]
public partial class AssetWindow : Window
{
    public AssetViewModel Vm { get; }

    public AssetWindow(AssetViewModel vm)
    {
        InitializeComponent();
        Vm = vm;
        DataContext = vm;

        // The software list is a view over the target's own collection, which a scan replaces
        // item by item: hundreds of change events per scan. One refresh per burst is plenty.
        vm.Target.Apps.CollectionChanged += OnAppsChanged;
        Closed += (_, _) =>
        {
            // The target outlives this window; leaving these attached kept every closed window alive.
            vm.Target.Apps.CollectionChanged -= OnAppsChanged;
            vm.Detach();
        };
    }

    private bool _appsRefreshQueued;
    private void OnAppsChanged(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_appsRefreshQueued) return;
        _appsRefreshQueued = true;
        Dispatcher.BeginInvoke(() => { _appsRefreshQueued = false; Vm.RefreshAppSummary(); },
                               System.Windows.Threading.DispatcherPriority.Background);
    }

    public string TargetName => Vm.Target.Name;

    private void AppsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Vm.SelectedApps = AppsGrid.SelectedItems;

    /// <summary>A WPF DataGrid does not select a row on right-click; see MainWindow's own
    /// Grid_RightButtonDown for the same trap.</summary>
    private void AppsGrid_RightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d is not null and not DataGridRow) d = VisualTreeHelper.GetParent(d);
        if (d is not DataGridRow row || row.IsSelected) return;
        AppsGrid.SelectedItems.Clear();
        row.IsSelected = true;
    }
}

/// <summary>Status text to pill colour. Kept next to the window that shows the pills.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Online = new(Color.FromRgb(0x2E, 0x7D, 0x46));
    private static readonly SolidColorBrush Warn = new(Color.FromRgb(0xB5, 0x83, 0x00));
    private static readonly SolidColorBrush Bad = new(Color.FromRgb(0xB3, 0x3A, 0x35));
    private static readonly SolidColorBrush Idle = new(Color.FromRgb(0x8A, 0x90, 0x99));

    static StatusBrushConverter()
    {
        // Frozen so the same brush can be used from any thread and never re-rendered.
        Online.Freeze(); Warn.Freeze(); Bad.Freeze(); Idle.Freeze();
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value as string) switch
        {
            "Online" => Online,
            "No WinRM" => Warn,
            "Error" => Bad,
            _ => Idle
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Zero renders as blank rather than "0" in the at-a-glance counters.</summary>
public sealed class ZeroToBlankConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is int i) return i == 0 ? "—" : i.ToString(culture);
        return value?.ToString() ?? "";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
