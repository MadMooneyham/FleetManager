using System.Windows;
using Microsoft.Win32;

namespace FleetConsole.Views;

public partial class PushDialog : Window
{
    public PushDialog() { InitializeComponent(); Loaded += (_, _) => FilesBox.Focus(); }

    public string FilesText   => FilesBox.Text;
    public string CommandText => CmdBox.Text;
    public bool   DeleteAfter => CleanBox.IsChecked == true;

    public string Destination { get => DestBox.Text; set => DestBox.Text = value; }

    public int TimeoutMinutes
    {
        get => int.TryParse(TimeoutBox.Text.Trim(), out var m) && m > 0 ? m : 10;
        set => TimeoutBox.Text = value.ToString();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog { Multiselect = true };
        if (ofd.ShowDialog(this) != true) return;
        var cur = FilesBox.Text.TrimEnd();
        var add = string.Join(Environment.NewLine, ofd.FileNames);
        FilesBox.Text = cur.Length > 0 ? cur + Environment.NewLine + add : add;
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Multiselect = true, Title = "Choose folders to push" };
        if (dlg.ShowDialog(this) != true) return;
        var cur = FilesBox.Text.TrimEnd();
        var add = string.Join(Environment.NewLine, dlg.FolderNames);
        FilesBox.Text = cur.Length > 0 ? cur + Environment.NewLine + add : add;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
