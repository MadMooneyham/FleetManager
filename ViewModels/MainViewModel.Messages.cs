using System.Runtime.Versioning;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;

namespace FleetConsole.ViewModels;

/// <summary>
/// Popups for whoever is signed in to the targets. Runs on each target (msg.exe), so it goes
/// through the job engine like any other remote action and gets a line per machine - but with
/// queuePerTarget: false, like the quick check. A message is harmless alongside any other job,
/// and "your machine restarts in ten minutes" is exactly what you want to send while a
/// deployment is still working on that machine; queueing it behind the deployment would deliver
/// it after the fact.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    public RelayCommand SendMessageCommand { get; private set; } = null!;
    public RelayCommand MessageRebootDueCommand { get; private set; } = null!;

    private void BuildMessageCommands()
    {
        // Selection only, never "all shown": a popup on every screen in the building is not
        // something a stray click should be able to do.
        SendMessageCommand = new RelayCommand(() => SendMessageFlow(Require()));
        MessageRebootDueCommand = new RelayCommand(MessageRebootDueFlow);
    }

    public void SendMessageTo(FleetTarget t) => SendMessageFlow(new[] { t }, header: $"To everyone signed in on {t.Name}");

    private void SendMessageFlow(IReadOnlyList<FleetTarget> targets, string? initialText = null, string? header = null)
    {
        var windows = targets.Where(t => !t.IsLinux).ToList();
        if (windows.Count == 0)
        {
            if (targets.Count > 0) Info("Messages need Windows; the selected machines are all Linux targets.");
            return;
        }
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        var dlg = new MessageDialog(header ?? $"To everyone signed in on {windows.Count} machine(s): {NameList(windows, 8)}",
                                    Settings.MessageTemplates, Settings.MessageDisplaySeconds, initialText) { Owner = owner };
        if (dlg.ShowDialog() != true) return;

        if (dlg.SaveAsTemplate && !Settings.MessageTemplates.Contains(dlg.Text))
        {
            Settings.MessageTemplates.Add(dlg.Text);
            SaveSettings();
        }
        Observe(SendMessageAsync(windows, dlg.Text, dlg.Seconds), "Message");
    }

    /// <summary>
    /// Machines whose pending-reboot flag is set, from their last inventory. Picked explicitly
    /// and listed in the dialog header, rather than "whatever the grid happens to show", so it is
    /// clear exactly who gets the popup.
    /// </summary>
    private void MessageRebootDueFlow()
    {
        var due = Targets.Where(t => !t.IsLinux && t.PendingReboot == true).ToList();
        if (due.Count == 0)
        {
            Info("No machine has a pending reboot in its last inventory. Run Inventory or a full scan first if that is out of date.");
            return;
        }
        var template = Settings.MessageTemplates.FirstOrDefault(m => m.Contains("restart", StringComparison.OrdinalIgnoreCase));
        SendMessageFlow(due, template,
            $"To everyone signed in on the {due.Count} machine(s) with a reboot due: {NameList(due, 8)}");
    }

    public Task SendMessageAsync(IReadOnlyList<FleetTarget> targets, string text, int seconds)
    {
        Log.WriteBlock($"message to {targets.Count} machine(s), {seconds}s on screen", text);
        var preview = text.Length > 60 ? text[..60].Replace("\r\n", " ") + "…" : text.Replace("\r\n", " ");
        return RunJobAsync("Message", $"\"{preview}\"", targets,
            (t, ct) => SendMessageToAsync(t.Name, text, seconds, ct),
            (t, o) => new JobLine { Computer = t.Name, Outcome = o.Result, Detail = o.Text, ExitCode = o.ExitCode },
            (t, o) =>
            {
                if (o.IsOk) RecordEvent(t, $"Message shown ({o.Summary}): \"{preview}\"");
                if (o.Result == "Not reached" && t.Status == TargetStatus.Online) t.Status = TargetStatus.NoWinRm;
            },
            queuePerTarget: false);
    }

    /// <summary>Also used as a step of a scheduled restart. Carries its own time limit, because
    /// a message job is never worth waiting on for longer than the single-action timeout.</summary>
    private async Task<RemoteOutcome> SendMessageToAsync(string computer, string text, int seconds, CancellationToken ct)
    {
        int minutes = Timing.Current.RemoteActionTimeoutMinutes;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(minutes));
        try
        {
            return await _ps.RunAsync(computer, RemoteScripts.SendMessage, new object?[] { text, seconds }, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new RemoteOutcome(computer, "Timed out", $"No answer within {minutes} minute(s); the message may not have been shown.");
        }
    }
}
