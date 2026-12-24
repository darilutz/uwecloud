using System.Text.Json;
using System.Text.Json.Serialization;

namespace UweCloud.Core;

public enum FolderMode { Encrypted, Shareable }

/// <summary>Ein lokaler Ordner und sein Ziel in der Cloud.</summary>
public sealed class FolderMapping
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Ordnername in der Cloud (eine Ebene, kein Pfad).</summary>
    public string Name { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public FolderMode Mode { get; set; } = FolderMode.Encrypted;
    public DateTime? LastRunUtc { get; set; }
    public string? LastRunSummary { get; set; }
    /// <summary>Der Ordner lag früher unverschlüsselt in der Cloud; im Server-Papierkorb können Reste liegen.</summary>
    public bool PlaintextRemnantsInTrash { get; set; }
    /// <summary>Die lokale Kopie wurde geändert, der Upload ist aber noch nicht bestätigt (nur unverschlüsselte Ordner).</summary>
    public bool UploadPending { get; set; }
    /// <summary>Stand der Freigaben, als das Freigaben-Fenster zuletzt offen war, etwa „2 Personen oder Gruppen“.</summary>
    public string? ShareSummary { get; set; }
}

public sealed class AppSettings
{
    /// <summary>Lokaler Sync-Ordner des Nextcloud-Clients.</summary>
    public string SyncRoot { get; set; } = "";
    /// <summary>Name des Ende-zu-Ende-verschlüsselten Hauptordners im Sync-Ordner.</summary>
    public string EncryptedFolderName { get; set; } = "E2EE";
    /// <summary>
    /// Lokaler Ordner für die Kopien unverschlüsselter Zuordnungen. Liegt außerhalb des Sync-Ordners,
    /// weil sie das Kommandozeilenprogramm hochlädt und nicht der Desktop-Client. Leer: Vorgabe neben dem Sync-Ordner.
    /// </summary>
    public string PlainRoot { get; set; } = "";
    public string ServerUrl { get; set; } = "";
    public string LoginName { get; set; } = "";
    /// <summary>Ab so vielen Löschungen in einem Lauf fragt die App extra nach.</summary>
    public int DeleteWarnThreshold { get; set; } = 100;
    /// <summary>Beim Start bei GitHub nach einer neueren Version fragen.</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Merker "Server|Ordner", für den die Verschlüsselung bestätigt wurde.</summary>
    public string? VerifiedEncryptedFolder { get; set; }
    public List<FolderMapping> Mappings { get; set; } = new();

    public static string DefaultPlainRoot(string syncRoot) =>
        string.IsNullOrWhiteSpace(syncRoot) ? "" : Path.TrimEndingDirectorySeparator(syncRoot) + "-Freigebbar";

    public string PlainRootPath => string.IsNullOrWhiteSpace(PlainRoot) ? DefaultPlainRoot(SyncRoot) : PlainRoot;

    /// <summary>Der Ordner, in dem die lokalen Kopien dieser Art liegen.</summary>
    public string RootFor(FolderMode mode) => mode == FolderMode.Encrypted ? SyncRoot : PlainRootPath;

    public string TargetPathFor(FolderMapping m) => m.Mode == FolderMode.Encrypted
        ? Path.Combine(SyncRoot, EncryptedFolderName, m.Name)
        : Path.Combine(PlainRootPath, m.Name);

    /// <summary>Pfad auf dem Server, mit führendem Schrägstrich.</summary>
    public string CloudPathFor(FolderMapping m) => m.Mode == FolderMode.Encrypted
        ? "/" + EncryptedFolderName + "/" + m.Name
        : "/" + m.Name;
}

public static class AppPaths
{
    public static string DataDir
    {
        get
        {
            var over = Environment.GetEnvironmentVariable("UWECLOUD_DATA_DIR");
            return !string.IsNullOrWhiteSpace(over)
                ? over
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UweCloud");
        }
    }

    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>true, wenn <paramref name="child"/> gleich <paramref name="parent"/> ist oder darin liegt.</summary>
    public static bool IsSameOrInside(string child, string parent)
    {
        static string Norm(string p) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
        return Norm(child).StartsWith(Norm(parent), PathComparison);
    }
}

