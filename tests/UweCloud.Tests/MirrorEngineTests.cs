using UweCloud.Core;
using Xunit;

namespace UweCloud.Tests;

public sealed class MirrorEngineTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "uwecloud-test-" + Guid.NewGuid().ToString("N"));
    readonly string _src, _dst, _data;
    readonly Guid _id = Guid.NewGuid();

    public MirrorEngineTests()
    {
        _src = Path.Combine(_root, "src");
        _dst = Path.Combine(_root, "sync", "Ziel");
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_src);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    void Write(string root, string rel, string text, DateTime? mtime = null)
    {
        var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (mtime != null) File.SetLastWriteTimeUtc(path, mtime.Value);
    }

    string Read(string root, string rel) => File.ReadAllText(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
    bool Exists(string root, string rel) => File.Exists(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));

    MirrorPlan Plan() => MirrorEngine.Plan(_src, _dst, MirrorEngine.LoadManifest(_id, _dst, _data));

    MirrorResult Run()
    {
        var result = MirrorEngine.Execute(Plan());
        MirrorEngine.SaveManifest(_id, _dst, _data);
        return result;
    }

    [Fact]
    public void FirstRun_CopiesEverything_AndSecondPlanIsEmpty()
    {
        Write(_src, "a.txt", "eins");
        Write(_src, "sub/tief/b.txt", "zwei");
        Directory.CreateDirectory(Path.Combine(_src, "leer"));

        var result = Run();

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Copied);
        Assert.Equal("eins", Read(_dst, "a.txt"));
        Assert.Equal("zwei", Read(_dst, "sub/tief/b.txt"));
        Assert.True(Directory.Exists(Path.Combine(_dst, "leer")));
        Assert.True(Plan().IsEmpty);
    }

    [Fact]
    public void ChangedAndDeletedSourceFiles_ArePropagated()
    {
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Write(_src, "bleibt.txt", "x", old);
        Write(_src, "geaendert.txt", "alt", old);
        Write(_src, "weg/datei.txt", "x", old);
        Run();

        Write(_src, "geaendert.txt", "neuer Inhalt");
        Directory.Delete(Path.Combine(_src, "weg"), true);
        var plan = Plan();

        Assert.Equal(1, plan.Updates);
        Assert.Equal(1, plan.FileDeletes);
        Assert.Equal(1, plan.Count(ActionKind.DeleteDir));
        Assert.Equal(0, plan.ForeignCount);

        var result = MirrorEngine.Execute(plan);
        Assert.Empty(result.Errors);
        Assert.Equal("neuer Inhalt", Read(_dst, "geaendert.txt"));
        Assert.False(Directory.Exists(Path.Combine(_dst, "weg")));
        Assert.True(Exists(_dst, "bleibt.txt"));
    }

    [Fact]
    public void SameSizeButDifferentTime_IsAnUpdate_WithinToleranceIsNot()
    {
        var t = new DateTime(2021, 5, 5, 12, 0, 0, DateTimeKind.Utc);
        Write(_src, "a.txt", "abc", t);
        Run();

        File.SetLastWriteTimeUtc(Path.Combine(_src, "a.txt"), t.AddSeconds(1));
        Assert.True(Plan().IsEmpty);

        Write(_src, "a.txt", "xyz", t.AddMinutes(5));
        Assert.Equal(1, Plan().Updates);
    }

    [Fact]
    public void ForeignChangesInCloudCopy_AreFlaggedAndReverted()
    {
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Write(_src, "a.txt", "original a", old);
        Write(_src, "b.txt", "original b", old);
        Run();

        // Jemand ändert die Kopie: a geändert, b gelöscht, c neu.
        Write(_dst, "a.txt", "fremd geändert!");
        File.Delete(Path.Combine(_dst, "b.txt"));
        Write(_dst, "c.txt", "fremd neu");

        var plan = Plan();
        Assert.Contains(plan.Actions, a => a is { Kind: ActionKind.Update, RelPath: "a.txt", Foreign: ForeignChange.Modified });
        Assert.Contains(plan.Actions, a => a is { Kind: ActionKind.Copy, RelPath: "b.txt", Foreign: ForeignChange.Deleted });
        Assert.Contains(plan.Actions, a => a is { Kind: ActionKind.DeleteFile, RelPath: "c.txt", Foreign: ForeignChange.Added });
        Assert.Equal(3, plan.ForeignCount);

        MirrorEngine.Execute(plan);
        Assert.Equal("original a", Read(_dst, "a.txt"));
        Assert.Equal("original b", Read(_dst, "b.txt"));
        Assert.False(Exists(_dst, "c.txt"));
    }

    [Fact]
    public void FileReplacedByFolder_AndFolderReplacedByFile()
    {
        Write(_src, "ding", "ich bin eine Datei");
        Write(_src, "ordner/x.txt", "x");
        Run();

        File.Delete(Path.Combine(_src, "ding"));
        Write(_src, "ding/innen.txt", "jetzt Ordner");
        Directory.Delete(Path.Combine(_src, "ordner"), true);
        Write(_src, "ordner", "jetzt Datei");

        var result = Run();
        Assert.Empty(result.Errors);
        Assert.Equal("jetzt Ordner", Read(_dst, "ding/innen.txt"));
        Assert.Equal("jetzt Datei", Read(_dst, "ordner"));
        Assert.True(Plan().IsEmpty);
    }

    [Fact]
    public void ReadOnlyFilesInCopy_CanBeOverwrittenAndDeleted()
    {
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Write(_src, "a.txt", "alt", old);
        Write(_src, "b.txt", "alt", old);
        Run();
        File.SetAttributes(Path.Combine(_dst, "a.txt"), FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(_dst, "b.txt"), FileAttributes.ReadOnly);

        Write(_src, "a.txt", "neu!");
        File.Delete(Path.Combine(_src, "b.txt"));
        var result = Run();

        Assert.Empty(result.Errors);
        Assert.Equal("neu!", Read(_dst, "a.txt"));
        Assert.False(Exists(_dst, "b.txt"));
    }

    [Fact]
    public void MissingSource_Throws_InsteadOfDeletingTheCopy()
    {
        Write(_src, "a.txt", "x");
        Run();
        Directory.Delete(_src, true);

        Assert.Throws<DirectoryNotFoundException>(() => Plan());
        Assert.True(Exists(_dst, "a.txt"));
    }

    [Fact]
    public void EmptySource_IsReportedAsDeletingEverything()
    {
        Write(_src, "a.txt", "x");
        Run();
        File.Delete(Path.Combine(_src, "a.txt"));

        var plan = Plan();
        Assert.True(plan.DeletesEverything);
        Assert.Equal(1, plan.FileDeletes);
    }

    [Fact]
    public void Cancellation_StopsBeforeFurtherActions()
    {
        for (int i = 0; i < 5; i++) Write(_src, $"f{i}.txt", "x");
        var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = MirrorEngine.Execute(Plan(), null, cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(0, result.Copied);
    }

    [Fact]
    public void ManifestOfAnotherTarget_IsIgnored_SoForeignFoldersAreNotMirroredOver()
    {
        Write(_src, "a.txt", "x");
        Run();
        // Der Nextcloud-Ordner wurde gewechselt: am neuen Ziel liegt schon etwas Fremdes.
        var other = Path.Combine(_root, "andere-cloud", "Ziel");
        Write(other, "wichtig.txt", "nicht von UweCloud");

        Assert.NotNull(MirrorEngine.LoadManifest(_id, _dst, _data));
        Assert.Null(MirrorEngine.LoadManifest(_id, other, _data));
        Assert.NotNull(MappingRules.ValidateNewTarget(other));
    }

    [Fact]
    public void OldManifestFormat_IsStillRead()
    {
        var path = MirrorEngine.ManifestPath(_id, _data);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"a.txt\":{\"Size\":3,\"MtimeTicks\":637134336000000000}}");
        var manifest = MirrorEngine.LoadManifest(_id, _dst, _data);
        Assert.Equal(3, manifest!["a.txt"].Size);
    }

    [Fact]
    public void SourceIsNeverModified()
    {
        var old = new DateTime(2019, 3, 3, 3, 3, 3, DateTimeKind.Utc);
        Write(_src, "a.txt", "inhalt", old);
        Run();
        Write(_dst, "a.txt", "fremd");
        Write(_dst, "extra.txt", "fremd");
        Run();

        Assert.Equal(new[] { "a.txt" }, Directory.GetFiles(_src).Select(Path.GetFileName));
        Assert.Equal("inhalt", Read(_src, "a.txt"));
        Assert.Equal(old, File.GetLastWriteTimeUtc(Path.Combine(_src, "a.txt")));
    }
}

