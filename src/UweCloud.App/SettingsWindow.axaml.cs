using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using UweCloud.Core;

namespace UweCloud.App;

public partial class SettingsWindow : Window
{
    readonly AppState? _state;
    CancellationTokenSource? _loginCts;
    string? _loginUrl;

    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(AppState state) : this()
    {
        _state = state;
        var s = state.Settings;
        SyncRootBox.Text = s.SyncRoot;
        EncryptedBox.Text = s.EncryptedFolderName;
        ServerBox.Text = s.ServerUrl;
        ThresholdBox.Value = s.DeleteWarnThreshold;
        PlainRootBox.Text = s.PlainRoot;
        UpdateBox.IsChecked = s.CheckForUpdates;
        Title = $"Einstellungen (UweCloud {Updater.CurrentVersion})";
        PlainRootBox.Watermark = AppSettings.DefaultPlainRoot(s.SyncRoot);
        SyncRootBox.TextChanged += (_, _) => PlainRootBox.Watermark = AppSettings.DefaultPlainRoot((SyncRootBox.Text ?? "").Trim());
        _shortcutTargets = s.Mappings.Select(m => (Label: $"Nur „{m.Name}“", File: $"UweCloud – {m.Name} spiegeln", Target: m.Id.ToString()))
            .Prepend((Label: "Alle Ordner", File: "UweCloud – Alle spiegeln", Target: "all")).ToList();
        ShortcutBox.ItemsSource = _shortcutTargets.Select(t => t.Label).ToList();
        ShortcutBox.SelectedIndex = 0;
        ShortcutPanel.IsVisible = s.Mappings.Count > 0;
        UpdateLoginState();
        Closed += (_, _) => _loginCts?.Cancel();
    }

    void UpdateLoginState(string? message = null)
    {
        if (_state == null) return;
        bool loggedIn = _state.HasLogin;
        // Der Anmelde-Link gilt nur, solange eine Anmeldung läuft.
        _loginUrl = null;
        CopyLinkButton.IsVisible = false;
        LogoutButton.IsVisible = loggedIn;
        LoginButton.Content = loggedIn ? "Neu anmelden" : "Im Browser anmelden";
        LoginText.Text = message ?? (loggedIn ? $"Angemeldet als {_state.Settings.LoginName}" : "Nicht angemeldet");
    }

    void ShowError(string? error)
    {
        ErrorText.Text = error ?? "";
        ErrorText.IsVisible = error != null;
    }

