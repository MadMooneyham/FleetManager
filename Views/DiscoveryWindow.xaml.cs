using System.Windows;
using System.Windows.Controls;
using FleetConsole.Models;
using FleetConsole.ViewModels;

namespace FleetConsole.Views;

public partial class DiscoveryWindow : Window
{
    private readonly DiscoveryViewModel _vm;

    public DiscoveryWindow(DiscoveryViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.SelectionRequested += SelectRows;

        // Inventory may have filled in addresses while this window was behind the main one.
        Activated += (_, _) => _vm.MarkAll();
        Closed += (_, _) =>
        {
            vm.SelectionRequested -= SelectRows;
            vm.CancelScan();
        };
    }

    private void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _vm.SelectedRows = ResultsGrid.SelectedItems;

    private void SelectRows(IReadOnlyList<DiscoveryRow> rows)
    {
        ResultsGrid.SelectedItems.Clear();
        foreach (var r in rows) ResultsGrid.SelectedItems.Add(r);
    }
}
