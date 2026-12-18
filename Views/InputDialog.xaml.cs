using System.Windows;

namespace FleetConsole.Views;

public partial class InputDialog : Window
{
    public InputDialog() { InitializeComponent(); Loaded += (_, _) => { Box.Focus(); Box.SelectAll(); }; }

    public string Prompt { set => Lbl.Text = value; }
    public string Value { get => Box.Text; set => Box.Text = value; }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
