using System.Windows;
using System.Windows.Controls;
using FleetConsole.Services;
using Microsoft.Win32;

namespace FleetConsole.Views;

public partial class SettingsDialog : Window
{
    /// <summary>One generated row on the Timing tab per TimingSettings.Fields entry.</summary>
    private readonly List<(TimingSettings.Field Field, TextBox Box)> _timing = new();

    public SettingsDialog(AppSettings s)
    {
        InitializeComponent();

        HeartbeatBox.IsChecked = s.AutoHeartbeat;
        ScanOnOnlineBox.IsChecked = s.ScanOnComeOnline;
        HeartbeatAgeBox.Text = s.HeartbeatAgeMinutes.ToString();
        // The timer has always floored this at 15 s; show what actually happens, so an older
        // settings file with a smaller number does not fail validation the moment OK is pressed.
        HeartbeatIntervalBox.Text = Math.Max(15, s.HeartbeatCheckSeconds).ToString();

        FullScanBox.IsChecked = s.AutoFullScan;
        FullScanAgeBox.Text = s.FullScanAgeHours.ToString();
        FullScanIntervalBox.Text = s.FullScanCheckMinutes.ToString();
        InventoryOnAddBox.IsChecked = s.InventoryOnAdd;
        VendorLookupBox.IsChecked = s.VendorVersionLookup;

        MaxParallelBox.Text = s.MaxParallel.ToString();
        RestartDelayBox.Text = s.RestartDelaySeconds.ToString();
        RestartWaitBox.Text = s.RestartWaitMinutes.ToString();
        PushTimeoutBox.Text = s.PushTimeoutMinutes.ToString();

        PackagesDirBox.Text = s.PackagesDir;

        BuildTimingRows(s.Timing);

        // The saved secret is never shown or round-tripped through the box: blank means "keep it".
        DellIdBox.Text = s.DellClientId;
        WarrantyRecheckBox.Text = s.WarrantyRecheckDays.ToString();
        DellSecretState.Text = s.DellClientSecretDpapi.Length > 0
            ? "A secret is saved. Leave the box blank to keep it."
            : "No secret saved.";

        MessageSecondsBox.Text = s.MessageDisplaySeconds.ToString();
        TemplatesBox.Text = string.Join(Environment.NewLine, s.MessageTemplates);
    }

