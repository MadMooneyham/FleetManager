using System.Windows;
using System.Windows.Controls;

namespace FleetConsole.Views;

public partial class BitLockerDialog : Window
{
    // Index 5 is "Indefinitely", which is BitLocker's own -RebootCount 0.
    private static readonly int[] Counts = { 1, 2, 3, 5, 10, 0 };

    public BitLockerDialog(int delaySeconds = 60, string message = "", bool skipWarning = false, bool wait = true, int waitMinutes = 15)
    {
        InitializeComponent();
        CountBox.SelectedIndex = 0;
        DelayBox.Text = Math.Max(1, delaySeconds).ToString();
        MessageText.Text = message;
        SkipBox.IsChecked = skipWarning;
        WaitBox.IsChecked = wait;
        WaitMinutesBox.Text = Math.Max(1, waitMinutes).ToString();
        Skip_Changed(null, null!);
    }

    public int RebootCount => Counts[Math.Clamp(CountBox.SelectedIndex, 0, Counts.Length - 1)];
    public bool SkipWarning => SkipBox.IsChecked == true;
    public int DelaySeconds => SkipWarning ? 0 : (int.TryParse(DelayBox.Text.Trim(), out var d) && d >= 1 ? d : 60);
    public string Message => SkipWarning ? "" : MessageText.Text.Trim();
    public bool ForceClose => ForceBox.IsChecked == true;
    public bool WaitAndRescan => WaitBox.IsChecked == true;
    public int WaitMinutes => int.TryParse(WaitMinutesBox.Text.Trim(), out var m) && m >= 1 ? m : 15;

    private void Skip_Changed(object? sender, RoutedEventArgs e)
    {
        if (WarnPanel is null) return;
        WarnPanel.IsEnabled = !SkipWarning;
        WarnPanel.Opacity = SkipWarning ? 0.45 : 1;
    }

    private void Count_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (WarnText is null) return;
        WarnText.Visibility = CountBox.SelectedIndex == 5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
