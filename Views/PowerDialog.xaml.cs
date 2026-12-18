using System.Windows;

namespace FleetConsole.Views;

/// <summary>Options for a restart or shutdown: warning, message, force, and (restart only)
/// whether to wait for the machine to return and rescan it.</summary>
public partial class PowerDialog : Window
{
    private readonly bool _isRestart;

    // The one countdown box holds a short countdown normally, and the time people have to answer
    // when asking first. Each mode remembers its own number as the box is switched between them.
    private string _normalDelay = "60", _askDelay = "300";
    private bool _syncing;

    public PowerDialog(string action, int delaySeconds, string message, bool skipWarning, bool wait, int waitMinutes,
                       bool askFirst = false, int askSeconds = 300)
    {
        InitializeComponent();
        _isRestart = action == "Restart";
        Title = _isRestart ? "Restart" : "Shut down";
        Intro.Text = _isRestart
            ? "Restarts the selected machines. Every phase is tracked in the Jobs tab: the request, the machine going down, and the machine coming back."
            : "Shuts the selected machines down. Nothing here can turn them back on except Wake-on-LAN.";
        DefaultText.Text = "Default: \"" + Services.RebootTracker.DefaultMessage(_isRestart ? "Restart" : "Shutdown", "<you>") + "\"";

        _syncing = true;
        _normalDelay = Math.Max(0, delaySeconds).ToString();
        _askDelay = Math.Clamp(askSeconds, 30, 3600).ToString();
        bool ask = askFirst && !skipWarning;
        AskBox.IsChecked = ask;
        DelayBox.Text = ask ? _askDelay : _normalDelay;
        _syncing = false;
        ApplyAskState();
        MessageText.Text = message;
        SkipBox.IsChecked = skipWarning;
        WaitBox.IsChecked = wait;
        WaitMinutesBox.Text = Math.Max(1, waitMinutes).ToString();
        WaitPanel.Visibility = _isRestart ? Visibility.Visible : Visibility.Collapsed;
        AtDateBox.SelectedDate = DateTime.Today;
        Skip_Changed(null, null!);
    }

    public bool SkipWarning => SkipBox.IsChecked == true;
    /// <summary>Ask the people at the machine first; DelaySeconds is then how long they have to answer.</summary>
    public bool AskFirst => AskBox.IsChecked == true && !SkipWarning && !IsScheduled;
    public int DelaySeconds => SkipWarning ? 0 : (int.TryParse(DelayBox.Text.Trim(), out var d) && d is >= 1 and <= 315360000 ? d : 60);
    public string Message => SkipWarning ? "" : MessageText.Text.Trim();
    public bool ForceClose => ForceBox.IsChecked == true;
    public bool WaitAndRescan => _isRestart && !IsScheduled && WaitBox.IsChecked == true;
    public int WaitMinutes => int.TryParse(WaitMinutesBox.Text.Trim(), out var m) && m >= 1 ? m : 15;

    /// <summary>Set (local time) when "At" was chosen and validated.</summary>
    public DateTime? ScheduledAt { get; private set; }
    public bool IsScheduled => !SkipWarning && AtRadio.IsChecked == true;
    public bool MessageNow => IsScheduled && MessageNowBox.IsChecked == true;

    private void Ask_Changed(object? sender, RoutedEventArgs e)
    {
        if (_syncing || AskNote is null) return;
        // Swap the countdown box between its two remembered numbers.
        if (AskBox.IsChecked == true) { _normalDelay = DelayBox.Text; DelayBox.Text = _askDelay; }
        else { _askDelay = DelayBox.Text; DelayBox.Text = _normalDelay; }
        ApplyAskState();
    }

    /// <summary>Asking replaces the countdown, the schedule and "no warning": they are different answers
    /// to the same question, so turning one on turns the others off.</summary>
    private void ApplyAskState()
    {
        bool ask = AskBox.IsChecked == true;
        _syncing = true;
        if (ask) { SkipBox.IsChecked = false; CountdownRadio.IsChecked = true; }
        _syncing = false;
        AskNote.Visibility = ask ? Visibility.Visible : Visibility.Collapsed;
        SkipBox.IsEnabled = !ask;
        AtRadio.IsEnabled = !ask;
        Skip_Changed(null, null!);
    }

    private void Skip_Changed(object? sender, RoutedEventArgs e)
    {
        if (WarnPanel is null) return;
        // "No warning" and "ask first" exclude each other.
        if (!_syncing && AskBox is not null && SkipBox.IsChecked == true && AskBox.IsChecked == true)
        {
            _syncing = true; AskBox.IsChecked = false; _syncing = false;
        }
        if (AskBox is not null) AskBox.IsEnabled = SkipBox.IsChecked != true;
        WarnPanel.IsEnabled = !SkipWarning;
        WarnPanel.Opacity = SkipWarning ? 0.45 : 1;
        SkipNote.Visibility = SkipWarning ? Visibility.Visible : Visibility.Collapsed;
        When_Changed(null, null!);
    }

    private void When_Changed(object? sender, RoutedEventArgs e)
    {
        if (AtPanel is null || WaitPanel is null) return;
        AtPanel.Visibility = IsScheduled ? Visibility.Visible : Visibility.Collapsed;
        WaitPanel.IsEnabled = !IsScheduled;
        WaitPanel.Opacity = IsScheduled ? 0.45 : 1;
        NoWaitNote.Visibility = IsScheduled && _isRestart ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (IsScheduled)
        {
            if (AtDateBox.SelectedDate is not { } day ||
                !TimeSpan.TryParseExact(AtTimeBox.Text.Trim(), new[] { @"h\:mm", @"hh\:mm" }, null, out var time) || time >= TimeSpan.FromDays(1))
            {
                ShowNote("Pick a date and type the time as HH:mm, 24-hour (for example 22:00).");
                return;
            }
            var at = day.Date + time;
            if (at < DateTime.Now.AddMinutes(2)) { ShowNote("Pick a time at least two minutes from now."); return; }
            if (at > DateTime.Now.AddDays(30)) { ShowNote("Pick a time within the next 30 days."); return; }
            ScheduledAt = at;
        }
        else if (AskFirst && !(int.TryParse(DelayBox.Text.Trim(), out var answerSeconds) && answerSeconds is >= 30 and <= 3600))
        {
            ShowNote("Give people between 30 and 3600 seconds to answer.");
            return;
        }
        else if (!SkipWarning && !(int.TryParse(DelayBox.Text.Trim(), out var d) && d >= 1))
        {
            ShowNote("The countdown must be at least 1 second. To act immediately, tick 'Skip the warning' instead.");
            return;
        }
        DialogResult = true;
    }

    private static void ShowNote(string text) =>
        System.Windows.MessageBox.Show(text, "Mad Mooney's Magic Management Console TM", MessageBoxButton.OK, MessageBoxImage.Information);
}
