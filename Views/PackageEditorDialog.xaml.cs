using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FleetConsole.Models;
using FleetConsole.Services;
using Microsoft.Win32;

namespace FleetConsole.Views;

public partial class PackageEditorDialog : Window
{
    /// <summary>Mutable, observable mirror of a PackageStep while it is being edited. ListBox
    /// data binding refreshes each row's Summary automatically off this — no manual re-bind
    /// needed for a field edit, only for add/remove/reorder of the step list itself.</summary>
    private sealed class EditableStep : ObservableObject
    {
        private string _type = PackageStepType.Copy;
        public string Type { get => _type; set { if (Set(ref _type, value)) Raise(nameof(Summary)); } }

        public ObservableCollection<string> Files { get; } = new();

        private string _command = "";
        public string Command { get => _command; set { if (Set(ref _command, value)) Raise(nameof(Summary)); } }

        private int _timeoutSeconds = 600;
        public int TimeoutSeconds { get => _timeoutSeconds; set { if (Set(ref _timeoutSeconds, value)) Raise(nameof(Summary)); } }

        /// <summary>Kept as the text the operator typed ("0, 3010"); parsed at save time so a
        /// half-typed value is never lost or rejected mid-edit.</summary>
        public string SuccessCodesText { get; set; } = "";

        public string Message { get; set; } = "";
        private bool _skipWarning;
        public bool SkipWarning { get => _skipWarning; set { if (Set(ref _skipWarning, value)) Raise(nameof(Summary)); } }
        private int _delaySeconds = 60;
        public int DelaySeconds { get => _delaySeconds; set { if (Set(ref _delaySeconds, value)) Raise(nameof(Summary)); } }

        public EditableStep() => Files.CollectionChanged += (_, _) => Raise(nameof(Summary));

        public string Summary => Type switch
        {
            PackageStepType.Copy => $"Copy: {(Files.Count > 0 ? string.Join(", ", Files) : "(no files yet)")}",
            PackageStepType.RunCommand => $"Run: {(string.IsNullOrWhiteSpace(Command) ? "(no command yet)" : Command.ReplaceLineEndings(" "))}",
            PackageStepType.RebootAndWait => SkipWarning
                ? $"Restart now, no warning; wait up to {TimeoutSeconds / 60.0:0.#} min"
                : $"Restart in {DelaySeconds}s; wait up to {TimeoutSeconds / 60.0:0.#} min",
            PackageStepType.Verify => "Verify the install took",
            PackageStepType.Cleanup => "Clean up the copied files",
            _ => Type
        };

        /// <summary>Codes typed as text to codes; null (meaning the 0 and 3010 default) when blank.
        /// Returns false for anything that is not a comma-separated list of integers.</summary>
        public bool TryParseCodes(out List<int>? codes)
        {
            codes = null;
            if (string.IsNullOrWhiteSpace(SuccessCodesText)) return true;
            var list = new List<int>();
            foreach (var part in SuccessCodesText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(part, out var c)) return false;
                list.Add(c);
            }
            codes = list.Count > 0 ? list : null;
            return true;
        }

        public PackageStep ToStep()
        {
            TryParseCodes(out var codes);
            bool copy = Type == PackageStepType.Copy, run = Type == PackageStepType.RunCommand, reboot = Type == PackageStepType.RebootAndWait;
            return new PackageStep
            {
                Type = Type,
                Files = copy ? Files.ToList() : new List<string>(),
                Command = run && !string.IsNullOrWhiteSpace(Command) ? Command : null,
                TimeoutSeconds = run || reboot ? TimeoutSeconds : 0,
                SuccessCodes = run ? codes : null,
                Message = reboot && !SkipWarning && !string.IsNullOrWhiteSpace(Message) ? Message.Trim() : null,
                SkipWarning = reboot && SkipWarning,
                DelaySeconds = reboot && !SkipWarning ? DelaySeconds : null
            };
        }