    async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Nextcloud-Ordner auswählen", AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path != null) SyncRootBox.Text = path;
    }

    async void OnBrowsePlain(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Ordner für unverschlüsselte Kopien auswählen", AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path != null) PlainRootBox.Text = path;
    }

    List<(string Label, string File, string Target)> _shortcutTargets = new();

    void OnShortcut(object? sender, RoutedEventArgs e)
    {
        if (ShortcutBox.SelectedIndex < 0 || ShortcutBox.SelectedIndex >= _shortcutTargets.Count) return;
        var (_, file, target) = _shortcutTargets[ShortcutBox.SelectedIndex];
        try
        {
            Shortcuts.Create(file, target);
            ShortcutText.Text = "Angelegt.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.Runtime.InteropServices.COMException)
        {
            ShowError("Die Verknüpfung konnte nicht angelegt werden: " + ex.Message);
        }
    }

    async void OnDetect(object? sender, RoutedEventArgs e)
    {
        var accounts = NextcloudClientConfig.Detect();
        if (accounts.Count == 0)
        {
            ShowError("Es wurde keine Konfiguration des Nextcloud-Clients gefunden.");
            return;
        }
        var account = accounts[0];
        if (accounts.Count > 1)
        {
            // Mehrere Konten oder Sync-Ordner: der Nutzer wählt, in welchen gespiegelt wird.
            var shown = accounts.Take(4).ToList();
            var lines = shown.Select(a => $"{a.LocalPath}\n    {(a.User == "" ? "" : a.User + " auf ")}{a.ServerUrl}");
            var choice = await MsgBox.Show(this, "Sync-Ordner wählen",
                "Dein Nextcloud-Client synchronisiert mehrere Ordner. In welchen soll UweCloud spiegeln?\n\n" + string.Join("\n\n", lines),
                shown.Select(a => a.LocalPath).Append(MsgBox.Cancel).ToArray());
            var picked = shown.FirstOrDefault(a => a.LocalPath == choice);
            if (picked == null) return;
            account = picked;
        }
        ShowError(null);
        SyncRootBox.Text = account.LocalPath;
        if (_state is { HasLogin: false } || string.IsNullOrWhiteSpace(ServerBox.Text)) ServerBox.Text = account.ServerUrl;
    }

    async void OnLogin(object? sender, RoutedEventArgs e)
    {
        if (_state == null) return;
        if (_loginCts != null)
        {
            _loginCts.Cancel();
            return;
        }
        var server = NextcloudApi.NormalizeServer(ServerBox.Text ?? "");
        var error = NextcloudApi.ValidateServer(server);
        if (error != null) { ShowError(error); return; }
        ShowError(null);

        _loginCts = new CancellationTokenSource();
        var ct = _loginCts.Token;
        LoginButton.Content = "Anmeldung abbrechen";
        LogoutButton.IsVisible = false;
        try
        {
            var flow = await NextcloudApi.StartLoginAsync(server, null, ct);
            if (!Uri.TryCreate(flow.LoginUrl, UriKind.Absolute, out var loginUri) || loginUri.Scheme != Uri.UriSchemeHttps && !loginUri.IsLoopback)
                throw new NextcloudException("Der Server hat eine ungültige Anmeldeadresse geliefert.");
            _loginUrl = loginUri.AbsoluteUri;
            CopyLinkButton.IsVisible = true;
            var opened = await Launcher.LaunchUriAsync(loginUri);
            LoginText.Text = opened
                ? "Bestätige den Zugriff im Browser…"
                : "Der Browser ließ sich nicht öffnen. Kopiere den Link und öffne ihn selbst.";

            LoginResult? result = null;
            var deadline = DateTime.UtcNow.AddMinutes(20);
            while (result == null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(2000, ct);
                result = await NextcloudApi.PollLoginAsync(flow, null, ct);
            }
            if (result == null) throw new NextcloudException("Die Anmeldung wurde nicht rechtzeitig bestätigt.");

            var s = _state.Settings;
            if (_state.HasLogin && (s.ServerUrl != result.Server || s.LoginName != result.LoginName))
                CredentialStore.Delete(s.ServerUrl, s.LoginName);
            CredentialStore.Save(result.Server, result.LoginName, result.AppPassword);
            s.ServerUrl = result.Server;
            s.LoginName = result.LoginName;
            _state.Save();
            ServerBox.Text = result.Server;
            _loginCts = null;
            UpdateLoginState();
            Activate();
        }
        catch (OperationCanceledException)
        {
            _loginCts = null;
            UpdateLoginState();
        }
        catch (Exception ex) when (ex is NextcloudException or HttpRequestException or IOException
                                       or System.Text.Json.JsonException or KeyNotFoundException)
        {
            _loginCts = null;
            UpdateLoginState();
            ShowError("Anmeldung fehlgeschlagen: " + ex.Message);
        }
    }

    async void OnCopyLoginLink(object? sender, RoutedEventArgs e)
    {
        if (_loginUrl == null || Clipboard == null) return;
        await Clipboard.SetTextAsync(_loginUrl);
        LoginText.Text = "Link kopiert. Öffne ihn in einem Browser und bestätige dort den Zugriff.";
    }

    void OnLogout(object? sender, RoutedEventArgs e)
    {
        if (_state == null) return;
        var s = _state.Settings;
        try { CredentialStore.Delete(s.ServerUrl, s.LoginName); }
        catch (IOException ex) { ShowError(ex.Message); }
        s.LoginName = "";
        _state.Save();
        UpdateLoginState("Abgemeldet. Das App-Passwort kannst du zusätzlich in Nextcloud unter Sicherheit widerrufen.");
    }

    void OnSave(object? sender, RoutedEventArgs e)
    {
        if (_state == null) return;
        var s = _state.Settings;
        var root = (SyncRootBox.Text ?? "").Trim();
        var encrypted = (EncryptedBox.Text ?? "").Trim();
        var server = NextcloudApi.NormalizeServer(ServerBox.Text ?? "");

        string? error = null;
        if (root == "" || !Directory.Exists(root)) error = "Der Nextcloud-Ordner existiert nicht.";
        else if (encrypted == "" || encrypted.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            error = "Der Name des verschlüsselten Hauptordners ist ungültig.";
        else if (s.Mappings.Any(m => string.Equals(m.Name, encrypted, StringComparison.OrdinalIgnoreCase)))
            error = "Eine Zuordnung trägt bereits diesen Namen.";
        else if (server != "" && NextcloudApi.ValidateServer(server) is { } serverError) error = serverError;
        else if (s.Mappings.Any(m => AppPaths.IsSameOrInside(m.SourcePath, root) || AppPaths.IsSameOrInside(root, m.SourcePath)))
            error = "Ein zugeordneter Quellordner überschneidet sich mit diesem Nextcloud-Ordner.";
        var plain = (PlainRootBox.Text ?? "").Trim();
        if (error == null && plain != "")
        {
            if (!Path.IsPathFullyQualified(plain)) error = "Der Ordner für unverschlüsselte Kopien braucht einen vollständigen Pfad.";
            else if (AppPaths.IsSameOrInside(plain, root) || AppPaths.IsSameOrInside(root, plain))
                error = "Der Ordner für unverschlüsselte Kopien darf nicht im Nextcloud-Ordner liegen und ihn nicht enthalten.";
            else if (s.Mappings.Any(m => AppPaths.IsSameOrInside(m.SourcePath, plain) || AppPaths.IsSameOrInside(plain, m.SourcePath)))
                error = "Ein zugeordneter Quellordner überschneidet sich mit dem Ordner für unverschlüsselte Kopien.";
        }
        if (error != null) { ShowError(error); return; }

        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (_state.HasLogin && !string.Equals(server, s.ServerUrl, StringComparison.OrdinalIgnoreCase))
        {
            ShowError("Die Server-Adresse weicht von der Anmeldung ab. Melde dich für den neuen Server neu an oder zuerst ab.");
            return;
        }
        s.SyncRoot = root;
        s.PlainRoot = plain == "" ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(plain));
        s.EncryptedFolderName = encrypted;
        s.ServerUrl = server;
        s.DeleteWarnThreshold = (int)(ThresholdBox.Value ?? 100);
        s.CheckForUpdates = UpdateBox.IsChecked == true;
        _state.Save();
        Close();
    }

    void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
