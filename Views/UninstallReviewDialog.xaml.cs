using System.Windows;
using FleetConsole.Models;

namespace FleetConsole.Views;

public partial class UninstallReviewDialog : Window
{
    public UninstallReviewDialog(string machine, IReadOnlyList<UninstallReviewRow> rows)
    {
        InitializeComponent();
        HeaderText.Text = $"Uninstall {rows.Count} product(s) from {machine}";
        Rows.ItemsSource = rows;
        _rows = rows;
    }

    private readonly IReadOnlyList<UninstallReviewRow> _rows;

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.All(r => string.IsNullOrWhiteSpace(r.Command)))
        {
            MessageBox.Show("Every command is blank, so there is nothing to run.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }
}
