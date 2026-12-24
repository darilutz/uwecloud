using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using UweCloud.Core;

namespace UweCloud.App;

public sealed class ShareRow
{
    public Share Share { get; }
    public ShareRow(Share share) => Share = share;

    public bool HasUrl => !string.IsNullOrEmpty(Share.Url);

    public string Title => Share.ShareType switch
    {
        ShareTypes.User => "Person: " + Name,
        ShareTypes.Group => "Gruppe: " + Name,
        ShareTypes.PublicLink => "Öffentlicher Link" + (Share.HasPassword ? " (mit Passwort)" : " (ohne Passwort)"),
        _ => "Freigabe: " + Name,
    };

    string Name => string.IsNullOrEmpty(Share.DisplayName) ? Share.ShareWith : Share.DisplayName;

    public string Detail
    {
        get
        {
            var rights = Share.Permissions == 1 ? "nur lesen" : "mit Schreibrechten (nicht von UweCloud angelegt)";
            var expiry = Share.Expiration is { Length: >= 10 } e ? $", läuft ab am {e[..10]}" : "";
            return (HasUrl ? Share.Url + ", " : "") + rights + expiry;
        }
    }
}

public sealed class ShareeRow
{
    public Sharee Sharee { get; }
    public ShareeRow(Sharee sharee) => Sharee = sharee;
    public string Text => (Sharee.ShareType == ShareTypes.Group ? "Gruppe: " : "Person: ") + Sharee.Label +
                          (Sharee.Label == Sharee.ShareWith ? "" : $" ({Sharee.ShareWith})");
}

/// <summary>Zeigt und ändert die Freigaben eines unverschlüsselten Ordners.</summary>
public partial class SharesWindow : Window
{
    readonly AppState? _state;
    readonly NextcloudApi? _api;
    readonly string _cloudPath = "";

    public SharesWindow() => InitializeComponent();

    public SharesWindow(AppState state, FolderMapping mapping) : this()
    {
        _state = state;
        _api = state.CreateApi();
        _cloudPath = state.Settings.CloudPathFor(mapping);
        HeaderText.Text = $"Freigaben für „{mapping.Name}“";
        Closed += (_, _) => _api?.Dispose();
        Opened += async (_, _) => await ReloadAsync();
    }

    /// <summary>Führt einen Serveraufruf aus und zeigt Fehler in der Statuszeile.</summary>
    async Task<bool> CallAsync(string busyText, Func<NextcloudApi, Task> call)
    {
        if (_api == null)
        {
            StatusText.Text = "Nicht angemeldet.";
            return false;
        }
        StatusText.Text = busyText;
        IsEnabled = false;
        try
        {
            await call(_api);
            StatusText.Text = "";
            return true;
        }
        catch (Exception ex) when (ex is NextcloudException or HttpRequestException or TaskCanceledException)
        {
            StatusText.Text = ex is TaskCanceledException ? "Der Server antwortet nicht." : ex.Message;
            return false;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    async Task ReloadAsync()
    {
        List<Share>? shares = null;
        var ok = await CallAsync("Lade Freigaben…", async api => shares = await api.ListSharesAsync(_cloudPath));
        AddPanel.IsEnabled = SearchPanel.IsEnabled = ok;
        if (ok) Loaded = true;
        _shares = shares ?? new List<Share>();
        ShareList.ItemsSource = shares?.Select(s => new ShareRow(s)).ToList();
        EmptyText.IsVisible = ok && shares!.Count == 0;
    }

    // ----- Personen und Gruppen: Suche beim Tippen, ein Klick auf einen Treffer gibt frei -----

    int _added, _removed;

    /// <summary>true, sobald die Freigaben einmal vom Server gelesen wurden.</summary>
    public new bool Loaded { get; private set; }

    /// <summary>Was in diesem Fenster geändert wurde, als Satz für die Statuszeile; null, wenn nichts.</summary>
    public string? ChangeSummary
    {
        get
        {
            var parts = new List<string>();
            if (_added > 0) parts.Add($"{_added} hinzugefügt");
            if (_removed > 0) parts.Add($"{_removed} entfernt");
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }
    }

    /// <summary>Aktueller Stand, etwa „2 Personen oder Gruppen, 1 öffentlicher Link“.</summary>
    public string CurrentSummary
    {
        get
        {
            int links = _shares.Count(s => s.ShareType == ShareTypes.PublicLink), others = _shares.Count - links;
            var parts = new List<string>();
            if (others > 0) parts.Add(others == 1 ? "1 Person oder Gruppe" : $"{others} Personen oder Gruppen");
            if (links > 0) parts.Add(links == 1 ? "1 öffentlicher Link" : $"{links} öffentliche Links");
            return parts.Count == 0 ? "mit niemandem geteilt" : string.Join(", ", parts);
        }
    }

    CancellationTokenSource? _searchCts;
    List<Share> _shares = new();

    async void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var query = (SearchBox.Text ?? "").Trim();
        if (query.Length < 2 || _api == null)
        {
            ShowResults(null, query.Length == 0 ? null : "Tippe mindestens zwei Zeichen.");
            return;
        }
        try
        {
            // Kurz warten, damit nicht jeder Tastendruck den Server fragt.
            await Task.Delay(300, cts.Token);
            var found = await _api.SearchShareesAsync(query, cts.Token);
            if (cts.IsCancellationRequested) return;
            // Wer den Ordner schon hat, taucht nicht noch einmal auf.
            var rows = found.Where(f => !_shares.Any(s => s.ShareType == f.ShareType && s.ShareWith == f.ShareWith))
                .Select(f => new ShareeRow(f)).ToList();
            ShowResults(rows, rows.Count > 0 ? null : found.Count > 0 ? "Alle Treffer haben den Ordner schon." : "Niemand gefunden.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is NextcloudException or HttpRequestException)
        {
            ShowResults(null, "Die Suche ist fehlgeschlagen: " + ex.Message);
        }
    }

    const string DefaultHint = "Ein Klick auf einen Treffer gibt den Ordner sofort für ihn frei. Danach kannst du gleich den nächsten Namen tippen.";

    void ShowResults(List<ShareeRow>? rows, string? hint)
    {
        ResultList.ItemsSource = rows;
        ResultList.IsVisible = rows is { Count: > 0 };
        SearchHint.Text = hint ?? DefaultHint;
    }

    async void OnSearchKey(object? sender, KeyEventArgs e)
    {
        var rows = ResultList.ItemsSource as List<ShareeRow>;
        if (rows is not { Count: > 0 }) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await AddShareeAsync(rows[0]);
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            ResultList.SelectedIndex = 0;
            ResultList.Focus();
        }
    }

    async void OnResultTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is ShareeRow row) await AddShareeAsync(row);
    }

