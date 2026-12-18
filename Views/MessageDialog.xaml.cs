using System.Windows;
using System.Windows.Controls;
using FleetConsole.Models;

namespace FleetConsole.Views;

public partial class MessageDialog : Window
{
    private const string NoTemplate = "(none)";

    public MessageDialog(string header, IReadOnlyList<string> templates, int seconds, string? initialText = null)
    {
        InitializeComponent();
        HeaderText.Text = header;
        TemplateBox.ItemsSource = new[] { NoTemplate }.Concat(templates).ToList();
        TemplateBox.SelectedIndex = 0;
        SecondsBox.Text = seconds.ToString();
        BodyBox.MaxLength = MessageText.MaxLength;
        if (!string.IsNullOrEmpty(initialText)) BodyBox.Text = initialText;
        BodyBox.Focus();
    }

    /// <summary>Exactly what will be sent: already reduced to plain text.</summary>
    public string Text { get; private set; } = "";
    public int Seconds { get; private set; }
    public bool SaveAsTemplate => SaveTemplateBox.IsChecked == true;

    private void Template_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (TemplateBox.SelectedItem is string t && t != NoTemplate) BodyBox.Text = t;
    }

    private void Message_Changed(object sender, TextChangedEventArgs e)
    {
        if (!MessageText.ChangesText(BodyBox.Text)) { PlainNote.Visibility = Visibility.Collapsed; return; }
        PlainNote.Text = "Sent as plain text (the target's PowerShell cannot pass anything else to msg.exe):\n" + MessageText.ToPlain(BodyBox.Text);
        PlainNote.Visibility = Visibility.Visible;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var plain = MessageText.ToPlain(BodyBox.Text);
        if (plain.Length == 0) { Note("Type a message first."); return; }
        if (!int.TryParse(SecondsBox.Text.Trim(), out var s) || s is < 10 or > 86400)
        {
            Note("Time on screen must be between 10 and 86400 seconds (a day).");
            return;
        }
        Text = plain;
        Seconds = s;
        DialogResult = true;
    }

    private void Note(string text) =>
        System.Windows.MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Information);
}
