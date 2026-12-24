using System.Text.RegularExpressions;

namespace UweCloud.Core;

public sealed record ClientAccount(string ServerUrl, string User, string LocalPath);

/// <summary>Liest Server und Sync-Ordner aus der Konfiguration des Nextcloud-Desktop-Clients.</summary>
public static class NextcloudClientConfig
{
    public static string DefaultConfigPath()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nextcloud", "nextcloud.cfg");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Preferences", "Nextcloud", "nextcloud.cfg");
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = !string.IsNullOrEmpty(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "Nextcloud", "nextcloud.cfg");
    }

    public static List<ClientAccount> Detect(string? configPath = null)
    {
        var path = configPath ?? DefaultConfigPath();
        return File.Exists(path) ? Parse(File.ReadAllLines(path)) : new List<ClientAccount>();
    }

    // Zeilen der Form "0\url=..." und "0\Folders\1\localPath=..." (auch FoldersWithPlaceholders).
    static readonly Regex Line = new(@"^(\d+)\\(.+?)=(.*)$", RegexOptions.Compiled);

    public static List<ClientAccount> Parse(IEnumerable<string> lines)
    {
        var urls = new Dictionary<string, string>();
        var users = new Dictionary<string, string>();
        var paths = new List<(string Account, string Path)>();
        foreach (var raw in lines)
        {
            var m = Line.Match(raw.Trim());
            if (!m.Success) continue;
            var (acc, key, value) = (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value.Trim());
            if (key == "url") urls[acc] = value.TrimEnd('/');
            else if (key is "dav_user" or "webflow_user") users.TryAdd(acc, value);
            else if (key.StartsWith("Folders", StringComparison.Ordinal) && key.EndsWith(@"\localPath", StringComparison.Ordinal))
                paths.Add((acc, value));
        }
        var result = new List<ClientAccount>();
        foreach (var (acc, p) in paths)
        {
            if (!urls.TryGetValue(acc, out var url)) continue;
            var local = Path.TrimEndingDirectorySeparator(p.Replace('/', Path.DirectorySeparatorChar));
            result.Add(new ClientAccount(url, users.GetValueOrDefault(acc, ""), local));
        }
        return result;
    }
}
