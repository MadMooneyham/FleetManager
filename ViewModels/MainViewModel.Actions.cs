using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;
using Microsoft.Win32;

namespace FleetConsole.ViewModels;

/// <summary>Script runner, software, updates, push and export.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    // ---- script library ---------------------------------------------------------------------

    public ObservableCollection<string> ScriptNames { get; }

    private string? _selectedScript;
    public string? SelectedScriptName
    {
        get => _selectedScript;
        set
        {
            if (!Set(ref _selectedScript, value)) return;
            if (!string.IsNullOrEmpty(value)) ScriptText = ScriptLibrary.Read(value);
        }
    }

    private string _scriptText = "";
    public string ScriptText { get => _scriptText; set => Set(ref _scriptText, value); }

    private void SaveScriptFlow()
    {
        var dlg = new InputDialog
        {
            Owner = Application.Current.MainWindow,
            Title = "Save script",
            Prompt = "Save script as:",
            Value = _selectedScript ?? ""
        };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;

        var name = ScriptLibrary.Sanitize(dlg.Value);
        if (ScriptLibrary.Exists(name) && name != _selectedScript &&
            !Confirm($"Overwrite the saved script '{name}'?")) return;

        ScriptLibrary.Write(name, ScriptText);
        RefreshScriptNames(name);
        Log.Write($"Saved script '{name}'.");
    }

    private void DeleteScriptFlow()
    {
        if (string.IsNullOrEmpty(_selectedScript)) return;
        if (!Confirm($"Delete the saved script '{_selectedScript}'?")) return;
        ScriptLibrary.Delete(_selectedScript);
        Log.Write($"Deleted script '{_selectedScript}'.");
        ScriptText = "";
        RefreshScriptNames(null);
    }

    private void RefreshScriptNames(string? select)
    {
        ScriptNames.Clear();
        foreach (var n in ScriptLibrary.List()) ScriptNames.Add(n);
        SelectedScriptName = select;
    }

    private Task RunScriptFlowAsync()
    {
        if (string.IsNullOrWhiteSpace(ScriptText)) { Info("The script box is empty."); return Task.CompletedTask; }
        var sel = Require();
        if (sel.Count == 0) return Task.CompletedTask;

        var label = _selectedScript ?? "(unsaved script)";
        if (!Confirm($"Run '{label}' on {sel.Count} target(s)?\n\n{NameList(sel)}")) return Task.CompletedTask;

        Log.Write($@"Script '{label}' run by {Environment.UserDomainName}\{Environment.UserName} on: " +
                  string.Join(", ", sel.Select(t => t.Name)));
        Log.WriteBlock("script text", ScriptText);

        return SimpleJobAsync($"Script: {label}", label, RemoteScripts.RunUserScript,
                              null, new object?[] { ScriptText }, sel, $"Run script '{label}'");
    }

    // ---- updates -----------------------------------------------------------------------------
    // Filled per machine by the Updates and Installed-updates parts of a scan (ReplaceUpdateRows).

    public ObservableCollection<UpdateRow> Updates { get; } = new();
    // ---- push -----------------------------------------------------------------------------------

    private async Task PushFlowAsync()
    {
        var sel = Require();
        if (sel.Count == 0) return;

        var dlg = new PushDialog
        {
            Owner = Application.Current.MainWindow,
            Destination = Settings.PushDestination,
            TimeoutMinutes = Settings.PushTimeoutMinutes
        };
        if (dlg.ShowDialog() != true) return;

        var files = new List<string>();
        foreach (var raw in dlg.FilesText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = raw.Trim().Trim('"');
            if (p.Length == 0) continue;
            if (!File.Exists(p) && !Directory.Exists(p)) { Info($"Not a file or folder: {p}"); return; }
            files.Add(Path.GetFullPath(p));
        }
        if (files.Count == 0) { Info("No files or folders chosen."); return; }

        var dest = dlg.Destination.Trim().TrimEnd('\\');
        if (dest.Length < 3 || dest[1] != ':' || dest[2] != '\\')
        {
            Info(@"The destination must be a local path on the target, such as C:\Temp\FleetConsole.");
            return;
        }

        var req = new PushRequest
        {
            LocalFiles = files,
            Destination = dest,
            Command = string.IsNullOrWhiteSpace(dlg.CommandText) ? null : dlg.CommandText.Trim(),
            TimeoutSeconds = Math.Max(60, dlg.TimeoutMinutes * 60),
            DeleteAfter = dlg.DeleteAfter
        };

        var mb = req.TotalBytes / 1024d / 1024d;
        var sb = new StringBuilder($"Push {CopySources.Describe(files)}, {mb:0.#} MB, to {sel.Count} target(s)?\n\n");
        sb.AppendLine($"Destination: {dest}");
        if (req.Command is not null) sb.Append("\nThen run:\n").AppendLine(req.Command);
        if (req.DeleteAfter) sb.AppendLine("\nThe pushed files and folders are deleted afterwards.");
        sb.AppendLine($"\nTotal over the wire: about {req.TotalBytes * sel.Count / 1024d / 1024d / 1024d:0.##} GB.");
        sb.AppendLine().AppendLine(NameList(sel));
        if (!Confirm(sb.ToString())) return;

        Settings.PushDestination = dest;
        Settings.PushTimeoutMinutes = dlg.TimeoutMinutes;
        SaveSettings();

        Log.Write($@"Push by {Environment.UserDomainName}\{Environment.UserName} -> {dest} on {sel.Count} target(s): " +
                  string.Join(", ", files.Select(Path.GetFileName)));
        if (req.Command is not null) Log.WriteBlock("push command", req.Command);

        await RunJobAsync("Push", $"{CopySources.Describe(files)} -> {dest}", sel,
            (t, ctx, ct) => _push.PushAsync(t.Name, req, ctx.Rep, ct),
            (t, o) => new JobLine { Computer = t.Name, Outcome = o.Result, Detail = o.Text, ExitCode = o.ExitCode },
            (t, o) => { if (!o.IsOk) t.Error = o.Text; });
    }

    // ---- export ------------------------------------------------------------------------------------

    private void ExportFlow()
    {
        var rows = TargetsView.Cast<FleetTarget>().ToList();
        if (rows.Count == 0) { Info("Nothing to export."); return; }

        var sfd = new SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv",
            FileName = $"fleet-{DateTime.Now:yyyyMMdd-HHmm}.csv"
        };
        if (sfd.ShowDialog() != true) return;

        var sb = new StringBuilder();
        sb.AppendLine("Name,Status,Group,Note,IP,MAC,OS,Build,Model,Serial,CPU,ConsoleUser,LastBoot,Uptime," +
                      "DiskFreeGB,DiskSizeGB,RAMGB,PendingReboot,BitLocker,LastUpdate,UpdatesAvailable,LastChecked," +
                      "ShipDate,HardwareAgeYears,AgeFrom,Warranty,WarrantyEnd,WarrantyCoverage,ReplacementScore,ReplacementWhy," +
                      "AppsBehind,OutdatedApps,Error");
        foreach (var t in rows)
            sb.AppendLine(string.Join(',', new[]
            {
                t.Name, t.StatusText, t.Group, t.Note, t.Ip, t.Mac, t.Os, t.Build, t.Model, t.Serial, t.Cpu,
                t.ConsoleUser, t.LastBoot?.ToString("yyyy-MM-dd HH:mm") ?? "", t.UptimeText,
                t.DiskFreeGb?.ToString() ?? "", t.DiskSizeGb?.ToString() ?? "", t.RamGb?.ToString() ?? "",
                t.PendingRebootText, t.BitLocker, t.LastUpdate, t.UpdatesAvailable?.ToString() ?? "",
                t.LastChecked?.ToString("yyyy-MM-dd HH:mm") ?? "",
                t.ShipDateText, t.HardwareAgeYears?.ToString() ?? "", t.AgeBasisText,
                t.WarrantyText, t.WarrantyEndText, t.WarrantyLevel, t.ReplacementScore?.ToString() ?? "", t.ReplacementWhy,
                t.AppsBehind?.ToString() ?? "", t.AppsBehindText,
                t.Error
            }.Select(Csv)));

        File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
        Log.Write($"Exported {rows.Count} rows to {sfd.FileName}");
    }

    private void ExportJobFlow()
    {
        if (SelectedJob is null) { Info("Select a job first."); return; }
        var sfd = new SaveFileDialog
        {
            Filter = "Text file (*.txt)|*.txt",
            FileName = $"{SelectedJob.Kind.Replace(' ', '-')}-{SelectedJob.Started:yyyyMMdd-HHmm}.txt"
        };
        if (sfd.ShowDialog() != true) return;
        File.WriteAllText(sfd.FileName, SelectedJob.ToPlainText(), Encoding.UTF8);
        Log.Write($"Exported job '{SelectedJob.Kind}' to {sfd.FileName}");
    }

    private static string Csv(string? s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n')
            ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}

public sealed class UpdateRow
{
    public string Computer { get; init; } = "";
    /// <summary>Which scan part wrote it ("Available" or "Installed"), so a rescan replaces only its own rows.</summary>
    public string Source { get; init; } = "";
    public string Status { get; init; } = "";
    public string Kb { get; init; } = "";
    public string Title { get; init; } = "";
    public string Severity { get; init; } = "";
    public string Date { get; init; } = "";
}
