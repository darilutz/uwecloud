using Avalonia.Controls;
using Avalonia.Interactivity;
using UweCloud.Core;

namespace UweCloud.App;

public sealed record PreviewRow(string Kind, string Path, string Note);

/// <summary>Zeigt, was ein Lauf hochladen und löschen würde. Ergebnis: true = ausführen.</summary>
public partial class PreviewWindow : Window
{
    const int MaxRows = 3000;

    public PreviewWindow() => InitializeComponent();

    public PreviewWindow(string name, MirrorPlan plan) : this()
    {
        HeaderText.Text = $"Vorschau für „{name}“";
        SummaryText.Text =
            $"{plan.Copies} neu, {plan.Updates} geändert, {plan.FileDeletes} werden in der Cloud gelöscht. " +
            $"Zu kopieren: {Format.Bytes(plan.BytesToCopy)}.";

        if (plan.ForeignCount > 0)
        {
            ForeignBanner.IsVisible = true;
            ForeignText.Text =
                $"{plan.ForeignCount} Dateien wurden in der Cloud verändert, seit UweCloud zuletzt gespiegelt hat. " +
                "Der Lauf stellt den Stand deines Originals wieder her und verwirft diese Änderungen.";
        }
        if (plan.Notes.Count > 0)
        {
            NotesText.IsVisible = true;
            NotesText.Text = string.Join("\n", plan.Notes.Take(8)) + (plan.Notes.Count > 8 ? $"\n… und {plan.Notes.Count - 8} weitere Hinweise" : "");
        }

        var rows = plan.Actions
            .Where(a => a.Kind != ActionKind.CreateDir)
            .OrderByDescending(a => a.Foreign != ForeignChange.None)
            .Take(MaxRows)
            .Select(a => new PreviewRow(KindText(a.Kind), a.RelPath, NoteText(a)))
            .ToList();
        ActionList.ItemsSource = rows;
        var total = plan.Actions.Count(a => a.Kind != ActionKind.CreateDir);
        if (total > MaxRows)
        {
            TruncatedText.IsVisible = true;
            TruncatedText.Text = $"Angezeigt werden die ersten {MaxRows} von {total} Einträgen.";
        }
    }

    static string KindText(ActionKind kind) => kind switch
    {
        ActionKind.Copy => "Neu",
        ActionKind.Update => "Geändert",
        ActionKind.DeleteFile => "Löschen",
        ActionKind.DeleteDir => "Ordner weg",
        _ => "",
    };

    static string NoteText(MirrorAction a) => a.Foreign switch
    {
        ForeignChange.Added => "in der Cloud hinzugefügt",
        ForeignChange.Modified => "in der Cloud geändert",
        ForeignChange.Deleted => "in der Cloud gelöscht",
        _ => a.Kind is ActionKind.Copy or ActionKind.Update ? Format.Bytes(a.Size) : "",
    };

    void OnRun(object? sender, RoutedEventArgs e) => Close(true);
    void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
