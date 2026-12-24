using Avalonia.Controls;
using UweCloud.Core;

namespace UweCloud.App;

/// <summary>Rückfragen und Prüfungen vor einem Lauf, gemeinsam für Hauptfenster und Sofort-Spiegeln.</summary>
public static class MirrorUi
{
    /// <summary>
    /// Stellt sicher, dass der verschlüsselte Hauptordner wirklich verschlüsselt ist,
    /// damit nichts im Klartext hochgeladen wird.
    /// </summary>
    public static async Task<bool> EnsureEncryptedVerifiedAsync(Window owner, AppState state)
    {
        var s = state.Settings;
        var folder = s.EncryptedFolderName;
        var key = $"{s.ServerUrl}|{folder}";
        if (s.VerifiedEncryptedFolder == key) return true;

        string reason = "Ohne Anmeldung kann UweCloud das nicht selbst prüfen.";
        using var api = state.CreateApi();
        if (api == null && s.VerifiedEncryptedFolder == "manual:" + key) return true;
        if (api != null)
        {
            try
            {
                var encrypted = await api.IsEncryptedAsync("/" + folder);
                if (encrypted == true)
                {
                    s.VerifiedEncryptedFolder = key;
                    state.Save();
                    return true;
                }
                await MsgBox.Info(owner, "Nicht verschlüsselt", encrypted == false
                    ? $"Der Ordner „{folder}“ ist auf dem Server nicht Ende-zu-Ende-verschlüsselt. Es wird nichts gespiegelt.\n\nVerschlüsseln lässt sich nur ein leerer Ordner, und zwar im Nextcloud-Client."
                    : $"Der Ordner „{folder}“ ist auf dem Server noch nicht vorhanden. Lege ihn im Nextcloud-Client an, verschlüssle ihn und warte, bis er synchronisiert ist.");
                return false;
            }
            catch (Exception ex) when (ex is NextcloudException or HttpRequestException or TaskCanceledException)
            {
                reason = "Die Prüfung beim Server ist fehlgeschlagen: " + ex.Message;
            }
        }

        const string yes = "Ja, er ist verschlüsselt";
        var answer = await MsgBox.Show(owner, "Verschlüsselung bestätigen",
            $"Ist der Ordner „{folder}“ im Nextcloud-Client Ende-zu-Ende-verschlüsselt (Schloss-Symbol)?\n\n{reason}\n\nIst er es nicht, würden die Dateien unverschlüsselt hochgeladen.",
            yes, MsgBox.Cancel);
        if (answer != yes) return false;
        s.VerifiedEncryptedFolder = "manual:" + key;
        state.Save();
        return true;
    }

    public static async Task<bool> HasDiskSpaceAsync(Window owner, MirrorPlan plan)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(plan.TargetRoot));
            if (string.IsNullOrEmpty(root)) return true;
            var free = new DriveInfo(root).AvailableFreeSpace;
            if (plan.BytesToCopy <= free) return true;
            await MsgBox.Info(owner, "Zu wenig Platz",
                $"Für die Kopie im Nextcloud-Ordner werden {Format.Bytes(plan.BytesToCopy)} gebraucht, frei sind {Format.Bytes(free)}.");
            return false;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Fragt nach, wenn ein Lauf auffällig viel löschen würde, und prüft den freien Platz.</summary>
    public static async Task<bool> ConfirmRisksAsync(Window owner, AppState state, FolderMapping m, MirrorPlan plan)
    {
        if (plan.DeletesEverything)
        {
            if (!await MsgBox.Confirm(owner, "Alles löschen?",
                    $"Der Quellordner von „{m.Name}“ ist leer. Der Lauf würde alle {plan.FileDeletes} Dateien in der Cloud löschen.\n\nQuelle: {m.SourcePath}",
                    "Alles in der Cloud löschen")) return false;
        }
        else if (plan.FileDeletes >= Math.Max(1, state.Settings.DeleteWarnThreshold))
        {
            if (!await MsgBox.Confirm(owner, "Viele Löschungen",
                    $"Der Lauf für „{m.Name}“ würde {plan.FileDeletes} Dateien in der Cloud löschen.",
                    $"{plan.FileDeletes} Dateien löschen")) return false;
        }
        return await HasDiskSpaceAsync(owner, plan);
    }

    /// <summary>Prüft, ob gespiegelt werden darf. Rückgabe: Fehlermeldung oder null.</summary>
    public static async Task<string?> CheckAsync(Window owner, AppState state, FolderMapping m)
    {
        var s = state.Settings;
        var error = MappingRules.ValidatePaths(s, m);
        if (error != null) return error;
        if (m.Mode == FolderMode.Shareable && Uploads.CheckPlain(state) is { } plainError) return plainError;
        if (m.Mode == FolderMode.Encrypted && !await EnsureEncryptedVerifiedAsync(owner, state))
            return "Die Verschlüsselung des Hauptordners ist nicht bestätigt.";
        // Erster Lauf: nur in einen neuen oder leeren Ordner, nie über fremde Daten.
        var target = s.TargetPathFor(m);
        return MirrorEngine.LoadManifest(m.Id, target) == null ? MappingRules.ValidateNewTarget(target) : null;
    }
}

