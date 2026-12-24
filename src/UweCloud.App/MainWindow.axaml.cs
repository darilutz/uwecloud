using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using UweCloud.Core;

namespace UweCloud.App;

public partial class MainWindow : Window
{
    readonly AppState _state;
    readonly ObservableCollection<MappingRow> _rows = new();
    bool _busy;

    AppSettings S => _state.Settings;

    public MainWindow() : this(AppState.Load()) { }

    public MainWindow(AppState state)
    {
        _state = state;
        InitializeComponent();
        MappingList.ItemsSource = _rows;
        ReloadRows();
        Opened += async (_, _) =>
        {
            await FirstRunAsync();
            await OfferUpdateAsync();
        };
        Action<string> showStatus = text => StatusText.Text = text;
        Uploads.StatusChanged += showStatus;
        Closed += (_, _) => Uploads.StatusChanged -= showStatus;
    }

    /// <summary>Fragt GitHub nach einer neueren Version und bietet an, die laufende exe zu ersetzen.</summary>
    async Task OfferUpdateAsync()
    {
        if (!S.CheckForUpdates || !Updater.CanSelfUpdate || Environment.ProcessPath is not { } exe) return;
        var update = await Updater.CheckAsync(Updater.CurrentVersion);
        if (update == null || _busy || Uploads.ClientUploadActive) return;
        const string yes = "Jetzt aktualisieren";
        var answer = await MsgBox.Show(this, "Update verfügbar",
            $"Es gibt eine neue Version von UweCloud.\n\nInstalliert: {update.Current}\nNeu: {update.Latest}\n\n" +
            "Möchtest du jetzt aktualisieren? UweCloud lädt die neue Version und startet neu.", yes, "Später");
        if (answer != yes) return;
        var (ok, _) = await RunBusyTaskAsync("Lade Update…", async (ct, progress) =>
        {
            await Updater.DownloadAsync(update, exe + ".new", progress, null, ct);
            Updater.Swap(exe, exe + ".new");
            return true;
        });
        if (!ok) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--after-update") { UseShellExecute = false })?.Dispose();
        _closeConfirmed = true;
        Close();
    }

    bool _closeConfirmed;

