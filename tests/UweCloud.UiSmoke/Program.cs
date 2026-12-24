// Rendert die Fenster ohne Bildschirm in PNG-Dateien, um das Layout zu prüfen.
// Aufruf: dotnet run --project tests/UweCloud.UiSmoke -- <Ausgabeordner>
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using UweCloud.App;
using UweCloud.Core;

var outDir = Path.GetFullPath(args.Length > 0 ? args[0] : "ui-smoke");
Directory.CreateDirectory(outDir);
var work = Path.Combine(Path.GetTempPath(), "uwecloud-ui-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("UWECLOUD_DATA_DIR", Path.Combine(work, "data"));
var sync = Directory.CreateDirectory(Path.Combine(work, "Nextcloud")).FullName;
Directory.CreateDirectory(Path.Combine(sync, "E2EE"));
var src = Directory.CreateDirectory(Path.Combine(work, "Projekte")).FullName;
File.WriteAllText(Path.Combine(src, "neu.txt"), "neu");
File.WriteAllText(Path.Combine(src, "bericht.docx"), new string('x', 4000));

AppBuilder.Configure<App>().UseSkia().WithInterFont()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();

if (args.Length > 2 && args[1] == "shortcut")
{
    Directory.CreateDirectory(args[2]);
    var made = Shortcuts.Create("UweCloud – Test spiegeln", Guid.NewGuid().ToString(), args[2]);
    Console.WriteLine($"Verknüpfung: {made} ({new FileInfo(made).Length} Bytes)");
    return;
}

if (args.Length > 2 && args[1] == "icon")
{
    // Schreibt das Logo als .ico mit mehreren Größen (PNG-kodierte Einträge).
    int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
    var images = sizes.Select(sz => { using var ms = new MemoryStream(); Logo.Render(sz).Save(ms); return ms.ToArray(); }).ToList();
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[2]))!);
    using var ico = new BinaryWriter(File.Create(args[2]));
    ico.Write((short)0); ico.Write((short)1); ico.Write((short)sizes.Length);
    int offset = 6 + 16 * sizes.Length;
    for (int k = 0; k < sizes.Length; k++)
    {
        ico.Write((byte)(sizes[k] == 256 ? 0 : sizes[k])); ico.Write((byte)(sizes[k] == 256 ? 0 : sizes[k]));
        ico.Write((byte)0); ico.Write((byte)0); ico.Write((short)1); ico.Write((short)32);
        ico.Write(images[k].Length); ico.Write(offset);
        offset += images[k].Length;
    }
    foreach (var img in images) ico.Write(img);
    Console.WriteLine("Icon geschrieben: " + args[2]);
    return;
}

if (args.Length > 1 && args[1] == "logo")
{
    for (int v = 1; v <= 1; v++)
    {
        var sheet = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(420, 256));
        using (var ctx = sheet.CreateDrawingContext())
        {
            ctx.FillRectangle(Avalonia.Media.Brushes.White, new Rect(0, 0, 420, 256));
            Logo.Draw(ctx, new Rect(0, 0, 256, 256));
            Logo.Draw(ctx, new Rect(270, 10, 64, 64));
            Logo.Draw(ctx, new Rect(270, 90, 32, 32));
            Logo.Draw(ctx, new Rect(270, 140, 16, 16));
            ctx.FillRectangle(Avalonia.Media.Brushes.Black, new Rect(340, 0, 80, 256));
            Logo.Draw(ctx, new Rect(348, 10, 64, 64));
            Logo.Draw(ctx, new Rect(364, 90, 32, 32));
        }
        sheet.Save(Path.Combine(outDir, "logo.png"));
    }
    return;
}

var settings = new AppSettings { SyncRoot = sync, ServerUrl = "https://cloud.example.org", LoginName = "anna" };
settings.Mappings.Add(new FolderMapping { Name = "Projekte", SourcePath = src, LastRunUtc = DateTime.UtcNow.AddHours(-3), LastRunSummary = "12 neu, 3 geändert, 1 gelöscht" });
settings.Mappings.Add(new FolderMapping { Name = "Fotos Familie", SourcePath = @"D:\Bilder\Familie", Mode = FolderMode.Shareable, ShareSummary = "2 Personen oder Gruppen, 1 öffentlicher Link" });
settings.Mappings.Add(new FolderMapping { Name = "Steuer", SourcePath = @"D:\Dokumente\Steuer", PlaintextRemnantsInTrash = true });
var state = new AppState(new SettingsStore(), settings);

