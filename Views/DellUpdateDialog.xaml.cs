using System.Windows;
using System.Windows.Controls;
using FleetConsole.Models;

namespace FleetConsole.Views;

public partial class DellUpdateDialog : Window
{
    private readonly List<(string Value, CheckBox Box)> _types = new();
    private readonly List<(string Value, CheckBox Box)> _severities = new();

    public DellUpdateDialog(string header, IReadOnlyCollection<string> types, IReadOnlyCollection<string> severities,
                            bool install, bool force, bool restart)
    {
        InitializeComponent();
        HeaderText.Text = header;
        foreach (var t in DellCommandUpdate.AllTypes)
            _types.Add((t, Add(TypesPanel, t == "bios" ? "BIOS" : char.ToUpper(t[0]) + t[1..], types.Contains(t))));
        foreach (var s in DellCommandUpdate.AllSeverities)
            _severities.Add((s, Add(SeverityPanel, char.ToUpper(s[0]) + s[1..], severities.Contains(s))));
        ForceBox.IsChecked = force;
        RestartBox.IsChecked = restart;
        (install ? InstallRadio : ScanOnlyRadio).IsChecked = true;
        Mode_Changed(null, null!);
    }

    private static CheckBox Add(Panel p, string label, bool on)
    {
        var b = new CheckBox { Content = label, IsChecked = on, Margin = new Thickness(0, 2, 0, 2) };
        p.Children.Add(b);
        return b;
    }

    public DcuRequest Request { get; private set; } = null!;

    private void Mode_Changed(object? sender, RoutedEventArgs e)
    {
        if (InstallPanel is null) return;
        bool install = InstallRadio.IsChecked == true;
        InstallPanel.IsEnabled = install;
        InstallPanel.Opacity = install ? 1 : 0.45;
        OkButton.Content = install ? "Continue..." : "Scan";
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var types = _types.Where(t => t.Box.IsChecked == true).Select(t => t.Value).ToList();
        var sev = _severities.Where(s => s.Box.IsChecked == true).Select(s => s.Value).ToList();
        // Dell's own exit code 8: no filters is an error, not "everything".
        if (types.Count == 0 || sev.Count == 0)
        {
            ErrorText.Text = "Tick at least one update type and one severity.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        Request = new DcuRequest(types, sev, InstallRadio.IsChecked == true, ForceBox.IsChecked == true, RestartBox.IsChecked == true);
        DialogResult = true;
    }
}