/// <summary>
/// Bringt die lokalen Kopien auf den Server. Unverschlüsselte Ordner lädt das Kommandozeilenprogramm hoch,
/// verschlüsselte der Desktop-Client. Hat UweCloud den Desktop-Client selbst gestartet, beendet es ihn nach dem Upload wieder.
/// </summary>
public static class Uploads
{
    static bool _startedClient;
    static int _watches;

    /// <summary>true, solange ein von UweCloud gestarteter Nextcloud-Client noch hochlädt.</summary>
    public static bool ClientUploadActive => _startedClient && _watches > 0;

    public const string CloseWarning =
        "Der Nextcloud-Client lädt noch hoch. UweCloud hat ihn gestartet und beendet ihn deshalb mit.\n\n" +
        "Der Upload bricht dann ab und geht erst weiter, wenn der Nextcloud-Client das nächste Mal läuft.";

    /// <summary>Beendet den Nextcloud-Client, falls UweCloud ihn gestartet hat. Für das Schließen trotz laufendem Upload.</summary>
    public static void QuitStartedClient()
    {
        if (!_startedClient) return;
        _startedClient = false;
        NextcloudClient.Quit();
    }

    /// <summary>Meldungen aus dem Hintergrund, etwa „Upload fertig“.</summary>
    public static event Action<string>? StatusChanged;

    /// <summary>Fehlermeldung, wenn für unverschlüsselte Ordner etwas fehlt, sonst null.</summary>
    public static string? CheckPlain(AppState state)
    {
        if (NextcloudClient.Disabled) return null;
        var s = state.Settings;
        if (!state.HasLogin || CredentialStore.Load(s.ServerUrl, s.LoginName) is null or "")
            return "Unverschlüsselte Ordner lädt UweCloud selbst hoch. Melde dich dafür bitte in den Einstellungen bei deiner Nextcloud an.";
        if (NextcloudClient.FindExe("nextcloudcmd") == null)
            return "Das Programm „nextcloudcmd“ wurde nicht gefunden. Es gehört zum Nextcloud-Client und wird für den Upload unverschlüsselter Ordner gebraucht.";
        return null;
    }

