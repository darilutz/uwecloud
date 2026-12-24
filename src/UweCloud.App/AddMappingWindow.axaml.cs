using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using UweCloud.Core;

namespace UweCloud.App;

/// <summary>Legt eine neue Zuordnung an. Ergebnis: die Zuordnung oder null.</summary>
public partial class AddMappingWindow : Window
{
    readonly AppState? _state;

    public AddMappingWindow() => InitializeComponent();

    public AddMappingWindow(AppState state) : this()
    {
        _state = state;
        SourceBox.TextChanged += (_, _) => UpdateTarget();
        NameBox.TextChanged += (_, _) => UpdateTarget();
        EncryptedRadio.IsCheckedChanged += (_, _) => UpdateTarget();
        UpdateTarget();
    }

    FolderMapping Current() => new()
    {
        Name = NameBox.Text ?? "",
        SourcePath = (SourceBox.Text ?? "").Trim(),
        Mode = ShareableRadio.IsChecked == true ? FolderMode.Shareable : FolderMode.Encrypted,
    };

    void UpdateTarget()
    {
        if (_state == null) return;
        var m = Current();
        TargetText.Text = m.Name == "" ? "" : "Kopie auf diesem Rechner: " + _state.Settings.TargetPathFor(m);
        ErrorText.IsVisible = false;
    }

    async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Lokalen Ordner auswählen", AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path == null) return;
        SourceBox.Text = path;
        if (string.IsNullOrWhiteSpace(NameBox.Text))
            NameBox.Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
    }

    void OnOk(object? sender, RoutedEventArgs e)
    {
        if (_state == null) return;
        var m = Current();
        var s = _state.Settings;
        var error = MappingRules.ValidateName(m.Name, s)
                    ?? MappingRules.ValidatePaths(s, m)
                    ?? MappingRules.ValidateNewTarget(s.TargetPathFor(m));
        if (error == null && s.Mappings.Any(x => AppPaths.IsSameOrInside(m.SourcePath, x.SourcePath) || AppPaths.IsSameOrInside(x.SourcePath, m.SourcePath)))
            error = "Dieser Ordner überschneidet sich mit einer vorhandenen Zuordnung.";
        if (error != null)
        {
            ErrorText.Text = error;
            ErrorText.IsVisible = true;
            return;
        }
        Close(m);
    }

    void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
