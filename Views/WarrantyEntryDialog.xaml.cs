using System.Windows;
using FleetConsole.Models;

namespace FleetConsole.Views;

public partial class WarrantyEntryDialog : Window
{
    public WarrantyEntryDialog(string machine, string serial, string model, WarrantyInfo? existing)
    {
        InitializeComponent();
        HeaderText.Text = $"{machine}   serial {serial}" + (model.Length > 0 ? $"   {model}" : "");
        ShipBox.SelectedDate = existing?.ShipDate;
        EndBox.SelectedDate = existing?.End;
        CoverageBox.Text = existing?.ServiceLevel ?? "";
        RemoveButton.Visibility = existing is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public DateTime? ShipDate { get; private set; }
    public DateTime? EndDate { get; private set; }
    public string Coverage => CoverageBox.Text.Trim();
    public bool RemoveRequested { get; private set; }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        // Read the typed text rather than SelectedDate: a DatePicker only commits typed text when
        // it loses focus, and Enter on the default button does not move focus.
        if (!Lifecycle.TryParseManualDate(ShipBox.Text, out var ship)) { Error($"\"{ShipBox.Text}\" is not a date."); return; }
        if (!Lifecycle.TryParseManualDate(EndBox.Text, out var end)) { Error($"\"{EndBox.Text}\" is not a date."); return; }
        if (Lifecycle.CheckManualDates(ship, end, DateTime.Today) is { } bad) { Error(char.ToUpper(bad[0]) + bad[1..] + "."); return; }
        ShipDate = ship;
        EndDate = end;
        DialogResult = true;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        RemoveRequested = true;
        DialogResult = true;
    }

    private void Error(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
