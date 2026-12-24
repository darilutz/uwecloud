using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using UweCloud.Core;

namespace UweCloud.App;

/// <summary>Einstellungen und Zugang zur Nextcloud, von allen Fenstern geteilt.</summary>
public sealed class AppState
{
    public SettingsStore Store { get; }
    public AppSettings Settings { get; }

    public AppState(SettingsStore store, AppSettings settings)
    {
        Store = store;
        Settings = settings;
    }

    public static AppState Load()
    {
        var store = new SettingsStore();
        try
        {
            return new AppState(store, store.Load());
        }
        catch (System.Text.Json.JsonException)
        {
            // Beschädigte Einstellungen beiseitelegen statt abzustürzen. Die Cloud-Kopien bleiben unberührt.
            File.Copy(store.FilePath, store.FilePath + ".defekt", overwrite: true);
            return new AppState(store, new AppSettings());
        }
    }

    public void Save() => Store.Save(Settings);

    /// <summary>Hält Zeitpunkt und Ergebnis eines Laufs fest.</summary>
    public void RecordRun(FolderMapping mapping, string summary)
    {
        mapping.LastRunUtc = DateTime.UtcNow;
        mapping.LastRunSummary = summary;
        Save();
    }

    public bool HasLogin => Settings.ServerUrl != "" && Settings.LoginName != "";

    /// <summary>null, wenn nicht angemeldet oder das App-Passwort fehlt.</summary>
    public NextcloudApi? CreateApi()
    {
        if (!HasLogin) return null;
        var secret = CredentialStore.Load(Settings.ServerUrl, Settings.LoginName);
        return string.IsNullOrEmpty(secret) ? null : new NextcloudApi(Settings.ServerUrl, Settings.LoginName, secret);
    }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
    }
}

/// <summary>Gibt Fortschritt höchstens alle 80 ms weiter, damit viele kleine Dateien die Oberfläche nicht fluten.</summary>
public sealed class ThrottledProgress : IProgress<MirrorProgress>
{
    readonly IProgress<MirrorProgress> _inner;
    readonly Stopwatch _watch = Stopwatch.StartNew();
    long _last = -1000;

    public ThrottledProgress(IProgress<MirrorProgress> inner) => _inner = inner;

    public void Report(MirrorProgress value)
    {
        var now = _watch.ElapsedMilliseconds;
        if (value.Done != value.Total && now - _last < 80) return;
        _last = now;
        _inner.Report(value);
    }
}

/// <summary>Eine Zeile der Hauptansicht.</summary>
public sealed class MappingRow : INotifyPropertyChanged
{
    // Zustand als Farbe: Verschlüsselt im Blau des Logos, unverschlüsselt in einem warnenden Bernsteinton.
    static readonly IBrush EncryptedBrush = new SolidColorBrush(Color.Parse("#2F45B5"));
    static readonly IBrush ShareableBrush = new SolidColorBrush(Color.Parse("#A85A00"));

    readonly AppSettings _settings;
    public FolderMapping Mapping { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public MappingRow(FolderMapping mapping, AppSettings settings)
    {
        Mapping = mapping;
        _settings = settings;
    }

    public string Name => Mapping.Name;
    public string SourcePath => Mapping.SourcePath;
    public bool IsShareable => Mapping.Mode == FolderMode.Shareable;
    public string ModeText => IsShareable ? "Unverschlüsselt, freigebbar" : "Ende-zu-Ende-verschlüsselt";
    public IBrush BadgeBrush => IsShareable ? ShareableBrush : EncryptedBrush;
    public string CloudPath => _settings.CloudPathFor(Mapping);
    public string ConvertText => IsShareable ? "Wieder verschlüsseln…" : "Entschlüsseln und freigebbar machen…";
    public string ConvertTip => IsShareable
        ? "Verschiebt den Ordner in den verschlüsselten Bereich. Alle Freigaben enden."
        : "Lädt den Ordner unverschlüsselt hoch, damit du ihn für andere freigeben kannst.";
    public bool HasRemnants => Mapping.PlaintextRemnantsInTrash;

    public string LastRunText => Mapping.LastRunUtc == null
        ? "Noch nie"
        : $"{Mapping.LastRunUtc.Value.ToLocalTime():dd.MM.yyyy HH:mm}, {Mapping.LastRunSummary}";

    public bool HasShareInfo => IsShareable && !string.IsNullOrEmpty(Mapping.ShareSummary);
    /// <summary>Stand vom letzten Öffnen des Freigaben-Fensters; in Nextcloud selbst kann sich inzwischen etwas geändert haben.</summary>
    public string ShareText => Mapping.ShareSummary ?? "";

    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

/// <summary>Einfaches Meldungsfenster mit frei benannten Knöpfen.</summary>
public sealed class MsgBox : Window
{
    string? _result;

    MsgBox(string title, string text, string[] buttons)
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var message = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Width = 480 };
        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
        };
        for (int i = 0; i < buttons.Length; i++)
        {
            var label = buttons[i];
            var button = new Button { Content = label, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
            if (i == 0) { button.Classes.Add("accent"); button.IsDefault = buttons.Length == 1; }
            if (label == Cancel) button.IsCancel = true;
            button.Click += (_, _) => { _result = label; Close(); };
            buttonRow.Children.Add(button);
        }
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 18,
            Children = { new ScrollViewer { MaxHeight = 420, Content = message }, buttonRow },
        };
    }

    public const string Cancel = "Abbrechen";

    /// <summary>Meldung als eigenes Hauptfenster, wenn es kein anderes Fenster gibt.</summary>
    public static MsgBox Standalone(string title, string text) => new(title, text, new[] { "OK" })
    {
        WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowInTaskbar = true,
    };

    /// <summary>Zeigt die Meldung und liefert die Beschriftung des gewählten Knopfs (null: Fenster geschlossen).</summary>
    public static async Task<string?> Show(Window owner, string title, string text, params string[] buttons)
    {
        var box = new MsgBox(title, text, buttons.Length == 0 ? new[] { "OK" } : buttons);
        await box.ShowDialog(owner);
        return box._result;
    }

    public static Task Info(Window owner, string title, string text) => Show(owner, title, text, "OK");

    public static async Task<bool> Confirm(Window owner, string title, string text, string yesLabel) =>
        await Show(owner, title, text, yesLabel, Cancel) == yesLabel;
}
