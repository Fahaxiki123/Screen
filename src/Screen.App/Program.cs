using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using Screen.Core;

namespace Screen.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var started = Stopwatch.GetTimestamp();
        // Helpers and secondary launches never need WPF, its theme dictionaries or a tray icon.
        if (AssemblyPreloadWorker.TryRunFromArgs(args))
        {
            return 0;
        }

        using var instance = new SingleInstanceCoordinator();
        try
        {
            if (!instance.TryBecomePrimary())
            {
                SingleInstanceCoordinator.NotifyPrimary(requestCapture: !args.Contains(
                    StartupService.StartupArgument, StringComparer.OrdinalIgnoreCase));
                return 0;
            }
            // Only the primary may migrate settings. Overlap disk I/O and JSON initialization
            // with WPF startup, then consume the same snapshot when registering shortcuts.
            return RunDesktop(instance, Task.Run(StartupSettings.Load), started);
        }
        catch (Exception exception)
        {
            SimpleLogger.LogError("Screen initialization failed", exception);
            MessageBox.Show($"Flick 启动失败，即将退出：{exception.Message}", "Flick",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return -1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunDesktop(SingleInstanceCoordinator instance, Task<StartupSettings> settings, long started)
    {
        var app = new App { PrimaryInstance = instance, InitialSettings = settings, Started = started };
        app.InitializeComponent();
        return app.Run();
    }
}

internal sealed record StartupSettings(JsonSettingsStore Store, AppSettings Settings, bool LoadFailed)
{
    public static StartupSettings Load() => Read(new JsonSettingsStore());

    internal static StartupSettings Read(JsonSettingsStore store)
    {
        try
        {
            if (store.TryMigrateLegacyDefaultProvider(out var settings))
            {
                SimpleLogger.LogInfo("Migrated legacy translation settings.");
            }
            return new(store, settings, false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A transient file lock must not disable the tray or overwrite the user's configuration.
            SimpleLogger.LogWarning($"Settings load failed, using defaults: {exception.Message}");
            return new(store, new AppSettings(), true);
        }
    }
}