        public static EditableStep From(PackageStep s)
        {
            var e = new EditableStep
            {
                Type = s.Type, Command = s.Command ?? "", TimeoutSeconds = s.TimeoutSeconds,
                SuccessCodesText = s.SuccessCodes is { Count: > 0 } c ? string.Join(", ", c) : "",
                Message = s.Message ?? "", SkipWarning = s.SkipWarning, DelaySeconds = s.DelaySeconds ?? 60
            };
            foreach (var f in s.Files) e.Files.Add(f);
            return e;
        }
    }
    private readonly Package? _existing;
    private readonly List<EditableStep> _steps = new();
    private EditableStep? _current;
    private bool _populating;

    /// <summary>True once Save or Delete actually changed something on disk, so the caller
    /// knows to refresh its package list.</summary>
    public bool Changed { get; private set; }

    /// <summary>The folder name written by Save, so the caller can select it after refreshing.
    /// Null after a Delete or if nothing was saved.</summary>
    public string? SavedFolderName { get; private set; }

    public PackageEditorDialog(Package? existing)
    {
        InitializeComponent();
        _existing = existing;

        NewStepTypeBox.ItemsSource = PackageStepType.Selectable;
        NewStepTypeBox.SelectedIndex = 0;
        StepTypeBox.ItemsSource = PackageStepType.Selectable;

        if (existing?.Manifest is { } m)
        {
            Title = $"Edit package — {existing.FolderName}";
            FolderNameBox.Text = existing.FolderName;
            FolderNameBox.IsEnabled = false;
            NameBox.Text = m.Name;
            VersionBox.Text = m.Version;
            DescriptionBox.Text = m.Description;
            if (m.Detect is { } d)
            {
                DetectEnabledBox.IsChecked = true;
                DetectCommandBox.Text = d.Command;
                MinVersionBox.Text = d.MinVersion;
            }
            _steps.AddRange(m.ExpandedSteps().Select(EditableStep.From));
        }
        else
        {
            Title = "New package";
            DeleteButton.Visibility = Visibility.Collapsed;
            VersionBox.Text = "1.0";
        }

        RebindSteps(selectIndex: _steps.Count > 0 ? 0 : -1);
        DetectEnabledBox_Changed(this, new RoutedEventArgs());
    }

    // ---- step list plumbing ----------------------------------------------------------------

    private void RebindSteps(int selectIndex)
    {
        StepsList.ItemsSource = null;
        StepsList.ItemsSource = _steps;
        if (selectIndex >= 0 && selectIndex < _steps.Count) StepsList.SelectedIndex = selectIndex;
        else ShowStepDetail(null);
    }

    private void StepsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowStepDetail(StepsList.SelectedItem as EditableStep);

    private void ShowStepDetail(EditableStep? step)
    {
        _populating = true;
        _current = step;

        bool has = step is not null;
        NoStepText.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        StepTypePanel.Visibility = has ? Visibility.Visible : Visibility.Collapsed;

        if (has)
        {
            StepTypeBox.SelectedItem = step!.Type;
            FilesList.ItemsSource = step.Files;
            StepCommandBox.Text = step.Command;
            StepTimeoutBox.Text = step.TimeoutSeconds.ToString();
            SuccessCodesBox.Text = step.SuccessCodesText;
            SkipWarningBox.IsChecked = step.SkipWarning;
            DelayBox.Text = step.DelaySeconds.ToString();
            RestartMessageBox.Text = step.Message;
            ApplyTypeVisibility(step.Type);
        }
        else
        {
            FilesPanel.Visibility = CommandPanel.Visibility = TimeoutPanel.Visibility = VerifyNoteText.Visibility =
                SuccessCodesPanel.Visibility = RestartPanel.Visibility = CleanupNoteText.Visibility = Visibility.Collapsed;
        }
        _populating = false;
    }

    private void ApplyTypeVisibility(string type)
    {
        static Visibility V(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        bool copy = type == PackageStepType.Copy, run = type == PackageStepType.RunCommand, reboot = type == PackageStepType.RebootAndWait;
        FilesPanel.Visibility = V(copy);
        CommandPanel.Visibility = V(run);
        SuccessCodesPanel.Visibility = V(run);
        RestartPanel.Visibility = V(reboot);
        TimeoutPanel.Visibility = V(run || reboot);
        TimeoutLabel.Text = reboot ? "Wait up to" : "Give up after";
        VerifyNoteText.Visibility = V(type == PackageStepType.Verify);
        CleanupNoteText.Visibility = V(type == PackageStepType.Cleanup);
        RestartWarnPanel.IsEnabled = SkipWarningBox.IsChecked != true;
        RestartWarnPanel.Opacity = SkipWarningBox.IsChecked == true ? 0.45 : 1;
    }
    private void StepTypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populating || _current is null || StepTypeBox.SelectedItem is not string t) return;
        _current.Type = t;
        ApplyTypeVisibility(t);
    }

    private void AddStep_Click(object sender, RoutedEventArgs e)
    {
        var step = new EditableStep { Type = (string)NewStepTypeBox.SelectedItem };
        _steps.Add(step);
        RebindSteps(_steps.Count - 1);
    }

    private void RemoveStep_Click(object sender, RoutedEventArgs e)
    {
        if (StepsList.SelectedItem is not EditableStep step) return;
        var i = _steps.IndexOf(step);
        _steps.Remove(step);
        RebindSteps(Math.Min(i, _steps.Count - 1));
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        var i = StepsList.SelectedIndex;
        if (i <= 0) return;
        (_steps[i - 1], _steps[i]) = (_steps[i], _steps[i - 1]);
        RebindSteps(i - 1);
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        var i = StepsList.SelectedIndex;
        if (i < 0 || i >= _steps.Count - 1) return;
        (_steps[i + 1], _steps[i]) = (_steps[i], _steps[i + 1]);
        RebindSteps(i + 1);
    }

    // ---- step detail field edits -------------------------------------------------------------

    private void StepCommand_Changed(object sender, TextChangedEventArgs e)
    {
        if (_populating || _current is null) return;
        _current.Command = StepCommandBox.Text;
    }

    private void SuccessCodes_Changed(object sender, TextChangedEventArgs e)
    {
        if (_populating || _current is null) return;
        _current.SuccessCodesText = SuccessCodesBox.Text;
    }

    private void RestartOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_populating || _current is null) return;
        _current.SkipWarning = SkipWarningBox.IsChecked == true;
        RestartWarnPanel.IsEnabled = !_current.SkipWarning;
        RestartWarnPanel.Opacity = _current.SkipWarning ? 0.45 : 1;
    }

    private void RestartOptions_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_populating || _current is null) return;
        if (int.TryParse(DelayBox.Text.Trim(), out var d) && d >= 1) _current.DelaySeconds = d;
        _current.Message = RestartMessageBox.Text;
    }

    private void StepTimeout_Changed(object sender, TextChangedEventArgs e)
    {
        if (_populating || _current is null) return;
        if (int.TryParse(StepTimeoutBox.Text.Trim(), out var v) && v > 0) _current.TimeoutSeconds = v;
    }

    private void AddFile_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) { MessageBox.Show("Select a step first."); return; }
        if (!PackageStore.IsValidFolderName(FolderNameBox.Text.Trim()))
        {
            MessageBox.Show("Give the package a valid folder name first — files are copied straight into it.");
            return;
        }

        var ofd = new OpenFileDialog { Multiselect = true };
        if (ofd.ShowDialog(this) != true) return;

        var dir = Path.Combine(PackageStore.Root, FolderNameBox.Text.Trim());
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { MessageBox.Show($"Could not create {dir}: {ex.Message}"); return; }

        foreach (var src in ofd.FileNames)
        {
            var name = Path.GetFileName(src);
            try
            {
                File.Copy(src, Path.Combine(dir, name), overwrite: true);
                if (!_current.Files.Contains(name, StringComparer.OrdinalIgnoreCase)) _current.Files.Add(name);
            }
            catch (Exception ex) { MessageBox.Show($"Could not copy {name}: {ex.Message}"); }
        }
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) { MessageBox.Show("Select a step first."); return; }
        if (!PackageStore.IsValidFolderName(FolderNameBox.Text.Trim()))
        {
            MessageBox.Show("Give the package a valid folder name first — folders are copied straight into it.");
            return;
        }

        var ofd = new OpenFolderDialog { Multiselect = true, Title = "Choose folders to include" };
        if (ofd.ShowDialog(this) != true) return;

        var pkgDir = Path.Combine(PackageStore.Root, FolderNameBox.Text.Trim());
        try { Directory.CreateDirectory(pkgDir); }
        catch (Exception ex) { MessageBox.Show($"Could not create {pkgDir}: {ex.Message}"); return; }

        foreach (var src in ofd.FolderNames)
        {
            var name = Path.GetFileName(src.TrimEnd('\\', '/'));
            var target = Path.Combine(pkgDir, name);
            try
            {
                // Picking a folder that is already inside the package folder just lists it.
                if (!string.Equals(Path.GetFullPath(src).TrimEnd('\\'), Path.GetFullPath(target).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    if (Path.GetFullPath(target).StartsWith(Path.GetFullPath(src).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("the package folder is inside the folder you picked");
                    CopyDirectory(src, target);
                }
                if (!_current.Files.Contains(name, StringComparer.OrdinalIgnoreCase)) _current.Files.Add(name);
            }
            catch (Exception ex) { MessageBox.Show($"Could not copy folder {name}: {ex.Message}"); }
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)), overwrite: true);
    }

    private void RemoveFile_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || FilesList.SelectedItem is not string name) return;
        _current.Files.Remove(name);
    }

    // ---- detection ---------------------------------------------------------------------------

    private void DetectEnabledBox_Changed(object sender, RoutedEventArgs e) =>
        DetectFieldsPanel.Visibility = DetectEnabledBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    // ---- save / delete -------------------------------------------------------------------------

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var folderName = FolderNameBox.Text.Trim();
        if (!PackageStore.IsValidFolderName(folderName))
        {
            MessageBox.Show("Folder name can't be blank and can't contain characters a filesystem would reject.");
            return;
        }

        var dir = Path.Combine(PackageStore.Root, folderName);
        if (_existing is null && File.Exists(Path.Combine(dir, "package.json")))
        {
            MessageBox.Show("A package with this folder name already exists. Pick a different name.");
            return;
        }

        var manifest = new PackageManifest
        {
            Name = NameBox.Text.Trim(),
            Version = VersionBox.Text.Trim(),
            Description = DescriptionBox.Text.Trim(),
            Detect = DetectEnabledBox.IsChecked == true
                ? new DetectSpec { Command = DetectCommandBox.Text.Trim(), MinVersion = MinVersionBox.Text.Trim() }
                : null,
            Steps = _steps.Select(s => s.ToStep()).ToList()
        };

        for (int i = 0; i < _steps.Count; i++)
            if (_steps[i].Type == PackageStepType.RunCommand && !_steps[i].TryParseCodes(out _))
            {
                MessageBox.Show($"Step {i + 1}: the success exit codes must be whole numbers separated by commas, for example 0, 3010.");
                return;
            }

        var error = PackageStore.Validate(manifest);
        if (error is not null) { MessageBox.Show(error); return; }
        if (manifest.Detect is not null && string.IsNullOrWhiteSpace(manifest.Detect.Command))
        {
            MessageBox.Show("Detection is enabled but has no command. Add one, or uncheck detection.");
            return;
        }

        try { PackageStore.SaveManifest(dir, manifest); }
        catch (Exception ex) { MessageBox.Show($"Could not save package.json: {ex.Message}"); return; }

        Changed = true;
        SavedFolderName = folderName;
        DialogResult = true;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_existing is null) return;
        var result = MessageBox.Show($"Permanently delete the package '{_existing.DisplayName}' and everything in its folder?",
            "Delete package", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        try { Directory.Delete(_existing.FolderPath, recursive: true); }
        catch (Exception ex) { MessageBox.Show($"Could not delete the package folder: {ex.Message}"); return; }

        Changed = true;
        DialogResult = true;
    }
}
