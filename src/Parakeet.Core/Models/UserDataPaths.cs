namespace Parakeet.Core.Models;

/// <summary>
/// The one place this product keeps files that belong to the user rather than to the build.
/// </summary>
/// <remarks>Models and settings live outside the installation directory so they survive
/// updates and are kept by default on uninstall.</remarks>
public static class UserDataPaths
{
    /// <summary>
    /// The single directory name this product owns under local application data.
    /// </summary>
    public const string DirectoryName = "Uindosill";

    /// <summary>Environment variable that overrides the location, for portable installs and tests.</summary>
    /// <remarks>
    /// The models directory and the settings file have had one of these for as long as the suite
    /// has needed to stay out of the user's files; everything else under this root had none, so a
    /// caller that asked this class rather than one of those two reached the real profile whatever
    /// a test had redirected. That was measured rather than reasoned about on 2026-09-01: the App
    /// suite, on a machine with the cuda natives vendored and an NVIDIA driver, opened a window per
    /// test and downloaded 122 MB of the CUDA pack into the maintainer's own
    /// <c>%LOCALAPPDATA%\Uindosill</c> — <c>MainWindowViewModel.CudaPackRoot</c> is this method,
    /// and neither redirect covered it. One variable here covers every caller of the one place,
    /// present and future, which is the reasoning <c>TestUserData</c> already gives for redirecting
    /// unconditionally rather than at each call site.
    /// </remarks>
    public const string DirectoryEnvironmentVariable = "UINDOSILL_USER_DATA_DIR";

    /// <summary>
    /// <c>%LOCALAPPDATA%\Uindosill</c> on Windows, and the XDG equivalent elsewhere, always resolved
    /// through the platform API so redirected and roaming profiles keep working — never a hardcoded
    /// <c>%USERPROFILE%\.cache</c>, which is how managed Windows fleets get broken. Overridden
    /// whole by <see cref="DirectoryEnvironmentVariable"/>, which the models directory and the
    /// settings file then follow, because both are defined against this.
    /// </summary>
    public static string RootDirectory()
    {
        if (Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable) is { Length: > 0 } redirected)
        {
            return redirected;
        }

        return DefaultRootDirectory();
    }

    /// <summary>The data directory owned by the product, regardless of runtime overrides.</summary>
    public static string DefaultRootDirectory()
    {
        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create);

        if (string.IsNullOrEmpty(localAppData))
        {
            // A profile with no local application data is broken, but falling back to the
            // current directory would scatter 670 MB blobs wherever the app happened to start.
            return Path.Combine(Path.GetTempPath(), DirectoryName);
        }

        return Path.Combine(localAppData, DirectoryName);
    }
}