    /// <summary>Lädt einen unverschlüsselten Ordner hoch und wartet, bis das fertig ist.</summary>
    public static async Task<(bool Ok, string Text)> UploadPlainAsync(AppState state, FolderMapping m, CancellationToken ct)
    {
        var s = state.Settings;
        if (NextcloudClient.Disabled)
        {
            m.UploadPending = false;
            return (true, "Testmodus: Es wurde nichts hochgeladen.");
        }
        if (CheckPlain(state) is { } problem) return (false, problem);
        try
        {
            var cloudPath = s.CloudPathFor(m);
            using (var api = state.CreateApi()!) await api.CreateFolderAsync(cloudPath, ct);
            Directory.CreateDirectory(s.TargetPathFor(m));
            var result = await NextcloudCmd.SyncAsync(NextcloudClient.FindExe("nextcloudcmd")!, s.TargetPathFor(m), s.ServerUrl,
                s.LoginName, CredentialStore.Load(s.ServerUrl, s.LoginName)!, cloudPath, null, ct);
            if (!result.Ok)
                return (false, $"Der Upload ist fehlgeschlagen (Code {result.ExitCode}). Der nächste Lauf versucht es erneut.\n\n{result.LastOutput}");
            m.UploadPending = false;
            return (true, "Der Ordner ist hochgeladen.");
        }
        catch (Exception ex) when (ex is NextcloudException or HttpRequestException or IOException
                                       or System.ComponentModel.Win32Exception || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (false, "Der Upload ist fehlgeschlagen: " + ex.Message);
        }
    }

    /// <summary>Der Zielordner und einige der geänderten Dateien: daran lässt sich der Upload beobachten.</summary>
    public static List<string> WatchPaths(string targetRoot, MirrorPlan? plan = null)
    {
        var paths = new List<string> { targetRoot };
        if (plan != null)
            paths.AddRange(plan.Actions.Where(a => a.Kind is ActionKind.Copy or ActionKind.Update).Take(20)
                .Select(a => Path.Combine(targetRoot, a.RelPath.Replace('/', Path.DirectorySeparatorChar))));
        return paths;
    }

    /// <summary>
    /// Sorgt dafür, dass der Desktop-Client die verschlüsselten Kopien hochlädt. Rückgabe: Satz für die Ergebnismeldung
    /// und, falls UweCloud den Client gestartet hat, die Aufgabe, die auf das Ende des Uploads wartet.
    /// </summary>
    public static (string Text, Task? Done) BeginEncrypted(IReadOnlyCollection<string> paths, Action? onUploaded = null)
    {
        if (NextcloudClient.Disabled)
        {
            onUploaded?.Invoke();
            return ("Testmodus: Der Nextcloud-Client wurde nicht gestartet.", null);
        }
        if (!_startedClient)
        {
            if (NextcloudClient.IsRunning())
            {
                onUploaded?.Invoke();
                return ("Den Upload erledigt der laufende Nextcloud-Client.", null);
            }
            if (!NextcloudClient.Start())
                return ("Achtung: Der Nextcloud-Client läuft nicht und ließ sich nicht starten. Hochgeladen wird erst, wenn du ihn startest.", null);
            _startedClient = true;
        }
        _watches++;
        return ("Der Nextcloud-Client wurde gestartet und lädt jetzt hoch. UweCloud beendet ihn wieder, sobald der Upload fertig ist.",
            WatchAsync(paths, onUploaded));
    }

    static async Task WatchAsync(IReadOnlyCollection<string> paths, Action? onUploaded)
    {
        var outcome = NextcloudClient.UploadOutcome.NotReachable;
        try
        {
            outcome = await NextcloudClient.WaitForUploadAsync(paths, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
        }
        if (outcome == NextcloudClient.UploadOutcome.Done) onUploaded?.Invoke();
        if (--_watches > 0) return;
        // Wurde der Client inzwischen beim Schließen von UweCloud mit beendet, ist hier nichts mehr zu tun.
        if (!_startedClient) return;
        _startedClient = false;
        if (outcome == NextcloudClient.UploadOutcome.Done)
        {
            NextcloudClient.Quit();
            StatusChanged?.Invoke("Upload fertig. Der Nextcloud-Client wurde wieder beendet.");
        }
        else
        {
            StatusChanged?.Invoke(outcome == NextcloudClient.UploadOutcome.Errors
                ? "Der Nextcloud-Client meldet Fehler beim Upload und läuft deshalb weiter. Sieh dort nach."
                : "Der Stand des Uploads ließ sich nicht abfragen. Der Nextcloud-Client läuft weiter.");
        }
    }
}

/// <summary>Sofort-Spiegeln ohne Hauptfenster: starten, spiegeln, beenden. Für Verknüpfungen.</summary>
public sealed class QuickMirror
{
    readonly AppState _state;
    readonly ProgressWindow _window;
    readonly string _target;