public sealed class SettingsStore
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string FilePath { get; }

    public SettingsStore(string? dataDir = null)
    {
        FilePath = Path.Combine(dataDir ?? AppPaths.DataDir, "settings.json");
    }

    public AppSettings Load()
    {
        if (!File.Exists(FilePath)) return new AppSettings();
        var text = File.ReadAllText(FilePath);
        return JsonSerializer.Deserialize<AppSettings>(text, Json) ?? new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>Prüfungen, die vor jedem Lauf gelten. Rückgabe: Fehlermeldung oder null.</summary>
public static class MappingRules
{
    static readonly string[] Reserved =
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string? ValidateName(string name, AppSettings settings, Guid? ownId = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Der Cloud-Ordner braucht einen Namen.";
        if (name != name.Trim() || name.EndsWith('.')) return "Der Name darf nicht mit Leerzeichen beginnen oder enden und nicht mit einem Punkt enden.";
        if (name is "." or "..") return "Dieser Name ist nicht erlaubt.";
        if (name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || name.Any(char.IsControl))
            return "Der Name darf keines dieser Zeichen enthalten: / \\ : * ? \" < > |";
        if (Reserved.Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase)) return "Dieser Name ist unter Windows reserviert.";
        if (name.StartsWith('.')) return "Der Name darf nicht mit einem Punkt beginnen.";
        if (string.Equals(name, settings.EncryptedFolderName, StringComparison.OrdinalIgnoreCase))
            return "Dieser Name ist für den verschlüsselten Hauptordner vergeben.";
        if (settings.Mappings.Any(m => m.Id != ownId && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)))
            return "Es gibt schon eine Zuordnung mit diesem Namen.";
        return null;
    }

    public static string? ValidateSyncRoot(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.SyncRoot)) return "Der Nextcloud-Ordner ist noch nicht eingestellt.";
        if (!Directory.Exists(settings.SyncRoot)) return $"Der Nextcloud-Ordner „{settings.SyncRoot}“ existiert nicht.";
        if (string.IsNullOrWhiteSpace(settings.EncryptedFolderName)) return "Der Name des verschlüsselten Hauptordners fehlt.";
        return null;
    }

    public static string? ValidatePaths(AppSettings settings, FolderMapping m)
    {
        var err = ValidateSyncRoot(settings);
        if (err != null) return err;
        if (string.IsNullOrWhiteSpace(m.SourcePath) || !Directory.Exists(m.SourcePath))
            return $"Der Quellordner „{m.SourcePath}“ ist nicht erreichbar. Ohne ihn wird nichts gespiegelt, damit in der Cloud nichts gelöscht wird.";
        if (AppPaths.IsSameOrInside(m.SourcePath, settings.SyncRoot))
            return "Der Quellordner liegt im Nextcloud-Ordner. Das wird nicht unterstützt.";
        if (AppPaths.IsSameOrInside(settings.SyncRoot, m.SourcePath))
            return "Der Nextcloud-Ordner liegt im Quellordner. Das wird nicht unterstützt.";
        var plain = settings.PlainRootPath;
        if (AppPaths.IsSameOrInside(plain, settings.SyncRoot) || AppPaths.IsSameOrInside(settings.SyncRoot, plain))
            return "Der Ordner für unverschlüsselte Kopien darf nicht im Nextcloud-Ordner liegen und ihn nicht enthalten.";
        if (AppPaths.IsSameOrInside(m.SourcePath, plain) || AppPaths.IsSameOrInside(plain, m.SourcePath))
            return "Der Quellordner überschneidet sich mit dem Ordner für unverschlüsselte Kopien. Das wird nicht unterstützt.";
        var root = settings.RootFor(m.Mode);
        var target = settings.TargetPathFor(m);
        if (!AppPaths.IsSameOrInside(target, root) || AppPaths.IsSameOrInside(root, target))
            return "Der Zielordner liegt nicht im vorgesehenen Ordner.";
        if (m.Mode == FolderMode.Encrypted && !Directory.Exists(Path.Combine(settings.SyncRoot, settings.EncryptedFolderName)))
            return $"Der verschlüsselte Hauptordner „{settings.EncryptedFolderName}“ fehlt im Nextcloud-Ordner. Lege ihn im Nextcloud-Client an und verschlüssle ihn dort.";
        return null;
    }

    /// <summary>Ein neues Ziel darf nicht schon existieren, es sei denn, es ist leer.</summary>
    public static string? ValidateNewTarget(string targetPath)
    {
        if (File.Exists(targetPath)) return $"Am Ziel „{targetPath}“ liegt bereits eine Datei.";
        if (Directory.Exists(targetPath) && Directory.EnumerateFileSystemEntries(targetPath).Any())
            return $"Der Ordner „{targetPath}“ existiert bereits und ist nicht leer. UweCloud spiegelt nur in Ordner, die es selbst angelegt hat.";
        return null;
    }
}
