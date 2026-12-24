using System.Text.Json;

namespace UweCloud.Core;

public enum ActionKind { DeleteFile, DeleteDir, CreateDir, Copy, Update }

/// <summary>Änderung an der Cloud-Kopie, die seit dem letzten Lauf nicht von UweCloud kam.</summary>
public enum ForeignChange { None, Added, Modified, Deleted }

public sealed record MirrorAction(ActionKind Kind, string RelPath, long Size, ForeignChange Foreign = ForeignChange.None);

public sealed record FileEntry(bool IsDir, long Size, DateTime MtimeUtc);

public sealed record ManifestEntry(long Size, long MtimeTicks);

public sealed class MirrorPlan
{
    public required string SourceRoot { get; init; }
    public required string TargetRoot { get; init; }
    public List<MirrorAction> Actions { get; } = new();
    /// <summary>Hinweise: übersprungene Verknüpfungen, unlesbare Ordner.</summary>
    public List<string> Notes { get; } = new();
    public int SourceFileCount { get; set; }
    public int TargetFileCount { get; set; }

    public int Count(ActionKind k) => Actions.Count(a => a.Kind == k);
    public int Copies => Count(ActionKind.Copy);
    public int Updates => Count(ActionKind.Update);
    public int FileDeletes => Count(ActionKind.DeleteFile);
    public int ForeignCount => Actions.Count(a => a.Foreign != ForeignChange.None);
    public long BytesToCopy => Actions.Where(a => a.Kind is ActionKind.Copy or ActionKind.Update).Sum(a => a.Size);
    public bool IsEmpty => Actions.Count == 0;
    /// <summary>true, wenn der Lauf jede vorhandene Datei der Cloud-Kopie löschen würde.</summary>
    public bool DeletesEverything => TargetFileCount > 0 && FileDeletes == TargetFileCount && SourceFileCount == 0;
}

public sealed record MirrorProgress(int Done, int Total, string CurrentPath);

public sealed class MirrorResult
{
    public int Copied, Updated, DeletedFiles, DeletedDirs, CreatedDirs;
    public List<string> Errors { get; } = new();
    public bool Cancelled { get; set; }

    public string Summary()
    {
        var s = $"{Copied} neu, {Updated} geändert, {DeletedFiles} gelöscht";
        if (Errors.Count > 0) s += $", {Errors.Count} Fehler";
        if (Cancelled) s += " (abgebrochen)";
        return s;
    }
}

public static class MirrorEngine
{
    /// <summary>Zeitstempel gelten als gleich, wenn sie höchstens so weit auseinanderliegen.</summary>
    static readonly TimeSpan MtimeTolerance = TimeSpan.FromSeconds(2);

