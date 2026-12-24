using Avalonia.Controls;
using Avalonia.Interactivity;
using UweCloud.Core;

namespace UweCloud.App;

/// <summary>Zeigt laufende Arbeit mit dem UC-Logo im Hintergrund. Schließen bricht ab, bis die Arbeit beendet ist.</summary>
public partial class ProgressWindow : Window
{
    bool _finished;

    /// <summary>Der Nutzer will abbrechen (Knopf oder Fenster schließen).</summary>
    public event Action? CancelRequested;

    public ProgressWindow() => InitializeComponent();

    public void SetStatus(string title, string status)
    {
        TitleText.Text = title;
        StatusText.Text = status;
        PathText.Text = "";
        CountText.Text = "";
        Bar.IsVisible = true;
        Bar.IsIndeterminate = true;
        ActionButton.IsEnabled = true;
    }

    public void Report(MirrorProgress p)
    {
        if (_finished || p.Total <= 0) return;
        Bar.IsIndeterminate = false;
        Bar.Maximum = p.Total;
        Bar.Value = p.Done;
        CountText.Text = $"{p.Done} von {p.Total}";
        PathText.Text = p.CurrentPath;
    }

    /// <summary>Arbeit beendet: Ergebnis anzeigen, das Fenster lässt sich jetzt schließen.</summary>
    public void ShowResult(string title, string text)
    {
        _finished = true;
        TitleText.Text = title;
        StatusText.Text = text;
        PathText.Text = "";
        CountText.Text = "";
        Bar.IsVisible = false;
        ActionButton.Content = "Schließen";
        ActionButton.IsEnabled = true;
    }

    /// <summary>Arbeit beendet: Fenster sofort schließen.</summary>
    public void Finish()
    {
        _finished = true;
        Close();
    }

    void RequestCancel()
    {
        ActionButton.IsEnabled = false;
        PathText.Text = "Breche ab…";
        CancelRequested?.Invoke();
    }

    void OnAction(object? sender, RoutedEventArgs e)
    {
        if (_finished) Close();
        else RequestCancel();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_finished)
        {
            e.Cancel = true;
            RequestCancel();
        }
        base.OnClosing(e);
    }
}
