using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;

namespace UweCloud.Core;

/// <summary>Der installierte Nextcloud-Client: Programme finden, Desktop-Client starten und beenden.</summary>
public static class NextcloudClient
{
    /// <summary>Nur für Tests: kein Client wird gestartet, kein Upload angestoßen.</summary>
    public static bool Disabled => Environment.GetEnvironmentVariable("UWECLOUD_NO_CLIENT") == "1";

    static IEnumerable<string> InstallDirs()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        // Der Installer trägt seinen Zielordner in die Registrierung ein; das deckt auch eigene Installationsorte ab.
        foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry32, Microsoft.Win32.RegistryView.Registry64 })
        {
            string? dir = null;
            try
            {
                using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
                using var key = hklm.OpenSubKey(@"SOFTWARE\Nextcloud GmbH\Nextcloud");
                dir = key?.GetValue(null) as string;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }
            if (!string.IsNullOrWhiteSpace(dir)) yield return dir;
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData })
        {
            var root = Environment.GetFolderPath(folder);
            if (root == "") continue;
            yield return Path.Combine(root, "Nextcloud");
            yield return Path.Combine(root, "Programs", "Nextcloud");
        }
    }

    /// <summary>Pfad zu „nextcloud“ oder „nextcloudcmd“; null, wenn nicht installiert.</summary>
    public static string? FindExe(string name)
    {
        if (OperatingSystem.IsWindows())
            return InstallDirs().Select(d => Path.Combine(d, name + ".exe")).FirstOrDefault(File.Exists);
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return dirs.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
    }

    public static bool IsRunning()
    {
        var found = Process.GetProcessesByName("nextcloud");
        foreach (var p in found) p.Dispose();
        return found.Length > 0;
    }

    static bool Run(string argument)
    {
        var exe = FindExe("nextcloud");
        if (exe == null) return false;
        try
        {
            using var started = Process.Start(new ProcessStartInfo(exe, argument) { UseShellExecute = false });
            return started != null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Startet den Desktop-Client ohne Fenster. false, wenn er nicht gefunden wurde.</summary>
    public static bool Start() => Run("--background");

    /// <summary>Bittet den laufenden Desktop-Client, sich zu beenden.</summary>
    public static bool Quit() => Run("--quit");

    // ----- Status-Schnittstelle des Desktop-Clients (dieselbe, die die Symbole im Dateimanager speist) -----

    static async Task<Stream?> ConnectAsync(CancellationToken ct)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var pipe = new NamedPipeClientStream(".", "nextcloud-" + Environment.UserName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(2000, ct);
                    return pipe;
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            }
            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (string.IsNullOrEmpty(runtime)) return null;
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(runtime, "Nextcloud", "socket")), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or SocketException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Liest eine Antwortzeile „STATUS:OK:C:\Pfad“. null, wenn die Zeile etwas anderes ist.</summary>
    public static (string Status, string Path)? ParseStatusLine(string line)
    {
        const string prefix = "STATUS:";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = line[prefix.Length..];
        var cut = rest.IndexOf(':');
        if (cut <= 0) return null;
        return (rest[..cut], rest[(cut + 1)..].TrimEnd('\r'));
    }

    /// <summary>
    /// Fragt den Desktop-Client nach dem Sync-Status von Pfaden (OK, SYNC, NEW, NONE, IGNORE, ERROR).
    /// null, wenn der Client nicht erreichbar ist.
    /// </summary>
    public static async Task<Dictionary<string, string>?> QueryStatusAsync(IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await using var stream = await ConnectAsync(timeout.Token);
            if (stream == null) return null;
            var request = new StringBuilder();
            foreach (var p in paths) request.Append("RETRIEVE_FILE_STATUS:").Append(p).Append('\n');
            await stream.WriteAsync(Encoding.UTF8.GetBytes(request.ToString()), timeout.Token);
            await stream.FlushAsync(timeout.Token);

            var result = new Dictionary<string, string>(AppPaths.PathComparer);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (result.Count < paths.Count && await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (ParseStatusLine(line) is not { } status) continue;
                // Der Status kann einen Zusatz tragen, etwa „OK+SWM“ für geteilte Einträge.
                result[status.Path] = status.Status.Split('+')[0];
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public enum UploadOutcome { Done, Errors, NotReachable }

    /// <summary>
    /// Wartet, bis der Desktop-Client die Pfade als fertig abgeglichen meldet.
    /// Fertig heißt: erst wurde Arbeit gesehen, dann sind alle Pfade eine Weile ruhig. Wurde nie Arbeit gesehen
    /// (etwa bei reinen Löschungen), gilt nach <paramref name="idleLimit"/> Ruhe ebenfalls als fertig.
    /// </summary>
    public static async Task<UploadOutcome> WaitForUploadAsync(IReadOnlyCollection<string> paths, CancellationToken ct,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<Dictionary<string, string>?>>? query = null,
        TimeSpan? poll = null, TimeSpan? quiet = null, TimeSpan? idleLimit = null, TimeSpan? connectLimit = null)
    {
        query ??= QueryStatusAsync;
        var pollTime = poll ?? TimeSpan.FromSeconds(2);
        var quietTime = quiet ?? TimeSpan.FromSeconds(10);
        var idleTime = idleLimit ?? TimeSpan.FromMinutes(3);
        var connectTime = connectLimit ?? TimeSpan.FromSeconds(90);

        var clock = Stopwatch.StartNew();
        bool seenBusy = false, errors = false;
        TimeSpan? settledSince = null, unreachableSince = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var answer = await query(paths, ct);
            if (answer == null)
            {
                unreachableSince ??= clock.Elapsed;
                if (clock.Elapsed - unreachableSince.Value >= connectTime) return UploadOutcome.NotReachable;
                settledSince = null;
            }
            else
            {
                unreachableSince = null;
                bool settled = paths.All(p => answer.TryGetValue(p, out var s) && s is "OK" or "IGNORE" or "ERROR");
                errors = answer.Values.Any(s => s == "ERROR");
                if (!settled)
                {
                    seenBusy = true;
                    settledSince = null;
                }
                else
                {
                    settledSince ??= clock.Elapsed;
                    var calm = clock.Elapsed - settledSince.Value;
                    if (seenBusy ? calm >= quietTime : calm >= idleTime)
                        return errors ? UploadOutcome.Errors : UploadOutcome.Done;
                }
            }
            await Task.Delay(pollTime, ct);
        }
    }
}

/// <summary>Lädt einen Ordner mit dem Kommandozeilenprogramm „nextcloudcmd“ hoch. Für unverschlüsselte Ordner.</summary>
public static class NextcloudCmd
{
    public sealed record Result(int ExitCode, string LastOutput)
    {
        public bool Ok => ExitCode == 0;
    }

    /// <summary>
    /// Aufruf ohne Zugangsdaten: Die stehen in den Umgebungsvariablen NC_USER und NC_PASSWORD,
    /// damit das Passwort nicht in der Prozessliste erscheint. „-h“ nimmt auch versteckte Dateien mit.
    /// </summary>
    public static string[] BuildArguments(string localDir, string server, string cloudPath) =>
        new[] { "--non-interactive", "-h", "--path", "/" + cloudPath.Trim('/'), Path.TrimEndingDirectorySeparator(localDir), server };

    public static async Task<Result> SyncAsync(string exe, string localDir, string server, string user, string password,
        string cloudPath, Action<string>? onLine = null, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in BuildArguments(localDir, server, cloudPath)) info.ArgumentList.Add(a);
        info.Environment["NC_USER"] = user;
        info.Environment["NC_PASSWORD"] = password;

        using var process = new Process { StartInfo = info };
        var tail = new Queue<string>();
        void Collect(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (tail)
            {
                tail.Enqueue(line.Trim());
                while (tail.Count > 12) tail.Dequeue();
            }
            onLine?.Invoke(line.Trim());
        }
        process.OutputDataReceived += (_, e) => Collect(e.Data);
        process.ErrorDataReceived += (_, e) => Collect(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        lock (tail) return new Result(process.ExitCode, string.Join("\n", tail));
    }
}
