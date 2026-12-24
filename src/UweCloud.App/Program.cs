using Avalonia;

namespace UweCloud.App;

static class Program
{
    /// <summary>Bei „--mirror all“ oder „--mirror &lt;Kennung&gt;“: sofort spiegeln und beenden.</summary>
    public static string? QuickTarget { get; private set; }

    /// <summary>Es läuft schon ein UweCloud. Zwei gleichzeitig würden sich in die Quere kommen.</summary>
    public static bool AlreadyRunning { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        var i = Array.IndexOf(args, "--mirror");
        if (i >= 0 && i + 1 < args.Length) QuickTarget = args[i + 1];

        using var mutex = new Mutex(true, "UweCloud.EineInstanz", out var isFirst);
        // Nach einem Update startet die neue exe, während sich die alte noch beendet: kurz auf sie warten.
        if (!isFirst && args.Contains("--after-update"))
        {
            try { isFirst = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { isFirst = true; }
        }
        AlreadyRunning = !isFirst;
        if (isFirst) UweCloud.Core.Updater.CleanupOld(Environment.ProcessPath);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
