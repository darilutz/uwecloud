using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace UweCloud.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Jedes Fenster bekommt das UC-Logo als Symbol.
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => window.Icon ??= Logo.Icon);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Program.AlreadyRunning)
            {
                desktop.MainWindow = MsgBox.Standalone("UweCloud läuft bereits",
                    "Es ist schon ein UweCloud-Fenster geöffnet. Schließe es oder warte, bis der laufende Spiegellauf fertig ist.");
            }
            else if (Program.QuickTarget is { } target)
            {
                var window = new ProgressWindow { WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowInTaskbar = true };
                window.SetStatus("UweCloud", "Starte…");
                window.Opened += async (_, _) => await new QuickMirror(AppState.Load(), window, target).RunAsync();
                desktop.MainWindow = window;
            }
            else
            {
                desktop.MainWindow = new MainWindow();
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