    private void BuildTimingRows(TimingSettings t)
    {
        foreach (var group in TimingSettings.Fields.GroupBy(f => f.Group))
        {
            TimingPanel.Children.Add(new TextBlock
            {
                Text = group.Key, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, TimingPanel.Children.Count == 0 ? 0 : 12, 0, 4)
            });
            foreach (var f in group)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), ToolTip = f.Tip };
                var label = new TextBlock { Text = f.Label, Width = 270, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                var box = new TextBox { Width = 70, Text = f.Get(t).ToString(), Padding = new Thickness(3), VerticalContentAlignment = VerticalAlignment.Center };
                var hint = new TextBlock
                {
                    Text = $"{f.Unit}   default {f.Default}, {f.Min}-{f.Max}".Trim(),
                    Foreground = (System.Windows.Media.Brush)FindResource("Muted"),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
                };
                DockPanel.SetDock(label, Dock.Left);
                DockPanel.SetDock(box, Dock.Left);
                row.Children.Add(label);
                row.Children.Add(box);
                row.Children.Add(hint);
                TimingPanel.Children.Add(row);
                _timing.Add((f, box));
            }
        }
    }

    private void ResetTiming_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (f, box) in _timing) box.Text = f.Default.ToString();
    }

    private bool _clearDell;

    /// <summary>
    /// Writes the dialog back into the live settings object. Called only after Validate passed,
    /// so every number here is already known to be in range.
    /// </summary>
    public void ApplyTo(AppSettings s)
    {
        s.AutoHeartbeat = HeartbeatBox.IsChecked == true;
        s.ScanOnComeOnline = ScanOnOnlineBox.IsChecked == true;
        s.HeartbeatAgeMinutes = int.Parse(HeartbeatAgeBox.Text.Trim());
        s.HeartbeatCheckSeconds = int.Parse(HeartbeatIntervalBox.Text.Trim());

        s.AutoFullScan = FullScanBox.IsChecked == true;
        s.FullScanAgeHours = int.Parse(FullScanAgeBox.Text.Trim());
        s.FullScanCheckMinutes = int.Parse(FullScanIntervalBox.Text.Trim());
        s.InventoryOnAdd = InventoryOnAddBox.IsChecked == true;
        s.VendorVersionLookup = VendorLookupBox.IsChecked == true;

        s.MaxParallel = int.Parse(MaxParallelBox.Text.Trim());
        s.RestartDelaySeconds = int.Parse(RestartDelayBox.Text.Trim());
        s.RestartWaitMinutes = int.Parse(RestartWaitBox.Text.Trim());
        s.PushTimeoutMinutes = int.Parse(PushTimeoutBox.Text.Trim());

        s.PackagesDir = PackagesDirBox.Text.Trim();

        // In place: services hold Timing.Current, which is this same object.
        foreach (var (f, box) in _timing) f.Set(s.Timing, int.Parse(box.Text.Trim()));

        s.DellClientId = DellIdBox.Text.Trim();
        s.WarrantyRecheckDays = int.Parse(WarrantyRecheckBox.Text.Trim());
        if (DellSecretBox.Password.Trim() is { Length: > 0 } secret) s.DellClientSecretDpapi = SecretProtector.Protect(secret);
        else if (_clearDell) s.DellClientSecretDpapi = "";

        s.MessageDisplaySeconds = int.Parse(MessageSecondsBox.Text.Trim());
        s.MessageTemplates = TemplatesBox.Text.Split('\n')
            .Select(l => Models.MessageText.ToPlain(l)).Where(l => l.Length > 0).Distinct().ToList();
    }

    /// <summary>
    /// Every number checked before anything is applied, so a half-valid dialog never leaves the
    /// settings half-changed. Used to fall back silently to the old value; with this many
    /// timings that would hide typos, so OK now refuses and says which field and which tab.
    /// </summary>
    private bool Validate()
    {
        var bad = new List<(string Tab, string What)>();
        void Check(string tab, string what, TextBox box, int min, int max)
        {
            if (!int.TryParse(box.Text.Trim(), out var v) || v < min || v > max) bad.Add((tab, $"{what} ({min}-{max})"));
        }

        Check("General", "Heartbeat due after", HeartbeatAgeBox, 1, 10080);
        Check("General", "Heartbeat check interval", HeartbeatIntervalBox, 15, 86400);
        Check("General", "Full scan due after", FullScanAgeBox, 1, 8760);
        Check("General", "Full scan check interval", FullScanIntervalBox, 1, 1440);
        Check("General", "Machines at once", MaxParallelBox, 1, 256);
        Check("General", "Restart countdown", RestartDelayBox, 1, 315360000);
        Check("General", "Restart wait", RestartWaitBox, 1, 1440);
        Check("General", "Push command timeout", PushTimeoutBox, 1, 1440);
        foreach (var (f, box) in _timing) Check("Timing", $"{f.Group}: {f.Label}", box, f.Min, f.Max);
        Check("Warranty", "Re-ask Dell after", WarrantyRecheckBox, 1, 3650);
        Check("Messages", "Popup time on screen", MessageSecondsBox, 10, 86400);

        if (bad.Count == 0) { ErrorText.Text = ""; return true; }
        ErrorText.Text = $"Fix {bad.Count} value(s) first: " + string.Join("; ", bad.Take(4).Select(b => $"{b.Tab} > {b.What}")) +
                         (bad.Count > 4 ? " …" : "");
        Tabs.SelectedIndex = bad[0].Tab switch { "General" => 0, "Timing" => 1, "Warranty" => 2, _ => 3 };
        return false;
    }

    private void ClearDell_Click(object sender, RoutedEventArgs e)
    {
        _clearDell = true;
        DellIdBox.Text = "";
        DellSecretBox.Password = "";
        DellSecretState.Text = "The key will be removed when you press OK.";
    }

    private void BrowsePackagesDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Package folder",
            InitialDirectory = string.IsNullOrWhiteSpace(PackagesDirBox.Text) ? PackageStore.DefaultRoot : PackagesDirBox.Text
        };
        if (dlg.ShowDialog(this) == true) PackagesDirBox.Text = dlg.FolderName;
    }

    private void DefaultPackagesDir_Click(object sender, RoutedEventArgs e) => PackagesDirBox.Text = "";

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Validate()) DialogResult = true;
    }
}