    public QuickMirror(AppState state, ProgressWindow window, string target)
    {
        _state = state;
        _window = window;
        _target = target;
    }

    public async Task RunAsync()
    {
        var s = _state.Settings;
        var mappings = _target == "all"
            ? s.Mappings.ToList()
            : s.Mappings.Where(m => Guid.TryParse(_target, out var id) && m.Id == id).ToList();
        if (mappings.Count == 0)
        {
            _window.ShowResult("Nichts zu spiegeln", _target == "all"
                ? "Es sind noch keine Ordner zugeordnet."
                : "Diese Zuordnung gibt es nicht mehr. Die Verknüpfung kannst du löschen.");
            return;
        }

        using var cts = new CancellationTokenSource();
        _window.CancelRequested += cts.Cancel;
        var progress = new ThrottledProgress(new Progress<MirrorProgress>(_window.Report));
        var lines = new List<string>();
        var uploads = new List<Task>();
        bool attention = false;

        foreach (var m in mappings)
        {
            if (cts.IsCancellationRequested) break;
            var title = $"Spiegle „{m.Name}“";
            _window.SetStatus(title, "Vergleiche Original und Cloud-Kopie…");
            try
            {
                var error = await MirrorUi.CheckAsync(_window, _state, m);
                if (error != null)
                {
                    lines.Add($"{m.Name}: nicht gespiegelt. {error}");
                    attention = true;
                    continue;
                }
                var target = s.TargetPathFor(m);
                var manifest = MirrorEngine.LoadManifest(m.Id, target);
                var plan = await Task.Run(() => MirrorEngine.Plan(m.SourcePath, target, manifest, cts.Token));
                if (plan.IsEmpty)
                {
                    if (manifest == null) MirrorEngine.SaveManifest(m.Id, target);
                    _state.RecordRun(m, "keine Änderungen");
                    var pending = m.UploadPending ? await UploadAsync(m, plan, title, uploads, cts.Token) : null;
                    lines.Add($"{m.Name}: keine Änderungen" + (pending == null ? "" : ". " + pending));
                    continue;
                }
                // Ohne Vorschau wird nichts stillschweigend verworfen, was in der Cloud verändert wurde.
                if (plan.ForeignCount > 0 && !await MsgBox.Confirm(_window, "In der Cloud verändert",
                        $"In „{m.Name}“ wurden {plan.ForeignCount} Dateien in der Cloud verändert, seit UweCloud zuletzt gespiegelt hat. Der Lauf stellt den Stand deines Originals wieder her.",
                        "Änderungen verwerfen") ||
                    !await MirrorUi.ConfirmRisksAsync(_window, _state, m, plan))
                {
                    lines.Add($"{m.Name}: übersprungen");
                    attention = true;
                    continue;
                }

                _window.SetStatus(title, $"{plan.Copies} neu, {plan.Updates} geändert, {plan.FileDeletes} löschen");
                var result = await Task.Run(() =>
                {
                    var r = MirrorEngine.Execute(plan, progress, cts.Token);
                    MirrorEngine.SaveManifest(m.Id, target);
                    return r;
                });
                m.UploadPending = true;
                _state.RecordRun(m, result.Summary());
                if (result.Errors.Count > 0 || result.Cancelled)
                {
                    attention = true;
                    lines.Add($"{m.Name}: {result.Summary()}");
                    lines.AddRange(result.Errors.Take(5).Select(e => "    " + e));
                    if (result.Cancelled) continue;
                }
                var upload = await UploadAsync(m, plan, title, uploads, cts.Token);
                if (m.Mode == FolderMode.Shareable && m.UploadPending) attention = true;
                lines.Add($"{m.Name}: {result.Summary()}. {upload}");
            }
            catch (OperationCanceledException)
            {
                lines.Add($"{m.Name}: abgebrochen");
                attention = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lines.Add($"{m.Name}: Fehler. {ex.Message}");
                attention = true;
            }
        }

        _window.CancelRequested -= cts.Cancel;
        if (uploads.Count > 0)
        {
            // Der Desktop-Client lädt die verschlüsselten Ordner hoch. „Abbrechen“ beendet nur das Warten.
            _window.SetStatus("Nextcloud-Client lädt hoch…", string.Join("\n", lines));
            var all = Task.WhenAll(uploads);
            while (!all.IsCompleted)
            {
                var stop = new TaskCompletionSource();
                void StopWaiting() => stop.TrySetResult();
                _window.CancelRequested += StopWaiting;
                await Task.WhenAny(all, stop.Task);
                _window.CancelRequested -= StopWaiting;
                if (all.IsCompleted) break;
                // Abbrechen während des Uploads: erst warnen, dann den selbst gestarteten Client mit beenden.
                if (await MsgBox.Confirm(_window, "Upload läuft noch", Uploads.CloseWarning, "Trotzdem beenden"))
                {
                    Uploads.QuitStartedClient();
                    lines.Add("Der Upload wurde abgebrochen, der Nextcloud-Client beendet.");
                    attention = true;
                    break;
                }
                _window.SetStatus("Nextcloud-Client lädt hoch…", string.Join("\n", lines));
            }
        }
        _window.ShowResult(attention ? "Mit Hinweisen beendet" : "Fertig gespiegelt", string.Join("\n", lines));
        if (attention) return;
        await Task.Delay(2500);
        _window.Close();
    }
    async Task<string> UploadAsync(FolderMapping m, MirrorPlan plan, string title, List<Task> uploads, CancellationToken ct)
    {
        if (m.Mode == FolderMode.Shareable)
        {
            _window.SetStatus(title, "Lade hoch…");
            var (_, text) = await Uploads.UploadPlainAsync(_state, m, ct);
            _state.Save();
            return text;
        }
        var (note, done) = Uploads.BeginEncrypted(Uploads.WatchPaths(plan.TargetRoot, plan), () =>
        {
            m.UploadPending = false;
            _state.Save();
        });
        if (done != null) uploads.Add(done);
        return note;
    }
}

/// <summary>Legt Desktop-Verknüpfungen an, die UweCloud starten, spiegeln und wieder beenden.</summary>
public static class Shortcuts
{
    /// <param name="label">Anzeigename ohne Endung.</param>
    /// <param name="target">„all“ oder die Kennung einer Zuordnung.</param>
    /// <returns>Pfad der angelegten Verknüpfung.</returns>
    /// <param name="folder">Zielordner; ohne Angabe der Desktop.</param>
    public static string Create(string label, string target, string? folder = null)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Der Programmpfad ist unbekannt.");
        var args = $"--mirror {target}";
        // Gestartet über „dotnet UweCloud.dll“: dann gehört die DLL mit in den Aufruf.
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            args = $"\"{Path.Combine(AppContext.BaseDirectory, "UweCloud.dll")}\" {args}";

        var desktop = folder ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop))
            throw new IOException("Der Desktop-Ordner wurde nicht gefunden.");

        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(desktop, label + ".lnk");
            var type = Type.GetTypeFromProgID("WScript.Shell")
                       ?? throw new InvalidOperationException("Windows kann hier keine Verknüpfungen anlegen.");
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = exe;
            link.Arguments = args;
            link.WorkingDirectory = AppContext.BaseDirectory;
            link.Description = "Spiegelt mit UweCloud und beendet sich danach";
            link.IconLocation = exe + ",0";
            link.Save();
            return path;
        }
        else
        {
            var path = Path.Combine(desktop, label + ".desktop");
            File.WriteAllText(path,
                $"[Desktop Entry]\nType=Application\nName={label}\nExec=\"{exe}\" {args}\nTerminal=false\n");
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
            return path;
        }
    }
}