    async void OnResultKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ResultList.SelectedItem is not ShareeRow row) return;
        e.Handled = true;
        await AddShareeAsync(row);
    }

    async Task AddShareeAsync(ShareeRow row)
    {
        if (!await CallAsync("Lege Freigabe an…",
                api => api.CreateShareAsync(_cloudPath, row.Sharee.ShareType, row.Sharee.ShareWith))) return;
        _added++;
        SearchBox.Text = "";
        await ReloadAsync();
        if (StatusText.Text == "") StatusText.Text = $"Freigegeben für {row.Sharee.Label} (nur lesen).";
        SearchBox.Focus();
    }

    async void OnAddLink(object? sender, RoutedEventArgs e)
    {
        var password = PasswordBox.Text;
        var expiry = ExpiryPicker.SelectedDate;
        if (expiry != null && expiry.Value.Date <= DateTime.Today)
        {
            StatusText.Text = "Das Ablaufdatum muss in der Zukunft liegen.";
            return;
        }
        if (string.IsNullOrEmpty(password) &&
            !await MsgBox.Confirm(this, "Link ohne Passwort",
                "Ohne Passwort kann jeder, der den Link kennt, den Ordner lesen.", "Ohne Passwort anlegen")) return;
        Share? created = null;
        if (!await CallAsync("Lege Link an…",
                async api => created = await api.CreateShareAsync(_cloudPath, ShareTypes.PublicLink, null, password, expiry))) return;
        _added++;
        PasswordBox.Text = "";
        ExpiryPicker.SelectedDate = null;
        await ReloadAsync();
        if (!string.IsNullOrEmpty(created?.Url) && Clipboard != null)
        {
            await Clipboard.SetTextAsync(created.Url);
            StatusText.Text = "Link angelegt und in die Zwischenablage kopiert.";
        }
    }

    async void OnCopyLink(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ShareRow { HasUrl: true } row || Clipboard == null) return;
        await Clipboard.SetTextAsync(row.Share.Url!);
        StatusText.Text = "Link kopiert.";
    }

    async void OnDeleteShare(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ShareRow row) return;
        if (!await MsgBox.Confirm(this, "Freigabe entfernen", $"„{row.Title}“ entfernen?", "Entfernen")) return;
        if (!await CallAsync("Entferne Freigabe…", api => api.DeleteShareAsync(row.Share.Id))) return;
        _removed++;
        await ReloadAsync();
    }

    async void OnOpenBrowser(object? sender, RoutedEventArgs e)
    {
        if (_state == null) return;
        var url = _state.Settings.ServerUrl + "/apps/files/?dir=" + Uri.EscapeDataString(_cloudPath);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) await Launcher.LaunchUriAsync(uri);
    }

    void OnClose(object? sender, RoutedEventArgs e) => Close();
}
