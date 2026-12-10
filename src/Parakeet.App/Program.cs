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

        if (installation is not null)
        {
            GitHubReleaseUpdater.RemoveStaleDownloads();
            App.Updater = new GitHubReleaseUpdater(installation, PackagingIdentity.Version);
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Used by the visual designer and by the headless test host.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