public sealed class MappingRulesTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "uwecloud-rules-" + Guid.NewGuid().ToString("N"));

    public MappingRulesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    string Dir(params string[] parts)
    {
        var p = Path.Combine(new[] { _root }.Concat(parts).ToArray());
        Directory.CreateDirectory(p);
        return p;
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData("E2EE")]
    [InlineData("e2ee")]
    [InlineData("name ")]
    [InlineData("was?")]
    [InlineData("NUL")]
    [InlineData(".versteckt")]
    public void BadNames_AreRejected(string name) =>
        Assert.NotNull(MappingRules.ValidateName(name, new AppSettings()));

    [Fact]
    public void GoodName_IsAccepted_DuplicateIsNot()
    {
        var s = new AppSettings();
        Assert.Null(MappingRules.ValidateName("Projekte 2026", s));
        var m = new FolderMapping { Name = "Projekte 2026" };
        s.Mappings.Add(m);
        Assert.NotNull(MappingRules.ValidateName("projekte 2026", s));
        Assert.Null(MappingRules.ValidateName("Projekte 2026", s, m.Id));
    }

    [Fact]
    public void TargetPaths_FollowMode()
    {
        var s = new AppSettings { SyncRoot = Dir("sync") };
        var m = new FolderMapping { Name = "Fotos" };
        Assert.Equal(Path.Combine(s.SyncRoot, "E2EE", "Fotos"), s.TargetPathFor(m));
        Assert.Equal("/E2EE/Fotos", s.CloudPathFor(m));
        m.Mode = FolderMode.Shareable;
        // Unverschlüsselte Kopien liegen außerhalb des Sync-Ordners, weil sie das Kommandozeilenprogramm hochlädt.
        Assert.Equal(Path.Combine(s.SyncRoot + "-Freigebbar", "Fotos"), s.TargetPathFor(m));
        Assert.Equal("/Fotos", s.CloudPathFor(m));
        s.PlainRoot = Dir("klartext");
        Assert.Equal(Path.Combine(s.PlainRoot, "Fotos"), s.TargetPathFor(m));
    }

    [Fact]
    public void PlainRoot_MustNotOverlapSyncRootOrSource()
    {
        var s = new AppSettings { SyncRoot = Dir("sync4"), PlainRoot = Dir("sync4", "innen") };
        var m = new FolderMapping { Name = "A", SourcePath = Dir("quelle4"), Mode = FolderMode.Shareable };
        Assert.NotNull(MappingRules.ValidatePaths(s, m));
        s.PlainRoot = Dir("quelle4", "unter");
        Assert.NotNull(MappingRules.ValidatePaths(s, m));
        s.PlainRoot = Dir("klartext4");
        Assert.Null(MappingRules.ValidatePaths(s, m));
    }

    [Fact]
    public void SyncJournals_InTarget_AreNotPartOfTheMirror()
    {
        var src = Dir("j-quelle");
        var dst = Dir("j-ziel");
        File.WriteAllText(Path.Combine(src, "a.txt"), "eins");
        MirrorEngine.Execute(MirrorEngine.Plan(src, dst, null));
        // Das Kommandozeilenprogramm legt seine Verwaltungsdatei in den Zielordner.
        File.WriteAllText(Path.Combine(dst, ".sync_0123456789ab.db"), "journal");
        File.WriteAllText(Path.Combine(dst, ".sync_0123456789ab.db-wal"), "journal");
        Assert.True(MirrorEngine.Plan(src, dst, null).IsEmpty);
        Assert.True(File.Exists(Path.Combine(dst, ".sync_0123456789ab.db")));
    }

    [Fact]
    public void SourceInsideSyncRoot_OrAround_IsRejected()
    {
        var sync = Dir("sync");
        Dir("sync", "E2EE");
        var s = new AppSettings { SyncRoot = sync };
        Assert.NotNull(MappingRules.ValidatePaths(s, new FolderMapping { Name = "A", SourcePath = Dir("sync", "Documents") }));
        Assert.NotNull(MappingRules.ValidatePaths(s, new FolderMapping { Name = "A", SourcePath = _root }));
        Assert.NotNull(MappingRules.ValidatePaths(s, new FolderMapping { Name = "A", SourcePath = Path.Combine(_root, "gibtsnicht") }));
        Assert.Null(MappingRules.ValidatePaths(s, new FolderMapping { Name = "A", SourcePath = Dir("quelle") }));
    }

    [Fact]
    public void EncryptedMapping_NeedsEncryptedRootFolder()
    {
        var s = new AppSettings { SyncRoot = Dir("sync2") };
        var m = new FolderMapping { Name = "A", SourcePath = Dir("quelle2") };
        Assert.NotNull(MappingRules.ValidatePaths(s, m));
        m.Mode = FolderMode.Shareable;
        Assert.Null(MappingRules.ValidatePaths(s, m));
    }

    [Fact]
    public void ExistingNonEmptyTarget_IsRejected()
    {
        var existing = Dir("sync3", "Documents");
        File.WriteAllText(Path.Combine(existing, "wichtig.txt"), "x");
        Assert.NotNull(MappingRules.ValidateNewTarget(existing));
        Assert.Null(MappingRules.ValidateNewTarget(Dir("sync3", "Leer")));
        Assert.Null(MappingRules.ValidateNewTarget(Path.Combine(_root, "sync3", "Neu")));
    }

    [Fact]
    public void ClientConfig_IsParsed()
    {
        var accounts = NextcloudClientConfig.Parse(new[]
        {
            "[Accounts]",
            @"0\url=https://cloud.example.org/",
            @"0\dav_user=anna",
            @"0\FoldersWithPlaceholders\1\localPath=D:/Nextcloud/",
            @"0\FoldersWithPlaceholders\1\journalPath=.sync_abc.db",
            @"1\url=https://andere.example.org",
            @"1\Folders\1\localPath=/home/anna/Nextcloud2/",
        });
        Assert.Equal(2, accounts.Count);
        Assert.Equal("https://cloud.example.org", accounts[0].ServerUrl);
        Assert.Equal("anna", accounts[0].User);
        Assert.EndsWith("Nextcloud", accounts[0].LocalPath);
        Assert.Equal("", accounts[1].User);
    }

    [Fact]
    public void Settings_RoundTrip()
    {
        var store = new SettingsStore(Dir("data"));
        var s = new AppSettings { SyncRoot = "X", ServerUrl = "https://c.example.org" };
        s.Mappings.Add(new FolderMapping { Name = "A", SourcePath = "Q", Mode = FolderMode.Shareable });
        store.Save(s);
        var loaded = store.Load();
        Assert.Equal("X", loaded.SyncRoot);
        Assert.Equal(FolderMode.Shareable, loaded.Mappings.Single().Mode);
        Assert.Equal(s.Mappings[0].Id, loaded.Mappings[0].Id);
    }
}