    static string ToLocal(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));

    static bool SameFile(long sizeA, DateTime mtimeA, long sizeB, DateTime mtimeB) =>
        sizeA == sizeB && (mtimeA - mtimeB).Duration() <= MtimeTolerance;

    /// <summary>
    /// Liest einen Ordnerbaum. Schlüssel sind relative Pfade mit „/“.
    /// <paramref name="skipLinks"/>: Verknüpfungen (Symlinks, Junctions) nicht aufnehmen und nicht betreten.
    /// <paramref name="unreadable"/>: relative Pfade von Ordnern, die sich nicht lesen ließen.
    /// </summary>
    public static Dictionary<string, FileEntry> Scan(string root, bool skipLinks, List<string> notes,
        List<string> unreadable, CancellationToken ct = default)
    {
        var result = new Dictionary<string, FileEntry>(AppPaths.PathComparer);
        if (!Directory.Exists(root)) return result;
        var stack = new Stack<(DirectoryInfo Dir, string Rel)>();
        stack.Push((new DirectoryInfo(root), ""));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, rel) = stack.Pop();
            FileSystemInfo[] items;
            try { items = dir.GetFileSystemInfos(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(rel);
                notes.Add($"Nicht lesbar: {(rel == "" ? root : rel)} ({ex.Message})");
                continue;
            }
            foreach (var item in items)
            {
                if (IsSyncJournal(item.Name)) continue;
                var itemRel = rel == "" ? item.Name : rel + "/" + item.Name;
                bool isLink;
                try { isLink = item.LinkTarget != null; } catch (IOException) { isLink = false; }
                if (isLink && skipLinks)
                {
                    notes.Add($"Verknüpfung übersprungen: {itemRel}");
                    continue;
                }
                if (item is DirectoryInfo sub)
                {
                    result[itemRel] = new FileEntry(true, 0, default);
                    if (!isLink) stack.Push((sub, itemRel));
                }
                else if (item is FileInfo file)
                {
                    result[itemRel] = new FileEntry(false, file.Length, file.LastWriteTimeUtc);
                }
            }
        }
        return result;
    }

    /// <summary>Verwaltungsdateien der Nextcloud-Programme im Zielordner. Sie gehören nicht zum Spiegel und werden nie hochgeladen.</summary>
    public static bool IsSyncJournal(string name) =>
        (name.StartsWith(".sync_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("._sync_", StringComparison.OrdinalIgnoreCase))
        && name.Contains(".db", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".nextcloudsync.log", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".owncloudsync.log", StringComparison.OrdinalIgnoreCase);

    static bool IsUnder(string rel, List<string> prefixes) =>
        prefixes.Any(p => p == "" || rel.Equals(p, AppPaths.PathComparison) || rel.StartsWith(p + "/", AppPaths.PathComparison));

    /// <summary>
    /// Vergleicht Quelle und Cloud-Kopie und liefert die nötigen Schritte. Ändert nichts.
    /// <paramref name="manifest"/> ist der Stand der Cloud-Kopie nach dem letzten Lauf (oder null).
    /// </summary>
    public static MirrorPlan Plan(string sourceRoot, string targetRoot,
        IReadOnlyDictionary<string, ManifestEntry>? manifest, CancellationToken ct = default)
    {
        if (!Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException($"Der Quellordner „{sourceRoot}“ ist nicht erreichbar.");

        var plan = new MirrorPlan { SourceRoot = sourceRoot, TargetRoot = targetRoot };
        var unreadableSource = new List<string>();
        var source = Scan(sourceRoot, skipLinks: true, plan.Notes, unreadableSource, ct);
        if (unreadableSource.Contains(""))
            throw new IOException($"Der Quellordner „{sourceRoot}“ lässt sich nicht lesen.");
        var target = Scan(targetRoot, skipLinks: false, plan.Notes, new List<string>(), ct);
        plan.SourceFileCount = source.Count(e => !e.Value.IsDir);
        plan.TargetFileCount = target.Count(e => !e.Value.IsDir);

        // Fremde Änderungen an der Cloud-Kopie seit dem letzten Lauf.
        var foreign = new Dictionary<string, ForeignChange>(AppPaths.PathComparer);
        if (manifest != null)
        {
            foreach (var (rel, t) in target)
            {
                if (t.IsDir) continue;
                if (!manifest.TryGetValue(rel, out var old)) foreign[rel] = ForeignChange.Added;
                else if (!SameFile(t.Size, t.MtimeUtc, old.Size, new DateTime(old.MtimeTicks, DateTimeKind.Utc)))
                    foreign[rel] = ForeignChange.Modified;
            }
            foreach (var rel in manifest.Keys)
                if (!target.TryGetValue(rel, out var t) || t.IsDir) foreign[rel] = ForeignChange.Deleted;
        }
        ForeignChange F(string rel) => foreign.TryGetValue(rel, out var f) ? f : ForeignChange.None;

        var deleteFiles = new List<MirrorAction>();
        var deleteDirs = new List<MirrorAction>();
        foreach (var (rel, t) in target)
        {
            // Was unter einem unlesbaren Quellordner liegt, bleibt unangetastet.
            if (IsUnder(rel, unreadableSource)) continue;
            var inSource = source.TryGetValue(rel, out var s);
            if (inSource && s!.IsDir == t.IsDir) continue;
            if (t.IsDir) deleteDirs.Add(new MirrorAction(ActionKind.DeleteDir, rel, 0));
            else deleteFiles.Add(new MirrorAction(ActionKind.DeleteFile, rel, t.Size, F(rel)));
        }

        var createDirs = new List<MirrorAction>();
        var copies = new List<MirrorAction>();
        foreach (var (rel, s) in source)
        {
            var inTarget = target.TryGetValue(rel, out var t);
            if (s.IsDir)
            {
                if (!inTarget || !t!.IsDir) createDirs.Add(new MirrorAction(ActionKind.CreateDir, rel, 0));
            }
            else if (!inTarget || t!.IsDir)
            {
                var f = F(rel);
                copies.Add(new MirrorAction(ActionKind.Copy, rel, s.Size, f == ForeignChange.Deleted ? f : ForeignChange.None));
            }
            else if (!SameFile(s.Size, s.MtimeUtc, t.Size, t.MtimeUtc))
            {
                copies.Add(new MirrorAction(ActionKind.Update, rel, s.Size, F(rel)));
            }
        }

        // Reihenfolge: erst löschen (Ordner von tief nach flach), dann Ordner anlegen (flach nach tief), dann kopieren.
        static int Depth(MirrorAction a) => a.RelPath.Count(c => c == '/');
        plan.Actions.AddRange(deleteFiles.OrderBy(a => a.RelPath, StringComparer.OrdinalIgnoreCase));
        plan.Actions.AddRange(deleteDirs.OrderByDescending(Depth).ThenBy(a => a.RelPath, StringComparer.OrdinalIgnoreCase));
        plan.Actions.AddRange(createDirs.OrderBy(Depth).ThenBy(a => a.RelPath, StringComparer.OrdinalIgnoreCase));
        plan.Actions.AddRange(copies.OrderBy(a => a.RelPath, StringComparer.OrdinalIgnoreCase));
        return plan;
    }

    static void ClearReadOnly(string path)
    {
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
    }

    /// <summary>Führt den Plan aus. Schreibt und löscht nur unterhalb von <see cref="MirrorPlan.TargetRoot"/>.</summary>
    public static MirrorResult Execute(MirrorPlan plan, IProgress<MirrorProgress>? progress = null, CancellationToken ct = default)
    {
        var result = new MirrorResult();
        Directory.CreateDirectory(plan.TargetRoot);
        int done = 0;
        foreach (var a in plan.Actions)
        {
            if (ct.IsCancellationRequested) { result.Cancelled = true; break; }
            progress?.Report(new MirrorProgress(done, plan.Actions.Count, a.RelPath));
            var dst = ToLocal(plan.TargetRoot, a.RelPath);
            if (!AppPaths.IsSameOrInside(dst, plan.TargetRoot) || AppPaths.IsSameOrInside(plan.TargetRoot, dst))
            {
                result.Errors.Add($"{a.RelPath}: liegt außerhalb des Zielordners, übersprungen.");
                done++;
                continue;
            }
            try
            {
                switch (a.Kind)
                {
                    case ActionKind.DeleteFile:
                        if (File.Exists(dst)) { ClearReadOnly(dst); File.Delete(dst); }
                        result.DeletedFiles++;
                        break;
                    case ActionKind.DeleteDir:
                        if (Directory.Exists(dst)) Directory.Delete(dst, recursive: true);
                        result.DeletedDirs++;
                        break;
                    case ActionKind.CreateDir:
                        Directory.CreateDirectory(dst);
                        result.CreatedDirs++;
                        break;
                    case ActionKind.Copy:
                    case ActionKind.Update:
                        var src = ToLocal(plan.SourceRoot, a.RelPath);
                        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                        if (File.Exists(dst)) ClearReadOnly(dst);
                        File.Copy(src, dst, overwrite: true);
                        ClearReadOnly(dst);
                        File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
                        if (a.Kind == ActionKind.Copy) result.Copied++; else result.Updated++;
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                result.Errors.Add($"{a.RelPath}: {ex.Message}");
            }
            done++;
        }
        progress?.Report(new MirrorProgress(done, plan.Actions.Count, ""));
        return result;
    }

    /// <summary>
    /// Löscht eine Cloud-Kopie samt Inhalt. Nur unterhalb von <paramref name="syncRoot"/>, nie den Sync-Ordner selbst
    /// und nie einen der geschützten Ordner (z. B. den verschlüsselten Hauptordner).
    /// </summary>
    public static void DeleteTree(string path, string syncRoot, params string[] protectedPaths)
    {
        if (!AppPaths.IsSameOrInside(path, syncRoot) || AppPaths.IsSameOrInside(syncRoot, path))
            throw new InvalidOperationException($"„{path}“ liegt nicht im vorgesehenen Ordner und wird nicht gelöscht.");
        foreach (var p in protectedPaths)
            if (AppPaths.IsSameOrInside(p, path))
                throw new InvalidOperationException($"„{path}“ ist geschützt und wird nicht gelöscht.");
        if (!Directory.Exists(path)) return;
        var root = new DirectoryInfo(path);
        foreach (var info in root.EnumerateFileSystemInfos("*", new EnumerationOptions
                 { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
            if ((info.Attributes & FileAttributes.ReadOnly) != 0) info.Attributes &= ~FileAttributes.ReadOnly;
        root.Delete(recursive: true);
    }

    // ----- Manifest: Stand der Cloud-Kopie nach einem Lauf -----

    public static string ManifestPath(Guid mappingId, string? dataDir = null) =>
        Path.Combine(dataDir ?? AppPaths.DataDir, "state", mappingId.ToString("N") + ".json");

    static string NormalizeRoot(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// Stand der Cloud-Kopie nach dem letzten Lauf. null, wenn es keinen gibt oder wenn er zu einem anderen
    /// Zielordner gehört (z. B. nach einem Wechsel des Nextcloud-Ordners). Dann gilt der nächste Lauf als
    /// erster Lauf und spiegelt nicht über vorhandene fremde Daten.
    /// </summary>
    public static Dictionary<string, ManifestEntry>? LoadManifest(Guid mappingId, string targetRoot, string? dataDir = null)
    {
        var path = ManifestPath(mappingId, dataDir);
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            // Älteres Format ohne Zielordner: nur die Dateiliste.
            if (!root.TryGetProperty("Files", out var files)) files = root;
            else if (!string.Equals(root.GetProperty("TargetRoot").GetString(), NormalizeRoot(targetRoot), AppPaths.PathComparison))
                return null;
            var raw = files.Deserialize<Dictionary<string, ManifestEntry>>();
            return raw == null ? null : new Dictionary<string, ManifestEntry>(raw, AppPaths.PathComparer);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>Liest die Cloud-Kopie neu ein und speichert ihren Stand.</summary>
    public static void SaveManifest(Guid mappingId, string targetRoot, string? dataDir = null)
    {
        var entries = Scan(targetRoot, skipLinks: false, new List<string>(), new List<string>())
            .Where(e => !e.Value.IsDir)
            .ToDictionary(e => e.Key, e => new ManifestEntry(e.Value.Size, e.Value.MtimeUtc.Ticks));
        var path = ManifestPath(mappingId, dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new { TargetRoot = NormalizeRoot(targetRoot), Files = entries }));
        File.Move(tmp, path, overwrite: true);
    }

    public static void DeleteManifest(Guid mappingId, string? dataDir = null)
    {
        var path = ManifestPath(mappingId, dataDir);
        if (File.Exists(path)) File.Delete(path);
    }
}
