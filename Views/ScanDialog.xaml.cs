using System.Windows;
using System.Windows.Controls;
using FleetConsole.Models;

namespace FleetConsole.Views;

/// <summary>One checkbox per ScanParts value, generated from ScanPartsInfo so the dialog and the
/// scan cannot disagree about what the parts are or what order they run in.</summary>
public partial class ScanDialog : Window
{
    private readonly List<(ScanParts Part, CheckBox Box)> _boxes = new();

    /// <summary>The software name filter always starts blank. It used to be remembered, which turned
    /// every later software scan into a lookup that leaves the Applications tab alone, with nothing but
    /// a pre-filled box to say why the tab never changed.</summary>
    public ScanDialog(string header, ScanParts initial)
    {
        InitializeComponent();
        HeaderText.Text = header;
        foreach (var (part, label, tip) in ScanPartsInfo.All)
        {
            var box = new CheckBox { Content = label, ToolTip = tip, Margin = new Thickness(0, 3, 0, 3), IsChecked = initial.HasFlag(part) };
            box.Checked += (_, _) => Sync();
            box.Unchecked += (_, _) => Sync();
            PartsPanel.Children.Add(box);
            _boxes.Add((part, box));
        }
        FilterBox.TextChanged += (_, _) => Sync();
        Sync();
    }

    public ScanParts Parts { get; private set; }
    public string SoftwareFilter => FilterBox.Text.Trim();

    private ScanParts Ticked => _boxes.Where(b => b.Box.IsChecked == true).Aggregate(ScanParts.None, (a, b) => a | b.Part);

    private void Set(ScanParts p)
    {
        foreach (var (part, box) in _boxes) box.IsChecked = p.HasFlag(part);
        Sync();
    }

    /// <summary>Says up front whether this scan will change the Applications tab, since "I scanned and
    /// it did not update" is otherwise only answerable by reading the parts list closely.</summary>
    private void Sync()
    {
        bool sw = Ticked.HasFlag(ScanParts.Software);
        bool filtered = sw && FilterBox.Text.Trim().Length > 0;
        FilterPanel.IsEnabled = sw;
        FilterPanel.Opacity = sw ? 1 : 0.45;
        FilterNote.Foreground = (System.Windows.Media.Brush)FindResource(filtered ? "WarnFg" : "Muted");
        FilterNote.FontWeight = filtered ? FontWeights.SemiBold : FontWeights.Normal;
        FilterNote.Text =
            !sw ? "Installed software is not ticked, so the Applications tab will not change. Inventory alone does not read software."
            : filtered ? "Lookup only: the matches are listed in the job's output, and the saved snapshots and the Applications tab are left as they are. Clear the box for a full software scan."
            : "A full software scan: each machine's snapshot is replaced and the Applications tab is rebuilt when the scan finishes.";
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void PresetQuick_Click(object sender, RoutedEventArgs e) => Set(ScanParts.Quick);
    private void PresetFull_Click(object sender, RoutedEventArgs e) => Set(ScanParts.Full);
    private void PresetClear_Click(object sender, RoutedEventArgs e) => Set(ScanParts.None);

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Ticked == ScanParts.None)
        {
            ErrorText.Text = "Tick at least one part.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        Parts = Ticked;
        DialogResult = true;
    }
}
