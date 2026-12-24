using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace UweCloud.Core;

public sealed record UpdateInfo(Version Current, Version Latest, string DownloadUrl, string? Sha256);

/// <summary>Sucht auf GitHub nach einer neueren UweCloud.exe und tauscht die laufende gegen sie aus.</summary>
public static class Updater
{
    public const string Repo = "darilutz/uwecloud";
    const string AssetName = "UweCloud.exe";
    const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";

    /// <summary>Version dieses Programms, ohne Zusätze wie „+abc123“.</summary>
    public static Version CurrentVersion
    {
        get
        {
            var text = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return ParseVersion(text ?? "") ?? new Version(0, 0, 0);
        }
    }

    /// <summary>„v1.2.3“, „1.2“ oder „1.2.3+abc“ als Version; null, wenn es keine ist.</summary>
    public static Version? ParseVersion(string text)
    {
        text = text.Trim().TrimStart('v', 'V');
        var cut = text.IndexOfAny(new[] { '+', '-' });
        if (cut >= 0) text = text[..cut];
        if (!Version.TryParse(text.Contains('.') ? text : text + ".0", out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
    }

    /// <summary>Liest die Antwort von GitHub. null, wenn es nichts Neueres gibt oder die exe fehlt.</summary>
    public static UpdateInfo? ParseRelease(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tag_name", out var tag)) return null;
        var latest = ParseVersion(tag.GetString() ?? "");
        if (latest == null || latest <= current) return null;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out var name) || name.GetString() != AssetName) continue;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            // Geladen wird nur aus den Releases dieses einen Projekts.
            if (url == null || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) return null;
            var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            const string sha = "sha256:";
            return new UpdateInfo(current, latest, url, digest != null && digest.StartsWith(sha) ? digest[sha.Length..] : null);
        }
        return null;
    }

    static HttpClient NewClient(HttpMessageHandler? handler)
    {
        var http = handler == null ? new HttpClient() : new HttpClient(handler);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("UweCloud");
        return http;
    }

    /// <summary>null, wenn es nichts Neueres gibt oder GitHub nicht erreichbar ist.</summary>
    public static async Task<UpdateInfo?> CheckAsync(Version current, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        try
        {
            using var http = NewClient(handler);
            http.Timeout = TimeSpan.FromSeconds(15);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct);
            if (!resp.IsSuccessStatusCode) return null;
            return ParseRelease(await resp.Content.ReadAsStringAsync(ct), current);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Lädt die neue exe nach <paramref name="targetFile"/> und prüft die Prüfsumme, wenn GitHub eine nennt.</summary>
    public static async Task DownloadAsync(UpdateInfo update, string targetFile, IProgress<MirrorProgress>? progress = null,
        HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        using var http = NewClient(handler);
        http.Timeout = TimeSpan.FromMinutes(30);
        using var resp = await http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;
        using var sha = SHA256.Create();
        try
        {
            await using (var file = File.Create(targetFile))
            await using (var body = await resp.Content.ReadAsStreamAsync(ct))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    done += read;
                    if (total > 0) progress?.Report(new MirrorProgress((int)(done >> 10), (int)(total >> 10), "UweCloud.exe"));
                }
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            var actual = Convert.ToHexString(sha.Hash!);
            if (update.Sha256 != null && !actual.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Die geladene Datei ist beschädigt (Prüfsumme stimmt nicht).");
            if (new FileInfo(targetFile).Length < 1 << 20) throw new IOException("Die geladene Datei ist unvollständig.");
        }
        catch
        {
            try { File.Delete(targetFile); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>
    /// Tauscht die laufende exe gegen die neue. Unter Windows lässt sich eine laufende exe nicht überschreiben,
    /// aber umbenennen: Die alte bleibt als „.old“ liegen, bis der nächste Start sie wegräumt.
    /// </summary>
    public static void Swap(string exePath, string newFile)
    {
        var old = exePath + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(exePath, old);
        try
        {
            File.Move(newFile, exePath);
        }
        catch
        {
            File.Move(old, exePath);
            throw;
        }
    }

    public static void CleanupOld(string? exePath)
    {
        if (exePath == null) return;
        foreach (var leftover in new[] { exePath + ".old", exePath + ".new" })
        {
            try { if (File.Exists(leftover)) File.Delete(leftover); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>true, wenn dieses Programm als eigenständige UweCloud.exe unter Windows läuft und sich selbst ersetzen kann.</summary>
    public static bool CanSelfUpdate =>
        OperatingSystem.IsWindows() && string.Equals(Path.GetFileName(Environment.ProcessPath), AssetName, StringComparison.OrdinalIgnoreCase);
}
