using Avalonia;
using Parakeet.App.Services;

namespace Parakeet.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var installation = PackagingIdentity.CurrentInstallation();
        if (args is ["--uninstall-data"])
        {
            if (installation is not null && Environment.UserInteractive)
            {
                UninstallCleanup.Run(installation.RootDirectory);
            }

            return 0;
        }

        // Held until this process exits, so Setup and Uninstall can tell that an installed copy is running.
        using var running = installation is null ? null : HoldRunningMutex();
        if (installation is not null)
        {
            GitHubReleaseUpdater.RemoveStaleDownloads();
            App.Updater = new GitHubReleaseUpdater(installation, PackagingIdentity.Version);
        }

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            // Removes an update that was downloaded but not installed.
            (App.Updater as IDisposable)?.Dispose();
        }
    }

    private static Mutex? HoldRunningMutex()
    {
        try
        {
            return new Mutex(initiallyOwned: false, PackagingIdentity.AppMutexName);
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            // Setup also checks the installed files, so a missing mutex must not stop the app.
            return null;
        }
    }

    /// <summary>Configures the desktop entry point and the visual designer.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
