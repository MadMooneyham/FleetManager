using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using FleetConsole.Models;
using FleetConsole.Services;

namespace FleetConsole.Views;

public enum DeployAction { Deploy, CheckApplicability }

public partial class DeployDialog : Window
{
    /// <summary>ListBox display wrapper — a Package's own label needs the load error folded in.</summary>
    private sealed class PackageItem
    {
        public required Package Package { get; init; }
        public string ListLabel => Package.IsValid
            ? $"{Package.DisplayName}  ({Package.Manifest!.Version})"
            : $"⚠ {Package.DisplayName}";
    }

    public DeployDialog(List<Package> packages)
    {
        InitializeComponent();
        TargetHint.Text = "Uses the machines selected in the main list.";
        Populate(packages);
    }

    public Package? SelectedPackage { get; private set; }
    public DeployAction ChosenAction { get; private set; }

    private void Populate(List<Package> packages)
    {
        FolderText.Text = PackageStore.Root;
        PackageList.ItemsSource = packages.Select(p => new PackageItem { Package = p }).ToList();
        if (PackageList.Items.Count > 0) PackageList.SelectedIndex = 0;
        else ShowEmpty();
    }

    private void ShowEmpty()
    {
        NameText.Text = "No packages found.";
        VersionText.Text = "";
        DescriptionText.Text = $"Drop a package folder (with its own package.json) into:\n{PackageStore.Root}";
        DetectText.Text = "";
        StepsText.Text = "";
        ErrorText.Text = "";
    }

    private void PackageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PackageList.SelectedItem is not PackageItem item) { SelectedPackage = null; return; }
        SelectedPackage = item.Package;
        var pkg = item.Package;

        if (!pkg.IsValid)
        {
            NameText.Text = pkg.FolderName;
            VersionText.Text = "";
            DescriptionText.Text = "";
            DetectText.Text = "";
            StepsText.Text = "";
            ErrorText.Text = "This package cannot be used: " + pkg.LoadError;
            return;
        }

        var m = pkg.Manifest!;
        NameText.Text = m.Name;
        VersionText.Text = m.Version;
        DescriptionText.Text = m.Description;
        DetectText.Text = m.Detect is { Command.Length: > 0 }
            ? $"Skips machines already at or above version {m.Detect.MinVersion}."
            : "None — this package always runs, on every target it is pointed at.";
        var steps = m.ExpandedSteps().Select((s, i) => $"{i + 1}. {DescribeStep(s)}").ToList();
        steps.Add("then: rescan inventory and installed software (only if the machine was touched)");
        StepsText.Text = string.Join(Environment.NewLine, steps);        ErrorText.Text = "";
    }

    private static string DescribeStep(PackageStep s) => s.Type switch
    {
        PackageStepType.Copy => $"Copy {string.Join(", ", s.Files)} to the working folder",
        PackageStepType.Cleanup => "Clean up: remove the copied files and folders from the working folder",
        PackageStepType.RunCommand => $"Run: {PushService.Shorten(s.Command ?? "", 90)}  (success = exit " +
                                      $"{string.Join(", ", s.SuccessCodes ?? ExitCodes.DefaultSuccess.ToList())})",
        PackageStepType.RebootAndWait => (s.SkipWarning ? "Restart immediately, no warning" : $"Restart with a {s.DelaySeconds ?? 60}s warning") +
                                         $", wait up to {Math.Max(60, s.TimeoutSeconds) / 60} min for it to come back",
        PackageStepType.Verify => "Verify the install actually took",
        _ => $"Unknown step type '{s.Type}'"
    };
    private void Refresh_Click(object sender, RoutedEventArgs e) =>
        RefreshKeeping((PackageList.SelectedItem as PackageItem)?.Package.FolderName);

    private void RefreshKeeping(string? folderName)
    {
        Populate(PackageStore.List());
        if (folderName is null) return;
        var items = (List<PackageItem>)PackageList.ItemsSource;
        var again = items.FirstOrDefault(i => i.Package.FolderName == folderName);
        if (again is not null) PackageList.SelectedItem = again;
    }

    private void NewPackage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PackageEditorDialog(null) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Changed) RefreshKeeping(dlg.SavedFolderName);
    }

    private void EditPackage_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPackage is null) { MessageBox.Show("Select a package first."); return; }
        var folderName = SelectedPackage.FolderName;
        var dlg = new PackageEditorDialog(SelectedPackage) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Changed) RefreshKeeping(folderName);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PackageStore.EnsureCreated();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{PackageStore.Root}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Mad Mooney's Magic Management Console TM"); }
    }

    private void CheckApplicability_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirmed()) return;
        ChosenAction = DeployAction.CheckApplicability;
        DialogResult = true;
    }

    private void Deploy_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirmed()) return;
        ChosenAction = DeployAction.Deploy;
        DialogResult = true;
    }

    private bool Confirmed()
    {
        if (SelectedPackage is null) { MessageBox.Show("Select a package first."); return false; }
        if (!SelectedPackage.IsValid)
        {
            MessageBox.Show("This package cannot be used: " + SelectedPackage.LoadError);
            return false;
        }
        return true;
    }
}
