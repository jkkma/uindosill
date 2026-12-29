using System.Reflection;
using System.Text;

namespace Parakeet.App.Services;

/// <summary>The shared identity of the desktop application and its installer.</summary>
public static class PackagingIdentity
{
    private const string DesktopExecutable = "Uindosill.exe";
    private const string ChannelFile = "install-channel.txt";
    internal const string PayloadInventoryFile = "install-files.txt";
    internal const string PendingInventoryFile = "install-files.pending";
    internal const string PendingInventoryTempFile = "install-files.pending.tmp";
    private const string StagingFolder = "install-staging";
    private const string BackupFolder = "install-backup";
    private const long MaxInventoryBytes = 4L * 1024 * 1024;

    /// <summary>The package ID read by the installer build and stamped on the app assembly.</summary>
    public static string PackageId { get; } = ReadMetadata("InstallerPackageId");

    internal static string Version { get; } = ReadMetadata("InstallerVersion");

    internal static string SetupMutexName => $"{PackageId}Setup";

    internal static string AppMutexName => $@"Local\{PackageId}Application";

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

    internal static DesktopInstallation? FindInstallation(
        string installRoot,
        string directory,
        string executable,
        Func<bool>? isSetupRunning = null)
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
            if (!File.Exists(channelPath) || IsReparsePoint(channelPath))
            {
                return null;
            }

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

            if (!hasUninstaller)
            {
                return null;
            }

            var repairReason = CheckInstallationHealth(root, isSetupRunning);
            return new DesktopInstallation(root, channel, repairReason, CheckDiskHealth: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the Windows installer mutex is currently held by a running Setup process.
    /// </summary>
    internal static bool IsSetupRunning()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (Mutex.TryOpenExisting(SetupMutexName, out var mutex))
            {
                mutex.Dispose();
                return true;
            }

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Access denied means the named mutex exists in the session.
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks whether an installed directory shows signs of an interrupted or incomplete install
    /// that warrants offering a same-version repair. Returns null when the installation looks intact.
    /// </summary>
    internal static string? CheckInstallationHealth(string root, Func<bool>? isSetupRunning = null)
    {
        try
        {
            var setupRunning = (isSetupRunning ?? IsSetupRunning)();
            var pendingPath = Path.Combine(root, PendingInventoryFile);
            var pendingTempPath = Path.Combine(root, PendingInventoryTempFile);
            if ((Path.Exists(pendingPath) || Path.Exists(pendingTempPath)) && !setupRunning)
            {
                return "A previous update did not finish cleanly.";
            }

            var inventoryPath = Path.Combine(root, PayloadInventoryFile);
            if (!File.Exists(inventoryPath))
            {
                return "The installation file manifest is missing.";
            }

            var inventoryAttributes = File.GetAttributes(inventoryPath);
            if ((inventoryAttributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                return "The installation file manifest is invalid.";
            }

            using var stream = new FileStream(
                inventoryPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > MaxInventoryBytes)
            {
                return "The installation file manifest is invalid.";
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var count = 0;
            var hasExecutable = false;
            var hasChannel = false;
            var hasMissingFile = false;

            while (reader.ReadLine() is { } line)
            {
                count++;
                if (!TryValidatePayloadEntry(root, line, out var existsOnDisk))
                {
                    return "The installation file manifest is invalid.";
                }

                if (string.Equals(line, DesktopExecutable, StringComparison.OrdinalIgnoreCase))
                {
                    hasExecutable = true;
                }
                else if (string.Equals(line, ChannelFile, StringComparison.OrdinalIgnoreCase))
                {
                    hasChannel = true;
                }

                if (!existsOnDisk)
                {
                    hasMissingFile = true;
                }
            }

            if (count == 0 || !hasExecutable || !hasChannel)
            {
                return "The installation file manifest is incomplete.";
            }

            return hasMissingFile ? "One or more installed files are missing." : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "Could not verify the installed application files.";
        }
    }

    private static bool TryValidatePayloadEntry(string root, string relativePath, out bool existsOnDisk)
    {
        existsOnDisk = false;
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        foreach (var ch in relativePath)
        {
            if (ch < 32 || ch is ':' or '/' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        var parts = relativePath.Split('\\');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 || !string.Equals(part, part.Trim(), StringComparison.Ordinal) || part[^1] == '.')
            {
                return false;
            }
        }

        var first = parts[0];
        if (string.Equals(first, StagingFolder, StringComparison.OrdinalIgnoreCase)
            || string.Equals(first, BackupFolder, StringComparison.OrdinalIgnoreCase)
            || first.StartsWith(PendingInventoryFile, StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("unins", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var expectDirectory = i < parts.Length - 1;
            if (!Path.Exists(current))
            {
                existsOnDisk = false;
                return true;
            }

            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (isDirectory != expectDirectory)
            {
                return false;
            }
        }

        existsOnDisk = true;
        return true;
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}

internal sealed record DesktopInstallation(
    string RootDirectory,
    string Channel,
    string? RepairReason = null,
    bool CheckDiskHealth = false)
{
    public bool NeedsRepair => RepairReason is not null;
}