void Shot(Window w, string name)
{
    for (int i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    var frame = w.CaptureRenderedFrame() ?? throw new InvalidOperationException("kein Bild für " + name);
    frame.Save(Path.Combine(outDir, name + ".png"));
    Console.WriteLine($"{name}: {frame.PixelSize.Width}x{frame.PixelSize.Height}");
}

var main = new MainWindow(state);
main.Show();
Shot(main, "1-haupt");
// Prüft, dass die Einträge im Menü „Weitere Aktionen“ ihre Zeile kennen.
{
    var menuButton = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(main).OfType<Button>().First(b => b.Flyout is MenuFlyout);
    var flyout = (MenuFlyout)menuButton.Flyout!;
    flyout.ShowAt(menuButton);
    Dispatcher.UIThread.RunJobs();
    var items = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(main).OfType<MenuItem>().ToList();
    var popupItems = flyout.Items.OfType<MenuItem>().ToList();
    Console.WriteLine($"Menü: {popupItems.Count} Einträge, erste Zeile kennt: {(popupItems[0].DataContext as MappingRow)?.Name ?? "NICHTS"}, Text: {popupItems[0].Header}");
    Shot(main, "1c-menue");
    flyout.Hide();
}
main.Width = 740;
Shot(main, "1b-haupt-schmal");
main.Width = 940;

var plan = new MirrorPlan { SourceRoot = src, TargetRoot = Path.Combine(sync, "E2EE", "Projekte"), SourceFileCount = 2, TargetFileCount = 3 };
plan.Actions.Add(new MirrorAction(ActionKind.DeleteFile, "alt/entwurf-v1.docx", 100, ForeignChange.None));
plan.Actions.Add(new MirrorAction(ActionKind.DeleteFile, "notiz-vom-handy.txt", 100, ForeignChange.Added));
plan.Actions.Add(new MirrorAction(ActionKind.Copy, "neu.txt", 3));
plan.Actions.Add(new MirrorAction(ActionKind.Update, "bericht.docx", 2_400_000, ForeignChange.Modified));
plan.Notes.Add("Verknüpfung übersprungen: link-auf-anderes-laufwerk");
var preview = new PreviewWindow("Projekte", plan);
preview.Show();
Shot(preview, "2-vorschau");
preview.Close();

var prog = new ProgressWindow();
prog.Show();
prog.SetStatus("Spiegle „Projekte“", "3 neu, 1 geändert, 2 löschen");
prog.Report(new MirrorProgress(412, 1280, "Fotos/2026/Urlaub/IMG_2041.jpg"));
Shot(prog, "7-fortschritt");
prog.ShowResult("Fertig gespiegelt", "Projekte: 3 neu, 1 geändert, 2 gelöscht\nFotos Familie: keine Änderungen\n\nDen Upload erledigt der Nextcloud-Client.");
Shot(prog, "8-fertig");
prog.Close();

var add = new AddMappingWindow(state);
add.Show();
add.FindControl<TextBox>("SourceBox")!.Text = @"D:\Musik";
add.FindControl<TextBox>("NameBox")!.Text = "Musik";
Shot(add, "3-hinzufuegen");
add.Close();

var set = new SettingsWindow(state);
set.Show();
Shot(set, "4-einstellungen");
set.Close();

var shares = new SharesWindow(state, settings.Mappings[1]);
shares.Show();
shares.FindControl<ItemsControl>("ShareList")!.ItemsSource = new[]
{
    new ShareRow(new Share("1", ShareTypes.User, "bob", "Bob Beispiel", 1, null, null, false)),
    new ShareRow(new Share("2", ShareTypes.Group, "familie", "Familie", 1, "2027-06-30 00:00:00", null, false)),
    new ShareRow(new Share("3", ShareTypes.PublicLink, "", "", 1, "2027-01-31 00:00:00", "https://cloud.example.org/s/Ab12Cd34Ef", true)),
};
Shot(shares, "5-freigaben");
shares.Close();

_ = MsgBox.Confirm(main, "Ordner freigebbar machen",
    "„Projekte“ ist danach nicht mehr Ende-zu-Ende-verschlüsselt.\n\nDer Ordner wird aus dem verschlüsselten Bereich entfernt und unverschlüsselt neu hochgeladen. Der Server und sein Betreiber können die Dateien dann lesen.",
    "Unverschlüsselt hochladen");
Dispatcher.UIThread.RunJobs();
var box = main.OwnedWindows.OfType<MsgBox>().First();
Shot(box, "6-meldung");
box.Close();
main.Close();
try { Directory.Delete(work, true); } catch (IOException) { }
