using System.Windows;
using FleetConsole.Models;

namespace FleetConsole.Views;

public partial class AddTargetsDialog : Window
{
    public AddTargetsDialog()
    {
        InitializeComponent();
        Hdr.Text = "Names are stored uppercase. A quick check and one inventory run on whatever is added (Windows targets only get the inventory).";
        KindBox.SelectedIndex = 0;
        Loaded += (_, _) => { if (NamesPanel.Visibility == Visibility.Visible) NamesBox.Focus(); else GroupBox.Focus(); };
    }

    public string Names => NamesBox.Text;

    public string GroupName { get => GroupBox.Text.Trim(); set => GroupBox.Text = value; }
    public string NoteText  { get => NoteBox.Text.Trim();  set => NoteBox.Text = value; }
    public string Header    { set => Hdr.Text = value; }

    /// <summary>The chosen type, or null for "leave unchanged" (only offered when editing several
    /// machines that may not share one).</summary>
    public TargetKind? Kind
    {
        get => KindBox.SelectedIndex switch { 0 => TargetKind.Windows, 1 => TargetKind.Linux, _ => null };
        set => KindBox.SelectedIndex = value switch { TargetKind.Windows => 0, TargetKind.Linux => 1, _ => 2 };
    }

    /// <summary>Offers "(leave unchanged)" and selects it.</summary>
    public bool OfferKeepKind
    {
        set { KeepKindItem.Visibility = value ? Visibility.Visible : Visibility.Collapsed; if (value) KindBox.SelectedIndex = 2; }
    }

    /// <summary>Hides the names box so the same dialog edits group and note on existing rows.</summary>
    public bool EditOnly
    {
        set
        {
            NamesPanel.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            if (value) Title = "Type / group / note";
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
