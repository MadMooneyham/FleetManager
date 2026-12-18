using System.Security;
using System.Windows;

namespace FleetConsole.Views;

public partial class CredentialDialog : Window
{
    public CredentialDialog() { InitializeComponent(); Loaded += (_, _) => UserBox.Focus(); }

    public string UserName { get => UserBox.Text.Trim(); set => UserBox.Text = value; }

    /// <summary>The PasswordBox never exposes a plain string; this is the only accessor used.</summary>
    public SecureString? SecurePassword => PassBox.SecurePassword;

    public bool ClearRequested { get; private set; }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UserBox.Text)) { ClearRequested = true; }
        DialogResult = true;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ClearRequested = true;
        DialogResult = true;
    }
}
