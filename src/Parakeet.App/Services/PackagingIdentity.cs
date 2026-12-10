using System.Reflection;

namespace Parakeet.App.Services;

/// <summary>The shared identity of the desktop application and its installer.</summary>
public static class PackagingIdentity
{
    private const string DesktopExecutable = "Uindosill.exe";
    private const string ChannelFile = "install-channel.txt";

    /// <summary>The package ID read by the installer build and stamped on the app assembly.</summary>
    public static string PackageId { get; } = ReadMetadata("InstallerPackageId");

    internal static string Version { get; } = ReadMetadata("InstallerVersion");

    private static string ReadMetadata(string key) => typeof(PackagingIdentity).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => string.Equals(attribute.Key, key, StringComparison.Ordinal))
        .Value ?? throw new InvalidOperationException($"Missing assembly metadata for {key}.");

    /// <summary>The default per-user application directory.</summary>
    public static string InstallRootDirectory()
    {
        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return Path.Combine(string.IsNullOrEmpty(localAppData) ? Path.GetTempPath() : localAppData,
            "Programs", PackageId);
    }

    internal static DesktopInstallation? CurrentInstallation() =>
        OperatingSystem.IsWindows() && Environment.ProcessPath is { } executable
            ? FindInstallation(InstallRootDirectory(), AppContext.BaseDirectory, executable)
            : null;

    internal static DesktopInstallation? FindInstallation(string installRoot, string directory, string executable)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!string.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot)),
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.Combine(root, DesktopExecutable), Path.GetFullPath(executable),
                StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
        {
            return null;
        }

        try
        {
            var channelPath = Path.Combine(root, ChannelFile);
            using var marker = File.OpenRead(channelPath);
            if (marker.Length > 32)
            {
                return null;
            }

            using var reader = new StreamReader(marker);
            var channel = reader.ReadToEnd().Trim();
            if (channel is not ("win" or "win-cuda"))
            {
                return null;
            }

            // The marker selects the channel. The uninstaller pair identifies an installed copy.
            var hasUninstaller = Directory.EnumerateFiles(root, "unins*.exe").Any(uninstaller =>
            {
                var name = Path.GetFileNameWithoutExtension(uninstaller);
                return name.Length == 8 && !name.AsSpan(5).ContainsAnyExceptInRange('0', '9')
                    && File.Exists(Path.ChangeExtension(uninstaller, ".dat"));
            });

            return hasUninstaller ? new DesktopInstallation(root, channel) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed record DesktopInstallation(string RootDirectory, string Channel);