    /// <summary>Schließen bei laufendem Upload: erst warnen, dann den selbst gestarteten Nextcloud-Client mit beenden.</summary>
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closeConfirmed || !Uploads.ClientUploadActive) return;
        e.Cancel = true;
        if (!await MsgBox.Confirm(this, "Upload läuft noch", Uploads.CloseWarning, "Trotzdem beenden")) return;
        Uploads.QuitStartedClient();
        _closeConfirmed = true;
        Close();
    }

    void ReloadRows()
    {
        _rows.Clear();
        foreach (var m in S.Mappings) _rows.Add(new MappingRow(m, S));
        EmptyText.IsVisible = _rows.Count == 0;
        MirrorAllButton.IsEnabled = _rows.Count > 0 && !_busy;
    }

    async Task FirstRunAsync()
    {
        if (!string.IsNullOrWhiteSpace(S.SyncRoot)) return;
        var accounts = NextcloudClientConfig.Detect();
        if (accounts.Count == 1 && Directory.Exists(accounts[0].LocalPath))
        {
            S.SyncRoot = accounts[0].LocalPath;
            if (S.ServerUrl == "") S.ServerUrl = accounts[0].ServerUrl;
            _state.Save();
            StatusText.Text = $"Nextcloud-Ordner erkannt: {S.SyncRoot}";
        }
        else
        {
            await MsgBox.Info(this, "Willkommen", accounts.Count > 1
                ? "Dein Nextcloud-Client synchronisiert mehrere Ordner. Wähle in den Einstellungen über „Vom Client übernehmen“ aus, in welchen UweCloud spiegeln soll."
                : "Bitte stelle zuerst den Ordner ein, den dein Nextcloud-Client synchronisiert.");
            await new SettingsWindow(_state).ShowDialog(this);
        }
    }

    // ----- Beschäftigt-Zustand -----

    void SetBusy(bool busy, string status)
    {
        _busy = busy;
        StatusText.Text = status;
        AddButton.IsEnabled = SettingsButton.IsEnabled = MappingList.IsEnabled = !busy;
        MirrorAllButton.IsEnabled = !busy && _rows.Count > 0;
    }

    /// <summary>
    /// Führt Arbeit im Hintergrund aus. Dauert sie länger als einen Augenblick, erscheint das Fortschrittsfenster.
    /// Bei Fehlern erscheint eine Meldung und Ok ist false.
    /// </summary>
    async Task<(bool Ok, T Value)> RunBusyTaskAsync<T>(string status, Func<CancellationToken, IProgress<MirrorProgress>, Task<T>> work)
    {
        using var cts = new CancellationTokenSource();
        SetBusy(true, status);
        ProgressWindow? window = null;
        var progress = new ThrottledProgress(new Progress<MirrorProgress>(p => window?.Report(p)));
        void CloseWindow()
        {
            window?.Finish();
            window = null;
        }
        try
        {
            var token = cts.Token;
            var task = Task.Run(() => work(token, progress));
            if (await Task.WhenAny(task, Task.Delay(350)) != task)
            {
                window = new ProgressWindow();
                window.SetStatus("UweCloud", status);
                window.CancelRequested += cts.Cancel;
                _ = window.ShowDialog(this);
            }
            return (true, await task);
        }
        catch (OperationCanceledException)
        {
            return (false, default!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NextcloudException
                                       or HttpRequestException or InvalidOperationException)
        {
            CloseWindow();
            await MsgBox.Info(this, "Fehler", ex.Message);
            return (false, default!);
        }
        finally
        {
            CloseWindow();
            SetBusy(false, "Bereit.");
        }
    }

    Task<(bool Ok, T Value)> RunBusyAsync<T>(string status, Func<CancellationToken, IProgress<MirrorProgress>, T> work) =>
        RunBusyTaskAsync(status, (ct, p) => Task.FromResult(work(ct, p)));

    static MappingRow? RowOf(object? sender) => (sender as Control)?.DataContext as MappingRow;

    // ----- Prüfungen vor einem Lauf -----

    Task<bool> EnsureEncryptedVerifiedAsync() => MirrorUi.EnsureEncryptedVerifiedAsync(this, _state);
    Task<bool> HasDiskSpaceAsync(MirrorPlan plan) => MirrorUi.HasDiskSpaceAsync(this, plan);
    Task<bool> ConfirmRisksAsync(FolderMapping m, MirrorPlan plan) => MirrorUi.ConfirmRisksAsync(this, _state, m, plan);

    /// <summary>Vergleicht Quelle und Cloud-Kopie. Error ist gesetzt, wenn nicht gespiegelt werden darf.</summary>
    async Task<(MirrorPlan? Plan, string? Error)> BuildPlanAsync(FolderMapping m)
    {
        var error = await MirrorUi.CheckAsync(this, _state, m);
        if (error != null) return (null, error);
        var target = S.TargetPathFor(m);
        var manifest = MirrorEngine.LoadManifest(m.Id, target);
        var (ok, plan) = await RunBusyAsync($"Vergleiche „{m.Name}“…", (ct, _) => MirrorEngine.Plan(m.SourcePath, target, manifest, ct));
        return ok ? (plan, null) : (null, "");
    }

    static string PlanLine(MirrorPlan plan)
    {
        if (plan.IsEmpty) return "keine Änderungen";
        var s = $"{plan.Copies} neu, {plan.Updates} geändert, {plan.FileDeletes} löschen ({Format.Bytes(plan.BytesToCopy)} zu kopieren)";
        if (plan.ForeignCount > 0) s += $", davon {plan.ForeignCount} in der Cloud verändert";
        return s;
    }

    async Task<MirrorResult?> ExecuteAsync(MappingRow row, MirrorPlan plan)
    {
        var m = row.Mapping;
        var (ok, result) = await RunBusyAsync($"Spiegle „{m.Name}“…", (ct, progress) =>
        {
            var r = MirrorEngine.Execute(plan, progress, ct);
            MirrorEngine.SaveManifest(m.Id, plan.TargetRoot);
            return r;
        });
        if (!ok) return null;
        m.UploadPending = true;
        _state.RecordRun(m, result.Summary());
        row.Refresh();
        if (result.Errors.Count > 0)
            await MsgBox.Info(this, $"{m.Name}: {result.Errors.Count} Fehler",
                "Diese Dateien konnten nicht verarbeitet werden. Der nächste Lauf versucht es erneut.\n\n" +
                string.Join("\n", result.Errors.Take(25)) + (result.Errors.Count > 25 ? "\n…" : ""));
        return result;
    }

    /// <summary>Bringt die lokale Kopie auf den Server. Rückgabe: Satz für die Ergebnismeldung.</summary>
    async Task<string> UploadAsync(FolderMapping m, MirrorPlan? plan = null)
    {
        if (!m.UploadPending) return "Auf dem Server ist nichts zu ändern.";
        if (m.Mode == FolderMode.Shareable)
        {
            var (finished, upload) = await RunBusyTaskAsync($"Lade „{m.Name}“ hoch…", (ct, _) => Uploads.UploadPlainAsync(_state, m, ct));
            _state.Save();
            return finished ? upload.Text : "Der Upload wurde abgebrochen. Der nächste Lauf holt ihn nach.";
        }
        return Uploads.BeginEncrypted(Uploads.WatchPaths(S.TargetPathFor(m), plan), () =>
        {
            m.UploadPending = false;
            _state.Save();
        }).Text;
    }

    void MarkUnchanged(MappingRow row, MirrorPlan plan)
    {
        if (MirrorEngine.LoadManifest(row.Mapping.Id, plan.TargetRoot) == null) MirrorEngine.SaveManifest(row.Mapping.Id, plan.TargetRoot);
        _state.RecordRun(row.Mapping, "keine Änderungen");
        row.Refresh();
    }

    // ----- Knöpfe -----

    async void OnMirror(object? sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        if (row == null || _busy) return;
        var m = row.Mapping;
        var (plan, error) = await BuildPlanAsync(m);
        if (plan == null)
        {
            if (!string.IsNullOrEmpty(error)) await MsgBox.Info(this, m.Name, error);
            return;
        }
        if (plan.IsEmpty)
        {
            MarkUnchanged(row, plan);
            StatusText.Text = $"„{m.Name}“ ist aktuell, nichts zu tun.";
            await MsgBox.Info(this, m.UploadPending ? "Upload nachgeholt" : "Nichts zu tun",
                $"Die Kopie von „{m.Name}“ entspricht schon dem Original. Es wurde nichts kopiert oder gelöscht.\n\n{await UploadAsync(m)}");
            return;
        }
        if (!await new PreviewWindow(m.Name, plan).ShowDialog<bool>(this)) return;
        if (!await ConfirmRisksAsync(m, plan)) return;
        var result = await ExecuteAsync(row, plan);
        if (result == null) return;
        StatusText.Text = $"„{m.Name}“: {result.Summary()}.";
        var uploadText = result.Cancelled ? "Hochgeladen wird erst nach einem vollständigen Lauf." : await UploadAsync(m, plan);
        await MsgBox.Info(this, result.Cancelled ? "Abgebrochen" : "Fertig gespiegelt", $"„{m.Name}“: {result.Summary()}.\n\n{uploadText}");
    }

    async void OnMirrorAll(object? sender, RoutedEventArgs e)
    {
        if (_busy || _rows.Count == 0) return;
        var plans = new List<(MappingRow Row, MirrorPlan Plan)>();
        var lines = new List<string>();
        var problems = new List<string>();
        foreach (var row in _rows.ToList())
        {
            var (plan, error) = await BuildPlanAsync(row.Mapping);
            if (plan == null)
            {
                if (error == "") return; // abgebrochen oder Fehler bereits gemeldet
                problems.Add($"{row.Name}: {error}");
                continue;
            }
            plans.Add((row, plan));
            lines.Add($"{row.Name}: {PlanLine(plan)}");
        }

        var text = string.Join("\n", lines);
        if (problems.Count > 0) text += (text == "" ? "" : "\n\n") + "Nicht gespiegelt:\n" + string.Join("\n", problems);
        var todo = plans.Where(p => !p.Plan.IsEmpty).ToList();
        var uploadNotes = new List<string>();
        foreach (var (row, plan) in plans.Where(p => p.Plan.IsEmpty))
        {
            MarkUnchanged(row, plan);
            if (row.Mapping.UploadPending) uploadNotes.Add($"{row.Name}: {await UploadAsync(row.Mapping)}");
        }
        if (todo.Count == 0)
        {
            await MsgBox.Info(this, "Alle spiegeln", string.Join("\n\n", new[] { text == "" ? "Nichts zu tun." : text }.Concat(uploadNotes)));
            return;
        }
        if (!await MsgBox.Confirm(this, "Alle in die Cloud spiegeln", text, "Jetzt in die Cloud spiegeln")) return;

        int done = 0, errors = 0;
        foreach (var (row, plan) in todo)
        {
            if (!await ConfirmRisksAsync(row.Mapping, plan)) continue;
            var result = await ExecuteAsync(row, plan);
            if (result == null) break;
            done++;
            errors += result.Errors.Count;
            if (result.Cancelled) break;
            uploadNotes.Add($"{row.Name}: {await UploadAsync(row.Mapping, plan)}");
        }
        StatusText.Text = $"{done} von {todo.Count} Ordnern gespiegelt" + (errors > 0 ? $", {errors} Fehler." : ".");
        await MsgBox.Info(this, "Alle spiegeln", string.Join("\n\n", new[] { StatusText.Text! }.Concat(uploadNotes.Distinct())));
    }

    async void OnAdd(object? sender, RoutedEventArgs e)
    {
        var error = MappingRules.ValidateSyncRoot(S);
        if (error != null)
        {
            await MsgBox.Info(this, "Einstellungen fehlen", error);
            await new SettingsWindow(_state).ShowDialog(this);
            if (MappingRules.ValidateSyncRoot(S) != null) return;
        }
        var mapping = await new AddMappingWindow(_state).ShowDialog<FolderMapping?>(this);
        if (mapping == null) return;
        S.Mappings.Add(mapping);
        _state.Save();
        ReloadRows();
        StatusText.Text = $"„{mapping.Name}“ hinzugefügt. Hochgeladen wird erst mit „Jetzt in die Cloud spiegeln…“.";
    }

    async void OnSettings(object? sender, RoutedEventArgs e)
    {
        await new SettingsWindow(_state).ShowDialog(this);
        ReloadRows();
    }

    async void OnShares(object? sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        if (row == null) return;
        if (!_state.HasLogin || CredentialStore.Load(S.ServerUrl, S.LoginName) is null or "")
        {
            await MsgBox.Info(this, "Nicht angemeldet", "Für Freigaben melde dich bitte zuerst in den Einstellungen bei deiner Nextcloud an.");
            return;
        }
        var window = new SharesWindow(_state, row.Mapping);
        await window.ShowDialog(this);
        if (!window.Loaded) return;
        row.Mapping.ShareSummary = window.CurrentSummary;
        _state.Save();
        row.Refresh();
        StatusText.Text = window.ChangeSummary is { } changes
            ? $"Freigaben für „{row.Name}“ geändert: {changes}. Jetzt: {window.CurrentSummary}."
            : $"Freigaben für „{row.Name}“ unverändert: {window.CurrentSummary}.";
    }

    async void OnConvert(object? sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        if (row == null || _busy) return;
        var m = row.Mapping;
        bool toShareable = m.Mode == FolderMode.Encrypted;
        var probe = new FolderMapping
        {
            Id = m.Id, Name = m.Name, SourcePath = m.SourcePath,
            Mode = toShareable ? FolderMode.Shareable : FolderMode.Encrypted,
        };
        var oldTarget = S.TargetPathFor(m);
        var newTarget = S.TargetPathFor(probe);
        var error = MappingRules.ValidatePaths(S, probe) ?? MappingRules.ValidateNewTarget(newTarget);
        if (error != null) { await MsgBox.Info(this, m.Name, error); return; }
        if (toShareable && Uploads.CheckPlain(_state) is { } plainError) { await MsgBox.Info(this, m.Name, plainError); return; }
        if (!toShareable && !await EnsureEncryptedVerifiedAsync()) return;

        var confirmed = toShareable
            ? await MsgBox.Confirm(this, "Ordner freigebbar machen",
                $"„{m.Name}“ ist danach nicht mehr Ende-zu-Ende-verschlüsselt.\n\n" +
                "Der Ordner wird aus dem verschlüsselten Bereich entfernt und unverschlüsselt neu hochgeladen. " +
                "Der Server und sein Betreiber können die Dateien dann lesen. Bei großen Ordnern dauert der Upload.\n\n" +
                "Freigaben erteilst du anschließend über „Freigaben verwalten…“.",
                "Unverschlüsselt hochladen")
            : await MsgBox.Confirm(this, "Ordner wieder verschlüsseln",
                $"„{m.Name}“ wird in den verschlüsselten Bereich verschoben und neu hochgeladen. Die unverschlüsselte Fassung wird auf dem Server gelöscht, alle Freigaben dieses Ordners enden.\n\n" +
                "Wer den Ordner schon heruntergeladen hat, behält seine Kopie. Im Papierkorb des Servers bleiben zunächst unverschlüsselte Reste, " +
                "die du danach mit „Reste jetzt löschen…“ entfernst.",
                "Wieder verschlüsseln");
        if (!confirmed) return;

        var (planned, plan) = await RunBusyAsync($"Vergleiche „{m.Name}“…", (ct, _) => MirrorEngine.Plan(m.SourcePath, newTarget, null, ct));
        if (!planned || !await HasDiskSpaceAsync(plan)) return;
        var (ok, result) = await RunBusyAsync($"Kopiere „{m.Name}“…", (ct, progress) => MirrorEngine.Execute(plan, progress, ct));
        var encryptedRoot = Path.Combine(S.SyncRoot, S.EncryptedFolderName);
        if (!ok || result.Cancelled)
        {
            // Zurück zum alten Stand: das neue Ziel hat UweCloud gerade erst angelegt.
            await RunBusyAsync("Räume auf…", (_, _) => { MirrorEngine.DeleteTree(newTarget, S.RootFor(probe.Mode), encryptedRoot); return true; });
            StatusText.Text = "Abgebrochen, nichts geändert.";
            return;
        }
        var oldCloudPath = S.CloudPathFor(m);
        var oldRoot = S.RootFor(m.Mode);
        var (removed, _) = await RunBusyAsync("Entferne die alte Kopie…", (_, _) =>
        {
            MirrorEngine.DeleteTree(oldTarget, oldRoot, encryptedRoot);
            MirrorEngine.SaveManifest(m.Id, newTarget);
            return true;
        });
        m.Mode = probe.Mode;
        m.ShareSummary = null;
        m.PlaintextRemnantsInTrash = !toShareable;
        m.UploadPending = true;
        _state.RecordRun(m, result.Summary());
        row.Refresh();

        var problems = new List<string>();
        if (!removed) problems.Add($"Die alte Kopie unter „{oldTarget}“ konnte nicht gelöscht werden. Bitte lösche sie von Hand.");
        if (result.Errors.Count > 0) problems.Add($"{result.Errors.Count} Dateien ließen sich nicht kopieren. „Jetzt in die Cloud spiegeln…“ versucht es erneut.");
        if (toShareable)
        {
            // Die verschlüsselte Fassung löscht der Desktop-Client auf dem Server, die neue lädt UweCloud selbst hoch.
            if (removed) Uploads.BeginEncrypted(Uploads.WatchPaths(encryptedRoot));
        }
        else
        {
            // Die unverschlüsselte Fassung hat UweCloud hochgeladen, also löscht UweCloud sie dort auch.
            using var api = _state.CreateApi();
            var (deleted, _) = api == null
                ? (false, false)
                : await RunBusyTaskAsync("Lösche die unverschlüsselte Fassung auf dem Server…", (ct, _) => api.DeleteFolderAsync(oldCloudPath, ct));
            if (!deleted)
                problems.Add($"Die unverschlüsselte Fassung „{oldCloudPath}“ liegt noch auf dem Server. Lösche sie dort von Hand, die Freigaben enden erst damit.");
        }
        var uploadText = await UploadAsync(m, plan);
        StatusText.Text = $"„{m.Name}“ liegt jetzt im {(toShareable ? "unverschlüsselten" : "verschlüsselten")} Bereich. {uploadText.Split('\n')[0]}";
        if (m.Mode == FolderMode.Shareable && m.UploadPending) problems.Add(uploadText);
        if (problems.Count > 0) await MsgBox.Info(this, m.Name, string.Join("\n\n", problems));
    }

    async void OnPurge(object? sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        if (row == null || _busy) return;
        var m = row.Mapping;
        var api = _state.CreateApi();
        if (api == null)
        {
            await MsgBox.Info(this, "Nicht angemeldet", "Dafür melde dich bitte zuerst in den Einstellungen bei deiner Nextcloud an.");
            return;
        }
        using (api)
        {
            if (!await MsgBox.Confirm(this, "Klartext-Reste löschen",
                    $"Löscht im Papierkorb des Servers endgültig alles, was ursprünglich unter „/{m.Name}“ lag.",
                    "Endgültig löschen")) return;
            var (ok, count) = await RunBusyTaskAsync("Leere Papierkorb-Einträge…", (ct, _) => api.PurgeTrashAsync("/" + m.Name, ct));
            if (!ok) return;
            if (count > 0)
            {
                m.PlaintextRemnantsInTrash = false;
                await MsgBox.Info(this, m.Name, $"{count} Einträge wurden aus dem Papierkorb des Servers gelöscht.");
            }
            else if (await MsgBox.Show(this, m.Name,
                         "Im Papierkorb des Servers wurde nichts gefunden. Entweder hat der Nextcloud-Client die Löschung noch nicht übertragen, oder der Papierkorb ist schon leer.",
                         "Später noch einmal", "Hinweis ausblenden") == "Hinweis ausblenden")
            {
                m.PlaintextRemnantsInTrash = false;
            }
            _state.Save();
            row.Refresh();
        }
    }

    async void OnRemove(object? sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        if (row == null || _busy) return;
        var m = row.Mapping;
        const string keep = "Nur Zuordnung entfernen", wipe = "Auch Cloud-Kopie löschen";
        var answer = await MsgBox.Show(this, "Zuordnung entfernen",
            $"„{m.Name}“ entfernen?\n\nDein Original unter „{m.SourcePath}“ bleibt in jedem Fall unberührt.\n\n" +
            "Die Cloud-Kopie kannst du behalten oder mitlöschen. Gelöscht wird sie dann auf diesem Rechner und auf dem Server.",
            keep, wipe, MsgBox.Cancel);
        if (answer != keep && answer != wipe) return;
        string note = "";
        if (answer == wipe)
        {
            var target = S.TargetPathFor(m);
            var encryptedRoot = Path.Combine(S.SyncRoot, S.EncryptedFolderName);
            var (ok, _) = await RunBusyAsync("Lösche Cloud-Kopie…", (_, _) =>
            {
                MirrorEngine.DeleteTree(target, S.RootFor(m.Mode), encryptedRoot);
                return true;
            });
            if (!ok) return;
            if (m.Mode == FolderMode.Encrypted)
            {
                note = " " + Uploads.BeginEncrypted(Uploads.WatchPaths(encryptedRoot)).Text;
            }
            else
            {
                using var api = _state.CreateApi();
                var (deleted, _) = api == null
                    ? (false, false)
                    : await RunBusyTaskAsync("Lösche den Ordner auf dem Server…", (ct, _) => api.DeleteFolderAsync(S.CloudPathFor(m), ct));
                if (!deleted) note = $" Auf dem Server liegt „{S.CloudPathFor(m)}“ noch; lösche den Ordner dort von Hand.";
            }
        }
        MirrorEngine.DeleteManifest(m.Id);
        S.Mappings.Remove(m);
        _state.Save();
        ReloadRows();
        StatusText.Text = $"„{m.Name}“ entfernt.{note}";
    }
}
